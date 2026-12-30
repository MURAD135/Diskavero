using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace Masaha.Core;

// Windows 11 x64. Only this boundary touches pinned strings and native buffers.
// NT calls are synchronous, keep every parent alive and resolve one leaf at a time.
internal static unsafe class WindowsNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeName { public ushort Length, Capacity; public char* Text; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint Parent;
        public UnicodeName* Name;
        public uint Flags;
        public nint SecurityDescriptor, SecurityQos;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoResult { public nint Status; public nuint Information; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Basic { public long Created, Accessed, Written, Changed; public FileAttributes Flags; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Standard
    {
        public long AllocationSize, EndOfFile;
        public uint Links;
        public byte DeletePending, Directory;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Id { public ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Compression { public long CompressedSize; private ulong details; }

    // FILE_STAT_BASIC_INFORMATION. Native ABI, 104 bytes on x64. Contains full 128-bit identity.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Stat
    {
        internal ulong Index;
        internal long Created, Accessed, Written, Changed, Allocation, End;
        internal FileAttributes Flags;
        internal uint Tag, Links, DeviceType, Characteristics, Reserved;
        internal ulong Volume, Low, High;
    }

    [DllImport("ntdll.dll", ExactSpelling=true)]
    private static extern uint NtQueryInformationByName(ref ObjectAttributes attributes, out IoResult io,
        out Stat info,int bytes,int kind);

    internal static Issue ByName(SafeFileHandle parent,string leaf,out Stat stat)
    {
        const uint DontReparse=0x1000,ForceAccessCheck=0x400;
        const int FileStatBasicInformation=77;
        fixed(char* ptr=leaf)
        {
            var name=NativeName(ptr,leaf.Length);
            var attr=new ObjectAttributes { Length=(uint)sizeof(ObjectAttributes),
                Parent=parent.DangerousGetHandle(),Name=&name,Flags=DontReparse|ForceAccessCheck };
            uint status=NtQueryInformationByName(ref attr,out var io,out stat,sizeof(Stat),FileStatBasicInformation);
            GC.KeepAlive(parent);
            if(status is 0xC0000003 or 0xC000000D or 0xC0000010 or 0xC00000BB) return Issue.Unsupported;
            if(status!=0) return Error(RtlNtStatusToDosError(status));
            return io.Information==(nuint)sizeof(Stat)?Issue.None:Issue.Unsupported;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder name, int capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder target, int capacity, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, void* info, int length);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoResult result, nint allocation, uint flags, uint share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint NtQueryDirectoryFile(SafeFileHandle folder, nint evt, nint callback, nint context,
        out IoResult result, byte* records, int length, int infoClass, byte single, UnicodeName* match, byte restart);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(uint status);

    private const uint ReadAttributes = 0x80, ListDirectory = 1, Synchronize = 0x100000, ShareAll = 7;
    private const uint NtOpen = 1, Synchronous = 0x20, ReparsePoint = 0x200000, NoRecall = 0x400000;
    private const uint DirectoryFile = 1, NonDirectoryFile = 0x40;

    private static Issue Error(int code) => code switch
    {
        2 or 3 or 1168 => Issue.Missing,
        5 or 32 or 33 or 1314 => Issue.Denied,
        15 or 21 or 55 or 433 or 1167 => Issue.Offline,
        1 or 50 or 87 => Issue.Unsupported,
        267 => Issue.Changed,
        _ => Issue.Io
    };

    internal static Issue Query<T>(SafeFileHandle handle, int kind, out T result) where T : unmanaged
    {
        result = default;
        fixed (T* address = &result)
            return GetFileInformationByHandleEx(handle, kind, address, sizeof(T))
                ? Issue.None : Error(Marshal.GetLastPInvokeError());
    }

    internal static Issue OpenVolumeRoot(string drive, out SafeFileHandle handle)
    {
        handle = null!;
        if (GetDriveTypeW(drive) is not (2 or 3)) return Issue.Unsupported;
        var volume = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(drive, volume, volume.Capacity))
            return Error(Marshal.GetLastPInvokeError());
        // The trailing slash requests the root directory, never a raw device.
        string name = volume.ToString();
        if (!name.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(@"}\"))
            return Issue.Unsupported;
        const uint backupSemantics = 0x02000000, openReparse = 0x00200000, openNoRecall = 0x00100000;
        handle = CreateFileW(drive, ListDirectory | ReadAttributes, ShareAll, 0, 3,
            backupSemantics | openReparse | openNoRecall, 0);
        // A substituted drive may denote only a subfolder. Never broaden the scope to
        // its backing volume. Verify this same handle before enumerating any names.
        var actual = new StringBuilder(64);
        const uint volumeGuid = 1;
        uint size = handle.IsInvalid ? 0 : GetFinalPathNameByHandleW(handle, actual, actual.Capacity, volumeGuid);
        if (size > 0 && size < actual.Capacity && string.Equals(name, actual.ToString(), StringComparison.OrdinalIgnoreCase))
            return Issue.None;
        var error = size == 0 ? Error(Marshal.GetLastPInvokeError()) : Issue.Unsupported;
        handle.Dispose();
        return error;
    }

    // Only for a selected subfolder. A parent directory can be renamed even
    // though the handle still targets the same NTFS object.
    internal static Issue CheckLocation(SafeFileHandle handle,string expected)
    {
        var buffer=new StringBuilder(expected.Length+5);
        uint count=GetFinalPathNameByHandleW(handle,buffer,buffer.Capacity,0);
        if(count==0)return Error(Marshal.GetLastPInvokeError());
        if(count!=expected.Length+4)return Issue.Changed;
        var normalized=buffer.ToString();
        return normalized.StartsWith(@"\\?\",StringComparison.Ordinal) &&
            normalized.AsSpan(4).Equals(expected,StringComparison.OrdinalIgnoreCase)
            ? Issue.None : Issue.Changed;
    }

    private static UnicodeName NativeName(char* address, int length)
    {
        ushort bytes = checked((ushort)(length * sizeof(char)));
        return new UnicodeName { Text = address, Length = bytes, Capacity = bytes };
    }

    internal static Issue OpenChild(SafeFileHandle parent, string leaf, bool directory, out SafeFileHandle handle)
    {
        // FILE_LIST_DIRECTORY and FILE_READ_DATA share a bit. FILE_DIRECTORY_FILE
        // prevents granting that bit to a regular file substituted after enumeration.
        // Windows rejects FILE_OPEN_NO_RECALL together with FILE_DIRECTORY_FILE.
        // Inspect both the directory record and the opened directory before listing.
        fixed (char* text = leaf)
        {
            var name = NativeName(text, leaf.Length);
            var attributes = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                Parent = parent.DangerousGetHandle(),
                Name = &name
            };
            uint status = NtCreateFile(out handle, Synchronize | ReadAttributes | (directory ? ListDirectory : 0),
                ref attributes, out _, 0, 0, ShareAll, NtOpen,
                Synchronous | ReparsePoint | (directory ? DirectoryFile : NonDirectoryFile | NoRecall), 0, 0);
            GC.KeepAlive(parent);
            if (status == 0 && !handle.IsInvalid) return Issue.None;
            handle.Dispose();
            return Error(RtlNtStatusToDosError(status));
        }
    }

    internal static Issue Fetch(SafeFileHandle folder, byte[] records, string? exact,
        ref bool extended, bool first, out int bytes)
    {
        bytes = 0;
        fixed (byte* buffer = records)
        fixed (char* text = exact)
        {
            var name = NativeName(text, exact?.Length ?? 0);
            while (true)
            {
                // FileIdExtdDirectoryInformation and fallback FileFullDirectoryInformation.
                uint status = NtQueryDirectoryFile(folder, 0, 0, 0, out var io, buffer, records.Length,
                    extended ? 60 : 2, (byte)(exact is null ? 0 : 1), exact is null ? null : &name, (byte)(first ? 1 : 0));
                if (status == 0x80000006) return Issue.None; // STATUS_NO_MORE_FILES
                if (extended && first && status is 0xC0000003 or 0xC000000D or 0xC0000010 or 0xC00000BB)
                {
                    extended = false;
                    continue;
                }
                if (status != 0) return Error(RtlNtStatusToDosError(status));
                if (io.Information == 0 || io.Information > (nuint)records.Length) return Issue.Io;
                bytes = (int)io.Information;
                return Issue.None;
            }
        }
    }
}
