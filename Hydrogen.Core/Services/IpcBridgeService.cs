using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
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
    private const int MaxPayloadBytes = 64 * 1024;
    private const int MaxPathsPerMessage = 64;

    private static readonly string UserPipeSuffix = BuildUserPipeSuffix();

    public static string UraniumDocsPipeName { get; } = $"HydrogenSuite_UraniumDocs_IPC_v1_{UserPipeSuffix}";
    public static string HydrogenPipeName { get; } = $"HydrogenSuite_Hydrogen_IPC_v1_{UserPipeSuffix}";

    public const string ActionOpenPdfs = "OpenPdfs";
    public const string ActionRevealFolder = "RevealFolder";
    public const string ActionThemeChanged = "ThemeChanged";
    public const string ActionFocusWindow = "FocusWindow";

    private static readonly HashSet<string> AllowedActions = new(StringComparer.Ordinal)
    {
        ActionOpenPdfs, ActionRevealFolder, ActionThemeChanged, ActionFocusWindow
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _serverCts;
    private Task? _serverTask;
    private int _disposed;

    public event EventHandler<IpcBridgeMessage>? MessageReceived;

    private static string BuildUserPipeSuffix()
    {
        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrWhiteSpace(sid))
            {
                return sid.Replace('-', '_');
            }
        }
        catch
        {
            // Fallback to username hash
        }
        return Environment.UserName.GetHashCode(StringComparison.OrdinalIgnoreCase).ToString("X8");
    }

    public void StartServer(string pipeName)
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _serverCts is not null) return;

            _serverCts = new CancellationTokenSource();
            var ct = _serverCts.Token;
            _serverTask = Task.Run(() => RunServerLoopAsync(pipeName, ct), ct);
        }
    }

    private async Task RunServerLoopAsync(string pipeName, CancellationToken ct)
    {
        int backoffMs = 120;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                backoffMs = 120;

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(5));

                string? payload = await ReadBoundedUtf8Async(server, MaxPayloadBytes, readCts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var msg = JsonSerializer.Deserialize<IpcBridgeMessage>(payload, JsonOpts);
                    if (IsValidMessage(msg))
                    {
                        MessageReceived?.Invoke(this, msg!);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Single client timed out; keep accepting new clients
            }
            catch
            {
                // Transient pipe reset; exponential backoff prevents CPU spin on persistent errors
                try { await Task.Delay(backoffMs, ct).ConfigureAwait(false); } catch { break; }
                backoffMs = Math.Min(2000, backoffMs * 2);
            }
        }
    }

    private static async Task<string?> ReadBoundedUtf8Async(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(4096, maxBytes));
        byte[] buffer = new byte[4096];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
            {
                return null; // Reject oversized payload
            }
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool IsValidMessage(IpcBridgeMessage? msg)
    {
        if (msg is null || string.IsNullOrWhiteSpace(msg.Action) || !AllowedActions.Contains(msg.Action))
        {
            return false;
        }
        if (msg.Paths is null || msg.Paths.Length > MaxPathsPerMessage)
        {
            return false;
        }
        return true;
    }

    public static async Task<bool> TrySendAsync(string pipeName, IpcBridgeMessage message, int timeoutMs = 450)
    {
        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutMs).ConfigureAwait(false);

            string json = JsonSerializer.Serialize(message, JsonOpts);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length > MaxPayloadBytes)
            {
                return false;
            }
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
            .Where(p => !string.IsNullOrWhiteSpace(p) &&
                        p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxPathsPerMessage)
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
            psi.ArgumentList.Add($"--search={searchQuery}");
        }

        using var proc = Process.Start(psi);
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

        string fullFolder = Path.GetFullPath(folder);
        bool sent = await TrySendAsync(HydrogenPipeName, new IpcBridgeMessage
        {
            Action = ActionRevealFolder,
            Paths = new[] { fullFolder }
        }).ConfigureAwait(false);

        if (sent)
        {
            return (true, "Revealed folder in running Hydrogen");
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
        psi.ArgumentList.Add(fullFolder);

        using var proc = Process.Start(psi);
        return (true, "Launched Hydrogen to PDF folder");
    }

    public static string? ResolveCompanionExecutable(string projectFolderName, string exeName)
    {
        string baseDir = AppContext.BaseDirectory;

        // 1. Direct sibling next to current executable or trusted staging folder %LocalAppData%\HydrogenSuite\<App>\<Exe>
        string localStaging = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HydrogenSuite",
            projectFolderName,
            exeName);

        var candidates = new List<string>
        {
            Path.Combine(baseDir, exeName),
            localStaging
        };

#if DEBUG
        // 2. Development builds only: walk up from bin/x64/{Release|Debug}/... to solution root
        candidates.Add(Path.Combine(baseDir, "..", projectFolderName, exeName));
        DirectoryInfo? dir = new(baseDir);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, projectFolderName, "bin", "x64", "Release", "net8.0-windows10.0.19041.0", "win-x64", exeName));
            candidates.Add(Path.Combine(dir.FullName, projectFolderName, "bin", "x64", "Debug", "net8.0-windows10.0.19041.0", "win-x64", exeName));
            candidates.Add(Path.Combine(dir.FullName, projectFolderName, exeName));
            dir = dir.Parent;
        }
#endif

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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        CancellationTokenSource? cts;
        Task? serverTask;
        lock (_lifecycleLock)
        {
            cts = _serverCts;
            serverTask = _serverTask;
            _serverCts = null;
            _serverTask = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { serverTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
            cts.Dispose();
        }
    }
}
