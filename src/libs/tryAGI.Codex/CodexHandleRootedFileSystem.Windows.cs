using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace tryAGI.Codex;

public sealed partial class CodexHandleRootedFileSystem
{
    // Local NTFS only. Drive acquisition is the only Win32 path open. Descendants
    // use a pinned RootDirectory and NT object-manager reparse refusal.
    private const int Collision = unchecked((int)0xc0000035);
    private const int NoFile = unchecked((int)0xc0000034);
    private const int NoPath = unchecked((int)0xc000003a);
    private const int EndOfDirectory = unchecked((int)0x80000006);
    private const int DeleteHandle = -1, CreateFolder = -2;
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);

    [StructLayout(LayoutKind.Sequential)]
    private struct NtString
    {
        internal ushort Length, Capacity;
        internal nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes
    {
        internal uint Length;
        internal nint Root, Name;
        internal uint Flags;
        internal nint Security, Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus
    {
        internal nint Status;
        internal nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint DriveType(string root);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle Drive(string path, uint access, uint share, nint security, uint disposition,
        uint flags, nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    private static unsafe partial int VolumeInfo(SafeFileHandle handle, nint name, uint size, nint serial,
        nint max, nint flags, char* format, uint capacity);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint FinalName(SafeFileHandle handle, char* name, uint size, uint flags);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    private static partial int NativeInfo(SafeFileHandle handle, out FileInfoNative info);
    [LibraryImport("ntdll.dll")]
    private static partial int NtCreateFile(out nint file, uint access, ref Attributes attributes, out IoStatus status,
        nint allocation, uint fileAttributes, uint sharing, uint disposition, uint options, nint ea, uint eaLength);
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryDirectoryFile(SafeFileHandle file, nint signal, nint callback, nint state,
        out IoStatus status, byte* buffer, uint length, uint kind, byte single, nint filter, byte restart);
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtSetInformationFile(SafeFileHandle file, out IoStatus status,
        byte* buffer, uint length, uint kind);

    private static void RequireNt(int status)
    {
        if (status != 0) throw new IOException($"Rooted NTFS request failed (NTSTATUS 0x{status:X8}).");
    }

    private static unsafe string Canonical(SafeFileHandle file)
    {
        char* buffer = stackalloc char[4608];
        var size = FinalName(file, buffer, 4608, 1); // VOLUME_NAME_GUID
        if (size == 0 || size >= 4608) throw new IOException("Unable to identify local file.");
        return new string(buffer, 0, (int)size).TrimEnd('\\');
    }

    private static unsafe SafeFileHandle OpenWindowsRoot(string path)
    {
        if (DriveType(path[..3]) != 3) throw new UnauthorizedAccessException("Expected a local fixed drive.");
        using var drive = Drive(@"\\?\" + path[..3], 0x100080, 7, 0, 3, 0x02200000, 0);
        if (drive.IsInvalid) throw Error(Marshal.GetLastPInvokeError());
        char* format = stackalloc char[32];
        if (VolumeInfo(drive, 0, 0, 0, 0, 0, format, 32) == 0 || !new ReadOnlySpan<char>(format, 5).SequenceEqual("NTFS\0"))
            throw new PlatformNotSupportedException("Only local NTFS is supported.");
        return OpenWindows(drive, path[3..], Directory | PathOnly, false) ?? throw new DirectoryNotFoundException();
    }

    private static unsafe SafeFileHandle? OpenWindows(SafeFileHandle parent, string path, int flags, bool optional)
    {
        var relative = path == "." ? "" : path;
        var expected = Canonical(parent) + (relative.Length == 0 ? "" : "\\" + relative);
        var create = flags is CreateExclusive or CreateFolder;
        var access = 0x100080U; // SYNCHRONIZE | FILE_READ_ATTRIBUTES
        if (flags is CreateExclusive or DeleteHandle) access |= 0x10000;
        if (flags == CreateExclusive) access |= 2;
        if (flags is Directory or 0x900) access |= 1;
        if (flags == CreateFolder || flags >= 0 && (flags & Directory) != 0) access |= 0x20;
        var options = 0x200020U; // FILE_OPEN_REPARSE_POINT | FILE_SYNCHRONOUS_IO_NONALERT
        if (flags == CreateFolder || flags >= 0 && (flags & Directory) != 0) options |= 1;
        if (flags is CreateExclusive or 0x900) options |= 0x40;
        fixed (char* text = relative)
        {
            var length = checked((ushort)(relative.Length * 2));
            var name = new NtString { Length = length, Capacity = length, Buffer = (nint)text };
            var attrs = new Attributes
            {
                Length = (uint)sizeof(Attributes), Root = parent.DangerousGetHandle(),
                Name = (nint)(&name), Flags = 0x1000, // OBJ_DONT_REPARSE, exact case
            };
            var status = NtCreateFile(out var raw, access, ref attrs, out _, 0, 0, 7,
                create ? 2U : 1U, options, 0, 0);
            GC.KeepAlive(parent);
            if (optional && status is (NoFile or NoPath)) return null;
            if (flags == CreateFolder && status == Collision) return null;
            RequireNt(status);
            var file = new SafeFileHandle(raw, true);
            try
            {
                _ = InspectWindows(file);
                if (!string.Equals(Canonical(file), expected, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("Noncanonical NTFS name.");
                return file;
            }
            catch { file.Dispose(); throw; }
        }
    }

    private static Metadata InspectWindows(SafeFileHandle file)
    {
        if (NativeInfo(file, out var info) == 0) throw Error(Marshal.GetLastPInvokeError());
        var directory = (info.Attributes & 0x10) != 0;
        if ((info.Attributes & 0x440) != 0 || info.Links == 0 || !directory && info.Links != 1)
            throw new UnauthorizedAccessException("Unsupported NTFS entry or alias.");
        static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;
        var birth = Join(info.CreatedHigh, info.CreatedLow);
        var modified = Join(info.WrittenHigh, info.WrittenLow);
        return new Metadata
        {
            Mask = 0x800, Mode = directory ? (ushort)0x4000 : (ushort)0x8000, Links = info.Links,
            Mount = info.Volume, Inode = Join(info.IndexHigh, info.IndexLow), Size = Join(info.SizeHigh, info.SizeLow),
            Birth = (long)(birth / 10000000) - 11644473600L, BirthNs = (uint)(birth % 10000000) * 100,
            Modified = (long)(modified / 10000000) - 11644473600L, ModifiedNs = (uint)(modified % 10000000) * 100,
        };
    }

    private static unsafe List<string> WindowsNames(SafeFileHandle directory, int remaining, CancellationToken ct)
    {
        var names = new List<string>();
        byte* buffer = stackalloc byte[1024];
        byte restart = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var status = NtQueryDirectoryFile(directory, 0, 0, 0, out var io, buffer, 1024, 12, 1, 0, restart);
            if (status == EndOfDirectory) return names;
            RequireNt(status);
            restart = 0;
            if (io.Information < 12 || io.Information > 1024) throw new IOException("Invalid NTFS directory record.");
            var size = *(uint*)(buffer + 8);
            if (size == 0 || size > 510 || size % 2 != 0 || size + 12 > io.Information)
                throw new IOException("Invalid NTFS name.");
            var name = StrictUnicode.GetString(new ReadOnlySpan<byte>(buffer + 12, (int)size));
            if (name is "." or "..") continue;
            ValidateName(name);
            if (names.Count >= remaining) throw Invalid("Rooted entry budget exceeded.");
            names.Add(name);
        }
    }

    private static unsafe void RemoveWindows(SafeFileHandle parent, string name, Metadata identity)
    {
        using var file = OpenWindows(parent, name, DeleteHandle, false) ?? throw new FileNotFoundException();
        if (!identity.Same(InspectWindows(file))) throw new IOException("Removal target changed.");
        byte delete = 1;
        RequireNt(NtSetInformationFile(file, out _, &delete, 1, 13));
    }

    private static unsafe void RenameWindows(SafeFileHandle file, SafeFileHandle parent, string name, bool replace)
    {
        // FILE_RENAME_INFORMATION on 64-bit Windows, with a handle-relative destination.
        var bytes = checked(name.Length * 2);
        byte* data = stackalloc byte[20 + bytes];
        new Span<byte>(data, 20 + bytes).Clear();
        data[0] = replace ? (byte)1 : (byte)0;
        *(nint*)(data + 8) = parent.DangerousGetHandle();
        *(uint*)(data + 16) = (uint)bytes;
        name.AsSpan().CopyTo(new Span<char>(data + 20, name.Length));
        var status = NtSetInformationFile(file, out _, data, (uint)(20 + bytes), 10);
        GC.KeepAlive(parent);
        RequireNt(status);
    }
}
