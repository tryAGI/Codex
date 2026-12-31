using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace tryAGI.Codex;

public sealed partial class CodexWindowsTerminalAdapter
{
    // Windows 64-bit ABI only. STARTUPINFOEXW, JOBOBJECT_EXTENDED_LIMIT_INFORMATION.
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct Startup
    {
        [FieldOffset(0)] internal uint Size;
        [FieldOffset(60)] internal uint Flags;
        [FieldOffset(80)] internal nint Input;
        [FieldOffset(88)] internal nint Output;
        [FieldOffset(96)] internal nint Error;
        [FieldOffset(104)] internal nint Attributes;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Limits
    {
        [FieldOffset(16)] internal uint Flags;
        [FieldOffset(40)] internal uint ActiveProcesses;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Capabilities
    {
        [FieldOffset(0)] internal nint AppContainerSid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Created
    {
        [FieldOffset(0)] internal nint Process;
        [FieldOffset(8)] internal nint Thread;
    }

    private sealed class Resources : IDisposable
    {
        private nint job;
        private nint console;
        private Created created;
        private readonly object gate = new();
        private bool stopping;
        internal AnonymousPipeServerStream Input { get; }
        internal AnonymousPipeServerStream Output { get; }

        internal AnonymousPipeServerStream? Error { get; }
        private Exception? startupFailure;

        internal Resources(bool terminal)
        {
            var mode = terminal ? HandleInheritability.None : HandleInheritability.Inheritable;
            Input = new(PipeDirection.Out, mode);
            try
            {
                Output = new(PipeDirection.In, mode);
                try { if (!terminal) Error = new(PipeDirection.In, mode); }
                catch { Output.Dispose(); throw; }
            }
            catch { Input.Dispose(); throw; }
        }

        internal unsafe void Launch(string executable, string command, string environment, string? cwd,
            string profile, int limit, int dimensions)
        {
            job = CreateJobObjectW(0, 0);
            Check(job != 0);
            // ACTIVE_PROCESS | KILL_ON_JOB_CLOSE. Neither breakaway flag is enabled.
            var limits = new Limits { Flags = 0x2008, ActiveProcesses = (uint)limit };
            Check(SetInformationJobObject(job, 9, ref limits, (uint)sizeof(Limits)) != 0);
            var stdin = Input.ClientSafePipeHandle.DangerousGetHandle();
            var stdout = Output.ClientSafePipeHandle.DangerousGetHandle();
            var stderr = Error?.ClientSafePipeHandle.DangerousGetHandle() ?? 0;
            if (Error is null)
                Marshal.ThrowExceptionForHR(CreatePseudoConsole(dimensions, stdin, stdout, 0, out console));

            nuint size = 0;
            _ = InitializeProcThreadAttributeList(0, 3, 0, ref size);
            if (size == 0 || size > 65536) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var list = Marshal.AllocHGlobal((int)size);
            var initialized = false;
            nint sid = 0;
            try
            {
                Check(InitializeProcThreadAttributeList(list, 3, 0, ref size) != 0);
                initialized = true;
                Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName(profile, out sid));
                Check(sid != 0);
                var capabilities = new Capabilities { AppContainerSid = sid };
                var jobHandle = job;
                // PSEUDOCONSOLE takes HPCON itself. JOB_LIST and SECURITY_CAPABILITIES take pointers.
                nint* handles = stackalloc nint[3] { stdin, stdout, stderr };
                if (Error is null) Attribute(list, 0x20016, console, sizeof(nint));
                else Attribute(list, 0x20002, (nint)handles, 3 * sizeof(nint));
                Attribute(list, 0x2000D, (nint)(&jobHandle), sizeof(nint));
                Attribute(list, 0x20009, (nint)(&capabilities), sizeof(Capabilities));
                var startup = new Startup { Size = (uint)sizeof(Startup), Attributes = list };
                if (Error is not null)
                {
                    startup.Flags = 0x100; // STARTF_USESTDHANDLES
                    startup.Input = stdin;
                    startup.Output = stdout;
                    startup.Error = stderr;
                }
                var writable = (command + "\0").ToCharArray();
                fixed (char* argv = writable)
                fixed (char* block = environment)
                {
                    // CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT.
                    Check(CreateProcessW(executable, (nint)argv, 0, 0, Error is null ? 0 : 1, 0x80404, (nint)block,
                        cwd, ref startup, out var child) != 0);
                    created = child;
                    Input.DisposeLocalCopyOfClientHandle();
                    Output.DisposeLocalCopyOfClientHandle();
                    Error?.DisposeLocalCopyOfClientHandle();
                }
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(list);
                if (sid != 0) _ = FreeSid(sid);
                Marshal.FreeHGlobal(list);
            }
        }

        private static void Attribute(nint list, nuint key, nint value, int size) =>
            Check(UpdateProcThreadAttribute(list, 0, key, value, (nuint)size, 0, 0) != 0);

        internal void StopFromCancellation()
        {
            try { Stop(); }
            catch (Exception error) { Interlocked.CompareExchange(ref startupFailure, error, null); }
        }

        internal void Resume()
        {
            lock (gate)
            {
                if (stopping || startupFailure is not null) throw new OperationCanceledException("Terminal launch cancelled.");
                Check(ResumeThread(created.Thread) == 1);
            }
        }

        internal int Wait()
        {
            Check(WaitForSingleObject(created.Process, uint.MaxValue) == 0);
            Check(GetExitCodeProcess(created.Process, out var code) != 0);
            return unchecked((int)code);
        }

        internal void Resize(int size)
        {
            lock (gate)
            {
                if (Error is not null) throw new InvalidOperationException("Process has no PTY.");
                ObjectDisposedException.ThrowIf(stopping || console == 0, this);
                Marshal.ThrowExceptionForHR(ResizePseudoConsole(console, size));
            }
        }

        internal void Stop()
        {
            lock (gate)
            {
                if (stopping || job == 0) return;
                Check(TerminateJobObject(job, 1) != 0);
                stopping = true;
            }
        }

        internal void DrainTree()
        {
            Stop();
            // TerminateJobObject initiates asynchronous termination. Require the actual
            // active count to reach zero before returning the profile to its owner.
            var start = Environment.TickCount64;
            while (true)
            {
                Check(QueryInformationJobObject(job, 1, out var accounting, 48, 0) != 0);
                if (accounting.Active == 0) return;
                if (Environment.TickCount64 - start >= 10000)
                    throw new TimeoutException("Windows terminal job did not drain.");
                Thread.Sleep(10);
            }
        }

        internal void CloseTerminal()
        {
            nint handle;
            lock (gate) { handle = console; console = 0; }
            if (handle != 0) ClosePseudoConsole(handle);
        }

        public void Dispose()
        {
            try { if (created.Process != 0) DrainTree(); }
            finally
            {
                lock (gate)
                {
                    Release(ref job);
                    Release(ref created.Thread);
                    Release(ref created.Process);
                }
                CloseTerminal();
                Input.Dispose();
                Output.Dispose();
                Error?.Dispose();
            }
        }

        private static void Release(ref nint handle)
        {
            if (handle == 0) return;
            _ = CloseHandle(handle);
            handle = 0;
        }

        private static void Check(bool success)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct Accounting
    {
        [FieldOffset(40)] internal uint Active;
    }

    private const string Kernel = "kernel32.dll";
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial nint CreateJobObjectW(nint attributes, nint name);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial int SetInformationJobObject(nint job, int kind, ref Limits data, uint bytes);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial int QueryInformationJobObject(nint job, int kind, out Accounting data, uint bytes, nint used);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial int TerminateJobObject(nint job, uint exitCode);
    [LibraryImport(Kernel)]
    private static partial int CreatePseudoConsole(int size, nint input, nint output, uint flags, out nint console);
    [LibraryImport(Kernel)]
    private static partial int ResizePseudoConsole(nint console, int size);
    [LibraryImport(Kernel)]
    private static partial void ClosePseudoConsole(nint console);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial int InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint value, nuint size,
        nint previous, nint returned);
    [LibraryImport(Kernel)]
    private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [LibraryImport("advapi32.dll")]
    private static partial nint FreeSid(nint sid);
    [LibraryImport(Kernel, SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateProcessW(string application, nint command, nint processSecurity,
        nint threadSecurity, int inheritHandles, uint flags, nint environment, string? cwd,
        ref Startup startup, out Created child);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial uint ResumeThread(nint thread);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial uint WaitForSingleObject(nint handle, uint timeout);
    [LibraryImport(Kernel, SetLastError = true)]
    private static partial int GetExitCodeProcess(nint process, out uint code);
    [LibraryImport(Kernel)]
    private static partial int CloseHandle(nint handle);
}
