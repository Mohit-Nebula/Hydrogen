using System.Diagnostics;
using System.Runtime;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Monitors true process RAM usage, auto-evicts thumbnail cache if Private Working Set exceeds 300 MB,
/// and trims managed/OS working set when minimized, idle > 15s, or manually requested.
/// </summary>
public sealed class RamGovernorService : IDisposable
{
    public const long AutoEvictThresholdBytes = 300L * 1024 * 1024;
    public static readonly TimeSpan IdleTrimDelay = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MinAutoTrimCooldown = TimeSpan.FromSeconds(20);

    private readonly Action<double> _evictCacheCallback;
    private readonly Func<(int Count, long Bytes)> _cacheStatsProvider;
    private readonly Timer _watchdogTimer;
    private readonly object _stateLock = new();

    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private DateTime _lastAutoTrimUtc = DateTime.MinValue;
    private Func<long>? _extraFootprintProvider;
    private bool _isMinimized;
    private bool _trimmedForCurrentIdle;
    private bool _trimmedForCurrentMinimize;
    private int _isTrimming;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public RamGovernorService(ShellThumbnailService thumbnailService)
        : this(
            fraction => thumbnailService.EvictOldest(fraction),
            () => thumbnailService.GetCacheStats())
    {
    }

    public RamGovernorService(
        Action<double> evictCacheCallback,
        Func<(int Count, long Bytes)> cacheStatsProvider)
    {
        _evictCacheCallback = evictCacheCallback;
        _cacheStatsProvider = cacheStatsProvider;
        // One-shot periodic arming prevents overlapping timer callbacks when a trim runs longer than 3s
        _watchdogTimer = new Timer(OnWatchdogTick, null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
    }

    public event EventHandler<MemoryStats>? MemoryUpdated;
    public event EventHandler? TrimRequested;

    public void SetExtraFootprintProvider(Func<long> provider)
    {
        _extraFootprintProvider = provider;
    }

    public void NotifyUserActivity()
    {
        lock (_stateLock)
        {
            _lastActivityUtc = DateTime.UtcNow;
            _trimmedForCurrentIdle = false;
        }
    }

    public void SetMinimized(bool isMinimized)
    {
        bool shouldTrim = false;
        lock (_stateLock)
        {
            _isMinimized = isMinimized;
            if (isMinimized && !_trimmedForCurrentMinimize)
            {
                _trimmedForCurrentMinimize = true;
                shouldTrim = true;
            }
            else if (!isMinimized)
            {
                _trimmedForCurrentMinimize = false;
                _lastActivityUtc = DateTime.UtcNow;
                _trimmedForCurrentIdle = false;
            }
        }

        if (shouldTrim)
        {
            _ = Task.Run(() =>
            {
                try { TrimMemory(evictThumbnailsFraction: 0.25); }
                catch { }
            });
        }
    }

    public MemoryStats GetMemoryStats()
    {
        using var process = Process.GetCurrentProcess();
        long workingSet = process.WorkingSet64;
        long committed = process.PrivateMemorySize64;
        long privateWorkingSet = workingSet;

        try
        {
            var counters = new NativeMethods.PROCESS_MEMORY_COUNTERS_EX2
            {
                cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.PROCESS_MEMORY_COUNTERS_EX2>()
            };

            if (NativeMethods.GetProcessMemoryInfo(process.Handle, out counters, counters.cb))
            {
                privateWorkingSet = (long)counters.PrivateWorkingSetSize;
                workingSet = (long)counters.WorkingSetSize;
                committed = (long)counters.PrivateUsage;
            }
        }
        catch
        {
            privateWorkingSet = workingSet;
        }

        var (thumbCount, thumbBytes) = _cacheStatsProvider();

        ulong sysTotal = 0;
        ulong sysAvail = 0;
        uint sysLoad = 0;
        try
        {
            var memStatus = new NativeMethods.MEMORYSTATUSEX
            {
                dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
            };
            if (NativeMethods.GlobalMemoryStatusEx(ref memStatus))
            {
                sysTotal = memStatus.ullTotalPhys;
                sysAvail = memStatus.ullAvailPhys;
                sysLoad = memStatus.dwMemoryLoad;
            }
        }
        catch
        {
            // Ignore if GlobalMemoryStatusEx fails
        }

        long extraBytes = 0;
        if (_extraFootprintProvider is { } provider)
        {
            try { extraBytes = Math.Max(0, provider()); } catch { extraBytes = 0; }
        }

        return new MemoryStats(
            PrivateWorkingSetBytes: privateWorkingSet,
            CommittedPrivateBytes: committed,
            WorkingSetBytes: workingSet,
            CachedThumbnailCount: thumbCount,
            CachedThumbnailBytes: thumbBytes,
            SystemTotalPhysicalBytes: sysTotal,
            SystemAvailablePhysicalBytes: sysAvail,
            SystemMemoryLoadPercent: sysLoad,
            WebViewBytes: extraBytes);
    }

    public MemoryStats TrimMemory(double evictThumbnailsFraction = 0.0)
    {
        if (IsDisposed)
        {
            return default;
        }

        if (Interlocked.CompareExchange(ref _isTrimming, 1, 0) != 0)
        {
            return GetMemoryStats();
        }

        try
        {
            if (evictThumbnailsFraction > 0)
            {
                try { _evictCacheCallback(evictThumbnailsFraction); } catch { }
            }

            try { TrimRequested?.Invoke(this, EventArgs.Empty); } catch { }

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            try
            {
                using var process = Process.GetCurrentProcess();
                NativeMethods.SetProcessWorkingSetSize(process.Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch
            {
                // Ignore if OS restricts working set trim
            }

            var stats = GetMemoryStats();
            try { MemoryUpdated?.Invoke(this, stats); } catch { }
            return stats;
        }
        finally
        {
            Interlocked.Exchange(ref _isTrimming, 0);
        }
    }

    private void OnWatchdogTick(object? state)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            var stats = GetMemoryStats();
            try { MemoryUpdated?.Invoke(this, stats); } catch { }

            if (stats.PrivateWorkingSetBytes > AutoEvictThresholdBytes)
            {
                bool canAutoTrim = false;
                lock (_stateLock)
                {
                    if (DateTime.UtcNow - _lastAutoTrimUtc >= MinAutoTrimCooldown)
                    {
                        _lastAutoTrimUtc = DateTime.UtcNow;
                        canAutoTrim = true;
                    }
                }

                if (canAutoTrim)
                {
                    try { _evictCacheCallback(0.50); } catch { }
                    TrimMemory();
                }
                return;
            }

            bool shouldIdleTrim = false;
            lock (_stateLock)
            {
                if (_isMinimized && !_trimmedForCurrentMinimize)
                {
                    _trimmedForCurrentMinimize = true;
                    shouldIdleTrim = true;
                }
                else if (!_trimmedForCurrentIdle && (DateTime.UtcNow - _lastActivityUtc) >= IdleTrimDelay)
                {
                    _trimmedForCurrentIdle = true;
                    shouldIdleTrim = true;
                }
            }

            if (shouldIdleTrim)
            {
                TrimMemory();
            }
        }
        catch
        {
            // Never allow exceptions to escape Timer threadpool callback
        }
        finally
        {
            if (!IsDisposed)
            {
                try { _watchdogTimer.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        using var done = new ManualResetEvent(false);
        if (_watchdogTimer.Dispose(done))
        {
            done.WaitOne(TimeSpan.FromSeconds(2));
        }
    }
}
