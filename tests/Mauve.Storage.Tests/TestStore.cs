using Mauve.Storage.Btrfs;
using Mauve.Storage.Overlay;
using Mauve.Storage.Reflink;

namespace Mauve.Storage.Tests;

/// <summary>A throw-away store under <see cref="StorageTestEnvironment.TestRoot"/> with a lease held for the test.</summary>
internal sealed class TestStore : IAsyncDisposable
{
    private readonly bool _ownsDirectory;

    private TestStore(string directory, StorageStore store, Lease lease, bool ownsDirectory)
    {
        _ownsDirectory = ownsDirectory;
        Directory = directory;
        Store = store;
        Lease = lease;
    }

    public string Directory { get; }

    public StorageStore Store { get; }

    public Lease Lease { get; }

    public static StorageIdentity CurrentIdentity =>
        StorageTestEnvironment.UseRootStorageIdentity ? StorageIdentity.Root
        : StorageTestEnvironment.MappedLane ? StorageIdentity.MappedRootless
        : StorageIdentity.Rootless;

    public static IReadOnlyList<StorageBackendFactory> AllFactories { get; } =
        [BtrfsBackend.Factory, ReflinkBackend.Factory, OverlayBackend.Factory];

    public static string CreateDirectory(string? parent = null)
    {
        var path = Path.Combine(parent ?? StorageTestEnvironment.TestRoot, "mauve-storage-test-" + Guid.NewGuid().ToString("N"));
        _ = System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public static StorageStoreOptions Options(string root, StorageBackendKind backend) => new(root)
    {
        Backend = backend,
        BackendFactories = AllFactories,
        AllowCopyFallback = true,
        Identity = CurrentIdentity,
    };

    public static ValueTask<TestStore> CreateAsync(StorageBackendKind backend = StorageBackendKind.Reflink, Func<StorageStoreOptions, StorageStoreOptions>? configure = null)
    {
        // Skip before creating the owned directory: nothing would dispose it once the test is skipped.
        SkipWhenUnavailable(backend);
        return CreateAsync(CreateDirectory(), backend, configure, ownsDirectory: true);
    }

    private static void SkipWhenUnavailable(StorageBackendKind backend)
    {
        if (backend == StorageBackendKind.Overlay && !StorageTestEnvironment.OverlayAvailable)
        {
            Assert.Inconclusive("Overlay backend unavailable: the host kernel does not list overlay in /proc/filesystems.");
        }
    }

    /// <summary>Opens a store in <paramref name="directory"/>; the directory is removed on dispose only when <paramref name="ownsDirectory"/> is set.</summary>
    public static async ValueTask<TestStore> CreateAsync(string directory, StorageBackendKind backend, Func<StorageStoreOptions, StorageStoreOptions>? configure = null, bool ownsDirectory = false)
    {
        SkipWhenUnavailable(backend);
        var options = Options(Path.Combine(directory, "store"), backend);
        var store = await StorageStore.OpenAsync(configure is null ? options : configure(options)).ConfigureAwait(false);
        try
        {
            var lease = await store.AcquireLeaseAsync().ConfigureAwait(false);
            return new TestStore(directory, store, lease, ownsDirectory);
        }
        catch
        {
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Lease.DisposeAsync().ConfigureAwait(false);
        await Store.DisposeAsync().ConfigureAwait(false);
        if (_ownsDirectory)
        {
            RemoveTree(Directory);
        }
    }

    public static void RemoveTree(string path)
    {
        if (!System.IO.Directory.Exists(path))
        {
            return;
        }

        foreach (var directory in System.IO.Directory.EnumerateDirectories(
            path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        System.IO.Directory.Delete(path, recursive: true);
    }
}
