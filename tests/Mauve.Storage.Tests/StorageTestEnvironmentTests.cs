namespace Mauve.Storage.Tests;

[TestClass]
public sealed class StorageTestEnvironmentTests
{
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-001 Separate product root and dependency direction")]
    [DataRow("         0          0 4294967295\n", true)]
    [DataRow("0 1000 1\n1 100000 65536\n", false)]
    [DataRow("0 0 65536\n", false)]
    [DataRow("0 0 4294967295\n1 100000 1\n", false)]
    public void Only_the_full_initial_namespace_mapping_uses_root_storage_metadata(string uidMap, bool expected) =>
        Assert.AreEqual(expected, StorageTestEnvironment.HasInitialUserNamespaceMapping(uidMap));
}
