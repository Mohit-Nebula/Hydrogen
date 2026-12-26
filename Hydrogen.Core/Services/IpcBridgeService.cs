using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Lightweight zero-polling Named Pipe IPC bridge + executable resolver for Hydrogen &amp; UraniumDocs.
/// Handles single-instance activation, multi-PDF handoff, folder reveal, and live theme/backdrop sync.
/// </summary>
public sealed class IpcBridgeService : IDisposable
{
    public const string UraniumDocsPipeName = "HydrogenSuite_UraniumDocs_IPC_v1";
    public const string HydrogenPipeName = "HydrogenSuite_Hydrogen_IPC_v1";
    public const string AutoWatcherPipeName = "HydrogenSuite_AutoWatcher_IPC_v1";
    public const string AutoWatcherEngineMutexName = "HydrogenSuite_AutoWatcher_Engine_v1";

    public const string ActionOpenPdfs = "OpenPdfs";
    public const string ActionRevealFolder = "RevealFolder";
    public const string ActionThemeChanged = "ThemeChanged";
    public const string ActionFocusWindow = "FocusWindow";
    public const string ActionOpenAutoWatcher = "OpenAutoWatcher";
    public const string ActionScanNow = "ScanNow";
    public const string ActionSetActive = "SetActive";
    public const string ActionQuit = "Quit";
    public const int MaxPayloadBytes = 1024 * 1024; // 1 MB safety cap

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _serverCts;
    private Task? _serverTask;
    private bool _disposed;

    public event EventHandler<IpcBridgeMessage>? MessageReceived;

    public void StartServer(string pipeName)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _serverCts is not null) return;
            _serverCts = new CancellationTokenSource();
            var ct = _serverCts.Token;
            _serverTask = Task.Run(() => RunServerLoopAsync(pipeName, ct), ct);
        }
    }

    private async Task RunServerLoopAsync(string pipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // Hand off each connected client concurrently so a stalled client cannot block IPC
                var connected = server;
                server = null;
                _ = Task.Run(() => ReadAndDispatchClientAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task ReadAndDispatchClientAsync(NamedPipeServerStream server, CancellationToken outerCt)
    {
        await using (server.ConfigureAwait(false))
        {
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                readCts.CancelAfter(TimeSpan.FromSeconds(5));

                using var ms = new MemoryStream();
                byte[] buffer = new byte[4096];
                int read;
                while ((read = await server.ReadAsync(buffer, readCts.Token).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > MaxPayloadBytes)
                    {
                        return; // Reject oversized payload safely
                    }
                    ms.Write(buffer, 0, read);
                }

                if (ms.Length == 0) return;
                string payload = Encoding.UTF8.GetString(ms.ToArray());
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var msg = JsonSerializer.Deserialize<IpcBridgeMessage>(payload, JsonOpts);
                    if (msg is not null)
                    {
                        MessageReceived?.Invoke(this, msg);
                    }
                }
            }
            catch
            {
                // Ignore malformed or timed-out IPC client
            }
        }
    }

    public static async Task<bool> TrySendAsync(string pipeName, IpcBridgeMessage message, int timeoutMs = 450)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutMs).ConfigureAwait(false);

            string json = JsonSerializer.Serialize(message, JsonOpts);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await client.WriteAsync(bytes).ConfigureAwait(false);
            await client.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void NotifyThemeChanged(AppTheme theme, BackdropMode backdrop, bool fromHydrogen)
    {
        string targetPipe = fromHydrogen ? UraniumDocsPipeName : HydrogenPipeName;
        var msg = new IpcBridgeMessage
        {
            Action = ActionThemeChanged,
            Theme = theme.ToString(),
            Backdrop = backdrop.ToString()
        };
        _ = Task.Run(() => TrySendAsync(targetPipe, msg, timeoutMs: 250));
    }

    public static async Task<(bool Success, string StatusMessage)> OpenInUraniumDocsAsync(
        IReadOnlyList<string> pdfPaths,
        int? targetPageIndex = null,
        string? searchQuery = null)
    {
        var validPaths = pdfPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (validPaths.Length == 0)
        {
            return (false, "No valid PDF files selected.");
        }

        // 1. Live Named Pipe handoff if UraniumDocs is already running
        bool sent = await TrySendAsync(UraniumDocsPipeName, new IpcBridgeMessage
        {
            Action = ActionOpenPdfs,
            Paths = validPaths,
            TargetPageIndex = targetPageIndex,
            SearchQuery = searchQuery
        }).ConfigureAwait(false);

        if (sent)
        {
            return (true, $"Sent {validPaths.Length} PDF(s) to running Uranium Docs");
        }

        // 2. Otherwise locate UraniumDocs.exe cleanly and launch it
        string? exe = ResolveCompanionExecutable("UraniumDocs", "UraniumDocs.exe");
        if (exe is null)
        {
            return (false, "UraniumDocs.exe not found. Build UraniumDocs or run Setup-Desktop.ps1.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = false
        };
        foreach (var p in validPaths)
        {
            psi.ArgumentList.Add(p);
        }
        if (targetPageIndex.HasValue && targetPageIndex.Value >= 0)
        {
            psi.ArgumentList.Add($"--page={targetPageIndex.Value}");
        }
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            psi.ArgumentList.Add($"--search={searchQuery.Replace("\r", " ").Replace("\n", " ")}");
        }
        Process.Start(psi);

        return (true, $"Launched Uranium Docs with {validPaths.Length} PDF(s)");
    }

    public static async Task<(bool Success, string StatusMessage)> RevealInHydrogenAsync(string targetPath)
    {
        string folder = File.Exists(targetPath)
            ? (Path.GetDirectoryName(targetPath) ?? targetPath)
            : targetPath;

        if (!Directory.Exists(folder))
        {
            return (false, "Target folder no longer exists.");
        }

        bool sent = await TrySendAsync(HydrogenPipeName, new IpcBridgeMessage
        {
            Action = ActionRevealFolder,
            Paths = new[] { folder }
        }).ConfigureAwait(false);

        if (sent)
        {
            return (true, $"Revealed folder in running Hydrogen");
        }

        string? exe = ResolveCompanionExecutable("Hydrogen", "Hydrogen.exe");
        if (exe is null)
        {
            return (false, "Hydrogen.exe not found. Build Hydrogen or run Setup-Desktop.ps1.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(folder);
        Process.Start(psi);

        return (true, "Launched Hydrogen to PDF folder");
    }

    public static bool IsAutoWatcherRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(AutoWatcherEngineMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAutoWatcherInstalled()
        => ResolveCompanionExecutable("AutoWatcher", "AutoWatcher.exe") is not null;

    public static async Task<(bool Success, string StatusMessage)> OpenAutoWatcherAsync(string? section = null)
    {
        bool sent = await TrySendAsync(AutoWatcherPipeName, new IpcBridgeMessage
        {
            Action = ActionOpenAutoWatcher,
            SearchQuery = section
        }).ConfigureAwait(false);

        if (sent)
        {
            return (true, "Focused running AutoWatcher");
        }

        string? exe = ResolveCompanionExecutable("AutoWatcher", "AutoWatcher.exe");
        if (exe is null)
        {
            return (false, "AutoWatcher.exe not found. Build AutoWatcher or run Setup-Desktop.ps1.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = false
        };
        if (!string.IsNullOrWhiteSpace(section))
        {
            psi.ArgumentList.Add($"--section={section}");
        }
        Process.Start(psi);
        return (true, "Launched AutoWatcher");
    }

    public static string? ResolveCompanionExecutable(string projectFolderName, string exeName)
    {
        string baseDir = AppContext.BaseDirectory;

        // 1. Direct sibling next to current executable or staging folder %LocalAppData%\HydrogenSuite\<App>\<Exe>
        string localStaging = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HydrogenSuite",
            projectFolderName,
            exeName);

        var candidates = new List<string>
        {
            Path.Combine(baseDir, exeName),
            Path.Combine(baseDir, "..", projectFolderName, exeName),
            localStaging
        };

        // 2. Walk up from bin/x64/{Release|Debug}/net8.0-windows10.0.19041.0/win-x64 to solution root
        DirectoryInfo? dir = new(baseDir);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, projectFolderName, "bin", "x64", "Release", "net8.0-windows10.0.19041.0", "win-x64", exeName));
            candidates.Add(Path.Combine(dir.FullName, projectFolderName, "bin", "x64", "Debug", "net8.0-windows10.0.19041.0", "win-x64", exeName));
            candidates.Add(Path.Combine(dir.FullName, projectFolderName, exeName));
            dir = dir.Parent;
        }

        foreach (var c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // Ignore malformed relative traversal
            }
        }

        return null;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _serverCts;
            task = _serverTask;
            _serverCts = null;
            _serverTask = null;
        }
        try { cts?.Cancel(); } catch { }
        try { task?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        cts?.Dispose();
    }
}
