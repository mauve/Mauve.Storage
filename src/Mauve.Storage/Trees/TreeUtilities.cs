using System.Runtime.InteropServices;
using System.Text;
using Mauve.Storage.Interop;

namespace Mauve.Storage.Trees;

/// <summary>Extended attribute access for entries of any type, without following symbolic links.</summary>
internal static unsafe class Xattrs
{
    public const int MaximumValueLength = 65536;

    public static List<string> List(Fd directory, string name)
    {
        var path = Fs.ProcPath(directory, name);
        var size = name.Length == 0 ? LibC.Flistxattr(directory.Value, null, 0) : LibC.Llistxattr(path, null, 0);
        if (size < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            return errno is LibC.Eopnotsupp or LibC.Enodata ? [] : throw Fs.Error("listxattr", name, errno);
        }

        if (size == 0)
        {
            return [];
        }

        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            size = name.Length == 0 ? LibC.Flistxattr(directory.Value, pointer, (nuint)buffer.Length) : LibC.Llistxattr(path, pointer, (nuint)buffer.Length);
            if (size < 0)
            {
                throw Fs.LastError("listxattr", name);
            }
        }

        var names = new List<string>();
        var start = 0;
        for (var i = 0; i < size; i++)
        {
            if (buffer[i] == 0)
            {
                if (i > start)
                {
                    names.Add(Encoding.UTF8.GetString(buffer, start, i - start));
                }

                start = i + 1;
            }
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    public static byte[]? Get(Fd directory, string name, string attribute)
    {
        var path = Fs.ProcPath(directory, name);
        var buffer = new byte[256];
        while (true)
        {
            nint size;
            fixed (byte* pointer = buffer)
            {
                size = name.Length == 0 ? LibC.Fgetxattr(directory.Value, attribute, pointer, (nuint)buffer.Length) : LibC.Lgetxattr(path, attribute, pointer, (nuint)buffer.Length);
            }

            if (size >= 0)
            {
                return buffer.AsSpan(0, (int)size).ToArray();
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno is LibC.Enodata or LibC.Eopnotsupp)
            {
                return null;
            }

            if (errno != 34 || buffer.Length >= MaximumValueLength)
            {
                throw Fs.Error("getxattr", name, errno);
            }

            buffer = new byte[MaximumValueLength];
        }
    }

    public static void Set(Fd directory, string name, string attribute, ReadOnlySpan<byte> value)
    {
        if (!TrySet(directory, name, attribute, value, out var errno))
        {
            throw Fs.Error("setxattr", name + " " + attribute, errno, errno is LibC.Eopnotsupp or LibC.Eperm ? StorageErrorCodes.Unsupported : StorageErrorCodes.IoFailed);
        }
    }

    public static bool TrySet(Fd directory, string name, string attribute, ReadOnlySpan<byte> value, out int errno)
    {
        var path = Fs.ProcPath(directory, name);
        fixed (byte* pointer = value)
        {
            var status = name.Length == 0
                ? LibC.Fsetxattr(directory.Value, attribute, pointer, (nuint)value.Length, 0)
                : LibC.Lsetxattr(path, attribute, pointer, (nuint)value.Length, 0);
            if (status == 0)
            {
                errno = 0;
                return true;
            }
        }

        errno = Marshal.GetLastPInvokeError();
        return false;
    }
}

/// <summary>Removes directory trees beneath a descriptor without following symbolic links.</summary>
internal static class TreeRemover
{
    /// <summary>Removes <paramref name="name"/> (file or tree) from <paramref name="parent"/>; missing entries are ignored.</summary>
    public static void Remove(Fd parent, string name, CancellationToken cancellationToken)
    {
        if (!Fs.TryLstat(parent, name, out var stat))
        {
            return;
        }

        if (!stat.IsDirectory)
        {
            _ = Fs.TryUnlink(parent, name);
            return;
        }

        RemoveDirectory(parent, name, 0, cancellationToken);
    }

    private static void RemoveDirectory(Fd parent, string name, int depth, CancellationToken cancellationToken)
    {
        if (depth > 4096)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "directory tree is too deep to remove");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var directory = OpenForRemoval(parent, name);
        if (directory is not null)
        {
            var stat = Fs.Fstat(directory);
            if ((stat.Permissions & 0x1C0) != 0x1C0)
            {
                _ = LibC.Fchmod(directory.Value, stat.Permissions | 0x1C0);
            }

            foreach (var (child, type) in Fs.ReadDirectory(directory))
            {
                var isDirectory = type == LibC.DirentDirectory ||
                    (type == LibC.DirentUnknown && Fs.TryLstat(directory, child, out var childStat) && childStat.IsDirectory);
                if (isDirectory)
                {
                    RemoveDirectory(directory, child, depth + 1, cancellationToken);
                }
                else
                {
                    _ = Fs.TryUnlink(directory, child);
                }
            }
        }

        _ = Fs.TryUnlink(parent, name, isDirectory: true);
    }

    private static Fd? OpenForRemoval(Fd parent, string name)
    {
        var directory = Fs.TryOpen(parent, name, LibC.OReadOnly | LibC.ODirectory, 0, out var errno);
        if (directory != null)
        {
            return directory;
        }

        if (errno == LibC.Enoent)
        {
            return null;
        }

        if (errno != LibC.Eacces)
        {
            throw Fs.Error("open", name, errno);
        }

        _ = LibC.FchmodAt(parent.Value, name, 0x1C0, 0);
        return Fs.OpenDirectory(parent, name);
    }
}

/// <summary>Measures allocated bytes of a tree, counting each inode once.</summary>
internal static class TreeUsage
{
    public static long Measure(Fd root, CancellationToken cancellationToken)
    {
        var seen = new HashSet<ulong>();
        return Walk(root, seen, 0, cancellationToken);
    }

    private static long WalkChild(Fd parent, string name, HashSet<ulong> seen, int depth, CancellationToken cancellationToken)
    {
        using var directory = Fs.TryOpenDirectory(parent, name);
        return directory == null ? 0 : Walk(directory, seen, depth, cancellationToken);
    }

    private static long Walk(Fd directory, HashSet<ulong> seen, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stat = Fs.Fstat(directory);
        var total = (long)stat.Blocks * 512;
        if (depth > 4096)
        {
            return total;
        }

        foreach (var (name, _) in Fs.ReadDirectory(directory))
        {
            if (!Fs.TryLstat(directory, name, out var child))
            {
                continue;
            }

            if (child.IsDirectory)
            {
                total += WalkChild(directory, name, seen, depth + 1, cancellationToken);
            }
            else if (child.LinkCount <= 1 || seen.Add(child.Inode))
            {
                total += (long)child.Blocks * 512;
            }
        }

        return total;
    }
}
