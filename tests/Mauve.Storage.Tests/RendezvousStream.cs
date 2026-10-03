namespace Mauve.Storage.Tests;

/// <summary>Releases every party once <paramref name="parties"/> have arrived, after running <paramref name="onComplete"/>.</summary>
internal sealed class Rendezvous(int parties, Action? onComplete = null)
{
    private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) == parties)
        {
            onComplete?.Invoke();
            _all.SetResult();
        }

        return _all.Task;
    }
}

/// <summary>A read-only stream over <paramref name="content"/> that waits at <paramref name="pauseAt"/> for a <see cref="Rendezvous"/>.</summary>
internal sealed class RendezvousStream(byte[] content, int pauseAt, Rendezvous rendezvous) : Stream
{
    private int _position;
    private bool _arrived;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => content.Length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_arrived && _position >= pauseAt)
        {
            _arrived = true;
            await rendezvous.ArriveAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Copy(buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Copy(Span<byte> destination)
    {
        var limit = _arrived ? content.Length : pauseAt;
        var count = Math.Min(destination.Length, limit - _position);
        content.AsSpan(_position, count).CopyTo(destination);
        _position += count;
        return count;
    }
}
