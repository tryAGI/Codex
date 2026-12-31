using System.Runtime.CompilerServices;

namespace tryAGI.Codex;

/// <summary>Explicit local search source for a host-protected stable workspace. The lease
/// must authorize the entire traversal, prevent unauthorized topology/alias replacement
/// and remain held until enumeration finishes. This is not an OS-level race-safe walker
/// for arbitrary concurrently mutable roots; use an enforcing remote source for those.
/// The host supplies its ignore policy. Metadata under .git is excluded.
/// Link traversal requires a separate grant for each alias and a stable confined target.</summary>
public sealed class CodexStableDirectoryFileSearchSource : ICodexFileSearchSource
{
    private readonly Func<CodexFileSearchRoot, CancellationToken, ValueTask<IAsyncDisposable>> acquire;
    private readonly Func<CodexFileSearchRoot, CodexFileSearchEntry, CancellationToken, ValueTask<bool>> ignored;
    private readonly int maximumEntries;
    private const int MaximumDepth = 128;

    /// <summary>Optional host approval of a link and its direct normalized target under the
    /// protected root. Both paths are relative. The host must enforce mount and alias boundaries
    /// throughout the root lease. Unknown reparse types are skipped.</summary>
    public Func<CodexFileSearchRoot, string, string, CancellationToken, ValueTask<bool>>? AuthorizeLinkAsync { get; init; }

    /// <summary>Opt into resolving nested links under the stable lease. Each hop
    /// requires a separate link grant, as does the visible alias to the final target.</summary>
    public bool AllowLinkChains { get; init; }

    /// <summary>Allow local drive symlinks and junctions only when the host lease
    /// protects physical volume boundaries, aliases and case rules. The separate
    /// authorization callback remains mandatory. Network and device paths are excluded.</summary>
    public bool AllowWindowsLinks { get; init; }

    private sealed record Frame(string Physical, string Visible, IEnumerator<string> Entries);

    /// <summary>Creates a local source with an explicit stable-root lease and host ignore policy.
    /// The lease callback must not return a no-op lease for an untrusted mutable directory;
    /// it must reject any root for which the necessary protection cannot be established.</summary>
    public CodexStableDirectoryFileSearchSource(
        Func<CodexFileSearchRoot, CancellationToken, ValueTask<IAsyncDisposable>> acquire,
        Func<CodexFileSearchRoot, CodexFileSearchEntry, CancellationToken, ValueTask<bool>> ignored,
        int maximumEntries = 100000)
    {
        this.acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
        this.ignored = ignored ?? throw new ArgumentNullException(nameof(ignored));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEntries, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumEntries, 1000000);
        this.maximumEntries = maximumEntries;
    }

    /// <inheritdoc />
    public async ValueTask AuthorizeAsync(CodexFileSearchRoot root, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var lease = await AcquireAsync(root, cancellationToken).ConfigureAwait(false);
        CheckRoot(root.Root);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<CodexFileSearchEntry> EnumerateAsync(CodexFileSearchRoot root,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var lease = await AcquireAsync(root, cancellationToken).ConfigureAwait(false);
        CheckRoot(root.Root);
        var stack = new Stack<Frame>();
        var visited = 0;
        try
        {
            stack.Push(new Frame(root.Root, "", Entries(root.Root)));
            while (stack.TryPeek(out var frame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!frame.Entries.MoveNext())
                {
                    stack.Pop().Entries.Dispose();
                    continue;
                }
                if (++visited > maximumEntries)
                    throw new IOException("Local file search traversal budget exceeded.");
                if (visited % 256 == 0) await Task.Yield();
                var path = frame.Entries.Current;
                if (!CodexFileSystem.IsWithin(path, root.Root) ||
                    string.Equals(path, root.Root, CodexFileSystem.PathComparison))
                    throw new IOException("Local search entry escaped its root.");
                if (string.Equals(Path.GetFileName(path), ".git", StringComparison.OrdinalIgnoreCase)) continue;
                var visible = Path.Combine(frame.Visible, Path.GetFileName(path));
                var kind = CodexFileSystemNative.Kind(path, false);
                if (kind == CodexFileSystemNative.Symlink)
                {
                    var target = await ResolveAliasAsync(root, visible, path, cancellationToken).ConfigureAwait(false);
                    if (target is null) continue;
                    path = target;
                    kind = CodexFileSystemNative.Kind(path, false);
                    if (stack.Any(parent => string.Equals(parent.Physical, path, CodexFileSystem.PathComparison))) continue;
                }
                if (kind is not (CodexFileSystemNative.Regular or CodexFileSystemNative.DirectoryKind)) continue;
                var entry = new CodexFileSearchEntry(visible, kind == CodexFileSystemNative.DirectoryKind);
                if (await ignored(root, entry, cancellationToken).ConfigureAwait(false)) continue;
                var physical = Path.GetRelativePath(root.Root, path);
                if (physical != visible && await ignored(root, entry with { Path = physical }, cancellationToken).ConfigureAwait(false))
                    continue;
                cancellationToken.ThrowIfCancellationRequested();
                yield return entry;
                if (entry.IsDirectory)
                {
                    if (stack.Count >= MaximumDepth) throw new IOException("Local file search depth exceeded.");
                    stack.Push(new Frame(path, visible, Entries(path)));
                }
            }
        }
        finally
        {
            while (stack.TryPop(out var remaining)) remaining.Entries.Dispose();
        }
    }

    private async ValueTask<string?> ResolveAliasAsync(CodexFileSearchRoot root, string visible,
        string linkPath, CancellationToken ct)
    {
        if (AuthorizeLinkAsync is not { } authorize) return null;
        var windows = OperatingSystem.IsWindows();
        if (windows && (!AllowWindowsLinks || !LocalDrive(root.Root))) return null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var suffix = "";
        var directoryRequired = false;
        for (var hop = 0; hop < 32; hop++)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(linkPath) || hop != 0 && !AllowLinkChains) return null;
            var link = new FileInfo(linkPath).LinkTarget;
            if (string.IsNullOrEmpty(link) || link.Length > 4096 || link.Any(char.IsControl)) return null;
            if (windows)
            {
                link = link.Replace('\\', '/');
                if (Path.IsPathRooted(link) && !LocalDrive(link)) return null;
                var part = LocalDrive(link) ? link[3..] : link;
                if (part.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Any(name => name is not ("." or "..") && !SafeWindowsName(name))) return null;
            }
            if (suffix.Length == 0 && (link.EndsWith('/') || link.EndsWith("/."))) directoryRequired = true;
            var origin = Path.GetDirectoryName(linkPath);
            if (origin is null) return null;
            var folder = origin;
            // Only ascend from a physical directory already reached under the lease.
            // Never collapse x/.. lexically: x can itself be a link or excluded path.
            var absolute = Path.IsPathFullyQualified(link);
            var sawName = false;
            foreach (var component in link.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (component == ".") continue;
                if (component != "..") { sawName = true; continue; }
                if (absolute || sawName || folder == root.Root) return null;
                var parent = Path.GetDirectoryName(folder);
                if (parent is null || !CodexFileSystem.IsWithin(parent, root.Root)) return null;
                folder = parent;
            }
            var candidate = Path.GetFullPath(link, origin);
            if (!CodexFileSystem.IsWithin(candidate, root.Root) ||
                string.Equals(candidate, root.Root, CodexFileSystem.PathComparison)) return null;
            // A protected drive may contain case-sensitive directories. Never authorize
            // a sibling that differs from the leased root only by letter case.
            if (windows && !candidate.StartsWith(root.Root, StringComparison.Ordinal)) return null;
            if (suffix.Length != 0) candidate = Path.Combine(candidate, suffix);
            if (candidate.Length > 4096) return null;
            var relative = Path.GetRelativePath(root.Root, candidate);
            var components = relative.Split(Path.DirectorySeparatorChar);
            if (components.Length > MaximumDepth || components.Any(part => part is "" or "." or ".." ||
                part.Equals(".git", StringComparison.OrdinalIgnoreCase))) return null;
            var alias = Path.GetRelativePath(root.Root, linkPath);
            if (hop == 0 && !await authorize(root, visible, relative, ct).ConfigureAwait(false)) return null;
            if ((hop != 0 || alias != visible) && !await authorize(root, alias, relative, ct).ConfigureAwait(false))
                return null;
            var path = root.Root;
            for (var i = 0; i < components.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                path = Path.Combine(path, components[i]);
                try
                {
                    var kind = CodexFileSystemNative.Kind(path, false);
                    var directory = kind == CodexFileSystemNative.DirectoryKind;
                    var nested = kind == CodexFileSystemNative.Symlink;
                    var needsDirectory = i + 1 < components.Length || directoryRequired;
                    if (!nested && !directory && (needsDirectory || kind != CodexFileSystemNative.Regular)) return null;
                    var entry = new CodexFileSearchEntry(Path.GetRelativePath(root.Root, path), directory || nested);
                    if (await ignored(root, entry, ct).ConfigureAwait(false)) return null;
                    if (nested)
                    {
                        linkPath = path;
                        suffix = string.Join(Path.DirectorySeparatorChar.ToString(), components, i + 1, components.Length - i - 1);
                        break;
                    }
                    if (i + 1 == components.Length)
                    {
                        if (hop != 0 && !await authorize(root, visible, relative, ct).ConfigureAwait(false)) return null;
                        ct.ThrowIfCancellationRequested();
                        return path;
                    }
                }
                catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null;
                }
            }
        }
        return null;
    }

    private static bool LocalDrive(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && path[2] is '/' or '\\';

    private static bool SafeWindowsName(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' ') || name.Contains('~') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$") return false;
        return !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    private async ValueTask<IAsyncDisposable> AcquireAsync(CodexFileSearchRoot root, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(root.ConnectionId) || string.IsNullOrWhiteSpace(root.Root) ||
            !Path.IsPathFullyQualified(root.Root) ||
            root.Root != Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Root)) ||
            root.Root == Path.GetPathRoot(root.Root))
            throw new UnauthorizedAccessException("Local file search requires an exact absolute non-filesystem root.");
        return await acquire(root, ct).ConfigureAwait(false) ??
            throw new UnauthorizedAccessException("Local file search root has no authorization lease.");
    }

    private static void CheckRoot(string path)
    {
        var chain = new Stack<string>();
        for (var part = new DirectoryInfo(path); part is not null; part = part.Parent) chain.Push(part.FullName);
        foreach (var component in chain)
            if (CodexFileSystemNative.Kind(component, false) != CodexFileSystemNative.DirectoryKind)
                throw new UnauthorizedAccessException("Local search root contains a non-directory or symlink component.");
    }

    private static IEnumerator<string> Entries(string directory) =>
        Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        }).GetEnumerator();
}
