using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

/// <summary>Handle-relative filesystem for Linux x64/arm64 and local NTFS on 64-bit Windows.
/// Linux requires openat2 and statx mount identities. Windows requires a dedicated
/// host-protected NTFS workspace with private inherited ACLs and no drive remapping.
/// The host selects a private, stable filesystem root and must exclude device nodes,
/// alternate names, foreign mounts and concurrent namespace, inode and policy changes
/// under each operation grant. No unrestricted fallback. Recursive mutations may
/// partially commit on cancellation or I/O failure and must not be automatically replayed.</summary>
public sealed partial class CodexHandleRootedFileSystem : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxEntries = 10000, MaxBytes = 16 * 1024 * 1024;
    private readonly string connection;
    private readonly string root;
    private readonly SafeFileHandle handle;
    private readonly Func<CodexFileSystemAccess, CancellationToken, ValueTask> authorize;
    private readonly Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>> acquire;
    private readonly SemaphoreSlim gate = new(1, 1);

    private CodexHandleRootedFileSystem(string connection, string root, SafeFileHandle handle,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask> authorize,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>> acquire)
    {
        this.connection = connection;
        this.root = root;
        this.handle = handle;
        this.authorize = authorize;
        this.acquire = acquire;
    }

    /// <summary>Authorize and pin an existing host-selected root. The mandatory lease provider
    /// must cover the entire tree, including sibling staging files and candidate names. The
    /// root must remain protected during acquisition. The SDK never infers a lease from a path.</summary>
    public static async Task<CodexHandleRootedFileSystem> OpenAsync(string connection, string root,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask> authorize,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>> acquireExclusive,
        CancellationToken cancellationToken = default)
    {
        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException();
        ArgumentException.ThrowIfNullOrWhiteSpace(connection);
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(acquireExclusive);
        ValidatePath(root);
        await authorize(new(connection, "fs/rootOpen", [root], []), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var fd = Open(null, root, Directory | PathOnly) ?? throw new IOException("Missing root.");
        try
        {
            _ = Inspect(fd);
            return new(connection, root, fd, authorize, acquireExclusive);
        }
        catch { fd.Dispose(); throw; }
    }

    private static CodexFileSystemException Invalid(string message) => new(-32600, message);

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Any(char.IsControl) ||
            name.Contains('/') || Utf8.GetByteCount(name) > 255) throw Invalid("Invalid path component.");
        if (!OperatingSystem.IsWindows()) return;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (name.IndexOfAny(['\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 || name.EndsWith('.') ||
            name.EndsWith(' ') || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]))
            throw Invalid("Invalid NTFS component.");
    }

    private static void ValidatePath(string path)
    {
        var windows = OperatingSystem.IsWindows();
        if (string.IsNullOrEmpty(path) || path.Length > 4095 || Utf8.GetByteCount(path) > 4095 ||
            path.Count(c => c == Path.DirectorySeparatorChar) > 128 ||
            (windows ? path.Length < 4 || !char.IsAsciiLetterUpper(path[0]) || path[1] != ':' || path[2] != '\\'
                : path[0] != '/'))
            throw Invalid("Expected a bounded canonical absolute path.");
        foreach (var name in path[(windows ? 3 : 1)..].Split(Path.DirectorySeparatorChar)) ValidateName(name);
    }

    private string Relative(string path, bool allowRoot = false)
    {
        ValidatePath(path);
        if (allowRoot && path == root) return ".";
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Path outside the authorized subtree.");
        return path[(root.Length + 1)..];
    }

    private void CheckRoot()
    {
        using var current = Open(null, root, Directory | PathOnly) ?? throw new IOException("Missing root.");
        if (!Inspect(handle).Same(Inspect(current))) throw new UnauthorizedAccessException("Root identity changed.");
    }

    private static T Parse<T>(JsonElement? value, JsonTypeInfo<T> type, params string[] keys) where T : class
    {
        if (value is not { ValueKind: JsonValueKind.Object } obj ||
            obj.EnumerateObject().Any(p => !keys.Contains(p.Name, StringComparer.Ordinal)))
            throw Invalid("Unexpected filesystem parameters.");
        return CodexInventoryParams.Read(obj, type);
    }

    /// <summary>Register only the explicitly selected authority for this connection.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes(string connectionId, bool enableMutations = false)
    {
        if (connectionId != connection) throw new UnauthorizedAccessException("Connection mismatch.");
        var routes = new List<CodexNativeRpcRoute>();
        foreach (var method in new[] { "fs/readFile", "fs/getMetadata", "fs/readDirectory" })
            routes.Add(new(method, (args, ct) => ReadAsync(method, args, ct)));
        if (enableMutations)
            foreach (var method in new[] { "fs/writeFile", "fs/createDirectory", "fs/createUniqueDirectory", "fs/copy", "fs/remove" })
                routes.Add(new(method, (args, ct) => MutateAsync(method, args, ct)));
        return routes;
    }

    private async Task<T> ExecuteAsync<T>(CodexFileSystemAccess access, CancellationToken ct,
        Func<Task<T>> operation)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            // Host-visible arrays are independent of every subsequent admission.
            await authorize(access with { ReadPaths = [.. access.ReadPaths], WritePaths = [.. access.WritePaths] }, ct)
                .ConfigureAwait(false);
            await using var lease = await acquire(access, ct).ConfigureAwait(false)
                ?? throw new UnauthorizedAccessException("An exclusive filesystem grant is required.");
            ct.ThrowIfCancellationRequested();
            CheckRoot();
            var result = await operation().ConfigureAwait(false);
            CheckRoot();
            return result;
        }
        finally { gate.Release(); }
    }

    private Task<JsonElement> ReadAsync(string method, JsonElement? args, CancellationToken ct)
    {
        var json = CodexFileSystemJson.Default;
        var path = Parse(args, json.CodexFsPath, "path").Path;
        var relative = Relative(path, true);
        return ExecuteAsync(new(connection, method, [path], []), ct, async () =>
        {
            var entry = Lookup(relative) ?? throw new FileNotFoundException();
            if (method == "fs/getMetadata")
            {
                var modified = checked(entry.Modified * 1000 + entry.ModifiedNs / 1000000);
                var created = (entry.Mask & 0x800) == 0 ? 0 : checked(entry.Birth * 1000 + entry.BirthNs / 1000000);
                return JsonSerializer.SerializeToElement(new CodexFsMetadata(entry.IsDirectory, !entry.IsDirectory,
                    false, created, modified) { SizeBytes = entry.IsDirectory ? null : entry.Size }, json.CodexFsMetadata);
            }
            if (entry.IsDirectory != (method == "fs/readDirectory")) throw Invalid("Wrong filesystem entry type.");
            using var fd = Reopen(relative, entry);
            if (!entry.IsDirectory)
            {
                var bytes = await ReadBytesAsync(fd, entry, ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(new CodexFsReadFile(Convert.ToBase64String(bytes)), json.CodexFsReadFile);
            }
            var entries = new List<CodexFsDirectoryEntry>();
            foreach (var name in Names(fd, MaxEntries, ct))
            {
                var child = path + Path.DirectorySeparatorChar + name;
                var sub = Relative(child);
                await authorize(new(connection, method, [child], []), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var info = Lookup(sub) ?? throw new IOException("Directory changed.");
                entries.Add(new(name, info.IsDirectory, !info.IsDirectory));
            }
            return JsonSerializer.SerializeToElement(new CodexFsDirectory([.. entries]), json.CodexFsDirectory);
        });
    }

    private static async Task<byte[]> ReadBytesAsync(SafeFileHandle fd, Metadata entry, CancellationToken ct)
    {
        if (entry.Size > MaxBytes) throw Invalid("Read exceeds byte budget.");
        var bytes = new byte[(int)entry.Size];
        for (var offset = 0; offset < bytes.Length;)
        {
            var read = await RandomAccess.ReadAsync(fd, bytes.AsMemory(offset), offset, ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        var after = Inspect(fd);
        if (entry.Size != after.Size || entry.Modified != after.Modified || entry.ModifiedNs != after.ModifiedNs)
            throw new IOException("Input changed.");
        return bytes;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { handle.Dispose(); }
        finally { gate.Release(); }
    }
}
