using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Extracts thumbnails directly from Windows Shell (IShellItemImageFactory)
/// with OneDrive cloud-only protection, 2-way concurrency cap, CancellationToken support,
/// deterministic HBITMAP cleanup, and a bounded LRU cache (max 100 items / ~12 MB).
/// </summary>
public sealed class ShellThumbnailService : IDisposable
{
    public const int MaxCachedItems = 48;
    public const long MaxCacheBytes = 5L * 1024 * 1024;
    public const int MaxThumbnailDimensionPx = 256;
    public const int MaxEncodedCachedItems = 60;
    public const long MaxEncodedCacheBytes = 4L * 1024 * 1024;

    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);
    private readonly StaWorkerPool _staPool = new(2);
    private readonly object _cacheLock = new();
    private readonly Dictionary<ThumbnailKey, LinkedListNode<CacheEntry>> _cacheMap = new();
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly Dictionary<string, LinkedListNode<EncodedCacheEntry>> _encodedMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<EncodedCacheEntry> _encodedLru = new();

    private long _currentCacheBytes;
    private long _currentEncodedBytes;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public (int Count, long TotalBytes) GetCacheStats()
    {
        lock (_cacheLock)
        {
            return (_cacheMap.Count + _encodedMap.Count, _currentCacheBytes + _currentEncodedBytes);
        }
    }

    public bool TryGetEncodedThumbnail(string cacheKey, out byte[] bytes)
    {
        lock (_cacheLock)
        {
            if (_encodedMap.TryGetValue(cacheKey, out var node))
            {
                _encodedLru.Remove(node);
                _encodedLru.AddFirst(node);
                bytes = node.Value.Bytes;
                return true;
            }
        }
        bytes = Array.Empty<byte>();
        return false;
    }

    public void StoreEncodedThumbnail(string cacheKey, byte[] bytes)
    {
        if (IsDisposed || bytes.Length == 0 || bytes.Length > MaxEncodedCacheBytes)
        {
            return;
        }

        lock (_cacheLock)
        {
            if (IsDisposed) return;

            if (_encodedMap.TryGetValue(cacheKey, out var existing))
            {
                _encodedLru.Remove(existing);
                _encodedMap.Remove(cacheKey);
                _currentEncodedBytes = Math.Max(0, _currentEncodedBytes - existing.Value.Bytes.Length);
            }

            var node = new LinkedListNode<EncodedCacheEntry>(new EncodedCacheEntry(cacheKey, bytes));
            _encodedLru.AddFirst(node);
            _encodedMap[cacheKey] = node;
            _currentEncodedBytes += bytes.Length;

            while ((_encodedMap.Count > MaxEncodedCachedItems || _currentEncodedBytes > MaxEncodedCacheBytes) && _encodedLru.Last is { } tail)
            {
                _encodedLru.Remove(tail);
                _encodedMap.Remove(tail.Value.Key);
                _currentEncodedBytes = Math.Max(0, _currentEncodedBytes - tail.Value.Bytes.Length);
            }
        }
    }

    /// <summary>
    /// Fetches a ref-counted thumbnail pixel buffer. Caller MUST dispose the returned lease
    /// after uploading pixels to the UI bitmap.
    /// </summary>
    public async Task<ThumbnailLease?> GetThumbnailAsync(
        string path,
        int requestedSizePx,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        int sizePx = Math.Clamp(requestedSizePx, 32, MaxThumbnailDimensionPx);
        var key = new ThumbnailKey(path, sizePx);

        if (TryGetFromCache(key, out var cachedLease))
        {
            return cachedLease;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (IsCloudOnlyOrMissing(path))
        {
            return null;
        }

        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Re-check cache in case another task extracted it while we waited
            if (TryGetFromCache(key, out cachedLease))
            {
                return cachedLease;
            }

            if (IsCloudOnlyOrMissing(path))
            {
                return null;
            }

            var bitmap = await _staPool.RunAsync(
                () => ExtractShellThumbnailCore(path, sizePx, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (bitmap is null)
            {
                return null;
            }

            var cacheEntry = new RefCountedBitmap(bitmap);
            var callerLease = cacheEntry.TryAcquireLease();
            AddToCache(key, cacheEntry);

            return callerLease;
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    /// <summary>
    /// Evicts the oldest fraction (e.g., 0.50 = 50%) of cached thumbnails and disposes them.
    /// </summary>
    public int EvictOldest(double fraction = 0.5)
    {
        if (fraction <= 0)
        {
            return 0;
        }

        List<RefCountedBitmap> evicted = new();
        int removedEncoded = 0;
        lock (_cacheLock)
        {
            if (_lruList.Count > 0)
            {
                int targetRemove = Math.Max(1, (int)Math.Ceiling(_lruList.Count * Math.Clamp(fraction, 0.0, 1.0)));
                for (int i = 0; i < targetRemove && _lruList.Last is { } node; i++)
                {
                    RemoveNodeLocked(node, evicted);
                }
            }

            if (_encodedLru.Count > 0)
            {
                int targetEncoded = Math.Max(1, (int)Math.Ceiling(_encodedLru.Count * Math.Clamp(fraction, 0.0, 1.0)));
                for (int i = 0; i < targetEncoded && _encodedLru.Last is { } enode; i++)
                {
                    _encodedLru.Remove(enode);
                    _encodedMap.Remove(enode.Value.Key);
                    _currentEncodedBytes = Math.Max(0, _currentEncodedBytes - enode.Value.Bytes.Length);
                    removedEncoded++;
                }
            }
        }

        foreach (var item in evicted)
        {
            item.ReleaseCacheRef();
        }

        return evicted.Count + removedEncoded;
    }

    public void ClearCache()
    {
        List<RefCountedBitmap> evicted = new();
        lock (_cacheLock)
        {
            while (_lruList.Last is { } node)
            {
                RemoveNodeLocked(node, evicted);
            }
            _encodedLru.Clear();
            _encodedMap.Clear();
            _currentEncodedBytes = 0;
        }

        foreach (var item in evicted)
        {
            item.ReleaseCacheRef();
        }
    }

    private bool TryGetFromCache(ThumbnailKey key, out ThumbnailLease? lease)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                lease = node.Value.Bitmap.TryAcquireLease();
                return lease is not null;
            }
        }

        lease = null;
        return false;
    }

    private void AddToCache(ThumbnailKey key, RefCountedBitmap entry)
    {
        List<RefCountedBitmap> evicted = new();
        lock (_cacheLock)
        {
            if (IsDisposed)
            {
                entry.ReleaseCacheRef();
                return;
            }

            if (_cacheMap.TryGetValue(key, out var existing))
            {
                RemoveNodeLocked(existing, evicted);
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, entry));
            _lruList.AddFirst(node);
            _cacheMap[key] = node;
            _currentCacheBytes += entry.DataLength;

            while ((_cacheMap.Count > MaxCachedItems || _currentCacheBytes > MaxCacheBytes) && _lruList.Last is { } tail)
            {
                RemoveNodeLocked(tail, evicted);
            }
        }

        foreach (var old in evicted)
        {
            old.ReleaseCacheRef();
        }
    }

    private void RemoveNodeLocked(LinkedListNode<CacheEntry> node, List<RefCountedBitmap> evicted)
    {
        _lruList.Remove(node);
        _cacheMap.Remove(node.Value.Key);
        _currentCacheBytes = Math.Max(0, _currentCacheBytes - node.Value.Bitmap.DataLength);
        evicted.Add(node.Value.Bitmap);
    }

    private static bool IsCloudOnlyOrMissing(string path)
    {
        try
        {
            var attrs = (int)File.GetAttributes(path);
            const int cloudMask = NativeMethods.FILE_ATTRIBUTE_OFFLINE | NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;
            return (attrs & cloudMask) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static ThumbnailBitmap? ExtractShellThumbnailCore(
        string path,
        int sizePx,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        NativeMethods.IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;

        try
        {
            int hr = NativeMethods.SHCreateItemFromParsingName(
                path,
                IntPtr.Zero,
                NativeMethods.IID_IShellItemImageFactory,
                out factory);

            if (hr != 0 || factory is null)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var desiredSize = new NativeMethods.SIZE { cx = sizePx, cy = sizePx };
            var flags = NativeMethods.SIIGBF.SIIGBF_RESIZETOFIT | NativeMethods.SIIGBF.SIIGBF_BIGGERSIZEOK;

            hr = factory.GetImage(desiredSize, flags, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ConvertHBitmapToBgra(hBitmap);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(hBitmap);
            }

            if (factory is not null)
            {
                Marshal.ReleaseComObject(factory);
            }
        }
    }

    private static ThumbnailBitmap? ConvertHBitmapToBgra(IntPtr hBitmap)
    {
        if (NativeMethods.GetObject(hBitmap, Marshal.SizeOf<NativeMethods.BITMAP>(), out var bm) == 0)
        {
            return null;
        }

        int width = bm.bmWidth;
        int height = Math.Abs(bm.bmHeight);
        if (width <= 0 || height <= 0 || width > 1024 || height > 1024)
        {
            return null;
        }

        int byteCount = checked(width * height * 4);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(byteCount);
        bool success = false;
        IntPtr hdc = IntPtr.Zero;

        try
        {
            hdc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return null;
            }

            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = (uint)byteCount
                }
            };

            int scanLines = NativeMethods.GetDIBits(
                hdc,
                hBitmap,
                0,
                (uint)height,
                buffer,
                ref bmi,
                NativeMethods.DIB_RGB_COLORS);

            if (scanLines == 0)
            {
                return null;
            }

            // Legacy GDI thumbnails sometimes leave alpha = 0 across every pixel.
            bool hasAlpha = false;
            for (int i = 3; i < byteCount; i += 4)
            {
                if (buffer[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            if (!hasAlpha)
            {
                for (int i = 3; i < byteCount; i += 4)
                {
                    buffer[i] = 255;
                }
            }

            success = true;
            return new ThumbnailBitmap(width, height, buffer, byteCount);
        }
        finally
        {
            if (hdc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(hdc);
            }

            if (!success)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ClearCache();
        _staPool.Dispose();
    }

    private readonly record struct ThumbnailKey : IEquatable<ThumbnailKey>
    {
        public ThumbnailKey(string path, int sizePx)
        {
            Path = path;
            SizePx = sizePx;
        }

        public string Path { get; }
        public int SizePx { get; }

        public bool Equals(ThumbnailKey other) =>
            SizePx == other.SizePx && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Path), SizePx);
    }

    private readonly record struct CacheEntry(ThumbnailKey Key, RefCountedBitmap Bitmap);
    private readonly record struct EncodedCacheEntry(string Key, byte[] Bytes);

    private sealed class RefCountedBitmap
    {
        private readonly ThumbnailBitmap _bitmap;
        private int _refCount = 1; // Cache holds initial reference

        public RefCountedBitmap(ThumbnailBitmap bitmap)
        {
            _bitmap = bitmap;
            DataLength = bitmap.DataLength;
        }

        public int DataLength { get; }

        public ThumbnailLease? TryAcquireLease()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return null;
                }
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return new ThumbnailLease(_bitmap, ReleaseRef);
                }
            }
        }

        public void ReleaseCacheRef() => ReleaseRef();

        private void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                _bitmap.Dispose();
            }
        }
    }

    private sealed class StaWorkerPool : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread[] _threads;
        private int _disposed;

        public StaWorkerPool(int threadCount)
        {
            _threads = new Thread[threadCount];
            for (int i = 0; i < threadCount; i++)
            {
                var thread = new Thread(WorkerLoop)
                {
                    Name = $"Hydrogen.ShellThumb.STA.{i}",
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                _threads[i] = thread;
            }
        }

        public Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken.IsCancellationRequested ? cancellationToken : new CancellationToken(canceled: true));
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reg = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))
                : default;

            try
            {
                _queue.Add(() =>
                {
                    using (reg)
                    {
                        if (cancellationToken.IsCancellationRequested || tcs.Task.IsCanceled)
                        {
                            tcs.TrySetCanceled(cancellationToken);
                            return;
                        }

                        try
                        {
                            tcs.TrySetResult(work());
                        }
                        catch (OperationCanceledException oce)
                        {
                            tcs.TrySetCanceled(oce.CancellationToken);
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                    }
                });
            }
            catch (InvalidOperationException)
            {
                reg.Dispose();
                tcs.TrySetCanceled();
            }

            return tcs.Task;
        }

        private void WorkerLoop()
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _queue.CompleteAdding();
            bool allExited = true;
            foreach (var thread in _threads)
            {
                try
                {
                    if (!thread.Join(TimeSpan.FromMilliseconds(500)))
                    {
                        allExited = false;
                    }
                }
                catch
                {
                    allExited = false;
                }
            }
            if (allExited)
            {
                _queue.Dispose();
            }
        }
    }
}

/// <summary>
/// Ref-counted lease for safely reading cached ThumbnailBitmap pixels without race conditions.
/// </summary>
public sealed class ThumbnailLease : IDisposable
{
    private readonly ThumbnailBitmap _bitmap;
    private readonly Action _release;
    private int _disposed;

    internal ThumbnailLease(ThumbnailBitmap bitmap, Action release)
    {
        _bitmap = bitmap;
        _release = release;
    }

    public int Width => _bitmap.Width;
    public int Height => _bitmap.Height;
    public ReadOnlySpan<byte> Pixels => _bitmap.Pixels;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _release();
        }
    }
}
