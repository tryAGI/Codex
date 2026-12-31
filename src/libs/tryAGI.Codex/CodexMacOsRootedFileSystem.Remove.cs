using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

public sealed partial class CodexMacOsRootedFileSystem
{
    private sealed record Removal(string Parent, string Name, EntryStat Identity);

    /// <summary>Opt-in removal under a stable private root. The host must prevent namespace,
    /// mount, inode alias and policy changes throughout the exclusive grant. Preflight the
    /// complete bounded tree before deleting anything. A mid-operation I/O error can leave
    /// partial changes, so never replay an uncertain request automatically.</summary>
    public CodexNativeRpcRoute CreateRemoveRoute(string connection,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask<IAsyncDisposable>> acquireExclusive)
    {
        ArgumentNullException.ThrowIfNull(acquireExclusive);
        if (connection != connectionId) throw new UnauthorizedAccessException("Filesystem connection mismatch.");
        return new("fs/remove", async (value, ct) =>
        {
            if (value is not { ValueKind: JsonValueKind.Object } body) throw Invalid("Expected remove request.");
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in body.EnumerateObject())
                if (!fields.Add(property.Name) || property.Name is not ("path" or "recursive" or "force"))
                    throw Invalid("Invalid remove parameters.");
            CodexFsRemove args;
            try { args = body.Deserialize(CodexFileSystemJson.Default.CodexFsRemove) ?? throw Invalid("Missing remove parameters."); }
            catch (JsonException) { throw Invalid("Invalid remove parameters."); }
            ValidateAbsolute(args.Path);
            if (!args.Path.StartsWith(root + "/", StringComparison.Ordinal)) throw Invalid("Removal must be below the root.");
            var relative = args.Path[(root.Length + 1)..];
            CodexFileSystemAccess Access(string path) => new(connectionId, "fs/remove", [], [path]);
            await lifecycle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                await authorize(Access(args.Path), ct).ConfigureAwait(false);
                await using var lease = await acquireExclusive(Access(args.Path), ct).ConfigureAwait(false)
                    ?? throw new UnauthorizedAccessException("Missing exclusive removal lease.");
                RequireRootIdentity();
                var plan = new List<Removal>();
                var visited = new HashSet<(uint Device, ulong Inode)>();
                var parentPath = Path.GetDirectoryName(relative);
                var parent = string.IsNullOrEmpty(parentPath) ? "." : parentPath;
                var name = Path.GetFileName(relative);
                using var directory = OpenCheckedParent(parent, args.Force ?? true, ct);
                if (directory is not null)
                {
                    var target = StatRelative(checked((int)directory.DangerousGetHandle()), name);
                    if (target is { } entry)
                        await PlanRemovalAsync(parent, name, entry, args.Recursive ?? true, plan, visited, 0, ct).ConfigureAwait(false);
                    else if (args.Force == false) throw new FileNotFoundException("Missing removal target.");
                }
                ct.ThrowIfCancellationRequested();
                RequireRootIdentity();
                foreach (var item in plan)
                {
                    ct.ThrowIfCancellationRequested();
                    using var owner = OpenRelative(rootHandle, item.Parent, DirectoryOnly);
                    RequireAllowed(Stat(owner));
                    var actual = StatRelative(checked((int)owner.DangerousGetHandle()), item.Name);
                    if (actual is not { } found || !Allowed(found) || found.Device != item.Identity.Device ||
                        found.Inode != item.Identity.Inode || found.Kind != item.Identity.Kind)
                        throw new UnauthorizedAccessException("Rooted target changed before removal.");
                    const int removeDirectory = 0x0080;
                    if (UnlinkAt(owner, item.Name, found.Kind == CodexFileSystemNative.DirectoryKind ? removeDirectory : 0) != 0)
                        ThrowIo("unlinkat");
                }
                return JsonSerializer.SerializeToElement(new CodexFsEmpty(), CodexFileSystemJson.Default.CodexFsEmpty);
            }
            finally { lifecycle.Release(); }
        });
    }

    private void RequireRootIdentity()
    {
        using var current = OpenAbsoluteDirectory(root);
        var stat = Stat(current);
        if (stat.Device != rootStat.Device || stat.Inode != rootStat.Inode)
            throw new UnauthorizedAccessException("Rooted directory was replaced.");
    }

    private SafeFileHandle? OpenCheckedParent(string parent, bool allowMissing, CancellationToken ct)
    {
        var directory = OpenRelative(rootHandle, ".", DirectoryOnly);
        try
        {
            if (parent != ".")
                foreach (var component in parent.Split('/'))
                {
                    ct.ThrowIfCancellationRequested();
                    var found = StatRelative(checked((int)directory.DangerousGetHandle()), component);
                    if (found is null && allowMissing)
                    {
                        directory.Dispose();
                        return null;
                    }
                    if (found is not { } entry || !Allowed(entry) || entry.Kind != CodexFileSystemNative.DirectoryKind)
                        throw new UnauthorizedAccessException("Unapproved rooted parent.");
                    var child = OpenRelative(directory, component, DirectoryOnly);
                    directory.Dispose();
                    directory = child;
                    var actual = Stat(child);
                    if (actual.Device != entry.Device || actual.Inode != entry.Inode)
                        throw new UnauthorizedAccessException("Rooted parent changed.");
                }
            return directory;
        }
        catch { directory.Dispose(); throw; }
    }

    private async Task PlanRemovalAsync(string parent, string name, EntryStat entry, bool recursive, List<Removal> plan,
        HashSet<(uint Device, ulong Inode)> seen, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireAllowed(entry);
        if (depth >= 128 || seen.Count >= MaximumEntries || !seen.Add((entry.Device, entry.Inode)))
            throw Invalid("Rooted removal exceeds limits or encounters an alias.");
        var relative = parent == "." ? name : parent + "/" + name;
        var absolute = root + "/" + relative;
        ValidateAbsolute(absolute);
        await authorize(new(connectionId, "fs/remove", [], [absolute]), ct).ConfigureAwait(false);
        if (entry.Kind == CodexFileSystemNative.DirectoryKind)
        {
            using var directory = OpenRelative(rootHandle, relative, DirectoryOnly);
            var actual = Stat(directory);
            if (actual.Device != entry.Device || actual.Inode != entry.Inode)
                throw new UnauthorizedAccessException("Rooted removal directory changed.");
            var children = DirectoryEntries(directory, ct, true);
            if (children.Length > 0 && !recursive) throw new IOException("Directory is not empty.");
            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                var found = StatRelative(checked((int)directory.DangerousGetHandle()), child.FileName)
                    ?? throw new IOException("Directory changed during removal.");
                await PlanRemovalAsync(relative, child.FileName, found, recursive, plan, seen, depth + 1, ct).ConfigureAwait(false);
            }
        }
        plan.Add(new(parent, name, entry));
    }

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnlinkAt(SafeFileHandle directory, string path, int flags);
}
