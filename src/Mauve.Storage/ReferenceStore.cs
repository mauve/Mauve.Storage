using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>The target of a reference: exactly one of a snapshot key or a blob digest.</summary>
public readonly record struct ReferenceTarget
{
    private ReferenceTarget(SnapshotKey? snapshot, Digest? blob)
    {
        Snapshot = snapshot;
        Blob = blob;
    }

    /// <summary>The referenced snapshot, if this is a snapshot reference.</summary>
    public SnapshotKey? Snapshot { get; }

    /// <summary>The referenced blob, if this is a blob reference.</summary>
    public Digest? Blob { get; }

    /// <summary>Creates a snapshot target.</summary>
    public static ReferenceTarget ForSnapshot(SnapshotKey key)
    {
        _ = key.Value;
        return new(key, null);
    }

    /// <summary>Creates a blob target.</summary>
    public static ReferenceTarget ForBlob(Digest digest)
    {
        digest.ThrowIfInvalid(nameof(digest));
        return new(null, digest);
    }

    /// <inheritdoc />
    public override string ToString() => Snapshot is { } key ? "snapshot:" + key.Value : "blob:" + Blob;

    internal static bool TryParse(string value, out ReferenceTarget target)
    {
        target = default;
        if (value.StartsWith("snapshot:", StringComparison.Ordinal) && SnapshotKey.TryCreate(value[9..], out var key))
        {
            target = ForSnapshot(key);
            return true;
        }

        if (value.StartsWith("blob:", StringComparison.Ordinal) && Digest.TryParse(value[5..], out var digest))
        {
            target = ForBlob(digest);
            return true;
        }

        return false;
    }
}

/// <summary>A named reference.</summary>
/// <param name="Name">The reference name.</param>
/// <param name="Target">The referenced snapshot or blob.</param>
public sealed record ReferenceInfo(ReferenceName Name, ReferenceTarget Target);

/// <summary>
/// Named garbage-collection roots (for example <c>fleet/generation/42</c> to a container snapshot).
/// Updates are atomic: a reference always names either its old or its new target.
/// </summary>
public sealed class ReferenceStore
{
    private readonly StorageStore _store;

    internal ReferenceStore(StorageStore store)
    {
        _store = store;
    }

    /// <summary>Creates or replaces <paramref name="name"/> to point at an existing snapshot.</summary>
    /// <exception cref="StorageException">The snapshot does not exist (<c>MS-STORAGE-0004</c>).</exception>
    public ValueTask SetAsync(ReferenceName name, SnapshotKey key, CancellationToken cancellationToken = default)
    {
        _ = name.Value;
        using var guard = _store.EnterShared(cancellationToken);
        using var names = _store.Snapshots.LockNames(cancellationToken);
        if (_store.Snapshots.ResolveAny(key) is null)
        {
            throw new StorageException(StorageErrorCodes.NotFound, $"snapshot '{key}' does not exist");
        }

        Write(name, ReferenceTarget.ForSnapshot(key));
        return ValueTask.CompletedTask;
    }

    /// <summary>Creates or replaces <paramref name="name"/> to point at an existing blob.</summary>
    /// <exception cref="StorageException">The blob does not exist (<c>MS-STORAGE-0004</c>).</exception>
    public ValueTask SetAsync(ReferenceName name, Digest digest, CancellationToken cancellationToken = default)
    {
        _ = name.Value;
        digest.ThrowIfInvalid(nameof(digest));
        using var guard = _store.EnterShared(cancellationToken);
        if (!Fs.TryLstat(_store.Layout.Blobs(digest.Algorithm), digest.Hex, out _))
        {
            throw new StorageException(StorageErrorCodes.NotFound, $"blob {digest} does not exist");
        }

        Write(name, ReferenceTarget.ForBlob(digest));
        return ValueTask.CompletedTask;
    }

    /// <summary>Returns the target of <paramref name="name"/>, or <see langword="null"/> when absent.</summary>
    public ValueTask<ReferenceTarget?> GetAsync(ReferenceName name, CancellationToken cancellationToken = default)
    {
        using var guard = _store.EnterShared(cancellationToken);
        return ValueTask.FromResult(Read(name.Encode()));
    }

    /// <summary>Removes <paramref name="name"/>; returns <see langword="false"/> when it did not exist.</summary>
    public ValueTask<bool> RemoveAsync(ReferenceName name, CancellationToken cancellationToken = default)
    {
        using var guard = _store.EnterShared(cancellationToken);
        var removed = Fs.TryUnlink(_store.Layout.References, name.Encode());
        if (removed)
        {
            Fs.Fsync(_store.Layout.References);
        }

        return ValueTask.FromResult(removed);
    }

    /// <summary>Lists references whose names start with <paramref name="prefix"/> (ordinal).</summary>
    public async IAsyncEnumerable<ReferenceInfo> ListAsync(string? prefix = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<ReferenceInfo> result;
        using (_store.EnterShared(cancellationToken))
        {
            result = [.. Enumerate().Where(info => prefix is null || info.Name.Value.StartsWith(prefix, StringComparison.Ordinal))];
        }

        foreach (var info in result.OrderBy(static info => info.Name.Value, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return info;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    internal IEnumerable<ReferenceInfo> Enumerate()
    {
        foreach (var (encoded, _) in Fs.ReadDirectory(_store.Layout.References))
        {
            if (ReferenceName.TryDecode(encoded, out var name) && Read(encoded) is { } target)
            {
                yield return new ReferenceInfo(name, target);
            }
        }
    }

    internal bool ReferencesSnapshot(SnapshotKey key) => Enumerate().Any(info => info.Target.Snapshot == key);

    private ReferenceTarget? Read(string encoded) =>
        Fs.TryReadLink(_store.Layout.References, encoded, out var text) && ReferenceTarget.TryParse(text, out var target) ? target : null;

    private void Write(ReferenceName name, ReferenceTarget target)
    {
        var directory = _store.Layout.References;
        var temp = Fs.TempName();
        Fs.Symlink(target.ToString(), directory, temp);
        try
        {
            Fs.Rename(directory, temp, directory, name.Encode(), 0);
        }
        catch
        {
            _ = Fs.TryUnlink(directory, temp);
            throw;
        }

        Fs.Fsync(directory);
    }
}
