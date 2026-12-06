using System.Runtime.InteropServices;

namespace Mauve.Storage.Interop;

/// <summary>
/// Linux libc and system-call bindings owned by Mauve.Storage. Constants are the
/// generic values shared by x86_64 and arm64 unless a member selects by architecture.
/// System calls newer than glibc/musl wrappers use <c>syscall(2)</c> numbers.
/// </summary>
internal static unsafe partial class LibC
{
    private const string Library = "libc";

    public const int Eperm = 1;
    public const int Enoent = 2;
    public const int Eintr = 4;
    public const int Eio = 5;
    public const int Ebadf = 9;
    public const int Eagain = 11;
    public const int Eacces = 13;
    public const int Ebusy = 16;
    public const int Eexist = 17;
    public const int Exdev = 18;
    public const int Enotdir = 20;
    public const int Eisdir = 21;
    public const int Einval = 22;
    public const int Enospc = 28;
    public const int Erofs = 30;
    public const int Emlink = 31;
    public const int Enosys = 38;
    public const int Enotempty = 39;
    public const int Eloop = 40;
    public const int Enodata = 61;
    public const int Eopnotsupp = 95;
    public const int Enotconn = 107;
    public const int Edquot = 122;
    public const int Esrch = 3;
    public const int Enotsup = Eopnotsupp;
    public const int Enotty = 25;

    public const int AtFdCwd = -100;
    public const int AtSymlinkNoFollow = 0x100;
    public const int AtRemoveDir = 0x200;
    public const int AtSymlinkFollow = 0x400;
    public const int AtEmptyPath = 0x1000;
    public const int AtRecursive = 0x8000;

    public const int OReadOnly = 0;
    public const int OWriteOnly = 1;
    public const int OReadWrite = 2;
    public const int OCreate = 0x40;
    public const int OExclusive = 0x80;
    public const int ONoControllingTerminal = 0x100;
    public const int OTruncate = 0x200;
    public const int ONonBlock = 0x800;
    public const int OCloexec = 0x80000;
    public const int OPath = 0x200000;

    public const ulong ResolveNoXdev = 0x01;
    public const ulong ResolveNoMagicLinks = 0x02;
    public const ulong ResolveNoSymlinks = 0x04;
    public const ulong ResolveBeneath = 0x08;
    public const ulong ResolveInRoot = 0x10;

    public const uint RenameNoReplace = 1;
    public const uint RenameExchange = 2;

    public const int LockShared = 1;
    public const int LockExclusive = 2;
    public const int LockNonBlocking = 4;
    public const int LockUnlock = 8;

    public const uint SIfMt = 0xF000;
    public const uint SIfSock = 0xC000;
    public const uint SIfLnk = 0xA000;
    public const uint SIfReg = 0x8000;
    public const uint SIfBlk = 0x6000;
    public const uint SIfDir = 0x4000;
    public const uint SIfChr = 0x2000;
    public const uint SIfIfo = 0x1000;

    public const uint StatxInode = 0x100;
    public const uint StatxBasicStats = 0x7FF;
    public const int StatxSyncAsStat = 0;

    public const byte DirentUnknown = 0;
    public const byte DirentDirectory = 4;

    public const long UtimeOmit = (1L << 30) - 2;

    public const uint Ficlone = 0x40049409;
    public const uint FsIocGetXattr = 0x801C581F;
    public const uint FsIocSetXattr = 0x401C5820;
    public const uint FsXflagProjectInherit = 0x200;

    public const int XattrCreate = 1;
    public const int XattrReplace = 2;

    public const uint FsOpenCloexec = 1;
    public const uint FsConfigSetFlag = 0;
    public const uint FsConfigSetString = 1;
    public const uint FsConfigCmdCreate = 6;
    public const uint FsMountCloexec = 1;
    public const uint MountAttrReadOnly = 0x1;
    public const uint MountAttrNoSetUid = 0x2;
    public const uint MountAttrNoDevices = 0x4;
    public const uint MountAttrNoExec = 0x8;
    public const uint MoveMountFromEmptyPath = 0x4;
    public const uint OpenTreeClone = 1;
    public const int MountDetach = 2;

    public const long BtrfsSuperMagic = 0x9123683E;
    public const long OverlaySuperMagic = 0x794C7630;
    public const long TmpfsMagic = 0x01021994;
    public const long Ext4SuperMagic = 0xEF53;
    public const long XfsSuperMagic = 0x58465342;

    public const int PrjQuota = 2;
    public const int QGetInfo = 0x800005;
    public const int QGetQuota = 0x800007;
    public const int QSetQuota = 0x800008;
    public const uint QifBlockLimits = 1;

    private static readonly bool IsArm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    public static int ODirectory => IsArm64 ? 0x4000 : 0x10000;

    public static int ONoFollow => IsArm64 ? 0x8000 : 0x20000;

    private static long SysRenameAt2 => IsArm64 ? 276 : 316;

    private static long SysStatx => IsArm64 ? 291 : 332;

    private static long SysGetDents64 => IsArm64 ? 61 : 217;

    private const long SysOpenTree = 428;
    private const long SysMoveMount = 429;
    private const long SysFsOpen = 430;
    private const long SysFsConfig = 431;
    private const long SysFsMount = 432;
    private const long SysOpenAt2 = 437;
    private const long SysMountSetAttr = 442;
    private const long SysQuotactlFd = 443;

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatxTimestamp
    {
        public long Seconds;
        public uint Nanoseconds;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    public struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(20)] public uint UserId;
        [FieldOffset(24)] public uint GroupId;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(48)] public ulong Blocks;
        [FieldOffset(64)] public StatxTimestamp AccessTime;
        [FieldOffset(96)] public StatxTimestamp ChangeTime;
        [FieldOffset(112)] public StatxTimestamp ModifyTime;
        [FieldOffset(128)] public uint DeviceMajor;
        [FieldOffset(132)] public uint DeviceMinor;
        [FieldOffset(136)] public uint FileSystemMajor;
        [FieldOffset(140)] public uint FileSystemMinor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatFs
    {
        public long Type;
        public long BlockSize;
        public ulong Blocks;
        public ulong FreeBlocks;
        public ulong AvailableBlocks;
        public ulong Files;
        public ulong FreeFiles;
        public long FileSystemId;
        public long NameLength;
        public long FragmentSize;
        public long Flags;
        public long Spare0;
        public long Spare1;
        public long Spare2;
        public long Spare3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsXattr
    {
        public uint XFlags;
        public uint ExtentSize;
        public uint ExtentCount;
        public uint ProjectId;
        public uint CowExtentSize;
        public ulong Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DiskQuotaBlock
    {
        public ulong BlockHardLimit;
        public ulong BlockSoftLimit;
        public ulong CurrentSpace;
        public ulong InodeHardLimit;
        public ulong InodeSoftLimit;
        public ulong CurrentInodes;
        public ulong BlockTime;
        public ulong InodeTime;
        public uint Valid;
        public uint Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct QuotaInfo
    {
        public ulong BlockGrace;
        public ulong InodeGrace;
        public uint Flags;
        public uint Valid;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MountAttr
    {
        public ulong AttrSet;
        public ulong AttrClear;
        public ulong Propagation;
        public ulong UserNamespaceFd;
    }

    [LibraryImport(Library, EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall6(long number, long a1, long a2, long a3, long a4, long a5, long a6);

    [LibraryImport(Library, EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int OpenAt(int directoryFd, string path, int flags, uint mode);

    [LibraryImport(Library, EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport(Library, EntryPoint = "mkdirat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int MkdirAt(int directoryFd, string path, uint mode);

    [LibraryImport(Library, EntryPoint = "mknodat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int MknodAt(int directoryFd, string path, uint mode, ulong device);

    [LibraryImport(Library, EntryPoint = "symlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int SymlinkAt(string target, int directoryFd, string path);

    [LibraryImport(Library, EntryPoint = "readlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial nint ReadlinkAt(int directoryFd, string path, byte* buffer, nuint size);

    [LibraryImport(Library, EntryPoint = "linkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int LinkAt(int oldDirectoryFd, string oldPath, int newDirectoryFd, string newPath, int flags);

    [LibraryImport(Library, EntryPoint = "unlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int UnlinkAt(int directoryFd, string path, int flags);

    [LibraryImport(Library, EntryPoint = "fchownat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int FchownAt(int directoryFd, string path, uint userId, uint groupId, int flags);

    [LibraryImport(Library, EntryPoint = "fchmodat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int FchmodAt(int directoryFd, string path, uint mode, int flags);

    [LibraryImport(Library, EntryPoint = "fchmod", SetLastError = true)]
    public static partial int Fchmod(int fd, uint mode);

    [LibraryImport(Library, EntryPoint = "fchown", SetLastError = true)]
    public static partial int Fchown(int fd, uint userId, uint groupId);

    [LibraryImport(Library, EntryPoint = "utimensat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int UtimensAt(int directoryFd, string path, TimeSpec* times, int flags);

    [LibraryImport(Library, EntryPoint = "futimens", SetLastError = true)]
    public static partial int Futimens(int fd, TimeSpec* times);

    [LibraryImport(Library, EntryPoint = "fsync", SetLastError = true)]
    public static partial int Fsync(int fd);

    [LibraryImport(Library, EntryPoint = "syncfs", SetLastError = true)]
    public static partial int Syncfs(int fd);

    [LibraryImport(Library, EntryPoint = "flock", SetLastError = true)]
    public static partial int Flock(int fd, int operation);

    [LibraryImport(Library, EntryPoint = "ioctl", SetLastError = true)]
    public static partial int Ioctl(int fd, nuint request, void* argument);

    [LibraryImport(Library, EntryPoint = "ioctl", SetLastError = true)]
    public static partial int IoctlValue(int fd, nuint request, nint argument);

    [LibraryImport(Library, EntryPoint = "fstatfs", SetLastError = true)]
    public static partial int Fstatfs(int fd, StatFs* buffer);

    [LibraryImport(Library, EntryPoint = "copy_file_range", SetLastError = true)]
    public static partial nint CopyFileRange(int inputFd, long* inputOffset, int outputFd, long* outputOffset, nuint length, uint flags);

    [LibraryImport(Library, EntryPoint = "fsetxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int Fsetxattr(int fd, string name, byte* value, nuint size, int flags);

    [LibraryImport(Library, EntryPoint = "lsetxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int Lsetxattr(string path, string name, byte* value, nuint size, int flags);

    [LibraryImport(Library, EntryPoint = "fgetxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial nint Fgetxattr(int fd, string name, byte* value, nuint size);

    [LibraryImport(Library, EntryPoint = "lgetxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial nint Lgetxattr(string path, string name, byte* value, nuint size);

    [LibraryImport(Library, EntryPoint = "flistxattr", SetLastError = true)]
    public static partial nint Flistxattr(int fd, byte* list, nuint size);

    [LibraryImport(Library, EntryPoint = "llistxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial nint Llistxattr(string path, byte* list, nuint size);

    [LibraryImport(Library, EntryPoint = "fremovexattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int Fremovexattr(int fd, string name);

    [LibraryImport(Library, EntryPoint = "umount2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int Umount2(string target, int flags);

    [LibraryImport(Library, EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();

    [LibraryImport(Library, EntryPoint = "getegid")]
    public static partial uint GetEffectiveGroupId();

    [LibraryImport(Library, EntryPoint = "read", SetLastError = true)]
    public static partial nint Read(int fd, byte* buffer, nuint count);

    [LibraryImport(Library, EntryPoint = "pread", SetLastError = true)]
    public static partial nint PRead(int fd, byte* buffer, nuint count, long offset);

    [LibraryImport(Library, EntryPoint = "write", SetLastError = true)]
    public static partial nint Write(int fd, byte* buffer, nuint count);

    public static int OpenAt2(int directoryFd, string path, ulong flags, uint mode, ulong resolve)
    {
        var how = new OpenHow { Flags = flags, Mode = mode, Resolve = resolve };
        var bytes = Utf8Z(path);
        fixed (byte* pathPointer = bytes)
        {
            return (int)Syscall6(SysOpenAt2, directoryFd, (long)pathPointer, (long)&how, sizeof(OpenHow), 0, 0);
        }
    }

    public static int RenameAt2(int oldDirectoryFd, string oldPath, int newDirectoryFd, string newPath, uint flags)
    {
        var oldBytes = Utf8Z(oldPath);
        var newBytes = Utf8Z(newPath);
        fixed (byte* oldPointer = oldBytes)
        fixed (byte* newPointer = newBytes)
        {
            return (int)Syscall6(SysRenameAt2, oldDirectoryFd, (long)oldPointer, newDirectoryFd, (long)newPointer, flags, 0);
        }
    }

    public static int StatxAt(int directoryFd, string path, int flags, out Statx result)
    {
        var bytes = Utf8Z(path);
        Statx buffer;
        int status;
        fixed (byte* pathPointer = bytes)
        {
            status = (int)Syscall6(SysStatx, directoryFd, (long)pathPointer, flags, StatxBasicStats, (long)&buffer, 0);
        }

        result = buffer;
        return status;
    }

    public static nint GetDents64(int fd, byte* buffer, int size) =>
        (nint)Syscall6(SysGetDents64, fd, (long)buffer, size, 0, 0, 0);

    public static int QuotactlFd(int fd, int command, int type, uint id, void* argument) =>
        (int)Syscall6(SysQuotactlFd, fd, (command << 8) | (type & 0xFF), id, (long)argument, 0, 0);

    public static int FsOpen(string fileSystemType, uint flags)
    {
        var bytes = Utf8Z(fileSystemType);
        fixed (byte* pointer = bytes)
        {
            return (int)Syscall6(SysFsOpen, (long)pointer, flags, 0, 0, 0, 0);
        }
    }

    public static int FsConfig(int fd, uint command, string? key, string? value)
    {
        var keyBytes = key is null ? null : Utf8Z(key);
        var valueBytes = value is null ? null : Utf8Z(value);
        fixed (byte* keyPointer = keyBytes)
        fixed (byte* valuePointer = valueBytes)
        {
            return (int)Syscall6(SysFsConfig, fd, command, (long)keyPointer, (long)valuePointer, 0, 0);
        }
    }

    public static int FsMount(int fd, uint flags, uint attributes) =>
        (int)Syscall6(SysFsMount, fd, flags, attributes, 0, 0, 0);

    public static int MoveMount(int fromFd, string fromPath, int toFd, string toPath, uint flags)
    {
        var fromBytes = Utf8Z(fromPath);
        var toBytes = Utf8Z(toPath);
        fixed (byte* fromPointer = fromBytes)
        fixed (byte* toPointer = toBytes)
        {
            return (int)Syscall6(SysMoveMount, fromFd, (long)fromPointer, toFd, (long)toPointer, flags, 0);
        }
    }

    public static int OpenTree(int directoryFd, string path, uint flags)
    {
        var bytes = Utf8Z(path);
        fixed (byte* pointer = bytes)
        {
            return (int)Syscall6(SysOpenTree, directoryFd, (long)pointer, flags, 0, 0, 0);
        }
    }

    public static int MountSetAttr(int fd, uint flags, MountAttr attributes)
    {
        var empty = Utf8Z(string.Empty);
        fixed (byte* pointer = empty)
        {
            return (int)Syscall6(SysMountSetAttr, fd, (long)pointer, flags, (long)&attributes, sizeof(MountAttr), 0);
        }
    }

    public static ulong MakeDevice(uint major, uint minor) =>
        ((ulong)(major & 0xFFFFF000) << 32) |
        ((ulong)(major & 0x00000FFF) << 8) |
        ((ulong)(minor & 0xFFFFFF00) << 12) |
        (minor & 0x000000FF);

    private static byte[] Utf8Z(string value)
    {
        var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(value) + 1];
        _ = System.Text.Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }
}
