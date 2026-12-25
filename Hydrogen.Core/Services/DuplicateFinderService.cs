using System.Security.Cryptography;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Fast, low-RAM Duplicate &amp; Heavy File Finder using 3-step verified matching:
/// 1) Exact file size grouping, 2) 64 KB partial SHA-256 bucketing, 3) Full-file SHA-256 confirmation.
/// </summary>
public sealed class DuplicateFinderService
{
    private const int PartialHashBytes = 64 * 1024;
    private const int FullHashChunkBytes = 1024 * 1024;
    private const long HeavyFileThresholdBytes = 10L * 1024 * 1024;
    private const int CloudPlaceholderMask =
        Interop.NativeMethods.FILE_ATTRIBUTE_OFFLINE |
        Interop.NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS |
        Interop.NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN;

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
        var snapshot = folderPaths.ToList();
        return Task.Run(() => ScanCore(snapshot, scannedProgress, cancellationToken), cancellationToken);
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
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint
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

                long len;
                DateTime lastWrite;
                try
                {
                    if (((int)fi.Attributes & CloudPlaceholderMask) != 0)
                    {
                        continue;
                    }
                    len = fi.Length;
                    lastWrite = fi.LastWriteTime;
                }
                catch
                {
                    continue;
                }

                scanned++;
                if (scanned % 100 == 0)
                {
                    scannedProgress?.Report(scanned);
                }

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
                        LastModified = lastWrite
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

            var byPartialHash = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
            foreach (var fi in kvp.Value)
            {
                var hash = ComputePartialSha256(fi.FullName, kvp.Key, readBuffer);
                if (hash is null)
                {
                    continue;
                }

                if (!byPartialHash.TryGetValue(hash, out var list))
                {
                    list = new List<FileInfo>(2);
                    byPartialHash[hash] = list;
                }
                list.Add(fi);
            }

            foreach (var partialGroup in byPartialHash)
            {
                if (partialGroup.Value.Count < 2)
                {
                    continue;
                }

                // Stage 3: Confirm byte identity with full-file SHA-256 before flagging or pre-checking for deletion.
                var byFullHash = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                foreach (var fi in partialGroup.Value)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? fullHash = kvp.Key <= PartialHashBytes
                        ? partialGroup.Key
                        : ComputeFullSha256(fi.FullName, kvp.Key, cancellationToken);

                    if (fullHash is null)
                    {
                        continue;
                    }

                    if (!byFullHash.TryGetValue(fullHash, out var fullList))
                    {
                        fullList = new List<FileInfo>(2);
                        byFullHash[fullHash] = fullList;
                    }
                    fullList.Add(fi);
                }

                foreach (var fullGroup in byFullHash)
                {
                    if (fullGroup.Value.Count < 2)
                    {
                        continue;
                    }

                    var ordered = fullGroup.Value
                        .OrderBy(f =>
                        {
                            try { return f.CreationTimeUtc; } catch { return DateTime.MaxValue; }
                        })
                        .ToList();

                    var group = new DuplicateGroup
                    {
                        SizeBytes = kvp.Key,
                        SizeDisplay = FileSystemService.FormatBytesCompact(kvp.Key),
                        PartialHash = fullGroup.Key[..12],
                        Files = ordered.Select((f, idx) =>
                        {
                            DateTime mtime = DateTime.MinValue;
                            try { mtime = f.LastWriteTime; } catch { }
                            return new DuplicateFileInfo
                            {
                                FullPath = f.FullName,
                                Name = f.Name,
                                Directory = f.DirectoryName ?? string.Empty,
                                SizeBytes = kvp.Key,
                                SizeDisplay = FileSystemService.FormatBytesCompact(kvp.Key),
                                LastModified = mtime,
                                IsCheckedForDeletion = idx > 0 // Keep oldest, pre-select verified duplicates
                            };
                        }).ToList()
                    };
                    duplicateGroups.Add(group);
                }
            }
        }

        return new DuplicateScanResult
        {
            ScannedFiles = scanned,
            DuplicateGroups = duplicateGroups.OrderByDescending(g => g.SizeBytes * (g.Files.Count - 1)).ToList(),
            HeavyFiles = heavyFiles.OrderByDescending(h => h.SizeBytes).Take(50).ToList()
        };
    }

    private static string? ComputePartialSha256(string path, long expectedLength, byte[] buffer)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length != expectedLength)
            {
                return null;
            }

            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int n = fs.Read(buffer, totalRead, buffer.Length - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }

            if (totalRead <= 0)
            {
                return null;
            }
            var hash = SHA256.HashData(buffer.AsSpan(0, totalRead));
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    private static string? ComputeFullSha256(string path, long expectedLength, CancellationToken cancellationToken)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FullHashChunkBytes);
            if (fs.Length != expectedLength)
            {
                return null;
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] chunk = new byte[Math.Min(FullHashChunkBytes, (int)Math.Min(int.MaxValue, expectedLength))];
            int read;
            while ((read = fs.Read(chunk, 0, chunk.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha.AppendData(chunk, 0, read);
            }

            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
