namespace Mauve.Storage.Tests;

public sealed class StorageTestEnvironmentTests
{
    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-001")]
    [InlineData("         0          0 4294967295\n", true)]
    [InlineData("0 1000 1\n1 100000 65536\n", false)]
    [InlineData("0 0 65536\n", false)]
    [InlineData("0 0 4294967295\n1 100000 1\n", false)]
    public void Only_the_full_initial_namespace_mapping_uses_root_storage_metadata(string uidMap, bool expected) =>
        Assert.Equal(expected, StorageTestEnvironment.HasInitialUserNamespaceMapping(uidMap));
}
