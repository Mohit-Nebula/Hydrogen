using System.Collections.Concurrent;
using System.Text;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;

namespace Hydrogen.Core.Services;

/// <summary>
/// Throttled single-worker offline PDF content indexer backed by SQLite FTS5.
/// Serializes PDFium access via PdfiumService.GlobalPdfGate and immediately closes every
/// FPDF_TEXTPAGE, FPDF_PAGE, and FPDF_DOCUMENT handle so Intel i3 RAM and CPU remain flat.
/// </summary>
public sealed class PdfContentIndexService : IDisposable
{
    private const int CloudPlaceholderMask = NativeMethods.FILE_ATTRIBUTE_OFFLINE | NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;

    private readonly DatabaseService _database;
    private readonly SemaphoreSlim _workerGate = new(1, 1);
    private readonly ConcurrentQueue<(string Path, bool Force)> _queue = new();
    private readonly ConcurrentDictionary<string, byte> _queuedSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _drainLock = new();
    private Task? _drainTask;
    private int _isDraining;
    private int _disposed;

    public PdfContentIndexService(DatabaseService database)
    {
        _database = database;
        PdfiumService.AcquireLibrary();
    }

    public event EventHandler<string>? IndexUpdated;

    public void EnqueueFile(string pdfPath, bool force = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(pdfPath)) return;
        if (!pdfPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(pdfPath);
        }
        catch
        {
            return;
        }

        if (_queuedSet.TryAdd(fullPath, 0))
        {
            _queue.Enqueue((fullPath, force));
            TriggerDrain();
        }
    }

    public Task<int> EnqueueFolderAsync(string folderPath, bool recursive = true, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || !Directory.Exists(folderPath))
        {
            return Task.FromResult(0);
        }

        return Task.Run(() =>
        {
            int count = 0;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folderPath, "*.pdf", new EnumerationOptions
                {
                    RecurseSubdirectories = recursive,
                    IgnoreInaccessible = true
                });
            }
            catch
            {
                return 0;
            }

            foreach (var file in files)
            {
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) break;
                EnqueueFile(file);
                count++;
            }
            return count;
        }, cancellationToken);
    }

    private void TriggerDrain()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _isDraining, 1, 0) != 0)
        {
            return;
        }

        lock (_drainLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _isDraining, 0);
                return;
            }
            _drainTask = Task.Run(DrainQueueAsync);
        }
    }

    private async Task DrainQueueAsync()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && !_lifetimeCts.IsCancellationRequested && _queue.TryDequeue(out var item))
            {
                _queuedSet.TryRemove(item.Path, out _);

                await _workerGate.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
                try
                {
                    await IndexSinglePdfCoreAsync(item.Path, item.Force, _lifetimeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    // Skip unreadable/corrupted PDFs without halting background indexing
                }
                finally
                {
                    try { _workerGate.Release(); } catch (ObjectDisposedException) { }
                }

                await Task.Delay(35, _lifetimeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown
        }
        catch (ObjectDisposedException)
        {
            // Shutdown
        }
        finally
        {
            Interlocked.Exchange(ref _isDraining, 0);
            if (Volatile.Read(ref _disposed) == 0 && !_queue.IsEmpty)
            {
                TriggerDrain();
            }
        }
    }

    private async Task IndexSinglePdfCoreAsync(string filePath, bool force, CancellationToken ct)
    {
        if (!File.Exists(filePath)) return;

        try
        {
            var attrs = (int)File.GetAttributes(filePath);
            if ((attrs & CloudPlaceholderMask) != 0) return;
        }
        catch
        {
            return;
        }

        string writeUtc = File.GetLastWriteTimeUtc(filePath).ToString("O");
        if (!force)
        {
            var existing = _database.GetPdfIndexedFileWriteUtc(filePath);
            if (string.Equals(existing, writeUtc, StringComparison.Ordinal))
            {
                return;
            }
        }

        var pages = new List<(int PageIndex, string PageText)>();
        int pageCount = 0;

        await PdfiumService.GlobalPdfGate.WaitAsync(ct).ConfigureAwait(false);
        IntPtr doc = IntPtr.Zero;
        bool gateHeld = true;
        try
        {
            doc = PdfiumNative.FPDF_LoadDocument(filePath, null);
            if (doc == IntPtr.Zero) return;
            pageCount = PdfiumNative.FPDF_GetPageCount(doc);
        }
        catch
        {
            if (doc != IntPtr.Zero)
            {
                PdfiumNative.FPDF_CloseDocument(doc);
                doc = IntPtr.Zero;
            }
            throw;
        }
        finally
        {
            if (gateHeld)
            {
                PdfiumService.GlobalPdfGate.Release();
                gateHeld = false;
            }
        }

        if (doc == IntPtr.Zero) return;

        try
        {
            for (int p = 0; p < pageCount; p++)
            {
                ct.ThrowIfCancellationRequested();

                await PdfiumService.GlobalPdfGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(doc, p);
                    if (page == IntPtr.Zero) continue;
                    IntPtr textPage = IntPtr.Zero;
                    try
                    {
                        textPage = PdfiumNative.FPDFText_LoadPage(page);
                        if (textPage == IntPtr.Zero) continue;

                        int charCount = PdfiumNative.FPDFText_CountChars(textPage);
                        if (charCount <= 0) continue;

                        int cap = Math.Min(charCount, 65536);
                        ushort[] buf = new ushort[cap + 2];
                        int written = PdfiumNative.FPDFText_GetText(textPage, 0, cap, buf);
                        if (written > 0)
                        {
                            var sb = new StringBuilder(Math.Min(written, cap));
                            for (int i = 0; i < written && i < buf.Length; i++)
                            {
                                ushort ch = buf[i];
                                if (ch == 0) break;
                                sb.Append((char)ch);
                            }

                            string text = sb.ToString().Trim();
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                pages.Add((p, text));
                            }
                        }
                    }
                    finally
                    {
                        if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
                finally
                {
                    PdfiumService.GlobalPdfGate.Release();
                }

                // Low-CPU yield between pages so foreground UI & rendering stay snappy
                await Task.Delay(12, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await PdfiumService.GlobalPdfGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (doc != IntPtr.Zero)
                {
                    PdfiumNative.FPDF_CloseDocument(doc);
                }
            }
            finally
            {
                PdfiumService.GlobalPdfGate.Release();
            }
        }

        _database.UpsertPdfContentPages(filePath, writeUtc, pageCount, pages);
        IndexUpdated?.Invoke(this, filePath);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Task? drain;
        lock (_drainLock)
        {
            drain = _drainTask;
        }

        try { _lifetimeCts.Cancel(); } catch { }
        try { drain?.Wait(TimeSpan.FromSeconds(3)); } catch { }

        bool completed = drain is null || drain.IsCompleted;
        if (completed)
        {
            _lifetimeCts.Dispose();
            _workerGate.Dispose();
        }
        PdfiumService.ReleaseLibrary();
    }
}
