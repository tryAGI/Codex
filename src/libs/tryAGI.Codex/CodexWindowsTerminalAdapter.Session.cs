namespace tryAGI.Codex;

public sealed partial class CodexWindowsTerminalAdapter
{
    private sealed class Session : ICodexProcessSession
    {
        private readonly Resources resources;
        private readonly ICodexWindowsTerminalLease lease;
        private readonly Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output;
        private readonly CancellationTokenSource stop;
        private readonly CancellationTokenRegistration registration;
        private readonly SemaphoreSlim writes = new(1, 1);
        private readonly Lazy<Task> close;
        private Exception? terminationFailure;
        private int inputClosed;
        private readonly int outputCap;
        private readonly TaskCompletionSource<long> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(2);

        internal Session(Resources resources, ICodexWindowsTerminalLease lease,
            Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output,
            bool streamInput, int outputCap, TimeSpan timeout, CancellationToken cancellationToken, CancellationToken revoked)
        {
            this.outputCap = outputCap;
            inputClosed = streamInput ? 0 : 1;
            this.resources = resources;
            this.lease = lease;
            this.output = output;
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revoked);
            stop.CancelAfter(timeout);
            registration = stop.Token.Register(Stop);
            close = new(CloseAsync);
            Completion = ObserveAsync();
        }

        public Task<CodexProcessExit> Completion { get; }

        private void Stop()
        {
            try { resources.Stop(); }
            catch (Exception error) { Interlocked.CompareExchange(ref terminationFailure, error, null); }
        }

        private async Task<CodexProcessExit> ObserveAsync()
        {
            var stdout = Task.Run(() => PumpAsync(resources.Output, CodexCommandStream.Stdout));
            var stderr = resources.Error is { } errors
                ? Task.Run(() => PumpAsync(errors, CodexCommandStream.Stderr)) : Task.FromResult(false);
            var pump = Task.WhenAll(stdout, stderr);
            int exit;
            bool[] incomplete;
            try
            {
                exit = await Task.Run(resources.Wait).ConfigureAwait(false);
            }
            finally
            {
                exited.TrySetResult(Environment.TickCount64);
                Interlocked.Exchange(ref inputClosed, 1);
                try { resources.DrainTree(); }
                finally
                {
                    resources.CloseTerminal();
                    incomplete = await pump.ConfigureAwait(false);
                }
            }
            if (Volatile.Read(ref terminationFailure) is { } error)
                throw new IOException("Windows job termination failed.", error);
            return new(exit, incomplete[0] || incomplete[1]);
        }

        private async Task<bool> PumpAsync(Stream stream, CodexCommandStream channel)
        {
            var buffer = new byte[16384];
            var observed = 0;
            var capReported = false;
            long? deadline = null;
            try
            {
                while (true)
                {
                    var read = stream.ReadAsync(buffer.AsMemory(), CancellationToken.None).AsTask();
                    if (!read.IsCompleted && !exited.Task.IsCompleted)
                        await Task.WhenAny(read, exited.Task).ConfigureAwait(false);

                    if (exited.Task.IsCompleted)
                    {
                        deadline ??= await exited.Task.ConfigureAwait(false) + (long)DrainLimit.TotalMilliseconds;
                        var remaining = deadline.Value - Environment.TickCount64;
                        if (!read.IsCompleted && (remaining <= 0 ||
                            !await ReadBeforeDeadlineAsync(read, remaining).ConfigureAwait(false)))
                        {
                            // Windows anonymous pipes may use synchronous underlying I/O.
                            // Never reuse this buffer or dispatch a late completion.
                            _ = ObserveAbandonedReadAsync(read);
                            return observed != outputCap;
                        }
                    }

                    var count = await read.ConfigureAwait(false);
                    if (count == 0) return false;
                    if (deadline is { } due && Environment.TickCount64 >= due) return observed != outputCap;
                    if (capReported || stop.IsCancellationRequested) continue;
                    var take = Math.Min(count, outputCap - observed);
                    var before = Environment.TickCount64;
                    // The outer capture owns truncation and the capReached notification.
                    // Even a zero-byte cap needs the first nonempty read to trigger it.
                    await output(channel, buffer.AsMemory(0, count), stop.Token).ConfigureAwait(false);
                    observed += take;
                    capReported = observed == outputCap;
                    // Rust excludes time spent waiting on notification delivery.
                    var now = Environment.TickCount64;
                    if (deadline is { } end) deadline = end + (now - before);
                    else if (exited.Task.IsCompleted) deadline = now + (long)DrainLimit.TotalMilliseconds;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                Stop();
                return false;
            }
            catch
            {
                Stop();
                throw;
            }
        }

        private static async Task<bool> ReadBeforeDeadlineAsync(Task<int> read, long milliseconds)
        {
            using var timer = new CancellationTokenSource();
            var timeout = Task.Delay(TimeSpan.FromMilliseconds(milliseconds), timer.Token);
            var completed = await Task.WhenAny(read, timeout).ConfigureAwait(false);
            await timer.CancelAsync().ConfigureAwait(false);
            return completed == read || read.IsCompleted;
        }

        private static async Task ObserveAbandonedReadAsync(Task<int> read)
        {
            try { await read.ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Closing the owned stream releases the outstanding read.
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref inputClosed) != 0, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
            await writes.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref inputClosed) != 0, this);
                linked.Token.ThrowIfCancellationRequested();
                if (!bytes.IsEmpty)
                {
                    // Anonymous pipes on Windows may block through caller cancellation.
                    // A partially written command cannot safely be continued or replayed.
                    using var abort = linked.Token.Register(Stop);
                    await resources.Input.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                }
                if (closeStdin)
                {
                    Interlocked.Exchange(ref inputClosed, 1);
                    await resources.Input.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally { writes.Release(); }
        }

        public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            resources.Resize(Dimensions(size));
            return ValueTask.CompletedTask;
        }

        public ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            resources.Stop();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => new(close.Value);

        private async Task CloseAsync()
        {
            Interlocked.Exchange(ref inputClosed, 1);
            try
            {
                try { await stop.CancelAsync().ConfigureAwait(false); }
                finally { await Completion.ConfigureAwait(false); }
            }
            finally
            {
                await registration.DisposeAsync().ConfigureAwait(false);
                await writes.WaitAsync().ConfigureAwait(false);
                try
                {
                    stop.Dispose();
                    resources.Dispose();
                }
                finally
                {
                    writes.Release();
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
