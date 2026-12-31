using System.Globalization;
using System.Text;

namespace tryAGI.Codex;

/// <summary>One exclusive launch. The trusted host pins all canonical paths and their ancestors,
/// a non-setuid, reviewed /usr/bin/bwrap, an immutable minimal runtime image containing empty
/// /work, /dev, /proc and /tmp mount points, and a private workspace with no external aliases,
/// sockets, devices or nested mounts. The image must contain no host secrets or writable services.
/// Supply an empty, non-root delegated cgroup v2 leaf with resource limits and cgroup.kill.
/// No other writer may attach tasks or change these grants during the lease. Dispose only after
/// the leaf is empty. Run in an unprivileged worker with exclusive child reaping.</summary>
public interface ICodexLinuxSandboxLease : IAsyncDisposable
{
    /// <summary>Canonical host workspace mounted as /work.</summary>
    string WorkspaceRoot { get; }
    /// <summary>Canonical immutable sandbox root, distinct from the workspace.</summary>
    string RuntimeRoot { get; }
    /// <summary>Dedicated cgroup directory below /sys/fs/cgroup.</summary>
    string Cgroup { get; }
    /// <summary>Whether this exact launch may modify the workspace.</summary>
    bool AllowWrites { get; }
    /// <summary>Existing canonical host files and directories to hide inside the workspace.
    /// The host must resolve patterns, exclude aliases and keep every component pinned.
    /// Reject policies with missing, dynamic or unresolved exceptions during admission.</summary>
    IReadOnlyList<string> DeniedReads => Array.Empty<string>();
    /// <summary>Exact case-sensitive environment override names approved for this launch.
    /// The host must approve each value and the resulting executable behavior. No inherited values.</summary>
    IReadOnlyList<string> AllowedEnvironmentNames => Array.Empty<string>();
    /// <summary>Stop the entire scope on policy revocation.</summary>
    CancellationToken Revoked { get; }
    /// <summary>Recheck the exact request, paths, resource limits and policy before releasing the launcher.</summary>
    ValueTask AuthorizeStartAsync(CancellationToken cancellationToken);
}

/// <summary>Linux offline execution using host-approved Bubblewrap, glibc spawn and a private cgroup.
/// Requires user, PID, IPC and network namespaces. No automatic installation or fallback.
/// argv uses sandbox paths. Cwd is a host path within WorkspaceRoot.</summary>
public sealed partial class CodexLinuxSandboxAdapter : ICodexProcessAdapter, ICodexCommandAdapter
{
    /// <summary>Explicit immutable workspace profile.</summary>
    public const string ReadOnlyProfile = "linux-bwrap-offline-read-only";
    /// <summary>Explicit writable workspace profile.</summary>
    public const string WorkspaceProfile = "linux-bwrap-offline-workspace";
    private const string Launcher = "/usr/bin/bwrap";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexLinuxSandboxLease>>? command;
    private readonly Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexLinuxSandboxLease>>? process;

    /// <summary>Bind separately authorized command/exec and process/spawn policies. Null disables that route.</summary>
    public CodexLinuxSandboxAdapter(
        Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexLinuxSandboxLease>>? command,
        Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexLinuxSandboxLease>>? process)
    {
        this.command = command;
        this.process = process;
    }

    /// <inheritdoc/>
    async Task<ICodexCommandSession> ICodexCommandAdapter.StartAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken cancellationToken)
        => new CodexContainedCommandSession(await StartCoreAsync(request, output, true, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc/>
    Task<ICodexProcessSession> ICodexProcessAdapter.StartAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken cancellationToken)
        => StartCoreAsync(request, output, false, cancellationToken);

    /// <summary>Enable explicit null process limits only with a host that checks
    /// duration and streaming policy at admission and enforces cgroup limits and revocation.</summary>
    public bool SupportsExplicitNullLimits { get; init; }

    /// <inheritdoc />
    public bool SupportsImmediateTimeout => true;

    internal bool IsBound(bool isCommand) => (isCommand ? command : process) is not null;

    internal static bool HasPrerequisites()
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess ||
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is not
                (System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64) ||
            !File.Exists(Launcher) || !File.Exists("/sys/fs/cgroup/cgroup.controllers")) return false;
        try { return (File.GetUnixFileMode(Launcher) & (UnixFileMode.SetUser | UnixFileMode.SetGroup)) == 0; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Length > 4096 ||
            path.Length < 2 || path.Any(char.IsControl) || Path.GetFullPath(path) != path || path.EndsWith('/'))
            throw new UnauthorizedAccessException("Invalid sandbox directory.");
        _ = Utf8.GetByteCount(path);
        for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
            if (!current.Exists || current.LinkTarget is not null)
                throw new UnauthorizedAccessException("Sandbox paths must be pinned physical directories.");
        return path;
    }

    private static async Task<ICodexProcessSession> StartCoreImplAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
        ICodexLinuxSandboxLease lease, CancellationToken ct)
    {
        var image = Canonical(lease.RuntimeRoot);
        var root = Canonical(lease.WorkspaceRoot);
        var group = Canonical(lease.Cgroup);
        var cwd = request.Cwd is null ? root : Canonical(request.Cwd);
        if (!group.StartsWith("/sys/fs/cgroup/", StringComparison.Ordinal) ||
            !File.Exists(group + "/cgroup.kill") || !File.Exists(group + "/cgroup.controllers") ||
            !Empty(group) || !Within(cwd, root) || Within(image, root) || Within(root, image) ||
            Within(root, "/sys") || Within(image, "/sys") ||
            request.PermissionProfile is not null && lease.AllowWrites != (request.PermissionProfile == WorkspaceProfile))
            throw new UnauthorizedAccessException("The isolated launch policy cannot be enforced.");

        var args = new List<string> { Launcher, "--new-session", "--die-with-parent", "--unshare-user",
            "--disable-userns", "--assert-userns-disabled", "--unshare-pid", "--unshare-ipc", "--unshare-net", "--unshare-uts",
            "--cap-drop", "ALL", "--clearenv", "--setenv", "PATH", "/usr/bin:/bin",
            "--setenv", "HOME", "/work", "--args", "3", "--chdir", "/work" + cwd[root.Length..], "--" };
        args.AddRange(request.Command);
        // The child blocks reading descriptor 3 before it can fork. EOF without the mount
        // plan leaves an empty filesystem with neither /work nor the requested executable.
        var mounts = new List<string> { "--ro-bind", image, "/",
            lease.AllowWrites ? "--bind" : "--ro-bind", root, "/work",
            "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp" };
        AppendMasks(mounts, lease.DeniedReads, root, cwd);
        if (request.Environment.Count != 0)
        {
            var names = lease.AllowedEnvironmentNames.Take(257).ToArray();
            if (names.Length > 256) throw new UnauthorizedAccessException("Environment admission is too broad.");
            foreach (var (name, value) in request.Environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!names.Contains(name, StringComparer.Ordinal) ||
                    (!char.IsAsciiLetter(name[0]) && name[0] != '_') ||
                    name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                    throw new UnauthorizedAccessException("Sandbox environment override denied.");
                // Deliver approved values only in the atomic descriptor plan, not argv.
                mounts.Add(value is null ? "--unsetenv" : "--setenv");
                mounts.Add(name);
                if (value is not null) mounts.Add(value);
            }
        }
        mounts.Add("");
        var plan = Utf8.GetBytes(string.Join('\0', mounts));
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Revoked);
        admission.Token.ThrowIfCancellationRequested();
        if (plan.Length > 4096) throw new PlatformNotSupportedException("Sandbox plan exceeds atomic admission capacity.");
        var child = Child.Spawn(args, request);
        var attached = false;
        try
        {
            var pid = child.Pid.ToString(CultureInfo.InvariantCulture);
            File.WriteAllText(group + "/cgroup.procs", pid);
            attached = true;
            if (!File.ReadLines(group + "/cgroup.procs").SequenceEqual(new[] { pid }))
                throw new IOException("Cannot confirm sandbox placement.");
            await lease.AuthorizeStartAsync(admission.Token).ConfigureAwait(false);
            admission.Token.ThrowIfCancellationRequested();
            child.Release(plan);
            return new Session(child, group, lease, request, output, ct);
        }
        catch
        {
            child.Reject();
            try
            {
                if (attached) await DrainAsync(group).ConfigureAwait(false);
            }
            finally
            {
                try { await child.Exit.ConfigureAwait(false); }
                finally { child.Dispose(); }
            }
            throw;
        }
    }

    private static void AppendMasks(List<string> mounts, IReadOnlyList<string> denied, string root, string cwd)
    {
        ArgumentNullException.ThrowIfNull(denied);
        var paths = denied.Take(257).ToArray();
        if (paths.Length > 256) throw new PlatformNotSupportedException("Too many sandbox exclusions.");
        var covered = new List<string>();
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || path.EndsWith('/') ||
                path.Length > 4096 || path != Path.GetFullPath(path) || !Within(path, root) || Within(cwd, path))
                throw new UnauthorizedAccessException("Invalid or conflicting workspace exclusion.");
            if (covered.Any(parent => Within(path, parent))) continue;
            var parentPath = Path.GetDirectoryName(path) ?? throw new UnauthorizedAccessException();
            _ = Canonical(parentPath);
            var target = "/work" + path[root.Length..];
            if (Directory.Exists(path))
            {
                _ = Canonical(path);
                mounts.AddRange(["--perms", "000", "--tmpfs", target, "--remount-ro", target]);
            }
            else
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.LinkTarget is not null)
                    throw new UnauthorizedAccessException("Workspace exclusion cannot be pinned.");
                mounts.AddRange(["--ro-bind", "/dev/null", target]);
            }
            covered.Add(path);
        }
    }

    private static bool Within(string path, string root) =>
        path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    private static bool Empty(string group) =>
        File.ReadLines(group + "/cgroup.events").Contains("populated 0", StringComparer.Ordinal);

    private static async Task DrainAsync(string group)
    {
        File.WriteAllText(group + "/cgroup.kill", "1");
        var start = Environment.TickCount64;
        while (!Empty(group))
        {
            if (Environment.TickCount64 - start >= 10000) throw new IOException("Sandbox cleanup is unconfirmed.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private async Task<ICodexProcessSession> StartCoreAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, bool isCommand, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);
        var admit = isCommand ? command : process;
        if (!HasPrerequisites() ||
            admit is null || request.SandboxPolicy is not null ||
            (isCommand ? request.PermissionProfile is not (ReadOnlyProfile or WorkspaceProfile) :
                request.PermissionProfile is not null || string.IsNullOrWhiteSpace(request.ProcessId) || request.Cwd is null))
            throw new PlatformNotSupportedException("An approved Linux offline sandbox is required.");
        var exact = request with
        {
            Command = Array.AsReadOnly(request.Command.ToArray()),
            Environment = CodexProcessEnvironment.Capture(request.Environment, windows: false),
        };
        if (exact.ExecutionId == Guid.Empty || string.IsNullOrWhiteSpace(exact.ConnectionId) ||
            exact.Command.Count is < 1 or > 1024 || exact.Command.Any(x => x is null || x.Contains('\0')) ||
            !Path.IsPathFullyQualified(exact.Command[0]) || exact.Command.Sum(x => (long)Utf8.GetByteCount(x)) > 131072 ||
            (isCommand && exact.Timeout == TimeSpan.Zero) ||
            (exact.Timeout < TimeSpan.Zero && (isCommand || !SupportsExplicitNullLimits ||
                exact.Timeout != Timeout.InfiniteTimeSpan)) || exact.Timeout > TimeSpan.FromDays(1) ||
            (exact.OutputBytesCap < 0 && (isCommand || !SupportsExplicitNullLimits ||
                exact.OutputBytesCap != -1 || !exact.StreamStdoutStderr)) ||
            exact.Size is { } size && (!exact.Tty || size.Rows == 0 || size.Cols == 0))
            throw new ArgumentException("Invalid sandbox request.", nameof(request));
        ct.ThrowIfCancellationRequested();
        var lease = await admit(exact, ct).ConfigureAwait(false) ?? throw new UnauthorizedAccessException();
        try { return await StartCoreImplAsync(exact, output, lease, ct).ConfigureAwait(false); }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
    }
}
