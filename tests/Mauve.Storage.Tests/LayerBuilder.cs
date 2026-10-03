using System.IO.Compression;
using System.Text;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>Builds OCI layer tarballs in memory with the production tar writer.</summary>
internal sealed class LayerBuilder
{
    private readonly List<(TarHeader Header, byte[]? Content)> _entries = [];

    public LayerBuilder Directory(string name, uint mode = 0x1ED)
    {
        _entries.Add((new TarHeader { Name = name, Kind = TarEntryKind.Directory, Mode = mode }, null));
        return this;
    }

    public LayerBuilder File(string name, string content, uint mode = 0x1A4, uint userId = 0, params (string Name, byte[] Value)[] attributes)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var header = new TarHeader { Name = name, Kind = TarEntryKind.RegularFile, Mode = mode, Size = bytes.Length, UserId = userId, GroupId = userId };
        foreach (var (attribute, value) in attributes)
        {
            header.ExtendedAttributes.Add(new(attribute, value));
        }

        _entries.Add((header, bytes));
        return this;
    }

    public LayerBuilder Symlink(string name, string target)
    {
        _entries.Add((new TarHeader { Name = name, LinkName = target, Kind = TarEntryKind.Symlink, Mode = 0x1FF }, null));
        return this;
    }

    public LayerBuilder HardLink(string name, string target)
    {
        _entries.Add((new TarHeader { Name = name, LinkName = target, Kind = TarEntryKind.HardLink, Mode = 0x1A4 }, null));
        return this;
    }

    public LayerBuilder Node(string name, TarEntryKind kind, uint major = 0, uint minor = 0)
    {
        _entries.Add((new TarHeader { Name = name, Kind = kind, Mode = 0x1A4, DeviceMajor = major, DeviceMinor = minor }, null));
        return this;
    }

    public LayerBuilder Whiteout(string name) => File(WhiteoutName(name, ".wh."), string.Empty);

    public LayerBuilder Opaque(string directory) => File(directory.TrimEnd('/') + "/.wh..wh..opq", string.Empty);

    public async Task<byte[]> TarAsync()
    {
        using var output = new MemoryStream();
        var writer = new TarStreamWriter(output);
        foreach (var (header, content) in _entries)
        {
            await writer.WriteAsync(header, content is null ? null : new MemoryStream(content), CancellationToken.None).ConfigureAwait(false);
        }

        await writer.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        return output.ToArray();
    }

    public async Task<Layer> BuildAsync(OciCompression compression = OciCompression.Gzip)
    {
        var tar = await TarAsync().ConfigureAwait(false);
        var blob = await CompressAsync(tar, compression).ConfigureAwait(false);
        return new Layer(
            new OciLayerDescriptor(OciMediaTypes.ForCompression(compression), Digest.Compute(blob), blob.Length) { DiffId = new DiffId(Digest.Compute(tar)) },
            blob,
            tar);
    }

    public static async Task<byte[]> CompressAsync(byte[] tar, OciCompression compression)
    {
        using var output = new MemoryStream();
        switch (compression)
        {
            case OciCompression.Uncompressed:
                return tar;
            case OciCompression.Gzip:
                var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
                await using (gzip.ConfigureAwait(false))
                {
                    await gzip.WriteAsync(tar).ConfigureAwait(false);
                }

                return output.ToArray();
            case OciCompression.Zstd:
                var zstd = new ZstdCompressionStream(output, 3, leaveOpen: true);
                await using (zstd.ConfigureAwait(false))
                {
                    await zstd.WriteAsync(tar).ConfigureAwait(false);
                    await zstd.FinishAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return output.ToArray();
            case OciCompression.None:
            default:
                throw new ArgumentOutOfRangeException(nameof(compression));
        }
    }

    private static string WhiteoutName(string path, string prefix)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? prefix + path : string.Concat(path.AsSpan(0, slash + 1), prefix, path.AsSpan(slash + 1));
    }

    internal sealed record Layer(OciLayerDescriptor Descriptor, byte[] Blob, byte[] Tar);
}
