using System.Diagnostics;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Monitors Windows battery status (charge %, power source, battery saver, drain rate)
/// and scans running background processes to identify suspicious or unnecessary high-RAM apps.
/// </summary>
public sealed class SystemMonitorService
{
    private static readonly HashSet<string> CriticalSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit",
        "services", "lsass", "svchost", "dwm", "explorer", "winlogon", "fontdrvhost",
        "sihost", "taskhostw", "ctfmon", "RuntimeBroker", "dllhost", "conhost",
        "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
        "SecurityHealthService", "MsMpEng", "NisSrv", "audiodg", "spoolsv", "WmiPrvSE",
        "Hydrogen", "UraniumDocs", "msedgewebview2"
    };

    private static readonly Dictionary<string, string> KnownUnnecessaryBackgroundApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CrossDeviceService"] = "Windows Phone Link / Cross-Device background sync",
        ["PhoneExperienceHost"] = "Phone Link background host",
        ["YourPhone"] = "Your Phone background service",
        ["OneDrive"] = "OneDrive cloud sync running in background",
        ["Teams"] = "Microsoft Teams background helper",
        ["ms-teams"] = "Microsoft Teams background helper",
        ["GameBar"] = "Xbox Game Bar overlay",
        ["GameBarPresenceWriter"] = "Xbox Game Bar presence writer",
        ["Cortana"] = "Cortana background assistant",
        ["AdobeUpdateService"] = "Adobe background updater",
        ["AGSService"] = "Adobe Genuine Service",
        ["CCXProcess"] = "Adobe Creative Cloud background process",
        ["CoreSync"] = "Adobe CoreSync background helper",
        ["ArmouryCrate.UserSessionHelper"] = "ASUS Armoury Crate background helper",
        ["RazerCentralService"] = "Razer Synapse background service",
        ["Discord"] = "Discord running in background",
        ["Spotify"] = "Spotify running in background",
        ["Steam"] = "Steam client running in background",
        ["steamwebhelper"] = "Steam WebHelper background renderer",
        ["EpicGamesLauncher"] = "Epic Games Launcher in background",
        ["GoogleUpdate"] = "Google Updater background process",
        ["google"] = "Google background app in AppData"
    };

    private static readonly string[] SuspiciousPathMarkers =
    {
        "\\temp\\",
        "\\tmp\\",
        "\\users\\public\\",
        "\\$recycle.bin\\",
        "\\downloads\\",
        "\\appdata\\local\\temp\\"
    };

    private readonly object _batteryLock = new();
    private DateTime _batterySampleUtc = DateTime.MinValue;
    private int _batterySamplePercent = -1;
    private double _lastDrainRatePctPerHour;

    public BatteryStats GetBatteryStats()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var status))
        {
            return new BatteryStats(false, 100, true, false, false, -1, 0, "Power status unavailable");
        }

        bool noBattery = (status.BatteryFlag & 128) != 0 || status.BatteryLifePercent == 255;
        if (noBattery)
        {
            return new BatteryStats(
                HasBattery: false,
                ChargePercent: 100,
                IsPluggedIn: status.ACLineStatus == 1,
                IsCharging: false,
                IsBatterySaverOn: status.SystemStatusFlag == 1,
                RemainingMinutes: -1,
                DrainRatePercentPerHour: 0,
                StatusText: "AC Power (No Battery)");
        }

        int pct = Math.Clamp((int)status.BatteryLifePercent, 0, 100);
        bool pluggedIn = status.ACLineStatus == 1;
        bool charging = (status.BatteryFlag & 8) != 0;
        bool batterySaver = status.SystemStatusFlag == 1;
        int remainingMin = status.BatteryLifeTime > 0 ? status.BatteryLifeTime / 60 : -1;

        double drainRate = UpdateDrainRate(pct, pluggedIn);

        string text = charging
            ? $"Charging ({pct}%)"
            : pluggedIn
                ? $"Plugged in ({pct}%)"
                : remainingMin > 0
                    ? $"On Battery • {remainingMin / 60}h {remainingMin % 60}m left"
                    : $"On Battery ({pct}%)";

        return new BatteryStats(
            HasBattery: true,
            ChargePercent: pct,
            IsPluggedIn: pluggedIn,
            IsCharging: charging,
            IsBatterySaverOn: batterySaver,
            RemainingMinutes: remainingMin,
            DrainRatePercentPerHour: Math.Round(drainRate, 1),
            StatusText: text);
    }

    private double UpdateDrainRate(int currentPct, bool pluggedIn)
    {
        lock (_batteryLock)
        {
            var now = DateTime.UtcNow;
            if (pluggedIn)
            {
                _batterySampleUtc = now;
                _batterySamplePercent = currentPct;
                _lastDrainRatePctPerHour = 0;
                return 0;
            }

            if (_batterySamplePercent < 0 || _batterySampleUtc == DateTime.MinValue)
            {
                _batterySampleUtc = now;
                _batterySamplePercent = currentPct;
                return 0;
            }

            double elapsedHours = (now - _batterySampleUtc).TotalHours;
            int drop = _batterySamplePercent - currentPct;
            if (drop >= 1 && elapsedHours >= (1.0 / 60.0))
            {
                _lastDrainRatePctPerHour = Math.Clamp(drop / elapsedHours, 0, 100);
                _batterySampleUtc = now;
                _batterySamplePercent = currentPct;
            }
            else if (drop < 0)
            {
                _batterySampleUtc = now;
                _batterySamplePercent = currentPct;
                _lastDrainRatePctPerHour = 0;
            }

            return _lastDrainRatePctPerHour;
        }
    }

    public IReadOnlyList<BackgroundProcessInfo> ScanBackgroundProcesses(int maxResults = 35)
    {
        var results = new List<BackgroundProcessInfo>();
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return results;
        }

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).ToLowerInvariant();
        foreach (var proc in processes)
        {
            try
            {
                string name = proc.ProcessName;
                string exePath = TryGetProcessPath(proc);
                string lowerPath = exePath.ToLowerInvariant();

                // Only exempt critical system processes if running from Windows dir (or unreadable protected path)
                if (CriticalSystemProcesses.Contains(name) &&
                    (string.IsNullOrEmpty(lowerPath) || (!string.IsNullOrEmpty(windowsDir) && lowerPath.StartsWith(windowsDir + "\\", StringComparison.Ordinal))))
                {
                    continue;
                }

                double ramMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
                bool hasWindow = proc.MainWindowHandle != IntPtr.Zero;

                string category = "Background";
                string risk = "Low";
                string reason = string.Empty;

                bool inSuspiciousPath = !string.IsNullOrEmpty(lowerPath) &&
                    SuspiciousPathMarkers.Any(m => lowerPath.Contains(m, StringComparison.Ordinal));

                if (inSuspiciousPath)
                {
                    category = "Suspicious";
                    risk = "High";
                    reason = "Running from Temp, Downloads, or Public folder";
                }
                else if (KnownUnnecessaryBackgroundApps.TryGetValue(name, out var knownReason))
                {
                    category = "Unnecessary";
                    risk = ramMb >= 100 ? "Medium" : "Low";
                    reason = knownReason;
                }
                else if (!hasWindow && ramMb >= 90)
                {
                    category = "High-RAM Background";
                    risk = ramMb >= 200 ? "Medium" : "Low";
                    reason = $"No visible window • Using {ramMb:F0} MB RAM";
                }
                else if (!hasWindow && !string.IsNullOrEmpty(lowerPath) &&
                         lowerPath.Contains("\\appdata\\", StringComparison.Ordinal) &&
                         !lowerPath.Contains("\\antigravity\\", StringComparison.Ordinal) &&
                         !lowerPath.Contains("\\hydrogensuite\\", StringComparison.Ordinal) &&
                         !lowerPath.Contains("\\hydrogen\\", StringComparison.Ordinal) &&
                         ramMb >= 30)
                {
                    category = "AppData Background";
                    risk = "Medium";
                    reason = $"Hidden AppData process ({ramMb:F0} MB RAM)";
                }

                if (string.IsNullOrEmpty(reason))
                {
                    continue;
                }

                results.Add(new BackgroundProcessInfo(
                    Pid: proc.Id,
                    Name: name,
                    ExecutablePath: string.IsNullOrEmpty(exePath) ? "Protected / System" : exePath,
                    RamMegabytes: ramMb,
                    HasWindow: hasWindow,
                    Category: category,
                    RiskLevel: risk,
                    Reason: reason,
                    CanTerminate: true));
            }
            catch
            {
                // Skip processes that exit or deny access during enumeration
            }
            finally
            {
                proc.Dispose();
            }
        }

        return results
            .OrderByDescending(p => p.RiskLevel == "High" ? 3 : p.RiskLevel == "Medium" ? 2 : 1)
            .ThenByDescending(p => p.RamMegabytes)
            .Take(maxResults)
            .ToList();
    }

    public (bool Ok, string Message) TerminateBackgroundProcess(int pid, string? expectedName = null, string? expectedPath = null)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return (false, "Cannot terminate protected system or current process.");
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            string exePath = TryGetProcessPath(proc);
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).ToLowerInvariant();
            string lowerPath = exePath.ToLowerInvariant();

            if (CriticalSystemProcesses.Contains(proc.ProcessName) &&
                (string.IsNullOrEmpty(lowerPath) || (!string.IsNullOrEmpty(windowsDir) && lowerPath.StartsWith(windowsDir + "\\", StringComparison.Ordinal))))
            {
                return (false, $"'{proc.ProcessName}' is a protected system process.");
            }

            if (!string.IsNullOrWhiteSpace(expectedName) &&
                !string.Equals(proc.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Process {pid} changed (expected '{expectedName}', found '{proc.ProcessName}').");
            }

            if (!string.IsNullOrWhiteSpace(expectedPath) &&
                !string.Equals(expectedPath, "Protected / System", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(exePath) &&
                !string.Equals(exePath, expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Process {pid} executable no longer matches.");
            }

            string name = proc.ProcessName;
            proc.Kill(entireProcessTree: false);
            return (true, $"Stopped {name} (PID {pid}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not stop process {pid}: {ex.Message}");
        }
    }

    private static string TryGetProcessPath(Process proc)
    {
        try
        {
            return proc.MainModule?.FileName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
