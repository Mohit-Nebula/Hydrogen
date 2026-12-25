using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Data.Pdf;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace Hydrogen;

public sealed partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;
    private readonly ShellThumbnailService _thumbnails;
    private readonly RamGovernorService _ramGovernor;
    private readonly UndoService _undoService;
    private readonly AutoWatchService _autoWatch;
    private readonly SpotlightSearchService _spotlight;
    private readonly DuplicateFinderService _duplicateFinder;
    private readonly PdfContentIndexService _pdfIndex;
    private readonly IpcBridgeService _ipcServer = new();
    private readonly AppSettings _settings;
    private readonly string? _initialFolderPath;
    private readonly WebHostBridge _bridge;
    private readonly SemaphoreSlim _thumbSemaphore = new(2, 2);
    private uint _webViewBrowserPid;

    private bool _webReady;
    private bool _disposed;
    private bool _wasMaximizedBeforeFullscreen = true;

    public MainWindow(
        DatabaseService database,
        FileSystemService fileSystem,
        ShellThumbnailService thumbnails,
        RamGovernorService ramGovernor,
        UndoService undoService,
        AutoWatchService autoWatch,
        SpotlightSearchService spotlight,
        DuplicateFinderService duplicateFinder,
        PdfContentIndexService pdfIndex,
        AppSettings settings,
        string? initialFolderPath = null)
    {
        _database = database;
        _fileSystem = fileSystem;
        _thumbnails = thumbnails;
        _ramGovernor = ramGovernor;
        _undoService = undoService;
        _autoWatch = autoWatch;
        _spotlight = spotlight;
        _duplicateFinder = duplicateFinder;
        _pdfIndex = pdfIndex;
        _settings = settings.Clone();
        _initialFolderPath = initialFolderPath;

        InitializeComponent();

        _bridge = new WebHostBridge(
            this,
            _database,
            _fileSystem,
            _thumbnails,
            _ramGovernor,
            _undoService,
            _autoWatch,
            _settings,
            PostJsonEvent);

        ConfigureFramelessWindow();
        HookEvents();

        _ = InitializeWebViewAsync();
        _ = Task.Run(() =>
        {
            _autoWatch.SetEnabled(_settings.AutoWatchEnabled);
            _ipcServer.StartServer(IpcBridgeService.HydrogenPipeName);
        });
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000).ConfigureAwait(false);
            await _spotlight.RebuildIndexAsync().ConfigureAwait(false);
        });
    }

    private void ConfigureFramelessWindow()
    {
        try
        {
            AppWindow.Resize(new SizeInt32(1320, 840));
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hydrogen.ico");
            if (File.Exists(icoPath))
            {
                AppWindow.SetIcon(icoPath);
            }

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                presenter.Maximize();
            }

            AppWindow.Changed += OnAppWindowChanged;
        }
        catch
        {
            // Ignore on older shells
        }
    }

    private void HookEvents()
    {
        _ramGovernor.MemoryUpdated += OnMemoryUpdated;
        _autoWatch.FileOrganized += OnAutoWatchFileOrganized;
        _ipcServer.MessageReceived += OnIpcMessageReceived;
        Closed += OnWindowClosed;
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hydrogen",
                "WebView2Profile");
            Directory.CreateDirectory(userDataDir);

            var envOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--js-flags=--max-old-space-size=300 --renderer-process-limit=1 " +
                    "--disable-background-networking --disable-default-apps --disable-extensions --disable-sync --disable-translate"
            };
            var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, userDataDir, envOptions);
            await ExplorerWebView.EnsureCoreWebView2Async(env);

            var core = ExplorerWebView.CoreWebView2;
            _webViewBrowserPid = core.BrowserProcessId;
            _ramGovernor.SetExtraFootprintProvider(GetWebViewFootprintBytes);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = true;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
#if !DEBUG
            core.Settings.AreDevToolsEnabled = false;
#endif

            string webDir = Path.Combine(AppContext.BaseDirectory, "Web");
            core.SetVirtualHostNameToFolderMapping(
                "hydrogen.local",
                webDir,
                CoreWebView2HostResourceAccessKind.DenyCors);

            core.AddWebResourceRequestedFilter("https://localimg.hydrogen/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnLocalImageRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;

            core.Navigate("https://hydrogen.local/hydrogen.html");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WebView2 init failed: {ex}");
        }
    }

    private static bool IsAllowedAppOrigin(string? uriString)
    {
        return Uri.TryCreate(uriString, UriKind.Absolute, out var uri) &&
               uri.Scheme == Uri.UriSchemeHttps &&
               uri.Host.Equals("hydrogen.local", StringComparison.OrdinalIgnoreCase);
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsAllowedAppOrigin(args.Uri))
        {
            args.Cancel = true;
        }
    }

    private void OnFrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsAllowedAppOrigin(args.Uri))
        {
            args.Cancel = true;
        }
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _webReady = true;
        PushWindowState();
        PostEvent("ramUpdate", _bridge.FormatMemoryStats(_ramGovernor.GetMemoryStats()));

        if (!string.IsNullOrWhiteSpace(_initialFolderPath) && Directory.Exists(_initialFolderPath))
        {
            PostEvent("revealFolder", new { path = Path.GetFullPath(_initialFolderPath) });
        }
    }

    private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (_disposed || !IsAllowedAppOrigin(args.Source))
            {
                return;
            }

            _ramGovernor.NotifyUserActivity();
            string raw = args.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            // CoreWebView2 returns JSON string literal if postMessage was passed a string
            if (raw.StartsWith('"'))
            {
                try
                {
                    raw = JsonSerializer.Deserialize<string>(raw) ?? raw;
                }
                catch
                {
                    // Use raw as-is
                }
            }

            string responseJson = await _bridge.HandleMessageAsync(raw).ConfigureAwait(false);
            PostJsonEvent(responseJson);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OnWebMessageReceived error: {ex.Message}");
        }
    }

    internal (bool isFullscreen, bool isMaximized) ToggleFullscreen()
    {
        bool currentlyFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        if (currentlyFull)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                p.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                if (_wasMaximizedBeforeFullscreen)
                {
                    p.Maximize();
                }
            }
        }
        else
        {
            _wasMaximizedBeforeFullscreen = AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }

        bool isFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        bool isMax = AppWindow.Presenter is OverlappedPresenter pNow && pNow.State == OverlappedPresenterState.Maximized;
        PushWindowState();
        return (isFull, isMax);
    }

    internal async Task ClearWebCacheAsync()
    {
        var tcs = new TaskCompletionSource<bool>();
        bool queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (ExplorerWebView?.CoreWebView2 is { } core)
                {
                    core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                    if (core.Profile is { } profile)
                    {
                        await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
                    }
                    bool isMin = AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized;
                    if (!isMin)
                    {
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                    }
                }
            }
            catch
            {
                // Ignore if profile unavailable
            }
            finally
            {
                tcs.TrySetResult(true);
            }
        });
        if (!queued)
        {
            tcs.TrySetResult(false);
        }
        await tcs.Task.ConfigureAwait(false);
    }

    private static readonly HashSet<string> AllowedLocalAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg", ".ico", ".tif", ".tiff", ".avif",
        ".pdf",
        ".mp4", ".m4v", ".webm", ".mov", ".mkv", ".avi", ".wmv",
        ".mp3", ".wav", ".ogg", ".m4a", ".aac", ".flac"
    };

    private void TrySetErrorResponse(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args, int status, string reason)
    {
        if (_disposed) return;
        try
        {
            args.Response = sender.Environment.CreateWebResourceResponse(null, status, reason, "X-Content-Type-Options: nosniff");
        }
        catch { }
    }

    private void OnLocalImageRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        try
        {
            var uri = new Uri(args.Request.Uri);
            string query = uri.Query.TrimStart('?');
            string? filePath = null;
            bool isThumb = false;
            bool isShellThumb = false;
            int? pdfPage = null;
            int maxWidth = 320;

            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var key = kv[0];
                var val = Uri.UnescapeDataString(kv[1]);
                if (key == "path") filePath = val;
                else if (key == "thumb") isThumb = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                else if (key == "shellthumb") isShellThumb = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                else if (key == "pdfpage" && int.TryParse(val, out int parsedPage)) pdfPage = Math.Max(0, parsedPage);
                else if (key == "w" && int.TryParse(val, out int parsedW)) maxWidth = Math.Clamp(parsedW, 100, 1400);
            }

            if (string.IsNullOrWhiteSpace(filePath) || filePath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                TrySetErrorResponse(sender, args, 403, "Forbidden");
                return;
            }

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(filePath);
            }
            catch
            {
                TrySetErrorResponse(sender, args, 400, "Bad Request");
                return;
            }

            if (!_bridge.IsAllowedLocalAssetPath(normalizedPath))
            {
                TrySetErrorResponse(sender, args, 403, "Forbidden");
                return;
            }

            if (!File.Exists(normalizedPath))
            {
                TrySetErrorResponse(sender, args, 404, "Not Found");
                return;
            }

            string ext = Path.GetExtension(normalizedPath).ToLowerInvariant();
            // Shell thumbnails are allowed for any enumerated local file icon; raw/image serving requires allowlisted media extension
            if (!isShellThumb && !AllowedLocalAssetExtensions.Contains(ext))
            {
                TrySetErrorResponse(sender, args, 403, "Forbidden");
                return;
            }

            string version;
            try
            {
                version = File.GetLastWriteTimeUtc(normalizedPath).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                version = "0";
            }

            if (pdfPage.HasValue && ext == ".pdf")
            {
                string cacheKey = $"pdf|{normalizedPath}|{version}|{pdfPage.Value}|{maxWidth}";
                if (_thumbnails.TryGetEncodedThumbnail(cacheKey, out var cachedBytes))
                {
                    var ms = new MemoryStream(cachedBytes, writable: false);
                    args.Response = sender.Environment.CreateWebResourceResponse(
                        ms.AsRandomAccessStream(),
                        200,
                        "OK",
                        "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                    return;
                }

                var deferral = args.GetDeferral();
                string capturedPath = normalizedPath;
                int capturedPage = pdfPage.Value;
                int capturedWidth = maxWidth;
                _ = Task.Run(async () =>
                {
                    byte[]? pdfBytes = await RenderPdfPageJpegAsync(capturedPath, capturedPage, capturedWidth).ConfigureAwait(false);
                    if (pdfBytes is { Length: > 0 })
                    {
                        _thumbnails.StoreEncodedThumbnail(cacheKey, pdfBytes);
                    }

                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (_disposed) return;
                            if (pdfBytes is { Length: > 0 })
                            {
                                var ms = new MemoryStream(pdfBytes, writable: false);
                                args.Response = sender.Environment.CreateWebResourceResponse(
                                    ms.AsRandomAccessStream(),
                                    200,
                                    "OK",
                                    "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                            }
                            else
                            {
                                TrySetErrorResponse(sender, args, 404, "Not Found");
                            }
                        }
                        catch
                        {
                            TrySetErrorResponse(sender, args, 500, "Error");
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    if (!queued) deferral.Complete();
                });
                return;
            }

            if (isShellThumb)
            {
                string cacheKey = $"shell|{normalizedPath}|{version}|{maxWidth}";
                if (_thumbnails.TryGetEncodedThumbnail(cacheKey, out var cachedBytes))
                {
                    var ms = new MemoryStream(cachedBytes, writable: false);
                    args.Response = sender.Environment.CreateWebResourceResponse(
                        ms.AsRandomAccessStream(),
                        200,
                        "OK",
                        "Content-Type: image/png\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                    return;
                }

                var deferral = args.GetDeferral();
                string capturedPath = normalizedPath;
                int capturedWidth = Math.Min(256, maxWidth);
                _ = Task.Run(async () =>
                {
                    byte[]? pngBytes = await RenderShellThumbnailPngAsync(capturedPath, capturedWidth).ConfigureAwait(false);
                    if (pngBytes is { Length: > 0 })
                    {
                        _thumbnails.StoreEncodedThumbnail(cacheKey, pngBytes);
                    }

                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (_disposed) return;
                            if (pngBytes is { Length: > 0 })
                            {
                                var ms = new MemoryStream(pngBytes, writable: false);
                                args.Response = sender.Environment.CreateWebResourceResponse(
                                    ms.AsRandomAccessStream(),
                                    200,
                                    "OK",
                                    "Content-Type: image/png\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                            }
                            else
                            {
                                TrySetErrorResponse(sender, args, 404, "Not Found");
                            }
                        }
                        catch
                        {
                            TrySetErrorResponse(sender, args, 500, "Error");
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    if (!queued) deferral.Complete();
                });
                return;
            }

            if (isThumb && ext is not ".svg" and not ".ico")
            {
                string cacheKey = $"{normalizedPath}|{version}|{maxWidth}";
                if (_thumbnails.TryGetEncodedThumbnail(cacheKey, out var cachedBytes))
                {
                    var ms = new MemoryStream(cachedBytes, writable: false);
                    args.Response = sender.Environment.CreateWebResourceResponse(
                        ms.AsRandomAccessStream(),
                        200,
                        "OK",
                        "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                    return;
                }

                var deferral = args.GetDeferral();
                string capturedPath = normalizedPath;
                int capturedWidth = maxWidth;
                _ = Task.Run(async () =>
                {
                    byte[]? thumbBytes = await CreateDownscaledJpegAsync(capturedPath, capturedWidth).ConfigureAwait(false);
                    if (thumbBytes is { Length: > 0 })
                    {
                        _thumbnails.StoreEncodedThumbnail(cacheKey, thumbBytes);
                    }

                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (_disposed) return;
                            if (thumbBytes is { Length: > 0 })
                            {
                                var ms = new MemoryStream(thumbBytes, writable: false);
                                args.Response = sender.Environment.CreateWebResourceResponse(
                                    ms.AsRandomAccessStream(),
                                    200,
                                    "OK",
                                    "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                            }
                            else
                            {
                                ServeRawFile(sender, args, capturedPath, ext);
                            }
                        }
                        catch
                        {
                            TrySetErrorResponse(sender, args, 500, "Error");
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    if (!queued) deferral.Complete();
                });
                return;
            }

            ServeRawFile(sender, args, normalizedPath, ext);
        }
        catch
        {
            TrySetErrorResponse(sender, args, 500, "Error");
        }
    }

    private static void ServeRawFile(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args, string filePath, string ext)
    {
        string mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".tif" or ".tiff" => "image/tiff",
            ".avif" => "image/avif",
            ".pdf" => "application/pdf",
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".wmv" => "video/x-ms-wmv",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".m4a" or ".aac" => "audio/mp4",
            ".flac" => "audio/flac",
            _ => "application/octet-stream"
        };

        string securityHeaders = ext == ".svg"
            ? "X-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; sandbox"
            : "X-Content-Type-Options: nosniff";

        var fi = new FileInfo(filePath);
        long totalLen = fi.Length;
        string? rangeHeader = null;
        try
        {
            if (args.Request.Headers.Contains("Range"))
            {
                rangeHeader = args.Request.Headers.GetHeader("Range");
            }
        }
        catch { }

        const long MaxRangeChunk = 4L * 1024 * 1024;
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && totalLen > 0)
        {
            var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
            var parts = spec.Split('-', 2);
            long start;
            long end;
            bool hasStart = long.TryParse(parts[0], out long parsedStart) && parsedStart >= 0;
            bool hasEnd = parts.Length == 2 && long.TryParse(parts[1], out long parsedEnd) && parsedEnd >= 0;

            if (!hasStart && hasEnd)
            {
                // Suffix range: bytes=-N
                long suffixLen = Math.Min(parsedEnd, totalLen);
                if (suffixLen <= 0)
                {
                    args.Response = sender.Environment.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\n{securityHeaders}");
                    return;
                }
                start = totalLen - suffixLen;
                end = totalLen - 1;
            }
            else if (hasStart)
            {
                if (parsedStart >= totalLen)
                {
                    args.Response = sender.Environment.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\n{securityHeaders}");
                    return;
                }
                start = parsedStart;
                end = hasEnd ? Math.Min(totalLen - 1, parsedEnd) : totalLen - 1;
                if (end < start)
                {
                    args.Response = sender.Environment.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\n{securityHeaders}");
                    return;
                }
                end = Math.Min(end, start + MaxRangeChunk - 1);
            }
            else
            {
                args.Response = sender.Environment.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\n{securityHeaders}");
                return;
            }

            int chunkLen = (int)(end - start + 1);
            byte[] buf = new byte[chunkLen];
            int read = 0;
            using (var rfs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                rfs.Seek(start, SeekOrigin.Begin);
                while (read < chunkLen)
                {
                    int n = rfs.Read(buf, read, chunkLen - read);
                    if (n <= 0) break;
                    read += n;
                }
            }

            if (read <= 0)
            {
                args.Response = sender.Environment.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\n{securityHeaders}");
                return;
            }

            if (read < chunkLen)
            {
                Array.Resize(ref buf, read);
                end = start + read - 1;
            }

            var ms = new MemoryStream(buf, writable: false);
            args.Response = sender.Environment.CreateWebResourceResponse(
                ms.AsRandomAccessStream(),
                206,
                "Partial Content",
                $"Content-Type: {mime}\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{totalLen}\r\nContent-Length: {buf.Length}\r\n{securityHeaders}\r\nCache-Control: no-store");
            return;
        }

        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        args.Response = sender.Environment.CreateWebResourceResponse(
            fs.AsRandomAccessStream(),
            200,
            "OK",
            $"Content-Type: {mime}\r\nAccept-Ranges: bytes\r\nContent-Length: {totalLen}\r\n{securityHeaders}\r\nCache-Control: no-store");
    }

    private async Task<byte[]?> RenderPdfPageJpegAsync(string filePath, int pageIndex, int maxWidth)
    {
        await _thumbSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ras = fs.AsRandomAccessStream();
            var doc = await PdfDocument.LoadFromStreamAsync(ras);
            if (pageIndex < 0 || pageIndex >= doc.PageCount) return null;

            using var page = doc.GetPage((uint)pageIndex);
            using var outStream = new InMemoryRandomAccessStream();
            uint targetW = (uint)Math.Clamp(maxWidth, 120, 1400);
            double aspect = page.Size.Width > 0 ? page.Size.Height / page.Size.Width : 1.414;
            uint targetH = (uint)Math.Max(120, Math.Round(targetW * aspect));
            var opts = new PdfPageRenderOptions
            {
                DestinationWidth = targetW,
                DestinationHeight = targetH,
                BitmapEncoderId = BitmapEncoder.JpegEncoderId,
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };
            await page.RenderToStreamAsync(outStream, opts);

            int len = (int)outStream.Size;
            if (len <= 0) return null;
            byte[] bytes = new byte[len];
            outStream.Seek(0);
            await outStream.ReadAsync(bytes.AsBuffer(), (uint)len, InputStreamOptions.None);
            return bytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            _thumbSemaphore.Release();
        }
    }

    private async Task<byte[]?> RenderShellThumbnailPngAsync(string filePath, int maxDim)
    {
        await _thumbSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            using var lease = await _thumbnails.GetThumbnailAsync(filePath, maxDim).ConfigureAwait(false);
            if (lease is null) return null;
            if (lease.Width <= 0 || lease.Height <= 0 || lease.Pixels.Length <= 0) return null;

            byte[] pixels = lease.Pixels.ToArray();
            using var outStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                (uint)lease.Width,
                (uint)lease.Height,
                96,
                96,
                pixels);
            await encoder.FlushAsync();

            int len = (int)outStream.Size;
            if (len <= 0) return null;
            byte[] pngBytes = new byte[len];
            outStream.Seek(0);
            await outStream.ReadAsync(pngBytes.AsBuffer(), (uint)len, InputStreamOptions.None);
            return pngBytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            _thumbSemaphore.Release();
        }
    }

    private async Task<byte[]?> CreateDownscaledJpegAsync(string filePath, int maxDim)
    {
        await _thumbSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ras = fs.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras);

            uint origW = decoder.PixelWidth;
            uint origH = decoder.PixelHeight;
            if (origW == 0 || origH == 0) return null;

            double scale = Math.Min(1.0, (double)maxDim / Math.Max(origW, origH));
            uint targetW = Math.Max(1, (uint)Math.Round(origW * scale));
            uint targetH = Math.Max(1, (uint)Math.Round(origH * scale));

            using var outStream = new InMemoryRandomAccessStream();
            var propSet = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(0.80f, Windows.Foundation.PropertyType.Single) }
            };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream, propSet);
            var transform = new BitmapTransform
            {
                ScaledWidth = targetW,
                ScaledHeight = targetH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] pixels = pixelData.DetachPixelData();
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                targetW,
                targetH,
                96,
                96,
                pixels);
            await encoder.FlushAsync();

            int len = (int)outStream.Size;
            byte[] jpegBytes = new byte[len];
            outStream.Seek(0);
            await outStream.ReadAsync(jpegBytes.AsBuffer(), (uint)len, InputStreamOptions.None);
            return jpegBytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            _thumbSemaphore.Release();
        }
    }

    private void OnMemoryUpdated(object? sender, MemoryStats stats)
    {
        if (_disposed || !_webReady) return;
        PostEvent("ramUpdate", _bridge.FormatMemoryStats(stats));
    }

    private void SetWebViewMemoryTarget(bool low)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                if (ExplorerWebView?.CoreWebView2 is { } core)
                {
                    core.MemoryUsageTargetLevel = low
                        ? CoreWebView2MemoryUsageTargetLevel.Low
                        : CoreWebView2MemoryUsageTargetLevel.Normal;
                }
            }
            catch
            {
                // Ignore if WebView2 not ready
            }
        });
    }

    private long GetWebViewFootprintBytes()
    {
        if (_webViewBrowserPid == 0) return 0;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)_webViewBrowserPid);
            return proc.WorkingSet64;
        }
        catch
        {
            return 0;
        }
    }

    private void OnAutoWatchFileOrganized(object? sender, AutoWatchHistoryEntry entry)
    {
        if (_disposed || !_webReady) return;
        PostEvent("watcherOrganized", _bridge.FormatHistoryEntry(entry));
        _ = Task.Run(() => _spotlight.RebuildIndexAsync());
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender.Presenter is OverlappedPresenter overlapped)
        {
            bool minimized = overlapped.State == OverlappedPresenterState.Minimized;
            _ramGovernor.SetMinimized(minimized);
            SetWebViewMemoryTarget(minimized);
            if (args.DidSizeChange || args.DidPresenterChange)
            {
                PushWindowState();
            }
        }
        else if (args.DidPresenterChange)
        {
            PushWindowState();
        }
    }

    private void PushWindowState()
    {
        if (_disposed || !_webReady) return;
        bool isMax = AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized;
        bool isFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        PostEvent("windowState", new { isMaximized = isMax, isFullscreen = isFull });
    }

    private void OnIpcMessageReceived(object? sender, IpcBridgeMessage msg)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (msg.Action)
            {
                case IpcBridgeService.ActionRevealFolder:
                    if (msg.Paths.Length > 0 && Directory.Exists(msg.Paths[0]))
                    {
                        PostEvent("revealFolder", new { path = msg.Paths[0] });
                    }
                    BringWindowToFront();
                    break;

                case IpcBridgeService.ActionFocusWindow:
                    BringWindowToFront();
                    break;
            }
        });
    }

    private void BringWindowToFront()
    {
        try
        {
            WindowFocusHelper.BringToForeground(WindowNative.GetWindowHandle(this));
            Activate();
        }
        catch
        {
            // Ignore focus restrictions
        }
    }

    private void PostEvent(string eventName, object data)
    {
        string json = JsonSerializer.Serialize(new
        {
            @event = eventName,
            data
        }, JsonOptions);
        PostJsonEvent(json);
    }

    private void PostJsonEvent(string json)
    {
        if (_disposed) return;

        void Dispatch()
        {
            if (_disposed) return;
            try
            {
                ExplorerWebView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch
            {
                // Ignore during shutdown
            }
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            Dispatch();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Dispatch);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _disposed = true;
        _ramGovernor.MemoryUpdated -= OnMemoryUpdated;
        _autoWatch.FileOrganized -= OnAutoWatchFileOrganized;
        _ipcServer.MessageReceived -= OnIpcMessageReceived;
        _ipcServer.Dispose();
        _thumbSemaphore.Dispose();

        try
        {
            if (ExplorerWebView.CoreWebView2 is not null)
            {
                ExplorerWebView.CoreWebView2.WebResourceRequested -= OnLocalImageRequested;
                ExplorerWebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                ExplorerWebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
            }
            ExplorerWebView.Close();
        }
        catch
        {
            // Ignore cleanup errors on exit
        }
    }
}
