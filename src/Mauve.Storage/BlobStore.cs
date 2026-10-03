using System.Buffers;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>A stored blob.</summary>
/// <param name="Digest">The verified content digest.</param>
/// <param name="Size">The content size in bytes.</param>
public sealed record BlobInfo(Digest Digest, long Size);

/// <summary>
/// Content-addressed blob storage. Content becomes visible under its digest only after it was
/// streamed, verified, and made durable; blobs are read-only once published.
/// </summary>
public sealed class BlobStore
{
    private const int BufferSize = 128 * 1024;
    private readonly StorageStore _store;

    internal BlobStore(StorageStore store)
    {
        _store = store;
    }

    /// <summary>
    /// Streams <paramref name="source"/> into the store and publishes it as <paramref name="expected"/>
    /// after verifying the digest and exact size. Existing blobs are reused without reading the source.
    /// </summary>
    /// <exception cref="StorageException">The digest or size does not match (<c>MS-STORAGE-0003</c>).</exception>
    public async ValueTask<BlobInfo> IngestAsync(Digest expected, long expectedSize, Stream source, Lease lease, CancellationToken cancellationToken = default)
    {
        expected.ThrowIfInvalid(nameof(expected));
        ArgumentOutOfRangeException.ThrowIfNegative(expectedSize);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        if (TryProtectExisting(expected, lease, cancellationToken) is { } existing)
        {
            return existing.Size == expectedSize
                ? existing
                : throw new StorageException(StorageErrorCodes.DigestMismatch, $"stored blob {expected} has size {existing.Size}, expected {expectedSize}");
        }

        var writer = CreateWriterCore(expected.Algorithm);
        await using var configuredWriter = writer.ConfigureAwait(false);
        await writer.CopyFromAsync(source, expectedSize, cancellationToken).ConfigureAwait(false);
        return writer.Publish(expected, expectedSize, lease, cancellationToken);
    }

    /// <summary>
    /// Creates a writer for content whose digest is not known in advance (for example a commit output).
    /// Call <see cref="BlobWriteStream.CommitAsync"/> to publish it under the computed digest.
    /// </summary>
    public ValueTask<BlobWriteStream> CreateWriterAsync(DigestAlgorithm algorithm = DigestAlgorithm.Sha256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<BlobWriteStream>(CreateWriterCore(algorithm));
    }

    /// <summary>Opens a published blob for reading and records the access for LRU eviction.</summary>
    /// <exception cref="StorageException">The blob does not exist (<c>MS-STORAGE-0004</c>).</exception>
    public ValueTask<Stream> OpenReadAsync(Digest digest, CancellationToken cancellationToken = default)
    {
        digest.ThrowIfInvalid(nameof(digest));
        using var guard = _store.EnterShared(cancellationToken);
        var directory = _store.Layout.Blobs(digest.Algorithm);
        var handle = Fs.TryOpenHandle(directory, digest.Hex, LibC.OReadOnly | LibC.ONoFollow, out var errno) ?? throw (errno == LibC.Enoent
            ? new StorageException(StorageErrorCodes.NotFound, $"blob {digest} does not exist")
            : Fs.Error("open", digest.ToString(), errno));
        Fs.TouchModified(directory, digest.Hex);
        return new ValueTask<Stream>(new FileStream(handle, FileAccess.Read, bufferSize: 0));
    }

    /// <summary>Returns blob information, or <see langword="null"/> when absent.</summary>
    /// <param name="digest">The blob digest.</param>
    /// <param name="verify">Re-hash the content and fail with <c>MS-STORAGE-0003</c> when it no longer matches.</param>
    /// <param name="cancellationToken">Cancels verification.</param>
    public async ValueTask<BlobInfo?> TryGetAsync(Digest digest, bool verify = false, CancellationToken cancellationToken = default)
    {
        digest.ThrowIfInvalid(nameof(digest));
        long size;
        using (_store.EnterShared(cancellationToken))
        {
            if (!Fs.TryLstat(_store.Layout.Blobs(digest.Algorithm), digest.Hex, out var stat) || !stat.IsRegular)
            {
                return null;
            }

            size = stat.Size;
        }

        if (verify)
        {
            var stream = await OpenReadAsync(digest, cancellationToken).ConfigureAwait(false);
            await using var configuredStream = stream.ConfigureAwait(false);
            using var hasher = new DigestHasher(digest.Algorithm);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hasher.Append(buffer.AsSpan(0, read));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (hasher.Complete() != digest)
            {
                throw new StorageException(StorageErrorCodes.DigestMismatch, $"stored blob {digest} no longer matches its digest");
            }
        }

        return new BlobInfo(digest, size);
    }

    /// <summary>Adds an existing blob to <paramref name="lease"/>; returns <see langword="null"/> when absent.</summary>
    public ValueTask<BlobInfo?> TryProtectAsync(Digest digest, Lease lease, CancellationToken cancellationToken = default)
    {
        digest.ThrowIfInvalid(nameof(digest));
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        return ValueTask.FromResult(TryProtectExisting(digest, lease, cancellationToken));
    }

    /// <summary>Imports a local file (for example during migration), verifying digest and size.</summary>
    public async ValueTask<BlobInfo> ImportFileAsync(string path, Digest expected, Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var source = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan, BufferSize = 0 });
        await using var configuredSource = source.ConfigureAwait(false);
        return await IngestAsync(expected, source.Length, source, lease, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enumerates stored blob digests.</summary>
    public async IAsyncEnumerable<BlobInfo> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<BlobInfo> blobs;
        using (_store.EnterShared(cancellationToken))
        {
            blobs = [.. Enumerate()];
        }

        foreach (var blob in blobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return blob;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    internal IEnumerable<BlobInfo> Enumerate()
    {
        foreach (var algorithm in new[] { DigestAlgorithm.Sha256, DigestAlgorithm.Sha512 })
        {
            var directory = _store.Layout.Blobs(algorithm);
            foreach (var (name, _) in Fs.ReadDirectory(directory))
            {
                if (Digest.TryParse(Digest.AlgorithmName(algorithm) + ":" + name, out var digest) &&
                    Fs.TryLstat(directory, name, out var stat) && stat.IsRegular)
                {
                    yield return new BlobInfo(digest, stat.Size);
                }
            }
        }
    }

    internal long MeasureAll() => Enumerate().Sum(static blob => blob.Size);

    internal BlobWriteStream CreateWriterCore(DigestAlgorithm algorithm)
    {
        _store.ThrowIfDisposed();
        var name = Fs.TempName();
        var fd = Fs.Open(_store.Layout.Ingest, name, LibC.OReadWrite | LibC.OCreate | LibC.OExclusive, 0x180);
        try
        {
            if (!Fs.TryLock(fd, LibC.LockExclusive))
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "an ingest file lock was already held");
            }

            var writer = new BlobWriteStream(_store, name, fd, algorithm);
            fd = null;
            return writer;
        }
        finally
        {
            fd?.Dispose();
        }
    }

    private BlobInfo? TryProtectExisting(Digest digest, Lease lease, CancellationToken cancellationToken)
    {
        using var guard = _store.EnterShared(cancellationToken);
        var directory = _store.Layout.Blobs(digest.Algorithm);
        if (!Fs.TryLstat(directory, digest.Hex, out var stat) || !stat.IsRegular)
        {
            return null;
        }

        lease.ProtectBlob(digest);
        Fs.TouchModified(directory, digest.Hex);
        return new BlobInfo(digest, stat.Size);
    }
}

/// <summary>
/// A temporary blob being written. Bytes are hashed as they are written; <see cref="CommitAsync"/> publishes
/// the content under its computed digest. Disposing without committing discards it.
/// </summary>
public sealed class BlobWriteStream : Stream
{
    private readonly StorageStore _store;
    private readonly string _name;
    private readonly DigestHasher _hasher;
    private readonly FileStream _stream;
    private bool _published;
    private bool _disposed;

    internal BlobWriteStream(StorageStore store, string name, Fd fd, DigestAlgorithm algorithm)
    {
        _store = store;
        _name = name;
        _hasher = new DigestHasher(algorithm);
        _stream = new FileStream(fd.ToSafeFileHandle(), FileAccess.ReadWrite, bufferSize: 0);
    }

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => !_disposed && !_published;

    /// <inheritdoc />
    public override long Length => _hasher.Length;

    /// <inheritdoc />
    public override long Position
    {
        get => _hasher.Length;
        set => throw new NotSupportedException();
    }

    /// <summary>Publishes the written content under its computed digest and adds it to <paramref name="lease"/>.</summary>
    public ValueTask<BlobInfo> CommitAsync(Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        var size = _hasher.Length;
        var digest = _hasher.Complete();
        return ValueTask.FromResult(PublishCore(digest, size, lease, cancellationToken));
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ThrowIfNotWritable();
        _stream.Write(buffer);
        _hasher.Append(buffer);
    }

    /// <inheritdoc />
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfNotWritable();
        await _stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _hasher.Append(buffer.Span);
    }

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        Dispose(disposing: true);
        await base.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    internal async ValueTask CopyFromAsync(Stream source, long expectedSize, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                var remaining = expectedSize + 1 - _hasher.Length;
                if (remaining <= 0)
                {
                    throw new StorageException(StorageErrorCodes.DigestMismatch, $"content exceeds the expected size of {expectedSize} bytes");
                }

                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal BlobInfo Publish(Digest expected, long expectedSize, Lease lease, CancellationToken cancellationToken)
    {
        var size = _hasher.Length;
        var digest = _hasher.Complete();
        if (size != expectedSize || digest != expected)
        {
            throw new StorageException(StorageErrorCodes.DigestMismatch, $"content for {expected} did not match (received {size} bytes, digest {digest})");
        }

        return PublishCore(digest, size, lease, cancellationToken);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _stream.Dispose();
            _hasher.Dispose();
            if (!_published)
            {
                try
                {
                    _ = Fs.TryUnlink(_store.Layout.Ingest, _name);
                }
                catch (StorageException)
                {
                    // Abandoned ingest files are removed by the next collection.
                }
            }
        }

        base.Dispose(disposing);
    }

    private BlobInfo PublishCore(Digest digest, long size, Lease lease, CancellationToken cancellationToken)
    {
        ThrowIfNotWritable();
        if (LibC.Fchmod((int)_stream.SafeFileHandle.DangerousGetHandle(), 0x124) != 0)
        {
            throw Fs.LastError("chmod", _name);
        }

        _stream.Flush(flushToDisk: true);
        using var guard = _store.EnterShared(cancellationToken);
        lease.ProtectBlob(digest);
        var directory = _store.Layout.Blobs(digest.Algorithm);
        try
        {
            Fs.Rename(_store.Layout.Ingest, _name, directory, digest.Hex, LibC.RenameNoReplace);
            _published = true;
            Fs.Fsync(directory);
            StorageMetrics.BlobIngested.Add(size);
        }
        catch (StorageException exception) when (exception.Code == StorageErrorCodes.AlreadyExists)
        {
            _published = true;
            _ = Fs.TryUnlink(_store.Layout.Ingest, _name);
            Fs.TouchModified(directory, digest.Hex);
        }

        return new BlobInfo(digest, size);
    }

    private void ThrowIfNotWritable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_published)
        {
            throw new InvalidOperationException("The blob was already published.");
        }
    }
}
