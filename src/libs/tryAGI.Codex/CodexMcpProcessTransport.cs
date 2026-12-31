using System.Text.Json;
using System.Threading.Channels;

namespace tryAGI.Codex;

/// <summary>One approved MCP stdio process. The adapter must enforce the exact sandbox,
/// environment, descriptor allowlist and deadline, and own descendant cleanup. No raw
/// process fallback, merged stderr, automatic restart or request replay.</summary>
public sealed class CodexMcpProcessTransport : ICodexMcpTransport
{
    private readonly ICodexProcessSession session;
    private readonly Duplex pipes;
    private readonly CodexMcpStdioTransport framing;
    private readonly Task drain;
    private readonly Lazy<Task> close;

    private CodexMcpProcessTransport(ICodexProcessSession session, Duplex pipes, int maximumMessageBytes)
    {
        this.session = session;
        this.pipes = pipes;
        pipes.Writer = session;
        framing = new(pipes, pipes, maximumMessageBytes);
        close = new(CloseAsync);
        drain = ObserveExitAsync();
    }

    /// <summary>Start only a non-terminal process with separate streams. Keep the host
    /// cancellation token valid through launch. Dispose the transport to stop the process.</summary>
    public static async Task<CodexMcpProcessTransport> StartAsync(CodexApprovalProcessAdapter adapter,
        CodexCommandRequest request, int maximumMessageBytes = CodexMcpStdioTransport.DefaultMaximumMessageBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Tty || request.Size is not null || !request.StreamStdin || !request.StreamStdoutStderr ||
            request.Timeout <= TimeSpan.Zero || request.ExecutionId == Guid.Empty)
            throw new ArgumentException("MCP requires a bounded, non-PTY duplex launch.", nameof(request));
        if (maximumMessageBytes is < 1 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumMessageBytes));
        cancellationToken.ThrowIfCancellationRequested();
        var pipes = new Duplex();
        ICodexProcessSession? process = null;
        try
        {
            process = await adapter.StartAsync(request, pipes.OutputAsync, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new(process, pipes, maximumMessageBytes);
        }
        catch
        {
            pipes.Finish(null);
            if (process is not null) await process.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Actual process status including output drain state.</summary>
    public Task<CodexProcessExit> Completion => session.Completion;

    private async Task ObserveExitAsync()
    {
        try
        {
            var result = await session.Completion.ConfigureAwait(false);
            pipes.Finish(result.ExitCode != 0 || result.OutputDrainTimedOut == true
                ? new IOException("MCP process failed or output was truncated.") : null);
        }
        catch (Exception)
        {
            pipes.Finish(new IOException("MCP process observation failed."));
        }
    }

    /// <inheritdoc/>
    public ValueTask SendAsync(JsonElement message, CancellationToken cancellationToken) =>
        framing.SendAsync(message, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<JsonElement?> ReceiveAsync(CancellationToken cancellationToken) =>
        framing.ReceiveAsync(cancellationToken);

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => new(close.Value);

    private async Task CloseAsync()
    {
        pipes.Finish(null);
        try { await framing.DisposeAsync().ConfigureAwait(false); }
        finally { await session.DisposeAsync().ConfigureAwait(false); }
        await drain.ConfigureAwait(false);
    }

    private sealed class Duplex : Stream
    {
        private readonly Channel<ReadOnlyMemory<byte>> queue = Channel.CreateBounded<ReadOnlyMemory<byte>>(64);
        private ReadOnlyMemory<byte> remaining;
        internal ICodexProcessSession? Writer { get; set; }
        internal void Finish(Exception? error) => queue.Writer.TryComplete(error);

        internal ValueTask OutputAsync(CodexCommandStream stream, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (stream == CodexCommandStream.Stderr) return ValueTask.CompletedTask;
            if (stream != CodexCommandStream.Stdout) throw new IOException("Unexpected process stream.");
            // A launch callback can run before StartAsync returns. Never wait for a reader
            // in that state. Fail the session on overflow instead of dropping protocol bytes.
            while (!bytes.IsEmpty)
            {
                var size = Math.Min(65536, bytes.Length);
                if (!queue.Writer.TryWrite(bytes[..size].ToArray()))
                {
                    var error = new IOException("MCP output queue closed or full.");
                    Finish(error);
                    throw error;
                }
                bytes = bytes[size..];
            }
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            while (remaining.IsEmpty)
            {
                if (!await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
                queue.Reader.TryRead(out remaining);
            }
            var count = Math.Min(buffer.Length, remaining.Length);
            remaining[..count].CopyTo(buffer);
            remaining = remaining[count..];
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            (Writer ?? throw new ObjectDisposedException(nameof(Duplex))).WriteAsync(buffer, false, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Writer = null;
                Finish(null);
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
