using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

/// <summary>Exclusive topology and policy lease for a rooted write. The lease supplies an
/// empty private regular template on the same APFS volume. Keep it stable and free of ACLs,
/// extended attributes and sensitive metadata. It is cloned, never written or consumed.</summary>
public interface ICodexMacOsWriteLease : IAsyncDisposable
{
    /// <summary>Host-owned empty 0600 template open for reading.</summary>
    SafeFileHandle EmptyTemplate { get; }
}

public sealed partial class CodexMacOsRootedFileSystem
{
    /// <summary>Separate opt-in write and copy routes. The host must freeze mount, alias,
    /// policy and directory topology for the entire operation and authorize private staging
    /// within each destination directory. Missing clone support fails closed. Each file
    /// replacement is atomic. A recursive operation can partially complete and is never replayed.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> CreateWriteRoutes(string connection,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<ICodexMacOsWriteLease>> acquire)
    {
        if (connection != connectionId) throw new UnauthorizedAccessException("Filesystem connection mismatch.");
        ArgumentNullException.ThrowIfNull(acquire);
        return new CodexNativeRpcRoute[]
        {
            new("fs/writeFile", (p, ct) => MutateAsync(p, false, acquire, ct)),
            new("fs/copy", (p, ct) => MutateAsync(p, true, acquire, ct)),
        };
    }

    private string RelativeTarget(string path)
    {
        ValidateAbsolute(path);
        if (!path.StartsWith(root + "/", StringComparison.Ordinal)) throw Invalid("Expected a path below the pinned root.");
        return path[(root.Length + 1)..];
    }

    private async Task<JsonElement> MutateAsync(JsonElement? value, bool copy,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<ICodexMacOsWriteLease>> acquire, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (value is not { ValueKind: JsonValueKind.Object } body) throw Invalid("Expected rooted mutation.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in body.EnumerateObject())
            if (!seen.Add(field.Name) || (copy ? field.Name is not ("sourcePath" or "destinationPath" or "recursive")
                : field.Name is not ("path" or "dataBase64"))) throw Invalid("Unexpected rooted mutation field.");
        byte[]? bytes = null;
        string? source = null;
        string destination;
        var recursive = false;
        try
        {
            if (copy)
            {
                var args = body.Deserialize(CodexFileSystemJson.Default.CodexFsCopy) ?? throw Invalid("Missing copy request.");
                source = RelativeTarget(args.SourcePath);
                destination = RelativeTarget(args.DestinationPath);
                recursive = args.Recursive;
            }
            else
            {
                var args = body.Deserialize(CodexFileSystemJson.Default.CodexFsWriteFile) ?? throw Invalid("Missing write request.");
                destination = RelativeTarget(args.Path);
                if (args.DataBase64 is null || args.DataBase64.Length > (maximumReadBytes + 2) / 3 * 4)
                    throw Invalid("Invalid rooted write size.");
                bytes = Convert.FromBase64String(args.DataBase64);
                if (bytes.Length > maximumReadBytes || Convert.ToBase64String(bytes) != args.DataBase64)
                    throw Invalid("Invalid rooted write encoding.");
            }
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            throw Invalid("Invalid rooted mutation parameters.");
        }
        var method = copy ? "fs/copy" : "fs/writeFile";
        CodexFileSystemAccess Access(string? from, string target) =>
            new(connectionId, method, from is null ? [] : [root + "/" + from], [root + "/" + target]);
        await lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await authorize(Access(source, destination), ct).ConfigureAwait(false);
            await using var lease = await acquire(Access(source, destination), ct).ConfigureAwait(false)
                ?? throw new UnauthorizedAccessException("Missing exclusive write lease.");
            RequireRootIdentity();
            var template = Stat(lease.EmptyTemplate);
            RequireAllowed(template);
            if (template.Kind != CodexFileSystemNative.Regular || template.Size != 0 || (template.Mode & 0xfff) != 0x180)
                throw new UnauthorizedAccessException("Invalid write template.");
            var visited = new HashSet<(uint, ulong)>();
            var plan = new List<(string? From, string To, EntryStat? Identity)>();
            long totalBytes = 0;
            async Task CollectAsync(string from, string to, int depth)
            {
                ct.ThrowIfCancellationRequested();
                if (depth >= 128 || plan.Count >= MaximumEntries) throw Invalid("Rooted copy budget exceeded.");
                ValidateAbsolute(root + "/" + from);
                ValidateAbsolute(root + "/" + to);
                await authorize(Access(from, to), ct).ConfigureAwait(false);
                using var parent = WriteParent(from, ct);
                var entry = StatRelative(checked((int)parent.DangerousGetHandle()), Path.GetFileName(from))
                    ?? throw new FileNotFoundException("Missing rooted copy source.");
                RequireAllowed(entry);
                if (entry.Inode == template.Inode || !visited.Add((entry.Device, entry.Inode)))
                    throw new UnauthorizedAccessException("Aliased copy source.");
                plan.Add((from, to, entry));
                if (entry.Kind == CodexFileSystemNative.Regular)
                {
                    if (entry.Size < 0 || entry.Size > maximumReadBytes - totalBytes) throw Invalid("Copy exceeds rooted byte budget.");
                    totalBytes += entry.Size;
                    return;
                }
                if (!recursive) throw Invalid("Directory copy requires recursive mode.");
                using var opened = OpenRelative(rootHandle, from, DirectoryOnly);
                if (Stat(opened) != entry) throw new IOException("Rooted copy source changed.");
                foreach (var child in DirectoryEntries(opened, ct, true))
                    await CollectAsync(from + "/" + child.FileName, to + "/" + child.FileName, depth + 1).ConfigureAwait(false);
            }

            if (source is null) plan.Add((null, destination, null));
            else await CollectAsync(source, destination, 0).ConfigureAwait(false);
            RequireRootIdentity();
            foreach (var operation in plan)
            {
                ct.ThrowIfCancellationRequested();
                using var directory = WriteParent(operation.To, ct);
                var parentStat = Stat(directory);
                if (visited.Contains((parentStat.Device, parentStat.Inode))) throw Invalid("Destination inside copy source.");
                var name = Path.GetFileName(operation.To);
                var existing = StatRelative(checked((int)directory.DangerousGetHandle()), name);
                if (existing is { } target)
                {
                    RequireAllowed(target);
                    if (target.Inode == template.Inode || visited.Contains((target.Device, target.Inode)))
                        throw Invalid("Overlapping rooted mutation.");
                }
                if (operation.Identity is { Kind: CodexFileSystemNative.DirectoryKind })
                {
                    if (existing is { Kind: not CodexFileSystemNative.DirectoryKind }) throw Invalid("Destination is not a directory.");
                    if (existing is null && MakeDirectoryAt(directory, name, 0x1c0) != 0) ThrowIo("mkdirat");
                    continue;
                }
                if (existing is { Kind: not CodexFileSystemNative.Regular }) throw Invalid("Expected a regular file destination.");
                using var input = operation.From is null ? null : OpenRelative(rootHandle, operation.From, 0);
                if (input is not null && Stat(input) != operation.Identity) throw new IOException("Rooted copy input changed.");
                await ReplaceFileAsync(directory, name, existing, input, operation.Identity?.Size ?? 0,
                    bytes, lease.EmptyTemplate, ct).ConfigureAwait(false);
            }
            return JsonSerializer.SerializeToElement(new CodexFsEmpty(), CodexFileSystemJson.Default.CodexFsEmpty);
        }
        finally { lifecycle.Release(); }
    }

    private SafeFileHandle WriteParent(string relative, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(relative);
        return OpenCheckedParent(string.IsNullOrEmpty(parent) ? "." : parent, false, ct)
            ?? throw new DirectoryNotFoundException();
    }

    private async Task ReplaceFileAsync(SafeFileHandle directory, string name, EntryStat? original,
        SafeFileHandle? input, long length, byte[]? bytes, SafeFileHandle template, CancellationToken ct)
    {
        var staging = ".codex-" + Guid.NewGuid().ToString("N");
        ct.ThrowIfCancellationRequested();
        // fclonefileat creates exclusively without the Darwin arm64 variadic openat creation ABI.
        if (CloneAt(template, directory, staging, 0) != 0) ThrowIo("fclonefileat");
        var published = false;
        try
        {
            const int writeOnly = 1;
            using var handle = OpenRelative(directory, staging, writeOnly);
            var file = Stat(handle);
            RequireAllowed(file);
            if (file.Kind != CodexFileSystemNative.Regular || file.Size != 0 || (file.Mode & 0xfff) != 0x180)
                throw new UnauthorizedAccessException("Unexpected staged file.");
            if (input is not null)
            {
                var buffer = new byte[65536];
                long offset = 0;
                while (offset < length)
                {
                    var count = (int)Math.Min(buffer.Length, length - offset);
                    var read = await RandomAccess.ReadAsync(input, buffer.AsMemory(0, count), offset, ct).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException();
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), offset, ct).ConfigureAwait(false);
                    offset += read;
                }
            }
            else await RandomAccess.WriteAsync(handle, bytes ?? throw Invalid("Missing file bytes."), 0, ct).ConfigureAwait(false);
            RandomAccess.FlushToDisk(handle);
            RequireRootIdentity();
            var descriptor = checked((int)directory.DangerousGetHandle());
            var staged = StatRelative(descriptor, staging);
            if (staged is not { } current || current.Device != file.Device || current.Inode != file.Inode ||
                current.Links != 1 || StatRelative(descriptor, name) != original)
                throw new UnauthorizedAccessException("Rooted write identity changed.");
            ct.ThrowIfCancellationRequested();
            const uint exclusive = 0x00000004;
            if (RenameAt(directory, staging, directory, name, original is null ? exclusive : 0) != 0) ThrowIo("renameatx_np");
            published = true;
        }
        finally
        {
            if (!published && UnlinkAt(directory, staging, 0) != 0) ThrowIo("unlinkat");
        }
    }

    [LibraryImport("libc", EntryPoint = "fclonefileat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int CloneAt(SafeFileHandle source, SafeFileHandle destination, string name, uint flags);

    [LibraryImport("libc", EntryPoint = "renameatx_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAt(SafeFileHandle source, string from, SafeFileHandle destination, string to, uint flags);
}
