using System.Text;

namespace tryAGI.Codex;

/// <summary>Exclusive host lease on a pre-provisioned AppContainer profile. The host pins the
/// executable, working directory, ACLs and registration for the entire lease. Supply a dedicated
/// offline profile without loopback exemptions or shared writable state. Ordinary AppContainer
/// grants access to shared package resources and is not a workspace-only filesystem sandbox.</summary>
public interface ICodexWindowsTerminalLease : IAsyncDisposable
{
    /// <summary>Trusted profile name, independent of command arguments.</summary>
    string ProfileName { get; }
    /// <summary>Maximum concurrent processes, including the initial program.</summary>
    int ProcessLimit { get; }
    /// <summary>Revocation stops the job and prevents a pending resume.</summary>
    CancellationToken Revoked { get; }
    /// <summary>Recheck the resolved policy and exact launch immediately before resume.</summary>
    ValueTask AuthorizeResumeAsync(CancellationToken cancellationToken);
}

/// <summary>Explicit Windows process/spawn capability with separate pipes or ConPTY. Requires an exclusive approved
/// AppContainer lease. Use a host that prohibits concurrent unrestricted handle inheritance. Never used as a fallback for command/exec requests.</summary>
public sealed partial class CodexWindowsTerminalAdapter : ICodexProcessAdapter
{
    private readonly Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexWindowsTerminalLease>> admit;

    /// <summary>Bind a trusted account and connection-specific admission provider.</summary>
    public CodexWindowsTerminalAdapter(
        Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexWindowsTerminalLease>> admit) =>
        this.admit = admit ?? throw new ArgumentNullException(nameof(admit));

    /// <inheritdoc/>
    public Task<ICodexProcessSession> StartAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
        CancellationToken cancellationToken) => StartCoreAsync(request, output, false, cancellationToken);

    internal Task<ICodexProcessSession> StartCommandAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
        CancellationToken cancellationToken) => StartCoreAsync(request, output, true, cancellationToken);

    private async Task<ICodexProcessSession> StartCoreAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
        bool commandMode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) || !Environment.Is64BitProcess ||
            (request.Tty && (!request.StreamStdin || !request.StreamStdoutStderr)) ||
            (!request.Tty && request.Size is not null) ||
            request.SandboxPolicy is not null || request.PermissionProfile != (commandMode ? CodexWindowsCommandAdapter.Profile : null))
            throw new PlatformNotSupportedException("Requires the Windows AppContainer process capability.");
        var exact = request with
        {
            Command = Array.AsReadOnly(request.Command.ToArray()),
            Environment = CodexProcessEnvironment.Capture(request.Environment, windows: true),
        };
        if (exact.ExecutionId == Guid.Empty || string.IsNullOrWhiteSpace(exact.ConnectionId) ||
            ((!commandMode || exact.StreamStdin || exact.StreamStdoutStderr) && string.IsNullOrWhiteSpace(exact.ProcessId)) ||
            exact.Timeout <= TimeSpan.Zero ||
            exact.Timeout > TimeSpan.FromMinutes(5) || exact.OutputBytesCap is < 0 or > 8388608 ||
            exact.Command.Count is < 1 or > 1024 || exact.Command.Any(x => x is null || x.Contains('\0')) ||
            exact.Command.Sum(x => (long)x.Length) > 32766 || !LocalPath(exact.Command[0]) ||
            !exact.Command[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !LocalPath(exact.Cwd))
            throw new ArgumentException("An exact bounded terminal launch is required.", nameof(request));
        var dimensions = Dimensions(exact.Size ?? new(24, 80));
        var command = string.Join(' ', exact.Command.Select(Quote));
        var environment = EnvironmentBlock(exact.Environment);
        if (command.Length > 32766) throw new ArgumentException("Windows command line limit exceeded.", nameof(request));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(exact.Timeout);
        var lease = await admit(exact, startup.Token).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("Missing terminal lease.");
        Resources? resources = null;
        try
        {
            var profile = lease.ProfileName;
            var limit = lease.ProcessLimit;
            var revoked = lease.Revoked;
            if (string.IsNullOrWhiteSpace(profile) || profile.Length > 64 ||
                profile.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) ||
                limit is < 1 or > 256 || !revoked.CanBeCanceled)
                throw new UnauthorizedAccessException("Invalid terminal lease.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(startup.Token, revoked);
            linked.Token.ThrowIfCancellationRequested();
            resources = new Resources(exact.Tty);
            resources.Launch(exact.Command[0], command, environment, exact.Cwd, profile, limit, dimensions);
            if (!exact.StreamStdin) resources.Input.Dispose();
            using var startupStop = linked.Token.Register(resources.StopFromCancellation);
            await lease.AuthorizeResumeAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            var remaining = exact.Timeout - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Windows process admission timed out.");
            resources.Resume();
            var session = new Session(resources, lease, output, exact.StreamStdin, exact.OutputBytesCap, remaining, cancellationToken, revoked);
            resources = null;
            return session;
        }
        catch
        {
            try { resources?.Dispose(); }
            finally { await lease.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    private static bool LocalPath(string? path) =>
        path is { Length: >= 3 and < 32767 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        path.AsSpan(2).IndexOfAny(':', '"', '\0') < 0 && !path.Contains('/') &&
        !path.Split('\\').Any(part => part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.'));

    private static int Dimensions(CodexCommandTerminalSize size)
    {
        if (size.Rows is 0 or > (ushort)short.MaxValue || size.Cols is 0 or > (ushort)short.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(size));
        return size.Cols | (size.Rows << 16);
    }

    private static string EnvironmentBlock(IReadOnlyDictionary<string, string?> values)
    {
        var block = new StringBuilder();
        foreach (var (key, value) in values.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.Contains('\0') || value?.Contains('\0') == true ||
                (long)key.Length + (value?.Length ?? 0) + block.Length > 32764)
                throw new ArgumentException("Invalid Windows environment.", nameof(values));
            if (value is not null) block.Append(key).Append('=').Append(value).Append('\0');
        }
        return block.Length == 0 ? "\0\0" : block.Append('\0').ToString();
    }

    private static string Quote(string argument)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', 2 * slashes).Append('"').ToString();
    }
}
