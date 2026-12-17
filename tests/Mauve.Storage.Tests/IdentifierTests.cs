using System.Security.Cryptography;
using System.Text;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

public sealed class IdentifierTests
{
    private const string EmptySha256 = "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-002")]
    public void Digest_parses_formats_and_computes_sha256()
    {
        var digest = Digest.Parse(EmptySha256);

        Assert.Equal(DigestAlgorithm.Sha256, digest.Algorithm);
        Assert.Equal(EmptySha256, digest.ToString());
        Assert.Equal(digest, Digest.Compute([]));
        Assert.Equal(EmptySha256, $"{digest}");
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-002")]
    [InlineData("")]
    [InlineData("sha256:")]
    [InlineData("sha256:E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855")]
    [InlineData("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b85")]
    [InlineData("md5:d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("sha256:../../../../etc/passwd000000000000000000000000000000000000000")]
    public void Digest_rejects_malformed_values(string value) =>
        Assert.False(Digest.TryParse(value, out _));

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-002")]
    public void Digest_supports_sha512()
    {
        var content = "mauve"u8.ToArray();
        var digest = Digest.Compute(content, DigestAlgorithm.Sha512);

        Assert.Equal("sha512:" + Convert.ToHexStringLower(SHA512.HashData(content)), digest.ToString());
        Assert.Equal(digest, Digest.Parse(digest.ToString()));
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-005")]
    [InlineData("a")]
    [InlineData("fleet/generation/42")]
    [InlineData("oci/chain/sha256:abc")]
    [InlineData("A-z_0.9:@+=")]
    public void Snapshot_keys_accept_the_documented_grammar(string value) =>
        Assert.True(SnapshotKey.TryCreate(value, out _));

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-005")]
    [InlineData("")]
    [InlineData("/abs")]
    [InlineData("trailing/")]
    [InlineData("a//b")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("..")]
    [InlineData("space here")]
    [InlineData("nul\0")]
    public void Snapshot_keys_reject_paths_and_unsafe_characters(string value) =>
        Assert.False(SnapshotKey.TryCreate(value, out _));

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-005")]
    public void Snapshot_keys_are_bounded() =>
        Assert.False(SnapshotKey.TryCreate(new string('a', 201), out _));

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    public void Chain_ids_follow_the_oci_image_spec()
    {
        var first = new DiffId(Digest.Compute("one"u8));
        var second = new DiffId(Digest.Compute("two"u8));

        var chain = ChainId.Compute([first, second]);

        Assert.Equal(first.Digest, chain[0].Digest);
        var expected = Digest.Compute(Encoding.ASCII.GetBytes(first + " " + second));
        Assert.Equal(expected, chain[1].Digest);
        Assert.Equal(chain[1], ChainId.Next(chain[0], second));
        Assert.True(ChainId.TryFromSnapshotKey(chain[1].SnapshotKey, out var parsed));
        Assert.Equal(chain[1], parsed);
        Assert.False(ChainId.TryFromSnapshotKey(SnapshotKey.Create("fleet/generation/1"), out _));
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    [InlineData(OciMediaTypes.Layer, OciCompression.Uncompressed)]
    [InlineData(OciMediaTypes.LayerGzip, OciCompression.Gzip)]
    [InlineData(OciMediaTypes.LayerZstd, OciCompression.Zstd)]
    [InlineData(OciMediaTypes.DockerLayerGzip, OciCompression.Gzip)]
    [InlineData(OciMediaTypes.NondistributableLayerZstd, OciCompression.Zstd)]
    public void Media_types_map_to_compression(string mediaType, OciCompression expected)
    {
        Assert.True(OciMediaTypes.TryGetCompression(mediaType, out var compression));
        Assert.Equal(expected, compression);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    public void Unknown_media_types_are_not_mapped() =>
        Assert.False(OciMediaTypes.TryGetCompression("application/vnd.oci.image.layer.v1.tar+lz4", out _));
}
