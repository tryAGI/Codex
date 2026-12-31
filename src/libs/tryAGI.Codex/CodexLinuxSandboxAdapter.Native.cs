using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

public sealed partial class CodexLinuxSandboxAdapter
{
    private const int Cloexec = 0x80000;
    private const int Nonblock = 0x800;
    private const int NoCtty = 0x100;
    private const int ReadWrite = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Window(ushort rows, ushort cols)
    {
        internal ushort Rows = rows;
        internal ushort Cols = cols;
        internal ushort Width = 0;
        internal ushort Height = 0;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int pipe2(int* fds, int flags);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(int fd, int operation, int argument);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int posix_openpt(int flags);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int grantpt(int fd);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int unlockpt(int fd);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int OpenPeer(int fd, nuint operation, int flags);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int SetSize(SafeFileHandle fd, nuint operation, ref Window size);
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint read(SafeFileHandle fd, byte* bytes, nuint length);
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint write(SafeFileHandle fd, byte* bytes, nuint length);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);
    [LibraryImport("libc", SetLastError = true)]
    private static partial int waitpid(int pid, out int status, int options);
    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_init(nint actions);
    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_destroy(nint actions);
    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_adddup2(nint actions, int from, int to);
    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_addclosefrom_np(nint actions, int from);
    [LibraryImport("libc")]
    private static unsafe partial int posix_spawn(out int pid, nint path, nint actions, nint attributes, nint* argv, nint* env);

    private static void Check(int error)
    {
        if (error != 0) throw new IOException($"Linux sandbox operation failed ({error}).");
    }

    private static int Descriptor(int fd) => fd < 0
        ? throw new IOException($"Linux descriptor unavailable ({Marshal.GetLastPInvokeError()}).") : fd;

    private static unsafe int Transfer(SafeFileHandle fd, byte[] data, int offset, bool sending)
    {
        fixed (byte* p = data)
        {
            var length = (nuint)(data.Length - offset);
            var count = sending ? write(fd, p + offset, length) : read(fd, p + offset, length);
            return count < 0 ? -Marshal.GetLastPInvokeError() : (int)count;
        }
    }

    private sealed class Child : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        private SafeFileHandle? admission;
        private readonly Lazy<Task<int>> exit;
        internal int Pid { get; private set; }
        internal Task<int> Exit => exit.Value;
        internal SafeFileHandle? Input { get; private set; }
        internal SafeFileHandle? Output { get; private set; }
        internal SafeFileHandle? Error { get; private set; }

        private Child() => exit = new(() => Task.Run(Reap));

        private SafeFileHandle Own(int fd)
        {
            var handle = new SafeFileHandle(Descriptor(fd), true);
            handles.Add(handle);
            return handle;
        }

        private static int Fd(SafeFileHandle fd) => (int)fd.DangerousGetHandle();

        private unsafe (SafeFileHandle Reader, SafeFileHandle Writer) Pipe()
        {
            int* ends = stackalloc int[2];
            Descriptor(pipe2(ends, Cloexec));
            return (Own(ends[0]), Own(ends[1]));
        }

        internal static Child Spawn(List<string> args, CodexCommandRequest request)
        {
            if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
                throw new PlatformNotSupportedException("Unsupported Linux ABI.");
            var child = new Child();
            try
            {
                child.Start(args, request);
                return child;
            }
            catch { child.Dispose(); throw; }
        }

        private void Start(List<string> args, CodexCommandRequest request)
        {
            var (plan, release) = Pipe();
            admission = release;
            SafeFileHandle stdin, stdout, stderr;
            if (request.Tty)
            {
                var master = Own(posix_openpt(ReadWrite | NoCtty | Cloexec | Nonblock));
                Descriptor(grantpt(Fd(master)));
                Descriptor(unlockpt(Fd(master)));
                stdin = stdout = stderr = Own(OpenPeer(Fd(master), 0x5441, ReadWrite | NoCtty | Cloexec));
                Input = Output = master;
                Resize(request.Size ?? new CodexCommandTerminalSize(24, 80));
            }
            else
            {
                (stdin, Input) = Pipe();
                (Output, stdout) = Pipe();
                (Error, stderr) = Pipe();
                foreach (var endpoint in new[] { Input, Output, Error })
                {
                    var fd = Fd(endpoint ?? throw new IOException("Missing pipe."));
                    Descriptor(fcntl(fd, 4, Descriptor(fcntl(fd, 3, 0)) | Nonblock));
                }
                if (!request.StreamStdin) Input?.Dispose();
            }
            SafeFileHandle[] sources = [stdin, stdout, stderr, plan];
            // Make all dup sources disjoint from 0..3 even when the host has closed stdio.
            var copies = sources.Select(fd => Own(fcntl(Fd(fd), 1030, 4))).ToArray();
            try { Pid = Launch(args, copies); }
            finally
            {
                foreach (var handle in copies) handle.Dispose();
                foreach (var handle in sources) handle.Dispose();
            }
        }

        private static unsafe int Launch(List<string> args, SafeFileHandle[] copies)
        {
            // glibc x64/arm64 file actions storage, aligned and larger than the ABI structure.
            var actions = (nint)NativeMemory.AllocZeroed(256);
            var argv = new nint[args.Count + 1];
            try
            {
                Check(posix_spawn_file_actions_init(actions));
                try
                {
                    for (var i = 0; i < copies.Length; i++)
                        Check(posix_spawn_file_actions_adddup2(actions, Fd(copies[i]), i));
                    Check(posix_spawn_file_actions_addclosefrom_np(actions, 4));
                    for (var i = 0; i < args.Count; i++) argv[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                    nint empty = 0;
                    fixed (nint* first = argv)
                    {
                        Check(posix_spawn(out var pid, first[0], actions, 0, first, &empty));
                        return pid;
                    }
                }
                finally { _ = posix_spawn_file_actions_destroy(actions); }
            }
            finally
            {
                foreach (var ptr in argv) Marshal.FreeCoTaskMem(ptr);
                NativeMemory.Free((void*)actions);
            }
        }

        internal void Resize(CodexCommandTerminalSize size)
        {
            var window = new Window(size.Rows, size.Cols);
            Descriptor(SetSize(Output ?? throw new IOException("Missing terminal."), 0x5414, ref window));
        }

        internal void Release(byte[] plan)
        {
            if (plan.Length > 4096 || admission is null || Transfer(admission, plan, 0, true) != plan.Length)
                throw new IOException("Sandbox mount plan was not delivered atomically.");
            AbortAdmission();
        }

        internal void Reject()
        {
            // Before admission the child has not been reaped, so its PID is still reserved.
            if (admission is { IsClosed: false }) _ = kill(Pid, 9);
            AbortAdmission();
        }

        private void AbortAdmission() => admission?.Dispose();

        private int Reap()
        {
            while (true)
            {
                var result = waitpid(Pid, out var status, 0);
                if (result == Pid) return (status & 127) == 0 ? (status >> 8) & 255 : 128 + (status & 127);
                if (Marshal.GetLastPInvokeError() != 4) throw new IOException("Sandbox reaping failed.");
            }
        }

        public void Dispose()
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }
}
