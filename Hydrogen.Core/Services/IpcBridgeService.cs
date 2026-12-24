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

    public const string ActionOpenPdfs = "OpenPdfs";
    public const string ActionRevealFolder = "RevealFolder";
    public const string ActionThemeChanged = "ThemeChanged";
    public const string ActionFocusWindow = "FocusWindow";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private CancellationTokenSource? _serverCts;
    private Task? _serverTask;
    private bool _disposed;

    public event EventHandler<IpcBridgeMessage>? MessageReceived;

    public void StartServer(string pipeName)
    {
        if (_disposed || _serverCts is not null) return;

        _serverCts = new CancellationTokenSource();
        var ct = _serverCts.Token;
        _serverTask = Task.Run(() => RunServerLoopAsync(pipeName, ct), ct);
    }

    private async Task RunServerLoopAsync(string pipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                string payload = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var msg = JsonSerializer.Deserialize<IpcBridgeMessage>(payload, JsonOpts);
                    if (msg is not null)
                    {
                        MessageReceived?.Invoke(this, msg);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient pipe reset; brief backoff before accepting next client
                try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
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

        var args = new List<string>(validPaths.Length + 2);
        foreach (var p in validPaths)
        {
            args.Add($"\"{p}\"");
        }
        if (targetPageIndex.HasValue && targetPageIndex.Value >= 0)
        {
            args.Add($"--page={targetPageIndex.Value}");
        }
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            args.Add($"--search=\"{searchQuery.Replace("\"", "")}\"");
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(' ', args),
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = true
        });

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

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"\"{folder}\"",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = true
        });

        return (true, "Launched Hydrogen to PDF folder");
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
        if (_disposed) return;
        _disposed = true;
        try { _serverCts?.Cancel(); } catch { }
        _serverCts?.Dispose();
        _serverCts = null;
    }
}
