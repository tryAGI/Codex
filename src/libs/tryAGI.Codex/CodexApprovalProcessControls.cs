using System.Globalization;
using System.Security.Cryptography;

namespace tryAGI.Codex;

/// <summary>One stdin or terminal control operation. Payload bytes are never placed in a receipt.
/// The host must correlate the operation with its own persisted attempt ID, including on retries.</summary>
public sealed record CodexProcessControl(CodexApprovalAction Launch, string Method, int ByteCount,
    string? BytesSha256, bool CloseStdin, CodexCommandTerminalSize? Size)
{
    /// <inheritdoc/>
    public override string ToString() => "Process control [redacted]";
}

/// <summary>Authorize interactive operations independently of process launch.
/// Resolve the attempt before review and pin the effective policy through the actual device operation.</summary>
public sealed class CodexApprovalProcessControls
{
    private readonly Func<CodexProcessControl, CancellationToken, ValueTask<Guid>> identify;
    private readonly Func<CodexProcessControl, CodexApprovalAction, CancellationToken, ValueTask<Guid>> review;
    private readonly Func<CodexApprovalRecord, CancellationToken, ValueTask<IAsyncDisposable>> enforce;

    /// <summary>Bind to the session's host-owned operation journal. The final lease must check
    /// current policy, target process identity and expiry and fence concurrent revocation.</summary>
    public CodexApprovalProcessControls(
        Func<CodexProcessControl, CancellationToken, ValueTask<Guid>> identify,
        Func<CodexProcessControl, CodexApprovalAction, CancellationToken, ValueTask<Guid>> review,
        Func<CodexApprovalRecord, CancellationToken, ValueTask<IAsyncDisposable>> enforce)
    {
        this.identify = identify ?? throw new ArgumentNullException(nameof(identify));
        this.review = review ?? throw new ArgumentNullException(nameof(review));
        this.enforce = enforce ?? throw new ArgumentNullException(nameof(enforce));
    }

    internal ICodexProcessSession Bind(ICodexProcessSession session, CodexApprovalDispatcher dispatcher,
        CodexCommandRequest request, CodexApprovalAction launch, CodexApprovalLaunchScope scope) =>
        new GuardedSession(this, session, dispatcher, request, launch, scope);

    internal ICodexCommandSession BindCommand(ICodexCommandSession session, CodexApprovalDispatcher dispatcher,
        CodexCommandRequest request, CodexApprovalAction launch, CodexApprovalLaunchScope scope) =>
        new CodexContainedCommandSession(new GuardedSession(this, new CommandControls(session),
            dispatcher, request, launch, scope, true));

    private sealed class CommandControls(ICodexCommandSession command) : ICodexProcessSession
    {
        public Task<CodexProcessExit> Completion { get; } = ExitAsync(command.Completion);
        private static async Task<CodexProcessExit> ExitAsync(Task<int> exit) => new(await exit.ConfigureAwait(false));
        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin, CancellationToken cancellationToken) =>
            command.WriteAsync(bytes, closeStdin, cancellationToken);
        public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken) =>
            command.ResizeAsync(size, cancellationToken);
        public ValueTask TerminateAsync(CancellationToken cancellationToken) => command.TerminateAsync(cancellationToken);
        public ValueTask DisposeAsync() => command.DisposeAsync();
    }

    private sealed class GuardedSession(CodexApprovalProcessControls controls, ICodexProcessSession session,
        CodexApprovalDispatcher dispatcher, CodexCommandRequest request, CodexApprovalAction launch,
        CodexApprovalLaunchScope scope, bool command = false) : ICodexProcessSession
    {
        private readonly SemaphoreSlim serial = new(1, 1);
        private readonly CancellationTokenSource lifetime = new();
        private readonly object gate = new();
        private Task? closing;
        private bool closedInput;
        private bool uncertain;

        public Task<CodexProcessExit> Completion => session.Completion;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!request.StreamStdin || bytes.Length > 64 * 1024 * 1024 || (bytes.IsEmpty && !closeStdin))
                throw new InvalidOperationException("Unsupported stdin operation.");
            return WriteFrozenAsync(bytes.ToArray(), closeStdin, cancellationToken);
        }

        private async ValueTask WriteFrozenAsync(byte[] bytes, bool closeStdin, CancellationToken cancellationToken)
        {
            try
            {
                var operation = new CodexProcessControl(launch, command ? "command/exec/write" : "process/writeStdin", bytes.Length,
                    CodexApprovalAction.Fingerprint(bytes), closeStdin, null);
                await RunAsync(operation, token => session.WriteAsync(bytes, closeStdin, token),
                    cancellationToken).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(size);
            if (!request.Tty || size.Rows == 0 || size.Cols == 0)
                throw new InvalidOperationException("Invalid terminal operation.");
            var operation = new CodexProcessControl(launch, command ? "command/exec/resize" : "process/resizePty", 0, null, false, size);
            return RunAsync(operation, token => session.ResizeAsync(size, token), cancellationToken);
        }

        private async ValueTask RunAsync(CodexProcessControl operation, Func<CancellationToken, ValueTask> apply,
            CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            var ct = linked.Token;
            await serial.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (uncertain || Completion.IsCompleted || (closedInput && operation.Size is null))
                    throw new InvalidOperationException("Process control unavailable.");
                var id = await controls.identify(operation, ct).ConfigureAwait(false);
                if (id == Guid.Empty || id == request.ExecutionId)
                    throw new UnauthorizedAccessException("Independent control identity required.");
                var attempt = new CodexEffectAttempt(launch.ConnectionId, id, launch.ActionSha256, scope);
                var action = CodexApprovedEffects.Bind(attempt, CodexApprovalKind.Command, operation.Method,
                    [launch.ActionId, operation.ByteCount.ToString(CultureInfo.InvariantCulture), operation.BytesSha256,
                        operation.CloseStdin ? "close" : "open", operation.Size?.Rows.ToString(CultureInfo.InvariantCulture),
                        operation.Size?.Cols.ToString(CultureInfo.InvariantCulture)]);
                var approval = await controls.review(operation, action, ct).ConfigureAwait(false);
                if (approval == Guid.Empty) throw new UnauthorizedAccessException("Missing process control approval.");
                await dispatcher.DispatchAsync(approval, action, async (receipt, token) =>
                {
                    await using var lease = await controls.enforce(receipt, token).ConfigureAwait(false)
                        ?? throw new UnauthorizedAccessException("Control policy unavailable.");
                    token.ThrowIfCancellationRequested();
                    if (Completion.IsCompleted) throw new InvalidOperationException("Process exited.");
                    uncertain = true;
                    await apply(token).ConfigureAwait(false);
                    if (operation.CloseStdin) closedInput = true;
                    return true;
                }, ct).ConfigureAwait(false);
                uncertain = false;
            }
            finally { serial.Release(); }
        }

        public ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            lifetime.Cancel();
            return session.TerminateAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            lock (gate) return new(closing ??= CloseAsync());
        }

        private async Task CloseAsync()
        {
            try { await lifetime.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    await serial.WaitAsync().ConfigureAwait(false);
                    lifetime.Dispose();
                    serial.Release();
                }
            }
        }
    }
}
