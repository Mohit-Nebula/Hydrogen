using System.Security.Cryptography;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Fast, low-RAM Duplicate &amp; Heavy File Finder using 2-step matching:
/// 1) Exact file size grouping, 2) 64 KB partial SHA-256 hash on size collisions.
/// </summary>
public sealed class DuplicateFinderService
{
    private const int PartialHashBytes = 64 * 1024;
    private const long HeavyFileThresholdBytes = 10L * 1024 * 1024;

    public Task<DuplicateScanResult> ScanFolderAsync(
        string folderPath,
        IProgress<int>? scannedProgress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanCore(new[] { folderPath }, scannedProgress, cancellationToken), cancellationToken);
    }

    public Task<DuplicateScanResult> ScanFoldersAsync(
        IEnumerable<string> folderPaths,
        IProgress<int>? scannedProgress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanCore(folderPaths, scannedProgress, cancellationToken), cancellationToken);
    }

    private static DuplicateScanResult ScanCore(
        IEnumerable<string> folderPaths,
        IProgress<int>? scannedProgress,
        CancellationToken cancellationToken)
    {
        var bySize = new Dictionary<long, List<FileInfo>>();
        var heavyFiles = new List<HeavyFileInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int scanned = 0;

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        foreach (var root in folderPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*", opts))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!seen.Add(fi.FullName))
                {
                    continue;
                }

                scanned++;
                if (scanned % 100 == 0)
                {
                    scannedProgress?.Report(scanned);
                }

                long len = fi.Length;
                if (len <= 0)
                {
                    continue;
                }

                if (!bySize.TryGetValue(len, out var bucket))
                {
                    bucket = new List<FileInfo>(1);
                    bySize[len] = bucket;
                }
                bucket.Add(fi);

                if (len >= HeavyFileThresholdBytes)
                {
                    heavyFiles.Add(new HeavyFileInfo
                    {
                        FullPath = fi.FullName,
                        Name = fi.Name,
                        Directory = fi.DirectoryName ?? string.Empty,
                        SizeBytes = len,
                        SizeDisplay = FileSystemService.FormatBytesCompact(len),
                        LastModified = fi.LastWriteTime
                    });
                }
            }
        }

        scannedProgress?.Report(scanned);

        var duplicateGroups = new List<DuplicateGroup>();
        byte[] readBuffer = new byte[PartialHashBytes];

        foreach (var kvp in bySize)
        {
            if (kvp.Value.Count < 2)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var byHash = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
            foreach (var fi in kvp.Value)
            {
                var hash = ComputePartialSha256(fi.FullName, readBuffer);
                if (hash is null)
                {
                    continue;
                }

                if (!byHash.TryGetValue(hash, out var list))
                {
                    list = new List<FileInfo>(2);
                    byHash[hash] = list;
                }
                list.Add(fi);
            }

            foreach (var hashGroup in byHash)
            {
                if (hashGroup.Value.Count < 2)
                {
                    continue;
                }

                var ordered = hashGroup.Value.OrderBy(f => f.CreationTimeUtc).ToList();
                var group = new DuplicateGroup
                {
                    SizeBytes = kvp.Key,
                    SizeDisplay = FileSystemService.FormatBytesCompact(kvp.Key),
                    PartialHash = hashGroup.Key[..12],
                    Files = ordered.Select((f, idx) => new DuplicateFileInfo
                    {
                        FullPath = f.FullName,
                        Name = f.Name,
                        Directory = f.DirectoryName ?? string.Empty,
                        SizeBytes = kvp.Key,
                        SizeDisplay = FileSystemService.FormatBytesCompact(kvp.Key),
                        LastModified = f.LastWriteTime,
                        IsCheckedForDeletion = idx > 0 // Keep oldest, pre-select duplicates
                    }).ToList()
                };
                duplicateGroups.Add(group);
            }
        }

        return new DuplicateScanResult
        {
            ScannedFiles = scanned,
            DuplicateGroups = duplicateGroups.OrderByDescending(g => g.SizeBytes * (g.Files.Count - 1)).ToList(),
            HeavyFiles = heavyFiles.OrderByDescending(h => h.SizeBytes).Take(50).ToList()
        };
    }

    private static string? ComputePartialSha256(string path, byte[] buffer)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                return null;
            }
            var hash = SHA256.HashData(buffer.AsSpan(0, read));
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }
}
