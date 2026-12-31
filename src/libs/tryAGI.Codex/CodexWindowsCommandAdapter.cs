namespace tryAGI.Codex;

/// <summary>Opt-in Windows command/exec profile. The host must authorize command execution
/// independently of process/spawn. No implicit profile selection or policy translation.</summary>
public sealed class CodexWindowsCommandAdapter : ICodexCommandAdapter
{
    /// <summary>Dedicated offline AppContainer with package ACLs and a bounded job.</summary>
    public const string Profile = "windows-appcontainer-offline";

    private readonly CodexWindowsTerminalAdapter terminal;

    /// <summary>Provide the command-specific enforcement lease for the exact approved request.</summary>
    public CodexWindowsCommandAdapter(
        Func<CodexCommandRequest, CancellationToken, ValueTask<ICodexWindowsTerminalLease>> admitCommand) =>
        terminal = new(admitCommand);

    /// <inheritdoc/>
    public async Task<ICodexCommandSession> StartAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PermissionProfile != Profile || request.SandboxPolicy is not null)
            throw new PlatformNotSupportedException("An explicit Windows AppContainer command profile is required.");
        return new CodexContainedCommandSession(await terminal.StartCommandAsync(request, output, cancellationToken)
            .ConfigureAwait(false));
    }
}

internal sealed class CodexContainedCommandSession(ICodexProcessSession process) : ICodexCommandSession
{
    public Task<int> Completion { get; } = ExitAsync(process.Completion);

    private static async Task<int> ExitAsync(Task<CodexProcessExit> completion)
    {
        var result = await completion.ConfigureAwait(false);
        if (result.OutputDrainTimedOut == true) throw new IOException("Command output drain timed out.");
        return result.ExitCode;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin, CancellationToken cancellationToken) =>
        process.WriteAsync(bytes, closeStdin, cancellationToken);
    public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken) =>
        process.ResizeAsync(size, cancellationToken);
    public ValueTask TerminateAsync(CancellationToken cancellationToken) => process.TerminateAsync(cancellationToken);
    public ValueTask DisposeAsync() => process.DisposeAsync();
}
