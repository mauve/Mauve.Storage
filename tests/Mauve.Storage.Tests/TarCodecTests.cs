using System.Security.Cryptography;
using System.Text;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

[TestClass]
public sealed class TarCodecTests
{
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-010 Policy-driven OCI layer unpacking")]
    public async Task Round_trips_long_names_large_ids_and_binary_extended_attributes()
    {
        var longName = string.Join('/', Enumerable.Repeat("directory-name-segment", 12)) + "/file";
        var binary = new byte[] { 0x01, 0x00, 0x00, 0x02, 0xFF, 0xFE, 0x80, 0x00 };
        var header = new TarHeader
        {
            Name = longName,
            Kind = TarEntryKind.RegularFile,
            Mode = 0xDED,
            UserId = 3_000_000_000,
            GroupId = 7,
            Size = 3,
            ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_500),
        };
        header.ExtendedAttributes.Add(new("security.capability", binary));
        header.ExtendedAttributes.Add(new("user.text", "value"u8.ToArray()));

        var archive = await WriteAsync((header, "abc"u8.ToArray()), (new TarHeader { Name = "l", LinkName = longName, Kind = TarEntryKind.Symlink, Mode = 0x1FF }, null)).ConfigureAwait(false);
        var entries = await ReadAllAsync(archive).ConfigureAwait(false);

        Assert.HasCount(2, entries);
        var (parsed, content) = entries[0];
        Assert.AreEqual(longName, parsed.Name);
        Assert.AreEqual(TarEntryKind.RegularFile, parsed.Kind);
        Assert.AreEqual(0xDEDu, parsed.Mode);
        Assert.AreEqual(3_000_000_000u, parsed.UserId);
        Assert.AreEqual(7u, parsed.GroupId);
        Assert.AreEqual(header.ModifiedTime, parsed.ModifiedTime);
        Assert.AreSequenceEqual("abc"u8.ToArray(), content);
        Assert.AreSequenceEqual(binary, parsed.ExtendedAttributes.Single(pair => pair.Key == "security.capability").Value);
        Assert.AreSequenceEqual("value"u8.ToArray(), parsed.ExtendedAttributes.Single(pair => pair.Key == "user.text").Value);
        Assert.AreEqual(longName, entries[1].Header.LinkName);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-013 Commit and diff export")]
    public async Task Output_is_deterministic()
    {
        var header = new TarHeader { Name = "a", Kind = TarEntryKind.RegularFile, Mode = 0x1A4, Size = 1 };

        var first = await WriteAsync((header, "x"u8.ToArray())).ConfigureAwait(false);
        var second = await WriteAsync((header, "x"u8.ToArray())).ConfigureAwait(false);

        Assert.AreSequenceEqual(first, second);
        Assert.AreEqual(0, first.Length % 512);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-010 Policy-driven OCI layer unpacking")]
    public async Task Rejects_a_corrupted_header_checksum()
    {
        var archive = await WriteAsync((new TarHeader { Name = "a", Kind = TarEntryKind.Directory, Mode = 0x1ED }, null)).ConfigureAwait(false);
        archive[0] ^= 0x20;

        _ = await Assert.ThrowsAsync<Exception>(async () => await ReadAllAsync(archive).ConfigureAwait(false)).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-010 Policy-driven OCI layer unpacking")]
    public async Task Rejects_archives_truncated_inside_content()
    {
        var archive = await WriteAsync((new TarHeader { Name = "a", Kind = TarEntryKind.RegularFile, Mode = 0x1A4, Size = 2048 }, new byte[2048])).ConfigureAwait(false);

        _ = await Assert.ThrowsAsync<Exception>(async () => await ReadAllAsync(archive[..1024]).ConfigureAwait(false)).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-010 Policy-driven OCI layer unpacking")]
    public async Task Reads_archives_written_by_the_base_class_library()
    {
        using var output = new MemoryStream();
        var writer = new System.Formats.Tar.TarWriter(output, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, new string('n', 150))
            {
                DataStream = new MemoryStream("content"u8.ToArray()),
            };
            await writer.WriteEntryAsync(entry, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var entries = await ReadAllAsync(output.ToArray()).ConfigureAwait(false);

        Assert.AreEqual(new string('n', 150), Assert.ContainsSingle(entries).Header.Name);
        Assert.AreSequenceEqual("content"u8.ToArray(), entries[0].Content);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-012 Compression and diff ID verification")]
    [DataRow(1)]
    [DataRow(4_000_000)]
    public async Task Zstd_round_trips(int length)
    {
        var content = new byte[length];
        RandomNumberGenerator.Fill(content.AsSpan(0, length / 2));

        var compressed = await LayerBuilder.CompressAsync(content, OciCompression.Zstd).ConfigureAwait(false);
        var decompressor = new ZstdDecompressionStream(new MemoryStream(compressed));
        await using var decompressorScope = decompressor.ConfigureAwait(false);
        using var output = new MemoryStream();
        await decompressor.CopyToAsync(output, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreSequenceEqual(content, output.ToArray());
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-012 Compression and diff ID verification")]
    public async Task Zstd_rejects_truncated_frames()
    {
        var compressed = await LayerBuilder.CompressAsync(Encoding.ASCII.GetBytes(new string('z', 100_000)), OciCompression.Zstd).ConfigureAwait(false);
        var decompressor = new ZstdDecompressionStream(new MemoryStream(compressed[..^4]));
        await using var decompressorScope = decompressor.ConfigureAwait(false);

        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () => await decompressor.CopyToAsync(Stream.Null, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.DecompressionFailed, error.Code);
    }

    // Single raw block "a"; the window descriptor byte encodes windowLog = 10 + (descriptor >> 3).
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-012 Compression and diff ID verification")]
    [DataRow((byte)0x88, true)]
    [DataRow((byte)0x90, false)]
    public async Task Zstd_frames_declaring_a_window_above_the_limit_are_rejected(byte windowDescriptor, bool accepted)
    {
        byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0x00, windowDescriptor, 0x09, 0x00, 0x00, (byte)'a'];
        var decompressor = new ZstdDecompressionStream(new MemoryStream(frame));
        await using var decompressorScope = decompressor.ConfigureAwait(false);
        using var output = new MemoryStream();

        if (accepted)
        {
            await decompressor.CopyToAsync(output, TestContext.CancellationToken).ConfigureAwait(false);
            Assert.AreSequenceEqual("a"u8.ToArray(), output.ToArray());
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<StorageException>(async () => await decompressor.CopyToAsync(output, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(StorageErrorCodes.DecompressionFailed, error.Code);
        }
    }

    private static async Task<byte[]> WriteAsync(params (TarHeader Header, byte[]? Content)[] entries)
    {
        using var output = new MemoryStream();
        var writer = new TarStreamWriter(output);
        foreach (var (header, content) in entries)
        {
            await writer.WriteAsync(header, content is null ? null : new MemoryStream(content), CancellationToken.None).ConfigureAwait(false);
        }

        await writer.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        return output.ToArray();
    }

    private static async Task<List<(TarHeader Header, byte[] Content)>> ReadAllAsync(byte[] archive)
    {
        var reader = new TarStreamReader(new MemoryStream(archive), 4096);
        var entries = new List<(TarHeader, byte[])>();
        while (await reader.NextAsync(CancellationToken.None).ConfigureAwait(false) is { } header)
        {
            using var content = new MemoryStream();
            var entry = new TarEntryStream(reader);
            await using (entry.ConfigureAwait(false))
            {
                await entry.CopyToAsync(content).ConfigureAwait(false);
            }
            entries.Add((header, content.ToArray()));
        }

        return entries;
    }

    public TestContext TestContext { get; set; } = null!;
}
