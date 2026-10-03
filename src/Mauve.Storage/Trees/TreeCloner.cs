using System.Runtime.InteropServices;
using Mauve.Storage.Interop;

namespace Mauve.Storage.Trees;

/// <summary>
/// Clones a directory tree entry by entry, preserving types, ownership, modes, timestamps,
/// extended attributes, and hard links. Regular file data is cloned with <c>FICLONE</c> or,
/// when <see cref="AllowCopy"/> is set, copied with <c>copy_file_range</c>.
/// </summary>
internal sealed class TreeCloner(bool preserveOwnership, bool allowCopy)
{
    private readonly Dictionary<ulong, (Fd Directory, string Name)> _hardLinks = [];
    private readonly List<Fd> _retained = [];

    public bool AllowCopy { get; } = allowCopy;

    public void CloneContents(Fd source, Fd destination, CancellationToken cancellationToken)
    {
        try
        {
            CopyDirectoryContents(source, destination, 0, cancellationToken);
            CopyMetadata(source, string.Empty, destination, string.Empty, Fs.Fstat(source));
        }
        finally
        {
            foreach (var fd in _retained)
            {
                fd.Dispose();
            }

            _retained.Clear();
            _hardLinks.Clear();
        }
    }

    /// <summary>Clones a single regular file's data into a new file.</summary>
    public static unsafe void CloneFileData(Fd input, Fd output, long size, bool allowCopy)
    {
        if (size == 0)
        {
            return;
        }

        if (LibC.IoctlValue(output.Value, LibC.Ficlone, input.Value) == 0)
        {
            return;
        }

        var errno = Marshal.GetLastPInvokeError();
        if (!allowCopy)
        {
            throw Fs.Error("FICLONE", string.Empty, errno, errno is LibC.Eopnotsupp or LibC.Exdev or LibC.Einval or LibC.Enotty ? StorageErrorCodes.Unsupported : StorageErrorCodes.IoFailed);
        }

        long inputOffset = 0;
        long outputOffset = 0;
        while (inputOffset < size)
        {
            var copied = LibC.CopyFileRange(input.Value, &inputOffset, output.Value, &outputOffset, (nuint)Math.Min(size - inputOffset, 1L << 30), 0);
            if (copied < 0)
            {
                throw Fs.LastError("copy_file_range", string.Empty);
            }

            if (copied == 0)
            {
                break;
            }
        }
    }

    private void CopyDirectoryContents(Fd source, Fd destination, int depth, CancellationToken cancellationToken)
    {
        if (depth > 4096)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "directory tree is too deep to clone");
        }

        foreach (var (name, _) in Fs.ReadDirectory(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Fs.TryLstat(source, name, out var stat))
            {
                continue;
            }

            CopyEntry(source, destination, name, stat, depth, cancellationToken);
        }
    }

    private void CopyEntry(Fd source, Fd destination, string name, FsStat stat, int depth, CancellationToken cancellationToken)
    {
        if (!stat.IsDirectory && stat.LinkCount > 1 && _hardLinks.TryGetValue(stat.Inode, out var first))
        {
            if (LibC.LinkAt(first.Directory.Value, first.Name, destination.Value, name, 0) != 0)
            {
                throw Fs.LastError("link", name);
            }

            return;
        }

        switch (stat.Type)
        {
            case LibC.SIfDir:
                Fs.Mkdir(destination, name, 0x1C0);
                using (var sourceChild = Fs.OpenDirectory(source, name))
                using (var destinationChild = Fs.OpenDirectory(destination, name))
                {
                    CopyDirectoryContents(sourceChild, destinationChild, depth + 1, cancellationToken);
                    CopyMetadata(sourceChild, string.Empty, destinationChild, string.Empty, stat);
                }

                return;
            case LibC.SIfReg:
                using (var input = Fs.Open(source, name, LibC.OReadOnly | LibC.ONoFollow))
                using (var output = Fs.Open(destination, name, LibC.OWriteOnly | LibC.OCreate | LibC.OExclusive, 0x180))
                {
                    CloneFileData(input, output, stat.Size, AllowCopy);
                    CopyMetadata(source, name, output, string.Empty, stat);
                }

                break;
            case LibC.SIfLnk:
                Fs.Symlink(Fs.ReadLink(source, name), destination, name);
                CopyMetadata(source, name, destination, name, stat);
                break;
            default:
                if (LibC.MknodAt(destination.Value, name, stat.Mode, LibC.MakeDevice(stat.DeviceMajor, stat.DeviceMinor)) != 0)
                {
                    throw Fs.LastError("mknod", name);
                }

                CopyMetadata(source, name, destination, name, stat);
                break;
        }

        if (stat.LinkCount > 1)
        {
            var handle = Fs.OpenPath(destination, string.Empty);
            _retained.Add(handle);
            _hardLinks[stat.Inode] = (handle, name);
        }
    }

    private void CopyMetadata(Fd sourceDirectory, string sourceName, Fd destinationDirectory, string destinationName, FsStat stat)
    {
        if (preserveOwnership)
        {
            Fs.Chown(destinationDirectory, destinationName, stat.UserId, stat.GroupId);
        }

        if (!stat.IsSymlink)
        {
            var status = destinationName.Length == 0
                ? LibC.Fchmod(destinationDirectory.Value, stat.Permissions)
                : LibC.FchmodAt(destinationDirectory.Value, destinationName, stat.Permissions, 0);
            if (status != 0)
            {
                throw Fs.LastError("chmod", destinationName);
            }
        }

        foreach (var attribute in Xattrs.List(sourceDirectory, sourceName))
        {
            var value = Xattrs.Get(sourceDirectory, sourceName, attribute);
            if (value is not null && !Xattrs.TrySet(destinationDirectory, destinationName, attribute, value, out var errno) &&
                !(errno is LibC.Eperm or LibC.Eopnotsupp && !attribute.StartsWith("user.", StringComparison.Ordinal) && !preserveOwnership))
            {
                throw Fs.Error("setxattr", destinationName + " " + attribute, errno);
            }
        }

        Fs.SetTimes(destinationDirectory, destinationName, stat.ModifySeconds, stat.ModifyNanoseconds);
    }
}
