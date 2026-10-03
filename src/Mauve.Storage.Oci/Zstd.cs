using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mauve.Storage.Oci;

/// <summary>Bindings for the pinned, statically linked libzstd (streaming API only).</summary>
internal static unsafe partial class Zstd
{
    /// <summary>The largest accepted frame window (<c>2^27</c> bytes, the zstd default limit).</summary>
    public const int MaximumWindowLog = 27;

    private const string Library = "libzstd";
    private const int DecompressWindowLogMax = 100;
    private const int CompressionLevelParameter = 100;

    public static bool IsError(nuint code) => IsErrorNative(code) != 0;

    public static string ErrorName(nuint code) => Marshal.PtrToStringUTF8(GetErrorName(code)) ?? "unknown zstd error";

    public static DecompressionContext CreateDecompression()
    {
        var context = CreateDStream();
        if (context.IsInvalid)
        {
            context.Dispose();
            throw new StorageException(StorageErrorCodes.IoFailed, "ZSTD_createDStream failed");
        }

        _ = Check(DCtxSetParameter(context, DecompressWindowLogMax, MaximumWindowLog));
        return context;
    }

    public static CompressionContext CreateCompression(int level)
    {
        var context = CreateCCtx();
        if (context.IsInvalid)
        {
            context.Dispose();
            throw new StorageException(StorageErrorCodes.IoFailed, "ZSTD_createCCtx failed");
        }

        _ = Check(CCtxSetParameter(context, CompressionLevelParameter, level));
        return context;
    }

    public static nuint Check(nuint code) =>
        IsError(code) ? throw new StorageException(StorageErrorCodes.DecompressionFailed, "zstd: " + ErrorName(code)) : code;

    [LibraryImport(Library, EntryPoint = "ZSTD_isError")]
    private static partial uint IsErrorNative(nuint code);

    [LibraryImport(Library, EntryPoint = "ZSTD_getErrorName")]
    private static partial nint GetErrorName(nuint code);

    [LibraryImport(Library, EntryPoint = "ZSTD_createDStream")]
    private static partial DecompressionContext CreateDStream();

    [LibraryImport(Library, EntryPoint = "ZSTD_freeDStream")]
    internal static partial nuint FreeDStream(nint context);

    [LibraryImport(Library, EntryPoint = "ZSTD_DCtx_setParameter")]
    private static partial nuint DCtxSetParameter(DecompressionContext context, int parameter, int value);

    [LibraryImport(Library, EntryPoint = "ZSTD_decompressStream")]
    internal static partial nuint DecompressStream(DecompressionContext context, Buffer* output, Buffer* input);

    [LibraryImport(Library, EntryPoint = "ZSTD_createCCtx")]
    private static partial CompressionContext CreateCCtx();

    [LibraryImport(Library, EntryPoint = "ZSTD_freeCCtx")]
    internal static partial nuint FreeCCtx(nint context);

    [LibraryImport(Library, EntryPoint = "ZSTD_CCtx_setParameter")]
    private static partial nuint CCtxSetParameter(CompressionContext context, int parameter, int value);

    [LibraryImport(Library, EntryPoint = "ZSTD_compressStream2")]
    internal static partial nuint CompressStream2(CompressionContext context, Buffer* output, Buffer* input, int endOperation);

    /// <summary><c>ZSTD_inBuffer</c> and <c>ZSTD_outBuffer</c> share this layout.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Buffer
    {
        public void* Data;
        public nuint Size;
        public nuint Position;
    }

    internal sealed class DecompressionContext() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            _ = FreeDStream(handle);
            return true;
        }
    }

    internal sealed class CompressionContext() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            _ = FreeCCtx(handle);
            return true;
        }
    }
}

/// <summary>A read-only stream that decompresses zstd frames from an inner stream.</summary>
internal sealed class ZstdDecompressionStream(Stream inner) : Stream
{
    private const int InputSize = 128 * 1024;

    private readonly Stream _inner = inner;
    private readonly Zstd.DecompressionContext _context = Zstd.CreateDecompression();
    private readonly byte[] _input = ArrayPool<byte>.Shared.Rent(InputSize);
    private int _inputLength;
    private int _inputPosition;
    private bool _innerEnded;
    private bool _frameComplete = true;
    private bool _sawFrame;
    private bool _disposed;

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (true)
        {
            if (_inputPosition == _inputLength && !_innerEnded)
            {
                _inputLength = _inner.Read(_input.AsSpan(0, InputSize));
                _inputPosition = 0;
                _innerEnded = _inputLength == 0;
            }

            if (_inputPosition == _inputLength && _innerEnded)
            {
                if (!_frameComplete)
                {
                    var flushed = Decompress(buffer);
                    if (flushed > 0)
                    {
                        return flushed;
                    }
                }

                return EndOfInput();
            }

            var produced = Decompress(buffer);
            if (produced > 0)
            {
                return produced;
            }
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (true)
        {
            if (_inputPosition == _inputLength && !_innerEnded)
            {
                _inputLength = await _inner.ReadAsync(_input.AsMemory(0, InputSize), cancellationToken).ConfigureAwait(false);
                _inputPosition = 0;
                _innerEnded = _inputLength == 0;
            }

            if (_inputPosition == _inputLength && _innerEnded)
            {
                if (!_frameComplete)
                {
                    var flushed = Decompress(buffer.Span);
                    if (flushed > 0)
                    {
                        return flushed;
                    }
                }

                return EndOfInput();
            }

            var produced = Decompress(buffer.Span);
            if (produced > 0)
            {
                return produced;
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _context.Dispose();
            ArrayPool<byte>.Shared.Return(_input);
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int EndOfInput() =>
        !_frameComplete || !_sawFrame
            ? throw new StorageException(StorageErrorCodes.DecompressionFailed, "zstd stream ended inside a frame")
            : 0;

    private unsafe int Decompress(Span<byte> destination)
    {
        fixed (byte* input = _input)
        fixed (byte* output = destination)
        {
            var inputBuffer = new Zstd.Buffer { Data = input, Size = (nuint)_inputLength, Position = (nuint)_inputPosition };
            var outputBuffer = new Zstd.Buffer { Data = output, Size = (nuint)destination.Length, Position = 0 };
            var result = Zstd.Check(Zstd.DecompressStream(_context, &outputBuffer, &inputBuffer));
            _inputPosition = (int)inputBuffer.Position;
            _sawFrame = true;
            _frameComplete = result == 0;
            return (int)outputBuffer.Position;
        }
    }
}

/// <summary>A write-only stream that compresses into a single zstd frame on an inner stream.</summary>
internal sealed class ZstdCompressionStream(Stream inner, int level, bool leaveOpen) : Stream
{
    private const int OutputSize = 128 * 1024;
    private const int Continue = 0;
    private const int End = 2;

    private readonly Stream _inner = inner;
    private readonly bool _leaveOpen = leaveOpen;
    private readonly Zstd.CompressionContext _context = Zstd.CreateCompression(level);
    private readonly byte[] _output = ArrayPool<byte>.Shared.Rent(OutputSize);
    private bool _finished;
    private bool _disposed;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => !_disposed && !_finished;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
        {
            throw new InvalidOperationException("The zstd frame is already finished.");
        }

        var consumed = 0;
        while (consumed < buffer.Length)
        {
            var (used, produced, _) = Compress(buffer.Span[consumed..], Continue);
            consumed += used;
            if (produced > 0)
            {
                await _inner.WriteAsync(_output.AsMemory(0, produced), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Ends the zstd frame and flushes it to the inner stream.</summary>
    public async ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
        {
            return;
        }

        while (true)
        {
            var (_, produced, remaining) = Compress([], End);
            if (produced > 0)
            {
                await _inner.WriteAsync(_output.AsMemory(0, produced), cancellationToken).ConfigureAwait(false);
            }

            if (remaining == 0)
            {
                break;
            }
        }

        _finished = true;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            try
            {
                await FinishAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Release();
                if (!_leaveOpen)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            Release();
            if (!_leaveOpen)
            {
                _inner.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private void Release()
    {
        _disposed = true;
        _context.Dispose();
        ArrayPool<byte>.Shared.Return(_output);
    }

    private unsafe (int Consumed, int Produced, nuint Remaining) Compress(ReadOnlySpan<byte> source, int operation)
    {
        fixed (byte* input = source)
        fixed (byte* output = _output)
        {
            var inputBuffer = new Zstd.Buffer { Data = input, Size = (nuint)source.Length, Position = 0 };
            var outputBuffer = new Zstd.Buffer { Data = output, Size = OutputSize, Position = 0 };
            var remaining = Zstd.Check(Zstd.CompressStream2(_context, &outputBuffer, &inputBuffer, operation));
            return ((int)inputBuffer.Position, (int)outputBuffer.Position, remaining);
        }
    }
}
