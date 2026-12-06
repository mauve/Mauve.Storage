using System.Buffers;
using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Mauve.Storage.Interop;
using Microsoft.Win32.SafeHandles;

namespace Mauve.Storage.Trees;

/// <summary>Descriptor-relative primitives for inspecting a single filesystem tree.</summary>
internal static unsafe class ContainedTreeReader
{
    private const int MaximumFileBytes = 16 * 1024 * 1024;
    private const int MaximumDirectoryEntries = 100_000;
    private const long MaximumStreamedFileBytes = 32L * 1024 * 1024 * 1024;
    private const long ProcFileSystemMagic = 0x9fa0;
    private const ulong Resolution = LibC.ResolveInRoot | LibC.ResolveNoMagicLinks | LibC.ResolveNoXdev;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static (FsStat Metadata, string? LinkTarget)? Stat(Fd root, string path)
    {
        ValidatePath(path);
        using var entry = Open(root, path, followFinalLink: false);
        if (entry is null)
        {
            return null;
        }

        var metadata = VerifiedStat(entry).Metadata;
        return (metadata, metadata.IsSymlink ? ReadLink(entry) : null);
    }

    public static (FsStat Metadata, string? LinkTarget)? StatNoLinks(Fd root, string path)
    {
        ValidatePath(path);
        using var entry = OpenNoLinks(root, path);
        if (entry is null)
        {
            return null;
        }

        var metadata = VerifiedStat(entry).Metadata;
        return (metadata, metadata.IsSymlink ? ReadLink(entry) : null);
    }

    public static byte[] ReadFile(Fd root, string path, int maximumBytes, Action? onPinned = null)
    {
        ValidatePath(path);
        if (maximumBytes is < 0 or > MaximumFileBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested read limit is invalid");
        }

        using var entry = Open(root, path, followFinalLink: true) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested tree entry is missing");
        var before = VerifiedStat(entry);
        if (!before.Metadata.IsRegular)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested tree entry is not a regular file");
        }

        if (before.Metadata.Size > maximumBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested file exceeds the read limit");
        }

        using var readable = OpenPinnedContent(entry, LibC.ONonBlock, before);
        onPinned?.Invoke();
        var result = new byte[(int)before.Metadata.Size];
        fixed (byte* buffer = result)
        {
            var offset = 0;
            while (offset < result.Length)
            {
                var count = LibC.Read(readable.Value, buffer + offset, (nuint)(result.Length - offset));
                if (count < 0)
                {
                    if (Marshal.GetLastPInvokeError() == LibC.Eintr)
                    {
                        continue;
                    }

                    throw Fs.LastError("read pinned file", string.Empty);
                }

                if (count == 0)
                {
                    throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file changed while reading");
                }

                offset += (int)count;
            }
        }

        byte extra;
        nint trailing;
        do
        {
            trailing = LibC.Read(readable.Value, &extra, 1);
        }
        while (trailing < 0 && Marshal.GetLastPInvokeError() == LibC.Eintr);

        if (trailing < 0)
        {
            throw Fs.LastError("read pinned file", string.Empty);
        }

        var after = VerifiedStat(readable);
        var pinned = VerifiedStat(entry);
        if (trailing != 0 || !SameIdentity(before, after) || !SameIdentity(before, pinned) ||
            !SameMetadata(before.Metadata, after.Metadata) || !SameMetadata(before.Metadata, pinned.Metadata))
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file changed while reading");
        }

        return result;
    }

    public static long CopyFileNoLinks(
        Fd root, string path, Stream destination, long maximumBytes, CancellationToken cancellationToken,
        Action? onPinned = null, string descriptorDirectory = "/proc/self/fd", FsStat? expected = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ValidatePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes is < 0 or > MaximumStreamedFileBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested copy limit is invalid");
        }

        if (!destination.CanWrite)
        {
            throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        }

        using var entry = OpenNoLinks(root, path) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested tree entry is missing");
        var before = VerifiedStat(entry);
        if (expected is { } selected && !SameMetadata(selected, before.Metadata))
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the selected snapshot entry changed before copying");
        }

        if (!before.Metadata.IsRegular)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested tree entry is not a regular file");
        }

        if (before.Metadata.Size > maximumBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested file exceeds the copy limit");
        }

        using var readable = OpenPinnedNoLinksContent(entry, 0, before, descriptorDirectory);
        onPinned?.Invoke();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = before.Metadata.Size;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nint count;
                fixed (byte* pointer = buffer)
                {
                    count = LibC.Read(readable.Value, pointer, (nuint)Math.Min(remaining, 64 * 1024));
                }

                if (count < 0)
                {
                    if (Marshal.GetLastPInvokeError() == LibC.Eintr)
                    {
                        continue;
                    }

                    throw Fs.LastError("read pinned file", string.Empty);
                }

                if (count == 0)
                {
                    throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file changed while copying");
                }

                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, (int)count);
                remaining -= count;
            }

            nint trailing;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                fixed (byte* pointer = buffer)
                {
                    trailing = LibC.Read(readable.Value, pointer, 1);
                }
            }
            while (trailing < 0 && Marshal.GetLastPInvokeError() == LibC.Eintr);

            if (trailing < 0)
            {
                throw Fs.LastError("read pinned file", string.Empty);
            }

            var after = VerifiedStat(readable);
            var pinned = VerifiedStat(entry);
            if (trailing != 0 || !SameIdentity(before, after) || !SameIdentity(before, pinned) ||
                !SameMetadata(before.Metadata, after.Metadata) || !SameMetadata(before.Metadata, pinned.Metadata))
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file changed while copying");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return before.Metadata.Size;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static void ConsumeFileNoLinks(
        Fd root, string path, long maximumBytes, Action<Stream, long> consume, CancellationToken cancellationToken,
        FsStat? expected = null)
    {
        ArgumentNullException.ThrowIfNull(consume);
        ValidatePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes is < 0 or > MaximumStreamedFileBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested read limit is invalid");
        }

        using var entry = OpenNoLinks(root, path) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested tree entry is missing");
        var before = VerifiedStat(entry);
        if (expected is { } selected && !SameMetadata(selected, before.Metadata))
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the selected snapshot entry changed before reading");
        }

        if (!before.Metadata.IsRegular)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested tree entry is not a regular file");
        }

        if (before.Metadata.Size > maximumBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested file exceeds the read limit");
        }

        using var readable = OpenPinnedNoLinksContent(entry, 0, before, "/proc/self/fd");
        using var bounded = new ConsumedReadStream(readable, before.Metadata.Size, cancellationToken);
        consume(bounded, before.Metadata.Size);
        cancellationToken.ThrowIfCancellationRequested();
        Span<byte> extra = stackalloc byte[1];
        if (bounded.Position != before.Metadata.Size || ReadPinned(readable, extra, cancellationToken) != 0)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file was not consumed exactly");
        }

        var after = VerifiedStat(readable);
        var pinned = VerifiedStat(entry);
        if (!SameIdentity(before, after) || !SameIdentity(before, pinned) ||
            !SameMetadata(before.Metadata, after.Metadata) || !SameMetadata(before.Metadata, pinned.Metadata))
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file changed while reading");
        }
    }

    private static int ReadPinned(Fd source, Span<byte> buffer, CancellationToken cancellationToken)
    {
        nint count;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            fixed (byte* pointer = buffer)
            {
                count = LibC.Read(source.Value, pointer, (nuint)buffer.Length);
            }
        }
        while (count < 0 && Marshal.GetLastPInvokeError() == LibC.Eintr);

        return count < 0 ? throw Fs.LastError("read pinned file", string.Empty) : (int)count;
    }

    private sealed class ConsumedReadStream(Fd source, long length, CancellationToken cancellationToken) : Stream
    {
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty || _position == length)
            {
                return 0;
            }

            var count = ReadPinned(source,
                buffer[..(int)Math.Min(Math.Min(buffer.Length, 64 * 1024), length - _position)], cancellationToken);
            if (count == 0)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "the pinned file ended while reading");
            }

            _position += count;
            cancellationToken.ThrowIfCancellationRequested();
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }

    public static IReadOnlyList<string> List(Fd root, string path, int maximumEntries, Action? onPinned = null) =>
        ListCore(root, path, maximumEntries, false, onPinned, "/proc/self/fd");

    public static IReadOnlyList<string> ListNoLinks(
        Fd root, string path, int maximumEntries, Action? onPinned = null,
        string descriptorDirectory = "/proc/self/fd") =>
        ListCore(root, path, maximumEntries, true, onPinned, descriptorDirectory);

    private static ReadOnlyCollection<string> ListCore(
        Fd root, string path, int maximumEntries, bool noLinks, Action? onPinned, string descriptorDirectory)
    {
        ValidatePath(path);
        if (maximumEntries is < 0 or > MaximumDirectoryEntries)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested directory entry limit is invalid");
        }

        using var entry = (noLinks ? OpenNoLinks(root, path) : Open(root, path, followFinalLink: true)) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested tree entry is missing");
        var before = VerifiedStat(entry);
        if (!before.Metadata.IsDirectory)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested tree entry is not a directory");
        }

        using var readable = noLinks
            ? OpenPinnedNoLinksContent(entry, LibC.ODirectory, before, descriptorDirectory)
            : OpenPinnedContent(entry, LibC.ODirectory, before);
        onPinned?.Invoke();
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new byte[32768];
        fixed (byte* pointer = buffer)
        {
            while (true)
            {
                var count = LibC.GetDents64(readable.Value, pointer, buffer.Length);
                if (count < 0)
                {
                    if (Marshal.GetLastPInvokeError() == LibC.Eintr)
                    {
                        continue;
                    }

                    throw Fs.LastError("list pinned directory", string.Empty);
                }

                if (count == 0)
                {
                    break;
                }

                if (count > buffer.Length)
                {
                    throw new StorageException(StorageErrorCodes.IoFailed, "directory data could not be verified");
                }

                for (var offset = 0; offset < count;)
                {
                    var remaining = buffer.AsSpan(offset, (int)count - offset);
                    if (remaining.Length < 20)
                    {
                        throw new StorageException(StorageErrorCodes.IoFailed, "a directory entry could not be verified");
                    }

                    var length = BinaryPrimitives.ReadUInt16LittleEndian(remaining[16..]);
                    if (length < 20 || length > remaining.Length)
                    {
                        throw new StorageException(StorageErrorCodes.IoFailed, "a directory entry could not be verified");
                    }

                    var nameBytes = remaining[19..length];
                    var end = nameBytes.IndexOf((byte)0);
                    if (end <= 0)
                    {
                        throw new StorageException(StorageErrorCodes.IoFailed, "a directory entry could not be verified");
                    }

                    nameBytes = nameBytes[..end];
                    if (!nameBytes.SequenceEqual("."u8) && !nameBytes.SequenceEqual(".."u8))
                    {
                        AddName(names, seen, nameBytes, maximumEntries);
                    }

                    offset += length;
                }
            }
        }

        var after = VerifiedStat(readable);
        var pinned = VerifiedStat(entry);
        if (!SameIdentity(before, after) || !SameIdentity(before, pinned) ||
            !SameMetadata(before.Metadata, after.Metadata) || !SameMetadata(before.Metadata, pinned.Metadata))
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the pinned directory changed while listing");
        }

        names.Sort(StringComparer.Ordinal);
        return names.AsReadOnly();
    }

    public static bool IsOpaque(Fd root, string path, string attribute, bool noLinks = false)
    {
        ValidatePath(path);
        using var entry = (noLinks ? OpenNoLinks(root, path) : Open(root, path, followFinalLink: false)) ??
            throw new StorageException(StorageErrorCodes.IoFailed, "the directory disappeared while reading its attributes");
        var before = VerifiedStat(entry);
        if (!before.Metadata.IsDirectory)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the directory changed while reading its attributes");
        }

        using var readable = noLinks
            ? OpenPinnedNoLinksContent(entry, LibC.ODirectory, before, "/proc/self/fd")
            : OpenPinnedContent(entry, LibC.ODirectory, before);
        var value = Xattrs.Get(readable, string.Empty, attribute);
        var after = VerifiedStat(readable);
        var pinned = VerifiedStat(entry);
        if (!SameIdentity(before, after) || !SameIdentity(before, pinned) ||
            !SameMetadata(before.Metadata, after.Metadata) || !SameMetadata(before.Metadata, pinned.Metadata))
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the directory changed while reading its attributes");
        }

        if (value is null)
        {
            return false;
        }

        if (value is [(byte)'y'])
        {
            return true;
        }

        throw new StorageException(StorageErrorCodes.LayerRejected, "the overlay opaque attribute is unsupported");
    }

    private static void AddName(List<string> names, HashSet<string> seen, ReadOnlySpan<byte> bytes, int maximumEntries)
    {
        if (names.Count == maximumEntries)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the directory exceeds the entry limit");
        }

        string name;
        try
        {
            name = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "a directory entry is not valid UTF-8", innerException: exception);
        }

        if (bytes.Length > 255 || name.Any(character => char.IsControl(character) || character == '\\') || !seen.Add(name))
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "a directory entry is invalid or duplicated");
        }

        names.Add(name);
    }

    private static Fd OpenPinnedContent(
        Fd entry, int flags, (FsStat Metadata, uint FileSystemMajor, uint FileSystemMinor) before)
    {
        var descriptor = LibC.OpenAt(
            LibC.AtFdCwd, Fs.ProcPath(entry, string.Empty), LibC.OReadOnly | LibC.OCloexec | flags, 0);
        if (descriptor < 0)
        {
            throw Fs.LastError("open pinned entry", string.Empty);
        }

        var readable = new Fd(descriptor);
        try
        {
            var opened = VerifiedStat(readable);
            if (!SameIdentity(before, opened) || !SameMetadata(before.Metadata, opened.Metadata))
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "the pinned entry identity changed");
            }

            return readable;
        }
        catch
        {
            readable.Dispose();
            throw;
        }
    }

    private static Fd OpenPinnedNoLinksContent(
        Fd entry, int flags, (FsStat Metadata, uint FileSystemMajor, uint FileSystemMinor) before,
        string descriptorDirectory)
    {
        var directory = LibC.OpenAt(LibC.AtFdCwd, descriptorDirectory,
            LibC.OReadOnly | LibC.ODirectory | LibC.ONoFollow | LibC.OCloexec, 0);
        if (directory < 0)
        {
            throw Fs.LastError("open descriptor directory", string.Empty);
        }

        using var descriptors = new Fd(directory);
        if (Fs.StatFs(descriptors).Type != ProcFileSystemMagic)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the descriptor directory is not procfs");
        }

        var descriptor = LibC.OpenAt(descriptors.Value, entry.Value.ToString(CultureInfo.InvariantCulture),
            LibC.OReadOnly | LibC.ONonBlock | LibC.ONoControllingTerminal | LibC.OCloexec | flags, 0);
        if (descriptor < 0)
        {
            throw Fs.LastError("open pinned entry", string.Empty);
        }

        Fd? readable = new(descriptor);
        try
        {
            var opened = VerifiedStat(readable);
            if (!SameIdentity(before, opened) || !SameMetadata(before.Metadata, opened.Metadata))
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "the pinned entry identity changed");
            }

            var result = readable;
            readable = null;
            return result;
        }
        finally
        {
            readable?.Dispose();
        }
    }

    internal static Fd OpenPinnedEntryNoLinks(Fd root, string path, bool directory)
    {
        ValidatePath(path);
        var entry = OpenNoLinks(root, path) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested tree entry is missing");
        try
        {
            var metadata = VerifiedStat(entry).Metadata;
            if (directory ? !metadata.IsDirectory : !metadata.IsRegular)
            {
                throw new StorageException(StorageErrorCodes.LayerRejected, "the requested tree entry has the wrong type");
            }

            var result = entry;
            entry = null;
            return result;
        }
        finally
        {
            entry?.Dispose();
        }
    }

    internal static bool MatchesPinnedEntry(Fd entry, SafeFileHandle pinned)
    {
        var acquired = false;
        try
        {
            pinned.DangerousAddRef(ref acquired);
            var expected = VerifiedStat(entry.Value);
            var actual = VerifiedStat(pinned.DangerousGetHandle().ToInt32());
            return SameIdentity(expected, actual) && SameMetadata(expected.Metadata, actual.Metadata);
        }
        finally
        {
            if (acquired)
            {
                pinned.DangerousRelease();
            }
        }
    }

    private static Fd? OpenNoLinks(Fd root, string path)
    {
        var descriptor = LibC.OpenAt2(root.Value, path.Length == 0 ? "." : path,
            (ulong)(LibC.OPath | LibC.ONoFollow | LibC.OCloexec), 0,
            Resolution | LibC.ResolveNoSymlinks);
        if (descriptor >= 0)
        {
            return new Fd(descriptor);
        }

        var error = Marshal.GetLastPInvokeError();
        return error switch
        {
            LibC.Enoent or LibC.Enotdir => null,
            LibC.Eloop or LibC.Exdev => throw new StorageException(
                StorageErrorCodes.LayerRejected, "the tree path contains a link or mount crossing"),
            _ => throw Fs.Error("open contained tree entry", string.Empty, error),
        };
    }

    private static Fd? Open(Fd root, string path, bool followFinalLink)
    {
        var flags = LibC.OPath | LibC.OCloexec | (followFinalLink ? 0 : LibC.ONoFollow);
        var descriptor = LibC.OpenAt2(root.Value, path.Length == 0 ? "." : path, (ulong)flags, 0, Resolution);
        if (descriptor >= 0)
        {
            return new Fd(descriptor);
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno is LibC.Enoent or LibC.Enotdir ? null : throw Fs.Error("open contained tree entry", string.Empty, errno);
    }

    public static void ValidatePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            if (StrictUtf8.GetByteCount(path) > 4095 || path.Any(character => char.IsControl(character) || character == '\\'))
            {
                throw new StorageException(StorageErrorCodes.LayerRejected, "the tree path is invalid");
            }

            _ = TreePaths.Split(path);
        }
        catch (EncoderFallbackException exception)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the tree path is not valid UTF-8", innerException: exception);
        }
    }

    private static string ReadLink(Fd entry)
    {
        var buffer = new byte[4097];
        fixed (byte* pointer = buffer)
        {
            var length = LibC.ReadlinkAt(entry.Value, string.Empty, pointer, (nuint)buffer.Length);
            if (length < 0)
            {
                throw Fs.LastError("read pinned symlink", string.Empty);
            }

            if (length >= buffer.Length)
            {
                throw new StorageException(StorageErrorCodes.LimitExceeded, "the symlink target exceeds the read limit");
            }

            try
            {
                return StrictUtf8.GetString(buffer, 0, (int)length);
            }
            catch (DecoderFallbackException exception)
            {
                throw new StorageException(StorageErrorCodes.LayerRejected, "the symlink target is not valid UTF-8", innerException: exception);
            }
        }
    }

    private static (FsStat Metadata, uint FileSystemMajor, uint FileSystemMinor) VerifiedStat(Fd descriptor) =>
        VerifiedStat(descriptor.Value);

    private static (FsStat Metadata, uint FileSystemMajor, uint FileSystemMinor) VerifiedStat(int descriptor)
    {
        if (LibC.StatxAt(descriptor, string.Empty, LibC.AtEmptyPath, out var raw) != 0)
        {
            throw Fs.LastError("stat pinned file", string.Empty);
        }

        if ((raw.Mask & LibC.StatxBasicStats) != LibC.StatxBasicStats || raw.Size > long.MaxValue)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "the pinned entry metadata could not be verified");
        }

        return (new FsStat(
            raw.Mask, raw.Mode, raw.UserId, raw.GroupId, (long)raw.Size, raw.Inode, raw.LinkCount,
            raw.ModifyTime.Seconds, raw.ModifyTime.Nanoseconds, raw.AccessTime.Seconds, raw.AccessTime.Nanoseconds,
            raw.DeviceMajor, raw.DeviceMinor, raw.FileSystemMajor, raw.FileSystemMinor,
            raw.Blocks, raw.ChangeTime.Seconds, raw.ChangeTime.Nanoseconds),
            raw.FileSystemMajor, raw.FileSystemMinor);
    }

    private static bool SameIdentity(
        (FsStat Metadata, uint FileSystemMajor, uint FileSystemMinor) left,
        (FsStat Metadata, uint FileSystemMajor, uint FileSystemMinor) right) =>
        left.FileSystemMajor == right.FileSystemMajor && left.FileSystemMinor == right.FileSystemMinor &&
        left.Metadata.Inode == right.Metadata.Inode;

    private static bool SameMetadata(FsStat left, FsStat right) =>
        left.Mode == right.Mode && left.UserId == right.UserId && left.GroupId == right.GroupId &&
        left.Size == right.Size && left.Inode == right.Inode && left.LinkCount == right.LinkCount &&
        left.ModifySeconds == right.ModifySeconds && left.ModifyNanoseconds == right.ModifyNanoseconds &&
        left.ChangeSeconds == right.ChangeSeconds && left.ChangeNanoseconds == right.ChangeNanoseconds;
}
