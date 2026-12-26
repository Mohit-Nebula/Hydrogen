using System.Buffers;

namespace Hydrogen.Core.Models;

/// <summary>
/// Bounded, disposable BGRA32 pixel buffer extracted from a Windows Shell HBITMAP.
/// Uses ArrayPool to avoid LOH fragmentation and deterministic Dispose() for eviction.
/// </summary>
public sealed class ThumbnailBitmap : IDisposable
{
    private byte[]? _pooledBuffer;
    private bool _disposed;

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
    public bool IsDisposed => _disposed;

    public ReadOnlySpan<byte> Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed || _pooledBuffer is null, this);
            return _pooledBuffer.AsSpan(0, DataLength);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var buffer = Interlocked.Exchange(ref _pooledBuffer, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
