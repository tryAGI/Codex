using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

public sealed partial class CodexMacOsRootedFileSystem
{
    /// <summary>Explicit write capability for directory creation only. The host must exclude
    /// topology changes, mounts and renames until the lease is released and bind the exact
    /// authorized request. Each missing directory is separately authorized before creation.
    /// Partial recursive creation may survive cancellation. Never automatically retry.</summary>
    public CodexNativeRpcRoute CreateDirectoryRoute(string connection,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>> acquireExclusive)
    {
        ArgumentNullException.ThrowIfNull(acquireExclusive);
        if (connection != connectionId) throw new UnauthorizedAccessException("Filesystem connection mismatch.");
        return new("fs/createDirectory", async (parameters, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (parameters is not { ValueKind: JsonValueKind.Object } body) throw Invalid("Expected directory request.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in body.EnumerateObject())
                if (field.Name is not ("path" or "recursive") || !names.Add(field.Name)) throw Invalid("Invalid directory parameters.");
            if (!body.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String ||
                value.GetString() is not { } path) throw Invalid("Missing directory path.");
            ValidateAbsolute(path);
            if (!path.StartsWith(root + "/", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Directory must be strictly within the bound root.");
            var recursive = true;
            if (body.TryGetProperty("recursive", out var flag) && flag.ValueKind != JsonValueKind.Null)
            {
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("Expected recursive flag.");
                recursive = flag.GetBoolean();
            }
            var components = path[(root.Length + 1)..].Split('/');
            if (components.Length > 128) throw Invalid("Directory depth exceeds the rooted limit.");
            await lifecycle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                CodexFileSystemAccess Access(string target) => new(connectionId, "fs/createDirectory", [], [target]);
                await authorize(Access(path), ct).ConfigureAwait(false);
                await using var lease = await acquireExclusive(Access(path), ct).ConfigureAwait(false)
                    ?? throw new UnauthorizedAccessException("Missing exclusive directory lease.");
                using var current = OpenAbsoluteDirectory(root);
                var actual = Stat(current);
                if (actual.Device != rootStat.Device || actual.Inode != rootStat.Inode)
                    throw new UnauthorizedAccessException("The bound filesystem root was replaced.");
                var directory = OpenRelative(rootHandle, ".", DirectoryOnly);
                try
                {
                    var target = root;
                    for (var i = 0; i < components.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var leaf = components[i];
                        target += "/" + leaf;
                        var before = StatRelative(checked((int)directory.DangerousGetHandle()), leaf);
                        if (before is { } found)
                        {
                            if (!Allowed(found) || found.Kind != CodexFileSystemNative.DirectoryKind)
                                throw new UnauthorizedAccessException("Disallowed rooted directory component.");
                            if (!recursive && i == components.Length - 1) throw new IOException("Directory already exists.");
                        }
                        else
                        {
                            if (!recursive && i != components.Length - 1) throw new DirectoryNotFoundException();
                            await authorize(Access(target), ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (MakeDirectoryAt(directory, leaf, 0x1c0) != 0) ThrowIo("mkdirat");
                        }
                        var child = OpenRelative(directory, leaf, DirectoryOnly);
                        directory.Dispose();
                        directory = child;
                        var after = Stat(directory);
                        if (after.Device != rootStat.Device || after.Kind != CodexFileSystemNative.DirectoryKind ||
                            before is { } original && after.Inode != original.Inode)
                            throw new UnauthorizedAccessException("Rooted directory changed during admission.");
                    }
                }
                finally { directory.Dispose(); }
                return JsonSerializer.SerializeToElement(new CodexFsEmpty(), CodexFileSystemJson.Default.CodexFsEmpty);
            }
            finally { lifecycle.Release(); }
        });
    }

    [LibraryImport("libc", EntryPoint = "mkdirat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MakeDirectoryAt(SafeFileHandle directory, string path, ushort mode);
}
