using System.Diagnostics;
using System.Runtime;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Monitors true process RAM usage, auto-evicts thumbnail cache if Private Working Set exceeds 110 MB,
/// and trims managed/OS working set when minimized, idle > 15s, or manually requested.
/// </summary>
public sealed class RamGovernorService : IDisposable
{
    public const long AutoEvictThresholdBytes = 85L * 1024 * 1024;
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
    private bool _disposed;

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
        _watchdogTimer = new Timer(OnWatchdogTick, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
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
            _ = Task.Run(() => TrimMemory(evictThumbnailsFraction: 0.25));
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
        if (_disposed)
        {
            return default;
        }

        if (evictThumbnailsFraction > 0)
        {
            _evictCacheCallback(evictThumbnailsFraction);
        }

        TrimRequested?.Invoke(this, EventArgs.Empty);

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
        MemoryUpdated?.Invoke(this, stats);
        return stats;
    }

    private void OnWatchdogTick(object? state)
    {
        if (_disposed)
        {
            return;
        }

        var stats = GetMemoryStats();
        MemoryUpdated?.Invoke(this, stats);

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
                _evictCacheCallback(0.50);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watchdogTimer.Dispose();
    }
}
