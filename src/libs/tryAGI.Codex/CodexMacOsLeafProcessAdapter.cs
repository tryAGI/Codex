namespace tryAGI.Codex;

/// <summary>Explicit macOS process/spawn admission for a single system executable under
/// deny-default Seatbelt. The host must pin the canonical workspace and its ancestors, exclude
/// external inode aliases, and approve the exact argv, cwd, stdin and workspace access for
/// process/spawn independently from command/exec. PTY requires separate admission. No fork, network or environment overrides.
/// Never select this adapter as a fallback for a denied command or a missing sandbox.</summary>
public sealed class CodexMacOsLeafProcessAdapter : ICodexProcessAdapter
{
    private readonly CodexMacOsLeafCommandAdapter launcher;

    /// <summary>Bind an authenticated process-specific policy. No command authorization is inherited.</summary>
    public CodexMacOsLeafProcessAdapter(
        Func<CodexCommandRequest, CancellationToken, ValueTask<CodexMacOsLeafPolicy>> authorizeProcess)
    {
        ArgumentNullException.ThrowIfNull(authorizeProcess);
        launcher = new CodexMacOsLeafCommandAdapter(authorizeProcess);
    }

    /// <inheritdoc/>
    public async Task<ICodexProcessSession> StartAsync(CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExecutionId == Guid.Empty || string.IsNullOrWhiteSpace(request.ConnectionId) ||
            string.IsNullOrWhiteSpace(request.ProcessId) || string.IsNullOrWhiteSpace(request.Cwd) ||
            !Path.IsPathFullyQualified(request.Cwd))
            throw new ArgumentException("A scoped process handle and absolute cwd are required.", nameof(request));

        var leaf = await launcher.StartAsync(request, output, cancellationToken).ConfigureAwait(false);
        return new Session(leaf);
    }

    private sealed class Session(ICodexCommandSession leaf) : ICodexProcessSession
    {
        public Task<CodexProcessExit> Completion { get; } = ObserveAsync(leaf.Completion);

        private static async Task<CodexProcessExit> ObserveAsync(Task<int> completion)
        {
            // The Seatbelt leaf joins output delivery before publishing the exit code.
            var code = await completion.ConfigureAwait(false);
            return new CodexProcessExit(code, OutputDrainTimedOut: false);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin, CancellationToken cancellationToken)
            => leaf.WriteAsync(bytes, closeStdin, cancellationToken);

        public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken)
            => leaf.ResizeAsync(size, cancellationToken);

        public ValueTask TerminateAsync(CancellationToken cancellationToken) => leaf.TerminateAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try { await leaf.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                // A failed spawn acknowledgement can discard a session without awaiting Completion.
                if (Completion.IsFaulted) _ = Completion.Exception;
            }
        }
    }
}
