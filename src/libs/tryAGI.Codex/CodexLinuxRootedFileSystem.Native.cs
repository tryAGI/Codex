using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

public sealed partial class CodexHandleRootedFileSystem
{
    private const int Directory = 0x10000, PathOnly = 0x200000, CloseOnExec = 0x80000;
    private const int NoCrossDevice = 1, NoLinks = 4, Beneath = 8;
    private const int CreateExclusive = 1 | 0x40 | 0x80;
    private const uint PrivateFile = 0x180, PrivateDirectory = 0x1c0;
    private const int Missing = 2, Exists = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags, Mode, Resolve;
    }

    // Linux UAPI statx is architecture independent, including the reserved tail.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Metadata
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(80)] internal long Birth;
        [FieldOffset(88)] internal uint BirthNs;
        [FieldOffset(112)] internal long Modified;
        [FieldOffset(120)] internal uint ModifiedNs;
        [FieldOffset(144)] internal ulong Mount;
        internal readonly bool IsDirectory => (Mode & 0xf000) == 0x4000;
        internal readonly bool Same(Metadata other) =>
            Mount == other.Mount && Inode == other.Inode && IsDirectory == other.IsDirectory;
    }

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint OpenAt2(nint number, int fd, string path, ref OpenHow how, nuint size);
    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(SafeFileHandle fd, string path, int flags, uint mask, out Metadata result);
    [LibraryImport("libc", EntryPoint = "getdents64", SetLastError = true)]
    private static unsafe partial nint ReadEntries(SafeFileHandle fd, byte* data, nuint length);
    [LibraryImport("libc", EntryPoint = "mkdirat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Mkdir(SafeFileHandle fd, string name, uint mode);
    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Unlink(SafeFileHandle fd, string name, int flags);
    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Rename(SafeFileHandle from, string temp, SafeFileHandle to, string dest, uint flags);

    private static IOException Error(int code) => new($"Rooted filesystem operation failed (code {code}).");

    private static SafeFileHandle? Open(SafeFileHandle? parent, string path, int flags, bool optional = false)
    {
        if (OperatingSystem.IsWindows())
            return parent is null ? OpenWindowsRoot(path) : OpenWindows(parent, path, flags, optional);
        var how = new OpenHow
        {
            Flags = (uint)(flags | CloseOnExec),
            Mode = flags == CreateExclusive ? PrivateFile : 0,
            Resolve = (ulong)(parent is null ? NoLinks : Beneath | NoLinks | NoCrossDevice),
        };
        // Callers retain the parent under the session lifetime gate or a local using scope.
        var fd = parent is null ? -100 : checked((int)parent.DangerousGetHandle());
        var result = OpenAt2(437, fd, path, ref how, 24);
        var error = Marshal.GetLastPInvokeError();
        GC.KeepAlive(parent);
        if (result >= 0) return new SafeFileHandle(result, true);
        if (optional && error == Missing) return null;
        throw Error(error);
    }

    private static Metadata Inspect(SafeFileHandle fd)
    {
        if (OperatingSystem.IsWindows()) return InspectWindows(fd);
        const uint required = 0x1000 | 0x100 | 0x80 | 0x40 | 0x04 | 0x03;
        if (StatX(fd, "", 0x1000, required | 0x800, out var entry) != 0)
            throw Error(Marshal.GetLastPInvokeError());
        if ((entry.Mask & required) != required || entry.Links == 0 ||
            !entry.IsDirectory && ((entry.Mode & 0xf000) != 0x8000 || entry.Links != 1))
            throw new UnauthorizedAccessException("Expected an attached directory or a single-link regular file.");
        return entry;
    }

    private Metadata? Lookup(string relative)
    {
        using var fd = Open(handle, relative, PathOnly, true);
        return fd is null ? null : Inspect(fd);
    }

    private SafeFileHandle Reopen(string relative, Metadata expected)
    {
        var fd = Open(handle, relative, expected.IsDirectory ? Directory : 0x900)
            ?? throw new IOException("Missing entry.");
        try
        {
            if (!Inspect(fd).Same(expected)) throw new IOException("Entry changed.");
            return fd;
        }
        catch { fd.Dispose(); throw; }
    }

    private static unsafe List<string> Names(SafeFileHandle directory, int remaining, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) return WindowsNames(directory, remaining, ct);
        var names = new List<string>();
        Span<byte> buffer = stackalloc byte[8192];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int length;
            fixed (byte* bytes = buffer)
                length = checked((int)ReadEntries(directory, bytes, (nuint)buffer.Length));
            if (length < 0) throw Error(Marshal.GetLastPInvokeError());
            if (length == 0) return names;
            for (var offset = 0; offset < length;)
            {
                var record = buffer[offset..length];
                if (record.Length < 20) throw new IOException("Incomplete directory entry.");
                var size = BinaryPrimitives.ReadUInt16LittleEndian(record[16..]);
                if (size < 20 || size > record.Length) throw new IOException("Invalid directory entry.");
                var raw = record[19..size];
                var end = raw.IndexOf((byte)0);
                if (end < 1) throw new IOException("Invalid directory entry name.");
                var name = Utf8.GetString(raw[..end]);
                offset += size;
                if (name is "." or "..") continue;
                ValidateName(name);
                if (names.Count >= remaining) throw Invalid("Rooted entry budget exceeded.");
                names.Add(name);
            }
        }
    }
}
