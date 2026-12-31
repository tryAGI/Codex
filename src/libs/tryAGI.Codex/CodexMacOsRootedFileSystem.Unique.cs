using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexMacOsRootedFileSystem
{
    /// <summary>Claim a directory with Rust's collision sequence, using exclusive descriptor-relative
    /// creation. The lease must protect all candidate names and descendants. Symlink traversal is
    /// never enabled. Existing real ancestors may be named in resolveSymlinksThrough.</summary>
    public CodexNativeRpcRoute CreateUniqueDirectoryRoute(string connection,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>> acquire)
    {
        ArgumentNullException.ThrowIfNull(acquire);
        if (connection != connectionId) throw new UnauthorizedAccessException("Filesystem connection mismatch.");
        const string method = "fs/createUniqueDirectory";
        return new(method, async (parameters, ct) =>
        {
            var json = CodexAppServerJson.Default;
            var args = CodexInventoryParams.Read(parameters, json.CodexAppServerFsCreateUniqueDirectoryParams);
            var relative = RelativeTarget(args.Path);
            var path = relative.Split('/');
            var children = args.Subdirectories ?? Array.Empty<string>();
            static bool Valid(string name, int limit) => !string.IsNullOrEmpty(name) && name is not ("." or "..") &&
                !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\', ':']) < 0 && StrictUtf8.GetByteCount(name) <= limit;
            if (path.Length > 128 || !Valid(path[^1], 218) || path.Any(p => !Valid(p, 255)) ||
                children.Count > 16 || children.Any(p => !Valid(p, 255)) ||
                children.Distinct(StringComparer.Ordinal).Count() != children.Count)
                throw Invalid("Invalid unique directory or subdirectory name.");
            if (args.ResolveSymlinksThrough is { } ancestor)
            {
                ValidateAbsolute(ancestor);
                if (ancestor != root && !ancestor.StartsWith(root + "/", StringComparison.Ordinal) ||
                    !args.Path.StartsWith(ancestor + "/", StringComparison.Ordinal))
                    throw Invalid("Expected a rooted directory ancestor.");
            }
            var parent = Path.GetDirectoryName(args.Path) ?? throw Invalid("Missing directory parent.");
            CodexFileSystemAccess Access(string target) => new(connection, method, [], [target]);
            await lifecycle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                await authorize(Access(args.Path), ct).ConfigureAwait(false);
                await using var lease = await acquire(Access(args.Path), ct).ConfigureAwait(false)
                    ?? throw new UnauthorizedAccessException("Missing directory namespace lease.");
                RequireRootIdentity();
                var directory = OpenRelative(rootHandle, ".", DirectoryOnly);
                try
                {
                    var absolute = root;
                    for (var i = 0; i + 1 < path.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        absolute += "/" + path[i];
                        var entry = StatRelative(checked((int)directory.DangerousGetHandle()), path[i]);
                        if (entry is null)
                        {
                            await authorize(Access(absolute), ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (MakeDirectoryAt(directory, path[i], 0x1c0) != 0) ThrowIo("mkdirat");
                        }
                        else if (!Allowed(entry.Value) || entry.Value.Kind != CodexFileSystemNative.DirectoryKind)
                            throw new UnauthorizedAccessException("Disallowed unique directory ancestor.");
                        var next = OpenRelative(directory, path[i], DirectoryOnly);
                        directory.Dispose();
                        directory = next;
                        RequireAllowed(Stat(directory));
                    }
                    foreach (var name in Candidates(path[^1]))
                    {
                        var claimed = parent + "/" + name;
                        ValidateAbsolute(claimed);
                        await authorize(Access(claimed), ct).ConfigureAwait(false);
                        foreach (var child in children)
                        {
                            var target = claimed + "/" + child;
                            ValidateAbsolute(target);
                            await authorize(Access(target), ct).ConfigureAwait(false);
                        }
                        ct.ThrowIfCancellationRequested();
                        if (MakeDirectoryAt(directory, name, 0x1c0) != 0)
                        {
                            if (Marshal.GetLastPInvokeError() == 17) continue;
                            ThrowIo("mkdirat");
                        }
                        using var selected = OpenRelative(directory, name, DirectoryOnly);
                        RequireAllowed(Stat(selected));
                        var complete = true;
                        foreach (var child in children)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (MakeDirectoryAt(selected, child, 0x1c0) != 0) complete = false;
                        }
                        return JsonSerializer.SerializeToElement(new CodexAppServerFsCreateUniqueDirectoryResponse(claimed, complete),
                            json.CodexAppServerFsCreateUniqueDirectoryResponse);
                    }
                    throw new IOException("Unique directory candidates exhausted.");
                }
                finally { directory.Dispose(); }
            }
            finally { lifecycle.Release(); }
        });
    }

    private static IEnumerable<string> Candidates(string preferred)
    {
        yield return preferred;
        for (var number = 2; number <= 100; number++)
            yield return preferred + "-" + number.ToString(CultureInfo.InvariantCulture);
        for (var i = 0; i < 5; i++) yield return preferred + "-" + Guid.NewGuid().ToString("D");
    }
}
