using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace tryAGI.Codex;

internal sealed partial class CodexMacOsLeafTerminal : ICodexCommandSession
{
    private readonly object gate = new();
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly CancellationTokenSource stop;
    private readonly CancellationTokenRegistration cancellation;
    private readonly int master;
    private readonly int pid;
    private readonly bool stdin;
    private bool reaped;
    private bool closed;
    private Exception? signalFailure;
    private Task? closing;

    public Task<int> Completion { get; }

    private CodexMacOsLeafTerminal(int master, int pid, CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken token)
    {
        this.master = master;
        this.pid = pid;
        stdin = request.StreamStdin;
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(request.Timeout);
        cancellation = stop.Token.Register(Kill);
        Completion = RunAsync(output);
    }

    internal static ICodexCommandSession Start(ProcessStartInfo start, CodexCommandRequest request,
        Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken token)
    {
        // Darwin O_RDWR | O_NOCTTY | O_NONBLOCK | O_CLOEXEC, atomic at allocation.
        int fd = open("/dev/ptmx", 0x01020006);
        if (fd < 0) throw Failure("open master");
        try
        {
            if (grantpt(fd) != 0 || unlockpt(fd) != 0) throw Failure("prepare terminal");
            var slave = SlaveName(fd);
            SetSize(fd, request.Size ?? new CodexCommandTerminalSize(24, 80));
            int child = Spawn(start, slave, token);
            try
            {
                return new CodexMacOsLeafTerminal(fd, child, request, output, token);
            }
            catch
            {
                _ = kill(child, 9);
                while (waitpid(child, out _, 0) < 0 && Marshal.GetLastPInvokeError() == 4) { }
                throw;
            }
        }
        catch
        {
            _ = close(fd);
            throw;
        }
    }

    private static int Spawn(ProcessStartInfo start, string slave, CancellationToken token)
    {
        using var argv = new Strings(start.ArgumentList.Prepend(start.FileName));
        using var env = new Strings(start.Environment.Select(pair => pair.Key + "=" + pair.Value));
        Check(posix_spawnattr_init(out var attributes));
        try
        {
            // Establish the session before opening the slave. Only the three explicit
            // file actions survive exec. The requested program never runs outside Seatbelt.
            Check(posix_spawnattr_setflags(ref attributes, 0x4400));
            Check(posix_spawn_file_actions_init(out var actions));
            try
            {
                Check(posix_spawn_file_actions_addchdir_np(ref actions, start.WorkingDirectory));
                Check(posix_spawn_file_actions_addopen(ref actions, 0, slave, 2, 0));
                Check(posix_spawn_file_actions_adddup2(ref actions, 0, 1));
                Check(posix_spawn_file_actions_adddup2(ref actions, 0, 2));
                token.ThrowIfCancellationRequested();
                Check(posix_spawn(out var child, start.FileName, ref actions, ref attributes, argv.Pointer, env.Pointer));
                return child;
            }
            finally { _ = posix_spawn_file_actions_destroy(ref actions); }
        }
        finally { _ = posix_spawnattr_destroy(ref attributes); }
    }

    private sealed class Strings : IDisposable
    {
        private readonly List<nint> values = [];
        internal nint Pointer { get; }
        internal Strings(IEnumerable<string> source)
        {
            try
            {
                foreach (var value in source)
                {
                    if (value.Contains('\0')) throw new ArgumentException("Embedded null in launch argument.");
                    values.Add(Marshal.StringToCoTaskMemUTF8(value));
                }
                values.Add(0);
                Pointer = Marshal.AllocHGlobal(checked(values.Count * IntPtr.Size));
                Marshal.Copy(values.ToArray(), 0, Pointer, values.Count);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            Marshal.FreeHGlobal(Pointer);
            foreach (var value in values) Marshal.FreeCoTaskMem(value);
        }
    }

    private void Kill()
    {
        lock (gate)
        {
            if (!reaped && kill(pid, 9) < 0 && Marshal.GetLastPInvokeError() != 3)
                signalFailure ??= Failure("terminate");
        }
    }

    private async Task<int> ReapAsync()
    {
        while (true)
        {
            lock (gate)
            {
                int result = waitpid(pid, out var status, 1);
                if (result == pid)
                {
                    reaped = true;
                    return (status & 127) == 0 ? (status >> 8) & 255 : 128 + (status & 127);
                }
                if (result < 0 && Marshal.GetLastPInvokeError() != 4)
                {
                    reaped = true;
                    throw Failure("waitpid");
                }
            }
            await Task.Delay(15, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<int> RunAsync(Func<CodexCommandStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> output)
    {
        await Task.Yield();
        var exit = ReapAsync();
        var bytes = new byte[16384];
        try
        {
            while (true)
            {
                // If waitpid settled during a read, do one more read after exit.
                bool done = exit.IsCompleted;
                int size = Transfer(master, bytes, false);
                if (size > 0)
                {
                    await output(CodexCommandStream.Stdout, bytes.AsMemory(0, size), stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (size == 0 || done) break;
                await Task.Delay(10, stop.Token).ConfigureAwait(false);
            }
            return await exit.ConfigureAwait(false);
        }
        catch
        {
            Kill();
            await exit.ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool closeStdin, CancellationToken cancellationToken)
    {
        if (!stdin) throw new InvalidOperationException("Stdin streaming was not requested.");
        if (closeStdin) throw new PlatformNotSupportedException("A terminal cannot half-close stdin.");
        await writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (!bytes.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count;
                lock (gate)
                {
                    EnsureLive();
                    count = Transfer(master, bytes.Span, true);
                }
                if (count < 0) await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                else if (count == 0) throw new IOException("Terminal closed during write.");
                else bytes = bytes[count..];
            }
        }
        finally { writes.Release(); }
    }

    private void EnsureLive()
    {
        if (closed || reaped || stop.IsCancellationRequested) throw new InvalidOperationException("Terminal is closed.");
    }

    public ValueTask ResizeAsync(CodexCommandTerminalSize size, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            EnsureLive();
            SetSize(master, size);
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask TerminateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Kill();
        await Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            closed = true;
            return new ValueTask(closing ??= CloseAsync());
        }
    }

    private async Task CloseAsync()
    {
        await Task.Yield();
        try
        {
            Kill();
            await stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            try { await Completion.ConfigureAwait(false); }
            catch (Exception) { /* Execution failures remain observable through Completion. */ }
            await cancellation.DisposeAsync().ConfigureAwait(false);
            _ = close(master);
            stop.Dispose();
        }
        if (signalFailure is not null) throw new IOException("Terminal shutdown failed.", signalFailure);
    }

    private static void Check(int code)
    {
        if (code != 0) throw new IOException($"Terminal spawn failed ({code}).");
    }

    private static IOException Failure(string operation) =>
        new($"Terminal {operation} failed ({Marshal.GetLastPInvokeError()}).");

    private static unsafe int Transfer(int fd, ReadOnlySpan<byte> bytes, bool writing)
    {
        fixed (byte* data = bytes)
        {
            while (true)
            {
                var result = writing ? write(fd, data, (nuint)bytes.Length) : read(fd, data, (nuint)bytes.Length);
                if (result >= 0) return checked((int)result);
                int error = Marshal.GetLastPInvokeError();
                if (error == 4) continue;
                if (error == 35) return -1;
                if (!writing && error == 5) return 0;
                throw Failure(writing ? "write" : "read");
            }
        }
    }

    // Darwin arm64 passes variadic arguments on the stack after eight integer registers.
    private static unsafe void Control(int fd, nuint request, void* data)
    {
        int result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ioctlArm(fd, request, 0, 0, 0, 0, 0, 0, data) : ioctl(fd, request, data);
        if (result != 0) throw Failure("ioctl");
    }

    private static unsafe string SlaveName(int fd)
    {
        byte* data = stackalloc byte[128];
        Control(fd, 0x40807453, data);
        var buffer = new ReadOnlySpan<byte>(data, 128);
        int length = buffer.IndexOf((byte)0);
        if (length < 9 || !buffer.StartsWith("/dev/tty"u8)) throw new IOException("Invalid terminal name.");
        return Encoding.ASCII.GetString(buffer[..length]);
    }

    private static unsafe void SetSize(int fd, CodexCommandTerminalSize size)
    {
        if (size.Rows == 0 || size.Cols == 0) throw new ArgumentOutOfRangeException(nameof(size));
        ushort* window = stackalloc ushort[4] { size.Rows, size.Cols, 0, 0 };
        Control(fd, 0x80087467, window);
    }

    [LibraryImport("libSystem.B.dylib", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int close(int fd);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int grantpt(int fd);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int unlockpt(int fd);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int kill(int pid, int signal);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int waitpid(int pid, out int status, int flags);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static unsafe partial nint read(int fd, byte* data, nuint length);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static unsafe partial nint write(int fd, byte* data, nuint length);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static unsafe partial int ioctl(int fd, nuint request, void* data);
    [LibraryImport("libSystem.B.dylib", SetLastError = true, EntryPoint = "ioctl")]
    private static unsafe partial int ioctlArm(int fd, nuint request, nint a, nint b, nint c, nint d, nint e, nint f, void* data);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int posix_spawnattr_init(out nint attr);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int posix_spawnattr_setflags(ref nint attr, short flags);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int posix_spawnattr_destroy(ref nint attr);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int posix_spawn_file_actions_init(out nint actions);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int posix_spawn_file_actions_destroy(ref nint actions);
    [LibraryImport("libSystem.B.dylib", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn_file_actions_addchdir_np(ref nint actions, string cwd);
    [LibraryImport("libSystem.B.dylib", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn_file_actions_addopen(ref nint actions, int fd, string path, int flags, ushort mode);
    [LibraryImport("libSystem.B.dylib", SetLastError = true)]
    private static partial int posix_spawn_file_actions_adddup2(ref nint actions, int fromFd, int toFd);
    [LibraryImport("libSystem.B.dylib", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn(out int pid, string path, ref nint actions, ref nint attr, nint argv, nint env);
}
