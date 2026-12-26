using System.Buffers;
using System.Security.Cryptography;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Accurate, low-RAM Duplicate &amp; Heavy File Finder using 3-stage matching:
/// 1) Exact file size grouping, 2) 64 KB partial SHA-256 hash, 3) Full-file streaming SHA-256 hash.
/// Skips reparse points and OneDrive cloud placeholders to prevent infinite loops or unwanted downloads.
/// </summary>
public sealed class DuplicateFinderService
{
    private const int PartialHashBytes = 64 * 1024;
    private const int FullHashChunkBytes = 256 * 1024;
    private const long HeavyFileThresholdBytes = 10L * 1024 * 1024;
    private const int CloudPlaceholderMask =
        NativeMethods.FILE_ATTRIBUTE_OFFLINE |
        NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS |
        NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN;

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

                // Skip OneDrive / cloud-only placeholders so scanning never hydrates files
                try
                {
                    if (((int)fi.Attributes & CloudPlaceholderMask) != 0)
                    {
                        continue;
                    }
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

                long len;
                try
                {
                    len = fi.Length;
                }
                catch
                {
                    continue;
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

            // Stage 2: 64 KB head hash
            var byPartialHash = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
            foreach (var fi in kvp.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var partialHash = ComputePartialSha256(fi.FullName, readBuffer);
                if (partialHash is null)
                {
                    continue;
                }

                if (!byPartialHash.TryGetValue(partialHash, out var list))
                {
                    list = new List<FileInfo>(2);
                    byPartialHash[partialHash] = list;
                }
                list.Add(fi);
            }

            // Stage 3: Full-file streaming SHA-256 for true collision confirmation
            foreach (var partialGroup in byPartialHash)
            {
                if (partialGroup.Value.Count < 2)
                {
                    continue;
                }

                var byFullHash = kvp.Key <= PartialHashBytes
                    ? new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal) { [partialGroup.Key] = partialGroup.Value }
                    : ComputeFullHashGroups(partialGroup.Value, cancellationToken);

                foreach (var hashGroup in byFullHash)
                {
                    if (hashGroup.Value.Count < 2)
                    {
                        continue;
                    }

                    // Keep oldest LastWriteTimeUtc first; never auto-delete without explicit user confirmation
                    var ordered = hashGroup.Value
                        .OrderBy(f => f.LastWriteTimeUtc)
                        .ThenBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                        .ToList();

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
                            IsCheckedForDeletion = false // Safe default: user explicitly chooses which copies to trash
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

    private static Dictionary<string, List<FileInfo>> ComputeFullHashGroups(
        List<FileInfo> candidates,
        CancellationToken cancellationToken)
    {
        var byFullHash = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(FullHashChunkBytes);
        try
        {
            foreach (var fi in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullHash = ComputeFullSha256(fi.FullName, chunk, cancellationToken);
                if (fullHash is null)
                {
                    continue;
                }

                if (!byFullHash.TryGetValue(fullHash, out var list))
                {
                    list = new List<FileInfo>(2);
                    byFullHash[fullHash] = list;
                }
                list.Add(fi);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return byFullHash;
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

    private static string? ComputeFullSha256(string path, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FullHashChunkBytes, FileOptions.SequentialScan);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hasher.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hasher.GetHashAndReset());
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
