namespace Hydrogen.Core.Models;

public readonly record struct MemoryStats(
    long PrivateWorkingSetBytes,
    long CommittedPrivateBytes,
    long WorkingSetBytes,
    int CachedThumbnailCount,
    long CachedThumbnailBytes,
    ulong SystemTotalPhysicalBytes = 0,
    ulong SystemAvailablePhysicalBytes = 0,
    uint SystemMemoryLoadPercent = 0,
    long WebViewBytes = 0)
{
    public double PrivateWorkingSetMegabytes => PrivateWorkingSetBytes / (1024.0 * 1024.0);
    public double PrivateMegabytes => PrivateWorkingSetMegabytes;
    public double CommittedMegabytes => CommittedPrivateBytes / (1024.0 * 1024.0);
    public double WorkingSetMegabytes => WorkingSetBytes / (1024.0 * 1024.0);
    public double WebViewMegabytes => WebViewBytes / (1024.0 * 1024.0);
    public double TotalAppMegabytes => (PrivateWorkingSetBytes + WebViewBytes) / (1024.0 * 1024.0);
    public double SystemTotalGigabytes => SystemTotalPhysicalBytes / (1024.0 * 1024.0 * 1024.0);
    public double SystemUsedGigabytes => SystemTotalPhysicalBytes >= SystemAvailablePhysicalBytes
        ? (SystemTotalPhysicalBytes - SystemAvailablePhysicalBytes) / (1024.0 * 1024.0 * 1024.0)
        : 0;
}

public readonly record struct BatteryStats(
    bool HasBattery,
    int ChargePercent,
    bool IsPluggedIn,
    bool IsCharging,
    bool IsBatterySaverOn,
    int RemainingMinutes,
    double DrainRatePercentPerHour,
    string StatusText);

public sealed record BackgroundProcessInfo(
    int Pid,
    string Name,
    string ExecutablePath,
    double RamMegabytes,
    bool HasWindow,
    string Category,
    string RiskLevel,
    string Reason,
    bool CanTerminate);

