using System.Runtime.InteropServices;
using System.Text;
using Mauve.Storage.Interop;
using Microsoft.Win32.SafeHandles;

namespace Mauve.Storage.Trees;

/// <summary>An owned Linux file descriptor.</summary>
internal sealed class Fd : SafeHandle
{
    public Fd(int fd)
        : base(-1, ownsHandle: true)
    {
        SetHandle(fd);
    }

    public override bool IsInvalid => handle == -1;

    public int Value => IsClosed ? throw new ObjectDisposedException(nameof(Fd)) : (int)handle;

    /// <summary>Transfers ownership to a <see cref="SafeFileHandle"/>.</summary>
    public SafeFileHandle ToSafeFileHandle()
    {
        var fd = Value;
        SetHandleAsInvalid();
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    protected override bool ReleaseHandle() => LibC.Close((int)handle) == 0;
}

/// <summary>Filesystem metadata returned by <see cref="Fs.Lstat"/>.</summary>
internal readonly record struct FsStat(
    uint Mask,
    uint Mode,
    uint UserId,
    uint GroupId,
    long Size,
    ulong Inode,
    uint LinkCount,
    long ModifySeconds,
    uint ModifyNanoseconds,
    long AccessSeconds,
    uint AccessNanoseconds,
    uint DeviceMajor,
    uint DeviceMinor,
    uint FileSystemMajor,
    uint FileSystemMinor,
    ulong Blocks,
    long ChangeSeconds,
    uint ChangeNanoseconds)
{
    public uint Type => Mode & LibC.SIfMt;

    public uint Permissions => Mode & 0xFFF;

    public bool IsDirectory => Type == LibC.SIfDir;

    public bool IsRegular => Type == LibC.SIfReg;

    public bool IsSymlink => Type == LibC.SIfLnk;

    public bool IsWhiteout => Type == LibC.SIfChr && DeviceMajor == 0 && DeviceMinor == 0;

    public bool SameFile(FsStat other) =>
        (Mask & other.Mask & LibC.StatxInode) != 0 &&
        Inode == other.Inode && FileSystemMajor == other.FileSystemMajor && FileSystemMinor == other.FileSystemMinor;
}

/// <summary>Descriptor-relative filesystem primitives that throw <see cref="StorageException"/>.</summary>
internal static unsafe class Fs
{
    public const ulong BeneathNoLinks = LibC.ResolveBeneath | LibC.ResolveNoSymlinks | LibC.ResolveNoMagicLinks | LibC.ResolveNoXdev;

    public static StorageException Error(string operation, string path, int errno, string code = StorageErrorCodes.IoFailed) =>
        new(errno == LibC.Edquot ? StorageErrorCodes.CapacityExhausted : code, $"{operation} failed for '{Bounded(path)}'", errno);

    public static StorageException LastError(string operation, string path, string code = StorageErrorCodes.IoFailed) =>
        Error(operation, path, Marshal.GetLastPInvokeError(), code);

    public static Fd OpenRootDirectory(string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath))
        {
            throw new ArgumentException("Path must be absolute.", nameof(absolutePath));
        }

        var fd = LibC.OpenAt(LibC.AtFdCwd, absolutePath, LibC.OReadOnly | LibC.ODirectory | LibC.OCloexec, 0);
        return fd < 0 ? throw LastError("open", absolutePath, StorageErrorCodes.StoreOpenFailed) : new Fd(fd);
    }

    public static Fd OpenRootDirectoryNoLinks(string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath) || absolutePath == "/" ||
            !string.Equals(Path.GetFullPath(absolutePath), absolutePath, StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the store root path is not canonical");
        }

        using var root = OpenRootDirectory("/");
        var fd = LibC.OpenAt2(root.Value, absolutePath[1..],
            (ulong)(LibC.OReadOnly | LibC.ODirectory | LibC.OCloexec), 0,
            LibC.ResolveBeneath | LibC.ResolveNoSymlinks | LibC.ResolveNoMagicLinks);
        return fd < 0 ? throw LastError("open", absolutePath, StorageErrorCodes.StoreOpenFailed) : new Fd(fd);
    }

    public static Fd OpenRootDirectory(SafeFileHandle directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var acquired = false;
        try
        {
            directory.DangerousAddRef(ref acquired);
            var fd = LibC.OpenAt((int)directory.DangerousGetHandle(), ".",
                LibC.OReadOnly | LibC.ODirectory | LibC.ONoFollow | LibC.OCloexec, 0);
            return fd < 0 ? throw LastError("open", "directory descriptor", StorageErrorCodes.StoreOpenFailed) : new Fd(fd);
        }
        catch (ObjectDisposedException exception)
        {
            throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the store directory descriptor is closed", 0, exception);
        }
        finally
        {
            if (acquired)
            {
                directory.DangerousRelease();
            }
        }
    }

    /// <summary>Opens <paramref name="path"/> beneath <paramref name="root"/> without following any symbolic link.</summary>
    public static Fd Open(Fd root, string path, int flags, uint mode = 0) =>
        TryOpen(root, path, flags, mode, out var errno) ?? throw Error("open", path, errno);

    public static Fd? TryOpen(Fd root, string path, int flags, uint mode, out int errno)
    {
        var result = OpenBeneath(root, path, flags, mode, out errno);
        return result < 0 ? null : new Fd(result);
    }

    /// <summary>Opens <paramref name="path"/> beneath <paramref name="root"/> as a handle suitable for <see cref="FileStream"/>.</summary>
    public static SafeFileHandle? TryOpenHandle(Fd root, string path, int flags, out int errno)
    {
        var result = OpenBeneath(root, path, flags, 0, out errno);
        return result < 0 ? null : new SafeFileHandle(result, ownsHandle: true);
    }

    public static SafeFileHandle OpenHandle(Fd root, string path, int flags) =>
        TryOpenHandle(root, path, flags, out var errno) ?? throw Error("open", path, errno);

    private static int OpenBeneath(Fd root, string path, int flags, uint mode, out int errno)
    {
        var result = LibC.OpenAt2(root.Value, path.Length == 0 ? "." : path, (ulong)(flags | LibC.OCloexec), mode, BeneathNoLinks);
        errno = result >= 0 ? 0 : Marshal.GetLastPInvokeError();
        return result < 0 ? -1 : result;
    }

    public static Fd OpenDirectory(Fd root, string path) => Open(root, path, LibC.OReadOnly | LibC.ODirectory);

    public static Fd? TryOpenDirectory(Fd root, string path)
    {
        var fd = TryOpen(root, path, LibC.OReadOnly | LibC.ODirectory, 0, out var errno);
        if (fd != null || errno is LibC.Enoent or LibC.Enotdir)
        {
            return fd;
        }

        throw Error("open", path, errno);
    }

    public static Fd OpenPath(Fd root, string path) => Open(root, path, LibC.OPath | LibC.ONoFollow);

    public static void Mkdir(Fd directory, string name, uint mode)
    {
        if (LibC.MkdirAt(directory.Value, name, mode) != 0)
        {
            throw LastError("mkdir", name);
        }
    }

    public static bool TryMkdir(Fd directory, string name, uint mode)
    {
        if (LibC.MkdirAt(directory.Value, name, mode) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno == LibC.Eexist ? false : throw Error("mkdir", name, errno);
    }

    /// <summary>Ensures <paramref name="name"/> is a real directory in <paramref name="directory"/> and opens it.</summary>
    public static Fd EnsureDirectory(Fd directory, string name, uint mode)
    {
        _ = TryMkdir(directory, name, mode);
        return OpenDirectory(directory, name);
    }

    public static bool TryLstat(Fd directory, string path, out FsStat stat)
    {
        var flags = LibC.AtSymlinkNoFollow | (path.Length == 0 ? LibC.AtEmptyPath : 0);
        if (LibC.StatxAt(directory.Value, path, flags, out var raw) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            stat = default;
            return errno is LibC.Enoent or LibC.Enotdir ? false : throw Error("statx", path, errno);
        }

        stat = new FsStat(
            raw.Mask,
            raw.Mode,
            raw.UserId,
            raw.GroupId,
            (long)raw.Size,
            raw.Inode,
            raw.LinkCount,
            raw.ModifyTime.Seconds,
            raw.ModifyTime.Nanoseconds,
            raw.AccessTime.Seconds,
            raw.AccessTime.Nanoseconds,
            raw.DeviceMajor,
            raw.DeviceMinor,
            raw.FileSystemMajor,
            raw.FileSystemMinor,
            raw.Blocks,
            raw.ChangeTime.Seconds,
            raw.ChangeTime.Nanoseconds);
        return true;
    }

    public static FsStat Lstat(Fd directory, string path) =>
        TryLstat(directory, path, out var stat) ? stat : throw Error("statx", path, LibC.Enoent, StorageErrorCodes.NotFound);

    public static FsStat Fstat(Fd fd) => Lstat(fd, string.Empty);

    public static string ReadLink(Fd directory, string name)
    {
        var buffer = new byte[4097];
        fixed (byte* pointer = buffer)
        {
            var length = LibC.ReadlinkAt(directory.Value, name, pointer, (nuint)buffer.Length);
            if (length < 0)
            {
                throw LastError("readlink", name);
            }

            if (length >= buffer.Length)
            {
                throw Error("readlink", name, LibC.Einval, StorageErrorCodes.LimitExceeded);
            }

            return Encoding.UTF8.GetString(buffer, 0, (int)length);
        }
    }

    public static bool TryReadLink(Fd directory, string name, out string target)
    {
        var buffer = new byte[4097];
        fixed (byte* pointer = buffer)
        {
            var length = LibC.ReadlinkAt(directory.Value, name, pointer, (nuint)buffer.Length);
            if (length < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                target = string.Empty;
                return errno is LibC.Enoent or LibC.Einval ? false : throw Error("readlink", name, errno);
            }

            target = Encoding.UTF8.GetString(buffer, 0, (int)Math.Min(length, buffer.Length - 1));
            return true;
        }
    }

    public static void Symlink(string target, Fd directory, string name)
    {
        if (LibC.SymlinkAt(target, directory.Value, name) != 0)
        {
            throw LastError("symlink", name);
        }
    }

    public static void Rename(Fd fromDirectory, string from, Fd toDirectory, string to, uint flags)
    {
        if (LibC.RenameAt2(fromDirectory.Value, from, toDirectory.Value, to, flags) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw Error("rename", to, errno, errno == LibC.Eexist ? StorageErrorCodes.AlreadyExists : StorageErrorCodes.IoFailed);
        }
    }

    public static bool TryUnlink(Fd directory, string name, bool isDirectory = false)
    {
        if (LibC.UnlinkAt(directory.Value, name, isDirectory ? LibC.AtRemoveDir : 0) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno == LibC.Enoent ? false : throw Error("unlink", name, errno);
    }

    public static void Fsync(Fd fd)
    {
        if (LibC.Fsync(fd.Value) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno != LibC.Einval)
            {
                throw Error("fsync", string.Empty, errno);
            }
        }
    }

    public static void Lock(Fd fd, int operation, CancellationToken cancellationToken)
    {
        if (LibC.Flock(fd.Value, operation | LibC.LockNonBlocking) == 0)
        {
            return;
        }

        var delay = 1;
        while (true)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is not (LibC.Eagain or LibC.Eintr))
            {
                throw Error("flock", string.Empty, errno);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(delay);
            delay = Math.Min(delay * 2, 50);
            if (LibC.Flock(fd.Value, operation | LibC.LockNonBlocking) == 0)
            {
                return;
            }
        }
    }

    public static bool TryLock(Fd fd, int operation)
    {
        if (LibC.Flock(fd.Value, operation | LibC.LockNonBlocking) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno is LibC.Eagain or LibC.Eintr ? false : throw Error("flock", string.Empty, errno);
    }

    /// <summary>Sets modification and access time; <paramref name="name"/> empty targets the descriptor itself.</summary>
    public static void SetTimes(Fd directory, string name, long seconds, uint nanoseconds, bool noFollow = true)
    {
        var times = stackalloc LibC.TimeSpec[2];
        times[0] = new LibC.TimeSpec { Seconds = seconds, Nanoseconds = nanoseconds };
        times[1] = times[0];
        var status = name.Length == 0
            ? LibC.Futimens(directory.Value, times)
            : LibC.UtimensAt(directory.Value, name, times, noFollow ? LibC.AtSymlinkNoFollow : 0);
        if (status != 0)
        {
            throw LastError("utimensat", name);
        }
    }

    /// <summary>Touches only the modification time with the current time (LRU marker).</summary>
    public static void TouchModified(Fd directory, string name)
    {
        var times = stackalloc LibC.TimeSpec[2];
        times[0] = new LibC.TimeSpec { Seconds = 0, Nanoseconds = LibC.UtimeOmit };
        times[1] = new LibC.TimeSpec { Seconds = 0, Nanoseconds = (1L << 30) - 1 };
        _ = LibC.UtimensAt(directory.Value, name, times, LibC.AtSymlinkNoFollow);
    }

    public static void Chown(Fd directory, string name, uint userId, uint groupId)
    {
        var flags = LibC.AtSymlinkNoFollow | (name.Length == 0 ? LibC.AtEmptyPath : 0);
        if (LibC.FchownAt(directory.Value, name, userId, groupId, flags) != 0)
        {
            throw LastError("chown", name);
        }
    }

    public static void Chmod(Fd fd, uint mode)
    {
        if (LibC.Fchmod(fd.Value, mode) != 0)
        {
            throw LastError("chmod", string.Empty);
        }
    }

    public static LibC.StatFs StatFs(Fd fd)
    {
        LibC.StatFs result;
        return LibC.Fstatfs(fd.Value, &result) != 0 ? throw LastError("statfs", string.Empty) : result;
    }

    /// <summary>Lists directory entry names (excluding <c>.</c> and <c>..</c>) with their <c>d_type</c>.</summary>
    public static List<(string Name, byte Type)> ReadDirectory(Fd directory, int maximumEntries = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumEntries);
        using var listing = Open(directory, string.Empty, LibC.OReadOnly | LibC.ODirectory);
        var entries = new List<(string, byte)>();
        var buffer = (byte*)NativeMemory.Alloc(32768);
        try
        {
            while (true)
            {
                var read = LibC.GetDents64(listing.Value, buffer, 32768);
                if (read < 0)
                {
                    throw LastError("getdents64", string.Empty);
                }

                if (read == 0)
                {
                    break;
                }

                for (var offset = 0; offset < read;)
                {
                    var record = buffer + offset;
                    var length = *(ushort*)(record + 16);
                    var type = record[18];
                    var name = new ReadOnlySpan<byte>(record + 19, length - 19);
                    var end = name.IndexOf((byte)0);
                    if (end >= 0)
                    {
                        name = name[..end];
                    }

                    if (!(name.Length == 1 && name[0] == '.') && !(name.Length == 2 && name[0] == '.' && name[1] == '.'))
                    {
                        if (entries.Count == maximumEntries)
                        {
                            throw new StorageException(StorageErrorCodes.LimitExceeded, "Directory enumeration exceeded its entry limit.");
                        }

                        entries.Add((Encoding.UTF8.GetString(name), type));
                    }

                    offset += length;
                }
            }
        }
        finally
        {
            NativeMemory.Free(buffer);
        }

        return entries;
    }

    /// <summary>Writes a small file atomically (temp, fsync, rename, directory fsync).</summary>
    public static void WriteFileAtomic(Fd directory, string name, ReadOnlySpan<byte> content, uint mode = 0x1A4)
    {
        var temp = TempName();
        using (var file = Open(directory, temp, LibC.OWriteOnly | LibC.OCreate | LibC.OExclusive, mode))
        {
            WriteAll(file, content);
            Fsync(file);
        }

        try
        {
            Rename(directory, temp, directory, name, 0);
        }
        catch
        {
            _ = TryUnlink(directory, temp);
            throw;
        }

        Fsync(directory);
    }

    public static bool TryReadSmallFile(Fd directory, string name, out string content, bool noFollow = false)
    {
        content = string.Empty;
        using var file = TryOpen(directory, name, LibC.OReadOnly | (noFollow ? LibC.ONoFollow | LibC.ONonBlock : 0), 0, out var errno);
        if (file is null)
        {
            return errno == LibC.Enoent ? false : throw Error("open", name, errno);
        }

        if (noFollow)
        {
            var stat = Fstat(file);
            if (!stat.IsRegular || stat.Size > 4096)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, $"metadata file '{name}' is not a bounded regular file");
            }
        }

        var buffer = new byte[4096];
        var total = 0;
        fixed (byte* pointer = buffer)
        {
            while (total < buffer.Length)
            {
                var read = LibC.Read(file.Value, pointer + total, (nuint)(buffer.Length - total));
                if (read < 0)
                {
                    throw LastError("read", name);
                }

                if (read == 0)
                {
                    break;
                }

                total += (int)read;
            }
        }

        content = Encoding.UTF8.GetString(buffer, 0, total);
        return true;
    }

    public static void WriteAll(Fd fd, ReadOnlySpan<byte> content)
    {
        fixed (byte* pointer = content)
        {
            var offset = 0;
            while (offset < content.Length)
            {
                var written = LibC.Write(fd.Value, pointer + offset, (nuint)(content.Length - offset));
                if (written < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == LibC.Eintr)
                    {
                        continue;
                    }

                    throw Error("write", string.Empty, errno);
                }

                offset += (int)written;
            }
        }
    }

    public static string TempName() => ".tmp-" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));

    public static string RandomId() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>Returns <c>/proc/self/fd/N/name</c> for path-only syscalls (xattrs on symlinks).</summary>
    public static string ProcPath(Fd directory, string name) =>
        name.Length == 0 ? $"/proc/self/fd/{directory.Value}" : $"/proc/self/fd/{directory.Value}/{name}";

    public static string Bounded(string value) => value.Length <= 256 ? value : string.Concat(value.AsSpan(0, 253), "...");

    /// <summary>Splits a relative path into its parent and final name.</summary>
    public static (string Parent, string Name) Split(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? (string.Empty, path) : (path[..slash], path[(slash + 1)..]);
    }

    public static string Join(string parent, string name) => parent.Length == 0 ? name : string.Concat(parent, "/", name);
}
