using Hydrogen.Core.Data;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Indexes filenames across watched, pinned, and study vault folders into SQLite FTS5
/// for instant Spotlight (Alt+Space) search.
/// </summary>
public sealed class SpotlightSearchService
{
    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;
    private int _isIndexing;

    public SpotlightSearchService(DatabaseService database, FileSystemService fileSystem)
    {
        _database = database;
        _fileSystem = fileSystem;
    }

    public IReadOnlyList<SpotlightSearchResult> Search(string query, int limit = 40)
    {
        return _database.QuerySpotlightIndex(query, limit);
    }

    public async Task<int> RebuildIndexAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _isIndexing, 1, 0) != 0)
        {
            return 0;
        }

        try
        {
            return await Task.Run(() => BuildIndexCore(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _isIndexing, 0);
        }
    }

    private int BuildIndexCore(CancellationToken cancellationToken)
    {
        var roots = new List<(string Path, string VaultName)>();

        var vault = _database.DefaultStudyVaultRoot;
        if (Directory.Exists(vault))
        {
            roots.Add((vault, "Study Vault"));
        }

        foreach (var src in _database.GetAutoWatchSources())
        {
            if (Directory.Exists(src.FolderPath))
            {
                roots.Add((src.FolderPath, Path.GetFileName(src.FolderPath) is { Length: > 0 } n ? n : src.FolderPath));
            }
        }

        foreach (var pin in _database.GetPinnedFolders())
        {
            if (Directory.Exists(pin.Path))
            {
                roots.Add((pin.Path, pin.DisplayName));
            }
        }

        var pics = _fileSystem.GetPicturesPath();
        if (Directory.Exists(pics))
        {
            roots.Add((pics, "Pictures"));
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<SpotlightSearchResult>(1024);

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        bool capReached = false;
        foreach (var (rootPath, vaultName) in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (capReached) break;

            try
            {
                foreach (var entry in new DirectoryInfo(rootPath).EnumerateFileSystemInfos("*", opts))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!seenPaths.Add(entry.FullName))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo di)
                    {
                        entries.Add(new SpotlightSearchResult
                        {
                            FileName = di.Name,
                            FullPath = di.FullName,
                            VaultName = vaultName,
                            Kind = "FOLDER",
                            SizeBytes = 0
                        });
                    }
                    else if (entry is FileInfo fi)
                    {
                        long len;
                        try
                        {
                            len = fi.Length;
                        }
                        catch
                        {
                            continue;
                        }
                        entries.Add(new SpotlightSearchResult
                        {
                            FileName = fi.Name,
                            FullPath = fi.FullName,
                            VaultName = vaultName,
                            Kind = string.IsNullOrEmpty(fi.Extension) ? "FILE" : fi.Extension.TrimStart('.').ToUpperInvariant(),
                            SizeBytes = len
                        });
                    }

                    if (entries.Count >= 15000)
                    {
                        capReached = true;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip inaccessible root
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        _database.ReplaceSpotlightIndex(entries);
        return entries.Count;
    }
}
