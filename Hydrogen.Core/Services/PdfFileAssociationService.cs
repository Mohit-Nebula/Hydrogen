using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Hydrogen.Core.Services;

/// <summary>
/// Registers and inspects unpackaged WinUI 3 HKCU .pdf file associations
/// (ProgID Hydrogen.UraniumDocs.PdfViewer.1) without requiring admin elevation.
/// </summary>
public sealed class PdfFileAssociationService
{
    public const string ProgId = "Hydrogen.UraniumDocs.PdfViewer.1";
    public const string ApplicationRegistryKey = @"Software\Hydrogen\UraniumDocs";
    public const string CapabilitiesKeyPath = @"Software\Hydrogen\UraniumDocs\Capabilities";

    [DllImport("shell32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    public string ResolveExecutablePath(string? customExePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customExePath) && File.Exists(customExePath))
        {
            return Path.GetFullPath(customExePath);
        }

        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            Path.GetFileName(procPath).Equals("UraniumDocs.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(procPath))
        {
            return procPath;
        }

        string? resolved = IpcBridgeService.ResolveCompanionExecutable("UraniumDocs", "UraniumDocs.exe");
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        return Path.Combine(AppContext.BaseDirectory, "UraniumDocs.exe");
    }

    public bool IsRegistered()
    {
        try
        {
            using var cmdKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
            string? cmd = cmdKey?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(cmd))
            {
                return false;
            }

            using var openWithKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids");
            if (openWithKey?.GetValue(ProgId) is null)
            {
                return false;
            }

            using var regApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications");
            return regApps?.GetValue("UraniumDocs") is string;
        }
        catch
        {
            return false;
        }
    }

    public bool IsWindowsDefaultPdfHandler()
    {
        try
        {
            using var userChoice = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice");
            string? progId = userChoice?.GetValue("ProgId") as string;
            return string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string Message) Register(string? customExePath = null)
    {
        try
        {
            string exePath = ResolveExecutablePath(customExePath);

            using (var progIdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
            {
                progIdKey.SetValue(null, "Uranium Docs PDF Document");
                progIdKey.SetValue("FriendlyTypeName", "Uranium Docs PDF Document");
            }

            using (var iconKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\DefaultIcon"))
            {
                iconKey.SetValue(null, $"\"{exePath}\",0");
            }

            using (var cmdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\shell\open\command"))
            {
                cmdKey.SetValue(null, $"\"{exePath}\" \"%1\" --resume-state");
            }

            using (var openWithKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.pdf\OpenWithProgids"))
            {
                openWithKey.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.Binary);
            }

            using (var capKey = Registry.CurrentUser.CreateSubKey(CapabilitiesKeyPath))
            {
                capKey.SetValue("ApplicationName", "Uranium Docs");
                capKey.SetValue("ApplicationDescription", "Ultra-low RAM Fluent WinUI 3 PDF reader & study suite.");
            }

            using (var assocKey = Registry.CurrentUser.CreateSubKey($@"{CapabilitiesKeyPath}\FileAssociations"))
            {
                assocKey.SetValue(".pdf", ProgId);
            }

            using (var regApps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            {
                regApps.SetValue("UraniumDocs", CapabilitiesKeyPath);
            }

            NotifyShellAssociationChanged();
            return (true, $"Registered {ProgId} for \"{Path.GetFileName(exePath)}\"");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to register HKCU association: {ex.Message}");
        }
    }

    public (bool Success, string Message) Unregister()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false);

            using (var openWithKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids", writable: true))
            {
                openWithKey?.DeleteValue(ProgId, throwOnMissingValue: false);
            }

            using (var regApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
            {
                regApps?.DeleteValue("UraniumDocs", throwOnMissingValue: false);
            }

            Registry.CurrentUser.DeleteSubKeyTree(ApplicationRegistryKey, throwOnMissingSubKey: false);
            NotifyShellAssociationChanged();
            return (true, "Unregistered Uranium Docs HKCU .pdf association");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to unregister association: {ex.Message}");
        }
    }

    public bool OpenWindowsDefaultApps()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps")
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void NotifyShellAssociationChanged()
    {
        try
        {
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Best effort shell notification
        }
    }
}
