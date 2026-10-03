using System.Buffers;
using System.Globalization;
using System.Text;

namespace Mauve.Storage.Oci;

/// <summary>The supported tar entry types.</summary>
internal enum TarEntryKind
{
    None = 0,
    RegularFile = 1,
    HardLink = 2,
    Symlink = 3,
    CharacterDevice = 4,
    BlockDevice = 5,
    Directory = 6,
    Fifo = 7,
}

/// <summary>One parsed tar header; <see cref="Name"/> is the raw (unnormalized) archive path.</summary>
internal sealed class TarHeader
{
    public string Name { get; set; } = string.Empty;

    public string LinkName { get; set; } = string.Empty;

    public TarEntryKind Kind { get; set; }

    public uint Mode { get; set; }

    public uint UserId { get; set; }

    public uint GroupId { get; set; }

    public long Size { get; set; }

    public DateTimeOffset ModifiedTime { get; set; } = DateTimeOffset.UnixEpoch;

    public uint DeviceMajor { get; set; }

    public uint DeviceMinor { get; set; }

    public List<KeyValuePair<string, byte[]>> ExtendedAttributes { get; } = [];
}

/// <summary>
/// A bounded streaming reader for POSIX ustar, PAX, and GNU long-name archives. Extended attribute values
/// (<c>SCHILY.xattr.*</c>, <c>LIBARCHIVE.xattr.*</c>) are kept as raw bytes.
/// </summary>
internal sealed class TarStreamReader(Stream source, int maximumPathBytes)
{
    public const int BlockSize = 512;
    private const int MaximumExtendedHeaderBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _block = new byte[BlockSize];
    private int _padding;

    /// <summary>The unread content bytes of the current entry.</summary>
    public long Remaining { get; private set; }

    /// <summary>Returns the next entry, or <see langword="null"/> at the end of the archive.</summary>
    public async ValueTask<TarHeader?> NextAsync(CancellationToken cancellationToken)
    {
        await SkipAsync(Remaining + _padding, cancellationToken).ConfigureAwait(false);
        Remaining = 0;
        _padding = 0;
        Dictionary<string, byte[]>? pax = null;
        string? longName = null;
        string? longLink = null;
        while (true)
        {
            if (!await ReadBlockAsync(cancellationToken).ConfigureAwait(false) || _block.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                if (pax is not null || longName is not null || longLink is not null)
                {
                    throw Invalid("the archive ended after an extended header");
                }

                return null;
            }

            ValidateChecksum();
            var type = (char)_block[156];
            var size = ParseNumber(_block.AsSpan(124, 12), "size");
            switch (type)
            {
                case 'x':
                    pax ??= new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    ParsePax(await ReadExtendedAsync(size, MaximumExtendedHeaderBytes, cancellationToken).ConfigureAwait(false), pax);
                    continue;
                case 'g':
                    _ = await ReadExtendedAsync(size, MaximumExtendedHeaderBytes, cancellationToken).ConfigureAwait(false);
                    continue;
                case 'L':
                    longName = DecodeName(TrimNul(await ReadExtendedAsync(size, maximumPathBytes + 1, cancellationToken).ConfigureAwait(false)));
                    continue;
                case 'K':
                    longLink = DecodeName(TrimNul(await ReadExtendedAsync(size, maximumPathBytes + 1, cancellationToken).ConfigureAwait(false)));
                    continue;
                default:
                    break;
            }

            var header = new TarHeader
            {
                Kind = type switch
                {
                    '0' or '\0' or '7' => TarEntryKind.RegularFile,
                    '1' => TarEntryKind.HardLink,
                    '2' => TarEntryKind.Symlink,
                    '3' => TarEntryKind.CharacterDevice,
                    '4' => TarEntryKind.BlockDevice,
                    '5' => TarEntryKind.Directory,
                    '6' => TarEntryKind.Fifo,
                    _ => throw Invalid($"unsupported tar entry type '{(char.IsAsciiLetterOrDigit(type) ? type.ToString() : ((int)type).ToString(CultureInfo.InvariantCulture))}'"),
                },
                Mode = (uint)(ParseNumber(_block.AsSpan(100, 8), "mode") & 0xFFF),
                UserId = ToId(ParseNumber(_block.AsSpan(108, 8), "uid")),
                GroupId = ToId(ParseNumber(_block.AsSpan(116, 8), "gid")),
                Size = size,
                ModifiedTime = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(ParseNumber(_block.AsSpan(136, 12), "mtime"), -62135596800L, 253402300799L)),
                DeviceMajor = (uint)Math.Min(ParseNumber(_block.AsSpan(329, 8), "devmajor"), uint.MaxValue),
                DeviceMinor = (uint)Math.Min(ParseNumber(_block.AsSpan(337, 8), "devminor"), uint.MaxValue),
                Name = longName ?? HeaderName(),
                LinkName = longLink ?? DecodeName(TrimNul(_block.AsSpan(157, 100))),
            };
            if (pax is not null)
            {
                ApplyPax(header, pax);
            }

            if (header.Kind == TarEntryKind.Directory && header.Name.EndsWith('/'))
            {
                header.Name = header.Name.TrimEnd('/');
            }

            Remaining = header.Size;
            _padding = (int)((BlockSize - (header.Size % BlockSize)) % BlockSize);
            return header;
        }
    }

    /// <summary>Reads content of the current entry.</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (Remaining == 0 || buffer.IsEmpty)
        {
            return 0;
        }

        var read = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, Remaining)], cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            throw Invalid("the archive ended inside an entry");
        }

        Remaining -= read;
        return read;
    }

    /// <summary>Reads and discards everything after the end-of-archive marker.</summary>
    public async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0)
            {
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static long ParseNumber(ReadOnlySpan<byte> field, string name)
    {
        if (field.Length > 0 && (field[0] & 0x80) != 0)
        {
            // GNU base-256: big-endian two's complement with the top bit as a marker.
            if ((field[0] & 0x40) != 0)
            {
                throw Invalid($"negative base-256 {name}");
            }

            long value = field[0] & 0x3F;
            foreach (var b in field[1..])
            {
                if (value > (long.MaxValue >> 8))
                {
                    throw Invalid($"{name} overflows");
                }

                value = (value << 8) | b;
            }

            return value;
        }

        long result = 0;
        var started = false;
        foreach (var b in field)
        {
            if (b is (byte)' ' or 0)
            {
                if (started)
                {
                    break;
                }

                continue;
            }

            if (b is < (byte)'0' or > (byte)'7')
            {
                throw Invalid($"malformed octal {name}");
            }

            started = true;
            if (result > (long.MaxValue >> 3))
            {
                throw Invalid($"{name} overflows");
            }

            result = (result << 3) | (uint)(b - '0');
        }

        return result;
    }

    private static uint ToId(long value) =>
        value is < 0 or > uint.MaxValue ? throw Invalid("user or group ID out of range") : (uint)value;

    private static StorageException Invalid(string reason) =>
        new(StorageErrorCodes.LayerRejected, "invalid tar archive: " + reason);

    private static ReadOnlySpan<byte> TrimNul(ReadOnlySpan<byte> value)
    {
        var end = value.IndexOf((byte)0);
        return end < 0 ? value : value[..end];
    }

    private static void ParsePax(byte[] content, Dictionary<string, byte[]> pax)
    {
        var span = content.AsSpan();
        while (span.Length > 0)
        {
            var space = span.IndexOf((byte)' ');
            if (space <= 0 || !int.TryParse(span[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= space + 2 || length > span.Length || span[length - 1] != (byte)'\n')
            {
                throw Invalid("malformed PAX record");
            }

            var record = span[(space + 1)..(length - 1)];
            var equals = record.IndexOf((byte)'=');
            if (equals <= 0)
            {
                throw Invalid("malformed PAX record");
            }

            var key = DecodeName(record[..equals]);
            if (key.StartsWith("GNU.sparse.", StringComparison.Ordinal))
            {
                throw Invalid("sparse files are not supported");
            }

            pax[key] = record[(equals + 1)..].ToArray();
            span = span[length..];
        }
    }

    private static void ApplyPax(TarHeader header, Dictionary<string, byte[]> pax)
    {
        foreach (var (key, value) in pax)
        {
            switch (key)
            {
                case "path":
                    header.Name = DecodeName(value);
                    break;
                case "linkpath":
                    header.LinkName = DecodeName(value);
                    break;
                case "size":
                    header.Size = ParseDecimal(value, "size");
                    break;
                case "uid":
                    header.UserId = ToId(ParseDecimal(value, "uid"));
                    break;
                case "gid":
                    header.GroupId = ToId(ParseDecimal(value, "gid"));
                    break;
                case "mtime":
                    header.ModifiedTime = ParseTime(value);
                    break;
                default:
                    if (key.StartsWith("SCHILY.xattr.", StringComparison.Ordinal))
                    {
                        header.ExtendedAttributes.Add(new(key["SCHILY.xattr.".Length..], value));
                    }
                    else if (key.StartsWith("LIBARCHIVE.xattr.", StringComparison.Ordinal))
                    {
                        var name = Uri.UnescapeDataString(key["LIBARCHIVE.xattr.".Length..]);
                        if (header.ExtendedAttributes.TrueForAll(existing => existing.Key != name))
                        {
                            header.ExtendedAttributes.Add(new(name, DecodeBase64(value)));
                        }
                    }

                    break;
            }
        }
    }

    private static byte[] DecodeBase64(byte[] value)
    {
        var padded = Encoding.ASCII.GetString(value);
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            throw Invalid("malformed LIBARCHIVE.xattr value");
        }
    }

    private static long ParseDecimal(ReadOnlySpan<byte> value, string name) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : throw Invalid($"malformed PAX {name}");

    private static DateTimeOffset ParseTime(ReadOnlySpan<byte> value)
    {
        var text = Encoding.ASCII.GetString(value);
        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            seconds < -62135596800m || seconds > 253402300799m)
        {
            throw Invalid("malformed PAX mtime");
        }

        var ticks = (long)decimal.Round(seconds * TimeSpan.TicksPerSecond, MidpointRounding.ToZero);
        return DateTimeOffset.UnixEpoch.AddTicks(ticks);
    }

    private static string DecodeName(ReadOnlySpan<byte> value)
    {
        try
        {
            return StrictUtf8.GetString(value);
        }
        catch (DecoderFallbackException)
        {
            throw Invalid("a name is not valid UTF-8");
        }
    }

    private string HeaderName()
    {
        var name = TrimNul(_block.AsSpan(0, 100));
        var isUstar = _block.AsSpan(257, 6).SequenceEqual("ustar\0"u8);
        var prefix = isUstar ? TrimNul(_block.AsSpan(345, 155)) : [];
        return prefix.IsEmpty ? DecodeName(name) : DecodeName(prefix) + "/" + DecodeName(name);
    }

    private void ValidateChecksum()
    {
        var expected = ParseNumber(_block.AsSpan(148, 8), "checksum");
        long unsigned = 0;
        long signed = 0;
        for (var i = 0; i < BlockSize; i++)
        {
            var b = i is >= 148 and < 156 ? (byte)' ' : _block[i];
            unsigned += b;
            signed += (sbyte)b;
        }

        if (expected != unsigned && expected != signed)
        {
            throw Invalid("header checksum mismatch");
        }
    }

    private async ValueTask<byte[]> ReadExtendedAsync(long size, int maximum, CancellationToken cancellationToken)
    {
        if (size < 0 || size > maximum)
        {
            throw Invalid($"extended header of {size} bytes exceeds {maximum}");
        }

        var content = new byte[size];
        await ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
        await SkipAsync((BlockSize - (size % BlockSize)) % BlockSize, cancellationToken).ConfigureAwait(false);
        return content;
    }

    private async ValueTask<bool> ReadBlockAsync(CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < BlockSize)
        {
            var read = await source.ReadAsync(_block.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return total == 0 ? false : throw Invalid("the archive ended inside a header");
            }

            total += read;
        }

        return true;
    }

    private async ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            await source.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw Invalid("the archive ended inside an extended header");
        }
    }

    private async ValueTask SkipAsync(long count, CancellationToken cancellationToken)
    {
        if (count == 0)
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(count, 64 * 1024));
        try
        {
            while (count > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw Invalid("the archive ended inside an entry");
                }

                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>Exposes the content of the current <see cref="TarStreamReader"/> entry as a read-only stream.</summary>
internal sealed class TarEntryStream(TarStreamReader reader) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        reader.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        reader.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Writes deterministic PAX-extended ustar archives: no access or change times, no user or group names,
/// and PAX records only when a value does not fit the ustar header or extended attributes are present.
/// </summary>
internal sealed class TarStreamWriter(Stream destination)
{
    private const long MaximumOctal7 = 0x1FFFFF;
    private const long MaximumOctal11 = 0x1FFFFFFFF;

    private readonly byte[] _block = new byte[TarStreamReader.BlockSize];

    public async ValueTask WriteAsync(TarHeader header, Stream? content, CancellationToken cancellationToken)
    {
        var name = header.Kind == TarEntryKind.Directory ? header.Name + "/" : header.Name;
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var linkBytes = Encoding.UTF8.GetBytes(header.LinkName);
        var pax = new List<KeyValuePair<string, byte[]>>();
        var (prefix, shortName) = SplitName(nameBytes);
        if (shortName is null)
        {
            pax.Add(new("path", nameBytes));
        }

        if (linkBytes.Length > 100)
        {
            pax.Add(new("linkpath", linkBytes));
        }

        if (header.UserId > MaximumOctal7)
        {
            pax.Add(new("uid", Ascii(header.UserId)));
        }

        if (header.GroupId > MaximumOctal7)
        {
            pax.Add(new("gid", Ascii(header.GroupId)));
        }

        if (header.Size > MaximumOctal11)
        {
            pax.Add(new("size", Ascii(header.Size)));
        }

        var ticks = header.ModifiedTime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var fraction);
        if (fraction < 0)
        {
            seconds--;
            fraction += TimeSpan.TicksPerSecond;
        }

        if (fraction != 0 || seconds < 0 || seconds > MaximumOctal11)
        {
            pax.Add(new("mtime", Encoding.ASCII.GetBytes(
                fraction == 0
                    ? seconds.ToString(CultureInfo.InvariantCulture)
                    : string.Create(CultureInfo.InvariantCulture, $"{seconds}.{fraction:D7}").TrimEnd('0'))));
        }

        foreach (var (attribute, value) in header.ExtendedAttributes.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            pax.Add(new("SCHILY.xattr." + attribute, value));
        }

        if (pax.Count > 0)
        {
            var records = EncodePax(pax);
            var paxName = Encoding.UTF8.GetBytes("PaxHeaders/" + Path.GetFileName(header.Name.TrimEnd('/')));
            WriteHeader(paxName.Length <= 100 ? paxName : "PaxHeaders/entry"u8.ToArray(), [], [], 'x', 0, 0, 0, records.Length, 0, 0, 0);
            await destination.WriteAsync(_block, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(records, cancellationToken).ConfigureAwait(false);
            await PadAsync(records.Length, cancellationToken).ConfigureAwait(false);
        }

        var type = header.Kind switch
        {
            TarEntryKind.RegularFile => '0',
            TarEntryKind.HardLink => '1',
            TarEntryKind.Symlink => '2',
            TarEntryKind.CharacterDevice => '3',
            TarEntryKind.BlockDevice => '4',
            TarEntryKind.Directory => '5',
            TarEntryKind.Fifo => '6',
            TarEntryKind.None => throw new ArgumentOutOfRangeException(nameof(header)),
            _ => throw new ArgumentOutOfRangeException(nameof(header)),
        };
        WriteHeader(
            shortName ?? Truncate(nameBytes, 100),
            shortName is null ? [] : prefix,
            linkBytes.Length > 100 ? Truncate(linkBytes, 100) : linkBytes,
            type,
            header.Mode,
            Math.Min(header.UserId, MaximumOctal7),
            Math.Min(header.GroupId, MaximumOctal7),
            Math.Min(header.Size, MaximumOctal11),
            Math.Clamp(seconds, 0, MaximumOctal11),
            header.DeviceMajor,
            header.DeviceMinor);
        await destination.WriteAsync(_block, cancellationToken).ConfigureAwait(false);
        if (header.Kind == TarEntryKind.RegularFile && header.Size > 0)
        {
            ArgumentNullException.ThrowIfNull(content);
            await CopyExactlyAsync(content, header.Size, cancellationToken).ConfigureAwait(false);
            await PadAsync(header.Size, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the end-of-archive marker (two zero blocks).</summary>
    public async ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        Array.Clear(_block);
        await destination.WriteAsync(_block, cancellationToken).ConfigureAwait(false);
        await destination.WriteAsync(_block, cancellationToken).ConfigureAwait(false);
    }

    private static byte[] Ascii(long value) => Encoding.ASCII.GetBytes(value.ToString(CultureInfo.InvariantCulture));

    private static byte[] Truncate(byte[] value, int length) => value.Length <= length ? value : value[..length];

    private static (byte[] Prefix, byte[]? Name) SplitName(byte[] name)
    {
        if (name.Length <= 100)
        {
            return ([], name);
        }

        for (var i = Math.Min(name.Length - 1, 155); i > 0; i--)
        {
            if (name[i] == (byte)'/' && name.Length - i - 1 is > 0 and <= 100)
            {
                return (name[..i], name[(i + 1)..]);
            }
        }

        return ([], null);
    }

    private static byte[] EncodePax(List<KeyValuePair<string, byte[]>> records)
    {
        using var buffer = new MemoryStream();
        foreach (var (key, value) in records)
        {
            var keyBytes = Encoding.UTF8.GetBytes(key);
            var body = keyBytes.Length + value.Length + 3;
            var length = body + 1;
            while (length != body + length.ToString(CultureInfo.InvariantCulture).Length)
            {
                length = body + length.ToString(CultureInfo.InvariantCulture).Length;
            }

            buffer.Write(Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture)));
            buffer.WriteByte((byte)' ');
            buffer.Write(keyBytes);
            buffer.WriteByte((byte)'=');
            buffer.Write(value);
            buffer.WriteByte((byte)'\n');
        }

        return buffer.ToArray();
    }

    private static void WriteOctal(Span<byte> field, long value)
    {
        var digits = field.Length - 1;
        for (var i = digits - 1; i >= 0; i--)
        {
            field[i] = (byte)('0' + (value & 7));
            value >>= 3;
        }

        field[digits] = 0;
    }

    private void WriteHeader(byte[] name, byte[] prefix, byte[] linkName, char type, uint mode, long userId, long groupId, long size, long modified, uint major, uint minor)
    {
        Array.Clear(_block);
        var block = _block.AsSpan();
        name.CopyTo(block[..100]);
        WriteOctal(block.Slice(100, 8), mode & 0xFFF);
        WriteOctal(block.Slice(108, 8), userId);
        WriteOctal(block.Slice(116, 8), groupId);
        WriteOctal(block.Slice(124, 12), size);
        WriteOctal(block.Slice(136, 12), modified);
        block[156] = (byte)type;
        linkName.CopyTo(block.Slice(157, 100));
        "ustar\0"u8.CopyTo(block.Slice(257, 6));
        "00"u8.CopyTo(block.Slice(263, 2));
        if (type is '3' or '4')
        {
            WriteOctal(block.Slice(329, 8), major);
            WriteOctal(block.Slice(337, 8), minor);
        }

        prefix.CopyTo(block.Slice(345, 155));
        block.Slice(148, 8).Fill((byte)' ');
        long checksum = 0;
        foreach (var b in block)
        {
            checksum += b;
        }

        WriteOctal(block.Slice(148, 7), checksum);
        block[155] = (byte)' ';
    }

    private async ValueTask PadAsync(long length, CancellationToken cancellationToken)
    {
        var padding = (int)((TarStreamReader.BlockSize - (length % TarStreamReader.BlockSize)) % TarStreamReader.BlockSize);
        if (padding > 0)
        {
            Array.Clear(_block);
            await destination.WriteAsync(_block.AsMemory(0, padding), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask CopyExactlyAsync(Stream content, long size, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            var remaining = size;
            while (remaining > 0)
            {
                var read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new StorageException(StorageErrorCodes.IoFailed, "a file shrank while it was exported");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
