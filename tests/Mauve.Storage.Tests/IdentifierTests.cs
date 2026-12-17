using System.Security.Cryptography;
using System.Text;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

[TestClass]
public sealed class IdentifierTests
{
    private const string EmptySha256 = "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public void Digest_parses_formats_and_computes_sha256()
    {
        var digest = Digest.Parse(EmptySha256);

        Assert.AreEqual(DigestAlgorithm.Sha256, digest.Algorithm);
        Assert.AreEqual(EmptySha256, digest.ToString());
        Assert.AreEqual(digest, Digest.Compute([]));
        Assert.AreEqual(EmptySha256, $"{digest}");
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    [DataRow("")]
    [DataRow("sha256:")]
    [DataRow("sha256:E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855")]
    [DataRow("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b85")]
    [DataRow("md5:d41d8cd98f00b204e9800998ecf8427e")]
    [DataRow("sha256:../../../../etc/passwd000000000000000000000000000000000000000")]
    public void Digest_rejects_malformed_values(string value) =>
        Assert.IsFalse(Digest.TryParse(value, out _));

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public void Digest_supports_sha512()
    {
        var content = "mauve"u8.ToArray();
        var digest = Digest.Compute(content, DigestAlgorithm.Sha512);

        Assert.AreEqual("sha512:" + Convert.ToHexStringLower(SHA512.HashData(content)), digest.ToString());
        Assert.AreEqual(digest, Digest.Parse(digest.ToString()));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    [DataRow("a")]
    [DataRow("fleet/generation/42")]
    [DataRow("oci/chain/sha256:abc")]
    [DataRow("A-z_0.9:@+=")]
    public void Snapshot_keys_accept_the_documented_grammar(string value) =>
        Assert.IsTrue(SnapshotKey.TryCreate(value, out _));

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    [DataRow("")]
    [DataRow("/abs")]
    [DataRow("trailing/")]
    [DataRow("a//b")]
    [DataRow("a/../b")]
    [DataRow("a/./b")]
    [DataRow("..")]
    [DataRow("space here")]
    [DataRow("nul\0")]
    public void Snapshot_keys_reject_paths_and_unsafe_characters(string value) =>
        Assert.IsFalse(SnapshotKey.TryCreate(value, out _));

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    public void Snapshot_keys_are_bounded() =>
        Assert.IsFalse(SnapshotKey.TryCreate(new string('a', 201), out _));

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-012 Compression and diff ID verification")]
    public void Chain_ids_follow_the_oci_image_spec()
    {
        var first = new DiffId(Digest.Compute("one"u8));
        var second = new DiffId(Digest.Compute("two"u8));

        var chain = ChainId.Compute([first, second]);

        Assert.AreEqual(first.Digest, chain[0].Digest);
        var expected = Digest.Compute(Encoding.ASCII.GetBytes(first + " " + second));
        Assert.AreEqual(expected, chain[1].Digest);
        Assert.AreEqual(chain[1], ChainId.Next(chain[0], second));
        Assert.IsTrue(ChainId.TryFromSnapshotKey(chain[1].SnapshotKey, out var parsed));
        Assert.AreEqual(chain[1], parsed);
        Assert.IsFalse(ChainId.TryFromSnapshotKey(SnapshotKey.Create("fleet/generation/1"), out _));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-012 Compression and diff ID verification")]
    [DataRow(OciMediaTypes.Layer, OciCompression.Uncompressed)]
    [DataRow(OciMediaTypes.LayerGzip, OciCompression.Gzip)]
    [DataRow(OciMediaTypes.LayerZstd, OciCompression.Zstd)]
    [DataRow(OciMediaTypes.DockerLayerGzip, OciCompression.Gzip)]
    [DataRow(OciMediaTypes.NondistributableLayerZstd, OciCompression.Zstd)]
    public void Media_types_map_to_compression(string mediaType, OciCompression expected)
    {
        Assert.IsTrue(OciMediaTypes.TryGetCompression(mediaType, out var compression));
        Assert.AreEqual(expected, compression);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-012 Compression and diff ID verification")]
    public void Unknown_media_types_are_not_mapped() =>
        Assert.IsFalse(OciMediaTypes.TryGetCompression("application/vnd.oci.image.layer.v1.tar+lz4", out _));
}
