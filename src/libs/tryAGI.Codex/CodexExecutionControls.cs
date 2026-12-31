namespace tryAGI.Codex;

// One instance per execution, never per reusable client handle. Close admission before
// disposing the session, then wait for in-flight adapter calls before releasing the handle.
internal sealed class CodexExecutionControls : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool closing;
    private int count;

    internal Lease Enter(CancellationToken caller)
    {
        lock (gate)
        {
            if (closing) throw CodexCommandExecution.Invalid("Execution is ending.");
            var lease = new Lease(this, CancellationTokenSource.CreateLinkedTokenSource(caller, stop.Token));
            count++;
            return lease;
        }
    }

    private void Leave()
    {
        lock (gate)
        {
            if (--count == 0 && closing) drained.TrySetResult();
        }
    }

    internal async ValueTask FinishAsync(IAsyncDisposable? session)
    {
        lock (gate)
        {
            closing = true;
            if (count == 0) drained.TrySetResult();
        }

        // A pending pipe write may only unblock when the session closes its endpoint.
        var cancellation = stop.CancelAsync();
        try
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try { await Task.WhenAll(cancellation, drained.Task).ConfigureAwait(false); }
            finally { Dispose(); }
        }
    }

    public void Dispose() => stop.Dispose();

    internal sealed class Lease(CodexExecutionControls owner, CancellationTokenSource linked) : IDisposable
    {
        private int disposed;
        internal CancellationToken Token => linked.Token;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            linked.Dispose();
            owner.Leave();
        }
    }
}
