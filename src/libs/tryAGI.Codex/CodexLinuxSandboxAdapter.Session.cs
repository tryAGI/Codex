using System.Runtime.InteropServices;

namespace tryAGI.Codex;

public sealed partial class CodexLinuxSandboxAdapter
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor(int fd)
    {
        internal int File = fd;
        internal short Events = 1;
        internal short Returned = 0;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(ref PollDescriptor descriptor, nuint count, int milliseconds);

    private sealed class Session : ICodexProcessSession
    {
        private readonly int outputCap;
        private readonly Child child;
        private readonly string group;
        private readonly ICodexLinuxSandboxLease lease;
        private readonly Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output;
        private readonly CancellationTokenSource lifetime;
        private readonly CancellationTokenSource controls = new();
        private readonly SemaphoreSlim inputGate = new(1, 1);
        private readonly TaskCompletionSource terminate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lazy<Task> close;
        private readonly bool tty;
        private bool inputClosed;
        private long exited = -1;
        private Exception? cleanupFailure;

        internal Session(Child child, string group, ICodexLinuxSandboxLease lease, CodexCommandRequest request,
            Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken ct)
        {
            this.child = child;
            outputCap = request.OutputBytesCap;
            this.group = group;
            this.lease = lease;
            this.output = output;
            tty = request.Tty;
            inputClosed = !request.StreamStdin;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Revoked);
            lifetime.CancelAfter(request.Timeout);
            close = new(CloseAsync);
            Completion = ObserveAsync();
        }

        public Task<CodexProcessExit> Completion { get; }

        private async Task<CodexProcessExit> ObserveAsync()
        {
            using var registration = lifetime.Token.Register(() => terminate.TrySetResult());
            var stdout = Task.Run(() => PumpAsync(child.Output, CodexCommandStream.Stdout));
            var stderr = Task.Run(() => PumpAsync(child.Error, CodexCommandStream.Stderr));
            var exit = child.Exit;
            await Task.WhenAny(exit, terminate.Task).ConfigureAwait(false);
            Interlocked.Exchange(ref exited, Environment.TickCount64);
            controls.Cancel();
            try { await DrainAsync(group).ConfigureAwait(false); }
            catch (Exception error) { cleanupFailure = error; }
            try
            {
                await Task.WhenAll(exit, stdout, stderr).ConfigureAwait(false);
            }
            catch (Exception error) when (cleanupFailure is not null)
            {
                throw new AggregateException(error, cleanupFailure);
            }
            if (cleanupFailure is { } failure) throw new IOException("Linux sandbox cleanup failed.", failure);
            lease.Revoked.ThrowIfCancellationRequested();
            return new CodexProcessExit(await exit.ConfigureAwait(false),
                await stdout.ConfigureAwait(false) || await stderr.ConfigureAwait(false));
        }

        private async Task<bool> PumpAsync(Microsoft.Win32.SafeHandles.SafeFileHandle? fd, CodexCommandStream stream)
        {
            if (fd is null) return false;
            var buffer = new byte[65536];
            var observed = 0;
            var capped = false;
            long deliveryDelay = 0;
            var descriptor = new PollDescriptor((int)fd.DangerousGetHandle());
            try
            {
                while (true)
                {
                    var end = Interlocked.Read(ref exited);
                    var remaining = end < 0 ? 2000L : 2000L - (Environment.TickCount64 - end - deliveryDelay);
                    if (remaining <= 0) return observed != outputCap;
                    var ready = poll(ref descriptor, 1, (int)Math.Min(100L, remaining));
                    if (ready == 0 || ready < 0 && Marshal.GetLastPInvokeError() == 4) continue;
                    if (ready < 0) throw new IOException("Sandbox pipe polling failed.");
                    var count = Transfer(fd, buffer, 0, false);
                    if (count == 0 || tty && count == -5) return false;
                    if (count is -4 or -11) continue;
                    if (count < 0) throw new IOException("Sandbox output failed.");
                    if (capped) continue; // Continue draining the pipe without notifying past the cap.
                    var before = Environment.TickCount64;
                    await output(stream, buffer.AsMemory(0, count), lifetime.Token).ConfigureAwait(false);
                    if (outputCap >= 0)
                    {
                        observed += Math.Min(count, outputCap - observed);
                        capped = observed == outputCap;
                    }
                    // Only delivery time overlapping post-exit drain belongs to this pipe.
                    var exitedAt = Interlocked.Read(ref exited);
                    if (exitedAt >= 0)
                        deliveryDelay += Environment.TickCount64 - Math.Max(before, exitedAt);
                }
            }
            catch
            {
                terminate.TrySetResult();
                throw;
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin, CancellationToken cancellationToken)
        {
            if (tty && closeStdin)
                throw new PlatformNotSupportedException("A Linux PTY cannot half-close stdin independently of output.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, controls.Token);
            await inputGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                if (inputClosed || child.Input is not { } fd) throw new IOException("Process input is closed.");
                var data = bytes.ToArray();
                try
                {
                    for (var offset = 0; offset < data.Length;)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        var count = Transfer(fd, data, offset, true);
                        if (count == -4) continue;
                        if (count == -11) { await Task.Delay(5, linked.Token).ConfigureAwait(false); continue; }
                        if (count <= 0) throw new IOException("Sandbox input failed.");
                        offset += count;
                    }
                }
                finally { Array.Clear(data); }
                if (closeStdin) { inputClosed = true; fd.Dispose(); }
            }
            finally { inputGate.Release(); }
        }

        public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            controls.Token.ThrowIfCancellationRequested();
            if (!tty || size.Rows == 0 || size.Cols == 0) throw new InvalidOperationException("Invalid terminal size or mode.");
            child.Resize(size);
            return ValueTask.CompletedTask;
        }

        public async ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            terminate.TrySetResult();
            await Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => new(close.Value);

        private async Task CloseAsync()
        {
            terminate.TrySetResult();
            try
            {
                try { await Completion.ConfigureAwait(false); }
                catch (Exception) when (cleanupFailure is null && child.Exit.IsCompletedSuccessfully)
                { /* Output and cancellation failures are reported by Completion. */ }
            }
            finally
            {
                await inputGate.WaitAsync().ConfigureAwait(false);
                try { child.Dispose(); }
                finally
                {
                    inputGate.Release();
                    lifetime.Dispose();
                    controls.Dispose();
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
