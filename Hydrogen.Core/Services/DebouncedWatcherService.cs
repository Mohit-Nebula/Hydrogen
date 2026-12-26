namespace Hydrogen.Core.Services;

/// <summary>
/// Zero-polling FileSystemWatcher wrapper with a 200ms debounce window
/// so bulk file copies or saves refresh the UI smoothly.
/// </summary>
public sealed class DebouncedWatcherService : IDisposable
{
    private readonly object _gate = new();
    private readonly int _debounceMs;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private string? _watchedPath;
    private bool _disposed;

    public DebouncedWatcherService(int debounceMs = 200)
    {
        _debounceMs = Math.Max(50, debounceMs);
    }

    public event EventHandler<string>? FolderChanged;

    public void Watch(string? folderPath)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            StopInternal();

            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return;
            }

            try
            {
                var watcher = new FileSystemWatcher(folderPath)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName
                                 | NotifyFilters.DirectoryName
                                 | NotifyFilters.Size
                                 | NotifyFilters.LastWrite
                                 | NotifyFilters.Attributes,
                    InternalBufferSize = 32 * 1024
                };

                watcher.Created += OnFsEvent;
                watcher.Deleted += OnFsEvent;
                watcher.Changed += OnFsEvent;
                watcher.Renamed += OnFsRenamed;
                watcher.Error += OnFsError;
                watcher.EnableRaisingEvents = true;

                _watcher = watcher;
                _watchedPath = folderPath;
            }
            catch
            {
                // Ignore watch errors on virtual/restricted folders
                StopInternal();
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopInternal();
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => ScheduleDebounce();
    private void OnFsRenamed(object sender, RenamedEventArgs e) => ScheduleDebounce();
    private void OnFsError(object sender, ErrorEventArgs e)
    {
        string? path;
        lock (_gate)
        {
            path = _watchedPath;
        }
        if (!string.IsNullOrWhiteSpace(path) && !_disposed)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(350).ConfigureAwait(false);
                if (!_disposed && Directory.Exists(path))
                {
                    Watch(path);
                    ScheduleDebounce();
                }
            });
        }
    }

    private void ScheduleDebounce()
    {
        lock (_gate)
        {
            if (_disposed || _watchedPath is null)
            {
                return;
            }

            _debounceTimer ??= new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        string? path;
        lock (_gate)
        {
            if (_disposed || _watchedPath is null)
            {
                return;
            }
            path = _watchedPath;
        }

        FolderChanged?.Invoke(this, path);
    }

    private void StopInternal()
    {
        _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFsEvent;
            _watcher.Deleted -= OnFsEvent;
            _watcher.Changed -= OnFsEvent;
            _watcher.Renamed -= OnFsRenamed;
            _watcher.Error -= OnFsError;
            _watcher.Dispose();
            _watcher = null;
        }
        _watchedPath = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            StopInternal();
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}
