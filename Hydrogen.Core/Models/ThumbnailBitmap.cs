using System.Buffers;

namespace Hydrogen.Core.Models;

/// <summary>
/// Bounded, disposable BGRA32 pixel buffer extracted from a Windows Shell HBITMAP.
/// Uses ArrayPool to avoid LOH fragmentation and deterministic Dispose() for eviction.
/// </summary>
public sealed class ThumbnailBitmap : IDisposable
{
    private byte[]? _pooledBuffer;
    private int _disposed;

    public ThumbnailBitmap(int width, int height, byte[] pooledBuffer, int dataLength)
    {
        Width = width;
        Height = height;
        _pooledBuffer = pooledBuffer;
        DataLength = dataLength;
    }

    public int Width { get; }
    public int Height { get; }
    public int DataLength { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ReadOnlySpan<byte> Pixels
    {
        get
        {
            var buffer = Volatile.Read(ref _pooledBuffer);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0 || buffer is null, this);
            return buffer.AsSpan(0, DataLength);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var buffer = Interlocked.Exchange(ref _pooledBuffer, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
