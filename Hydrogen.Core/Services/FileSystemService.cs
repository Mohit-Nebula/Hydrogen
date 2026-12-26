using System.Diagnostics;
using System.Runtime.InteropServices;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Fast, low-allocation file enumeration, special folder discovery, and basic Shell file actions.
/// </summary>
public sealed class FileSystemService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".heic", ".avif", ".svg"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".txt", ".md", ".rtf", ".xls", ".xlsx", ".csv", ".ppt", ".pptx"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz"
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".xaml", ".json", ".xml", ".py", ".js", ".ts", ".html", ".css", ".sql", ".cpp", ".h", ".ps1"
    };

    private static readonly NaturalNameComparer NaturalComparer = new();

    public string GetDownloadsPath()
    {
        IntPtr pszPath = IntPtr.Zero;
        try
        {
            int hr = NativeMethods.SHGetKnownFolderPath(NativeMethods.FOLDERID_Downloads, 0, IntPtr.Zero, out pszPath);
            if (hr == 0 && pszPath != IntPtr.Zero)
            {
                var path = Marshal.PtrToStringUni(pszPath);
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    return path;
                }
            }
        }
        finally
        {
            if (pszPath != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pszPath);
            }
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(fallback) ? fallback : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public string GetPicturesPath()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrWhiteSpace(pictures) && Directory.Exists(pictures))
        {
            return pictures;
        }
        var userPictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        return Directory.Exists(userPictures) ? userPictures : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public string? GetScreenshotsPath()
    {
        foreach (var dir in GetAllScreenshotsRoots())
        {
            return dir;
        }
        return null;
    }

    public IReadOnlyList<string> GetAllPicturesRoots()
    {
        var candidates = new List<string>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        var oneDriveCommercial = Environment.GetEnvironmentVariable("OneDriveCommercial");
        var oneDriveConsumer = Environment.GetEnvironmentVariable("OneDriveConsumer");

        void TryAdd(string? p)
        {
            if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p)) return;
            var full = Path.GetFullPath(p).TrimEnd('\\');
            if (!candidates.Any(c => string.Equals(c.TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Add(p);
            }
        }

        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        TryAdd(Path.Combine(userProfile, "Pictures"));
        TryAdd(Path.Combine(userProfile, "OneDrive", "Pictures"));
        if (!string.IsNullOrWhiteSpace(oneDrive)) TryAdd(Path.Combine(oneDrive, "Pictures"));
        if (!string.IsNullOrWhiteSpace(oneDriveConsumer)) TryAdd(Path.Combine(oneDriveConsumer, "Pictures"));
        if (!string.IsNullOrWhiteSpace(oneDriveCommercial)) TryAdd(Path.Combine(oneDriveCommercial, "Pictures"));

        return candidates;
    }

    public IReadOnlyList<string> GetAllScreenshotsRoots()
    {
        var candidates = new List<string>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        var oneDriveConsumer = Environment.GetEnvironmentVariable("OneDriveConsumer");

        void TryAdd(string? p)
        {
            if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p)) return;
            var full = Path.GetFullPath(p).TrimEnd('\\');
            if (!candidates.Any(c => string.Equals(c.TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Add(p);
            }
        }

        TryAdd(Path.Combine(GetPicturesPath(), "Screenshots"));
        TryAdd(Path.Combine(userProfile, "Pictures", "Screenshots"));
        TryAdd(Path.Combine(userProfile, "OneDrive", "Pictures", "Screenshots"));
        if (!string.IsNullOrWhiteSpace(oneDrive)) TryAdd(Path.Combine(oneDrive, "Pictures", "Screenshots"));
        if (!string.IsNullOrWhiteSpace(oneDriveConsumer)) TryAdd(Path.Combine(oneDriveConsumer, "Pictures", "Screenshots"));

        return candidates;
    }

    public bool HasDriveD() => Directory.Exists(@"D:\");

    public IReadOnlyList<FileItem> GetDirectoryContents(string path, CancellationToken cancellationToken = default)
    {
        if (string.Equals(path, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase))
        {
            return GetDrives();
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return Array.Empty<FileItem>();
        }

        if (path.Length == 2 && path[1] == ':')
        {
            path += "\\";
        }

        if (!Directory.Exists(path))
        {
            return Array.Empty<FileItem>();
        }

        var folders = new List<FileItem>();
        var files = new List<FileItem>();

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System,
            ReturnSpecialDirectories = false
        };

        var dirInfo = new DirectoryInfo(path);
        foreach (var entry in dirInfo.EnumerateFileSystemInfos("*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();

            int attrs = (int)entry.Attributes;
            bool isCloudOnly = (attrs & (NativeMethods.FILE_ATTRIBUTE_OFFLINE | NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS)) != 0;

            if (entry is DirectoryInfo di)
            {
                folders.Add(new FileItem
                {
                    Name = di.Name,
                    FullPath = di.FullName,
                    Kind = FileEntryKind.Folder,
                    IsDirectory = true,
                    IsCloudOnly = isCloudOnly,
                    LastModifiedLocal = di.LastWriteTime,
                    TypeBadge = "FOLDER",
                    SizeDisplay = string.Empty,
                    ModifiedDisplay = di.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                });
            }
            else if (entry is FileInfo fi)
            {
                var ext = fi.Extension;
                var kind = ClassifyFile(ext);
                var badge = string.IsNullOrEmpty(ext) ? "FILE" : ext.TrimStart('.').ToUpperInvariant();
                if (badge.Length > 6)
                {
                    badge = badge[..6];
                }

                files.Add(new FileItem
                {
                    Name = fi.Name,
                    FullPath = fi.FullName,
                    Kind = kind,
                    IsDirectory = false,
                    IsCloudOnly = isCloudOnly,
                    SizeBytes = fi.Length,
                    Extension = ext,
                    LastModifiedLocal = fi.LastWriteTime,
                    TypeBadge = isCloudOnly ? $"{badge} · CLOUD" : badge,
                    SizeDisplay = FormatBytes(fi.Length),
                    ModifiedDisplay = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                });
            }
        }

        folders.Sort((a, b) => NaturalComparer.Compare(a.Name, b.Name));
        files.Sort((a, b) => NaturalComparer.Compare(a.Name, b.Name));

        var result = new List<FileItem>(folders.Count + files.Count);
        result.AddRange(folders);
        result.AddRange(files);
        return result;
    }

    public IReadOnlyList<FileItem> GetDrives()
    {
        var list = new List<FileItem>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    list.Add(new FileItem
                    {
                        Name = $"{drive.Name.TrimEnd('\\')} (Not Ready)",
                        FullPath = drive.Name,
                        Kind = FileEntryKind.Drive,
                        IsDirectory = true,
                        IsDrive = true,
                        TypeBadge = drive.DriveType.ToString().ToUpperInvariant(),
                        SizeDisplay = "Offline"
                    });
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Local Disk" : drive.VolumeLabel;
                var driveLetter = drive.Name.TrimEnd('\\');
                list.Add(new FileItem
                {
                    Name = $"{label} ({driveLetter})",
                    FullPath = drive.Name,
                    Kind = FileEntryKind.Drive,
                    IsDirectory = true,
                    IsDrive = true,
                    SizeBytes = drive.TotalSize,
                    DriveFreeBytes = drive.AvailableFreeSpace,
                    DriveTotalBytes = drive.TotalSize,
                    TypeBadge = drive.DriveFormat.ToUpperInvariant(),
                    SizeDisplay = $"{FormatBytesCompact(drive.AvailableFreeSpace)} free / {FormatBytesCompact(drive.TotalSize)}"
                });
            }
            catch
            {
                // Skip inaccessible virtual drives
            }
        }

        return list;
    }

    public string CreateNewFolder(string parentDirectory, string baseName = "New folder")
    {
        if (!Directory.Exists(parentDirectory))
        {
            throw new DirectoryNotFoundException($"Directory not found: {parentDirectory}");
        }

        var candidate = Path.Combine(parentDirectory, baseName);
        int counter = 2;
        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            candidate = Path.Combine(parentDirectory, $"{baseName} ({counter++})");
        }

        Directory.CreateDirectory(candidate);
        return candidate;
    }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool IsSafeSingleName(string? name, out string trimmed)
    {
        trimmed = (name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed is "." or "..") return false;
        if (trimmed.EndsWith('.') || trimmed.EndsWith(' ')) return false;
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar)) return false;
        string stem = Path.GetFileNameWithoutExtension(trimmed);
        if (ReservedWindowsNames.Contains(trimmed) || ReservedWindowsNames.Contains(stem)) return false;
        return true;
    }

    public static bool IsProtectedSystemPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return true;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return true;
        }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root)) return true;
        if (string.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
        {
            return true; // Drive root like C:\
        }

        string norm = Path.TrimEndingDirectorySeparator(full);
        string[] exactProtected =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hydrogen"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hydrogen", "hydrogen.db"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hydrogen", "hydrogen.db.v2.bak")
        };

        foreach (var p in exactProtected)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            if (string.Equals(norm, Path.TrimEndingDirectorySeparator(p), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir) &&
            norm.StartsWith(Path.TrimEndingDirectorySeparator(winDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public string RenameItem(string currentPath, string newName)
    {
        if (!IsSafeSingleName(newName, out var trimmed))
        {
            throw new ArgumentException("Name is empty, reserved, or contains invalid characters.", nameof(newName));
        }

        var parent = Path.GetDirectoryName(currentPath)
            ?? throw new InvalidOperationException("Cannot rename a root drive.");

        var targetPath = Path.Combine(parent, trimmed);
        if (string.Equals(currentPath, targetPath, StringComparison.Ordinal))
        {
            return currentPath;
        }

        if (Directory.Exists(currentPath))
        {
            if (Directory.Exists(targetPath) && !string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"A folder named '{trimmed}' already exists.");
            }
            Directory.Move(currentPath, targetPath);
            return targetPath;
        }

        if (File.Exists(currentPath))
        {
            if (File.Exists(targetPath) && !string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"A file named '{trimmed}' already exists.");
            }
            File.Move(currentPath, targetPath);
            return targetPath;
        }

        throw new FileNotFoundException("Item no longer exists.", currentPath);
    }

    public bool DeleteToRecycleBin(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || IsProtectedSystemPath(path))
        {
            return false;
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(path); } catch { return false; }

        var fileOp = new NativeMethods.SHFILEOPSTRUCT
        {
            hwnd = IntPtr.Zero,
            wFunc = NativeMethods.FO_DELETE,
            pFrom = fullPath + "\0\0",
            pTo = null,
            fFlags = NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_NOCONFIRMATION | NativeMethods.FOF_NOERRORUI | NativeMethods.FOF_SILENT,
            fAnyOperationsAborted = false,
            hNameMappings = IntPtr.Zero,
            lpszProgressTitle = null
        };

        int result = NativeMethods.SHFileOperation(ref fileOp);
        return result == 0 && !fileOp.fAnyOperationsAborted;
    }

    public bool DeletePermanently(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || IsProtectedSystemPath(path))
        {
            return false;
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
            return true;
        }

        if (File.Exists(path))
        {
            File.Delete(path);
            return true;
        }

        return false;
    }

    public bool EmptyRecycleBin(IntPtr hwnd = default)
    {
        try
        {
            int hr = NativeMethods.SHEmptyRecycleBin(
                hwnd,
                null,
                NativeMethods.SHERB_NOCONFIRMATION | NativeMethods.SHERB_NOPROGRESSUI | NativeMethods.SHERB_NOSOUND);
            return hr == 0;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<RecycleBinEntry> GetRecycleBinItems(int maxCount = 200)
    {
        return RunSta(() =>
        {
            var list = new List<RecycleBinEntry>();
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return list;

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return list;

            dynamic? rb = null;
            dynamic? items = null;
            try
            {
                rb = shell.NameSpace(10);
                if (rb is null) return list;

                items = rb.Items();
                int count = (int)items.Count;
                int limit = Math.Min(count, maxCount);

                for (int i = 0; i < limit; i++)
                {
                    dynamic? item = null;
                    try
                    {
                        item = items.Item(i);
                        string name = Convert.ToString(item.Name) ?? string.Empty;
                        string path = Convert.ToString(item.Path) ?? string.Empty;
                        bool isFolder = (bool)item.IsFolder;
                        long size = 0;
                        try { size = Convert.ToInt64(item.Size); } catch { }
                        string origDir = string.Empty;
                        string deletedDate = string.Empty;
                        try { origDir = Convert.ToString(rb.GetDetailsOf(item, 1)) ?? string.Empty; } catch { }
                        try { deletedDate = Convert.ToString(rb.GetDetailsOf(item, 2)) ?? string.Empty; } catch { }

                        list.Add(new RecycleBinEntry(
                            RecyclePath: path,
                            Name: name,
                            OriginalLocation: origDir,
                            DeletedDateDisplay: deletedDate,
                            IsFolder: isFolder,
                            SizeBytes: size));
                    }
                    catch
                    {
                        // Skip unreadable shell item
                    }
                    finally
                    {
                        if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
                    }
                }
            }
            finally
            {
                if (items is not null && Marshal.IsComObject(items)) Marshal.ReleaseComObject(items);
                if (rb is not null && Marshal.IsComObject(rb)) Marshal.ReleaseComObject(rb);
                if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }

            return list;
        });
    }

    public bool RestoreFromRecycleBin(string recyclePath)
    {
        if (string.IsNullOrWhiteSpace(recyclePath)) return false;

        return RunSta(() =>
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return false;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return false;

            dynamic? rb = null;
            dynamic? items = null;
            try
            {
                rb = shell.NameSpace(10);
                if (rb is null) return false;
                items = rb.Items();
                int count = (int)items.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic? item = null;
                    try
                    {
                        item = items.Item(i);
                        string path = Convert.ToString(item.Path) ?? string.Empty;
                        if (string.Equals(path, recyclePath, StringComparison.OrdinalIgnoreCase))
                        {
                            item.InvokeVerb("Restore");
                            return true;
                        }
                    }
                    finally
                    {
                        if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (items is not null && Marshal.IsComObject(items)) Marshal.ReleaseComObject(items);
                if (rb is not null && Marshal.IsComObject(rb)) Marshal.ReleaseComObject(rb);
                if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        });
    }

    private static T RunSta<T>(Func<T> action)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new InvalidOperationException("STA shell operation failed.", error);
        }
        return result;
    }

    public static (int Width, int Height)? GetImageDimensions(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[32];
            int read = fs.Read(header);
            if (read < 10) return null;

            // PNG
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 && read >= 24)
            {
                int w = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
                int h = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
                if (w > 0 && h > 0) return (w, h);
            }

            // GIF
            if (header[0] == 'G' && header[1] == 'I' && header[2] == 'F')
            {
                int w = header[6] | (header[7] << 8);
                int h = header[8] | (header[9] << 8);
                if (w > 0 && h > 0) return (w, h);
            }

            // BMP
            if (header[0] == 'B' && header[1] == 'M' && read >= 26)
            {
                int w = header[18] | (header[19] << 8) | (header[20] << 16) | (header[21] << 24);
                int h = Math.Abs(header[22] | (header[23] << 8) | (header[24] << 16) | (header[25] << 24));
                if (w > 0 && h > 0) return (w, h);
            }

            // WEBP (VP8 / VP8L / VP8X)
            if (read >= 30 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F' &&
                header[8] == 'W' && header[9] == 'E' && header[10] == 'B' && header[11] == 'P')
            {
                if (header[12] == 'V' && header[13] == 'P' && header[14] == '8' && header[15] == ' ')
                {
                    int w = (header[26] | (header[27] << 8)) & 0x3FFF;
                    int h = (header[28] | (header[29] << 8)) & 0x3FFF;
                    if (w > 0 && h > 0) return (w, h);
                }
                else if (header[12] == 'V' && header[13] == 'P' && header[14] == '8' && header[15] == 'L')
                {
                    uint bits = (uint)(header[21] | (header[22] << 8) | (header[23] << 16) | (header[24] << 24));
                    int w = (int)(bits & 0x3FFF) + 1;
                    int h = (int)((bits >> 14) & 0x3FFF) + 1;
                    if (w > 0 && h > 0) return (w, h);
                }
                else if (header[12] == 'V' && header[13] == 'P' && header[14] == '8' && header[15] == 'X')
                {
                    int w = 1 + (header[24] | (header[25] << 8) | (header[26] << 16));
                    int h = 1 + (header[27] | (header[28] << 8) | (header[29] << 16));
                    if (w > 0 && h > 0) return (w, h);
                }
            }

            // JPEG SOF marker scan
            if (header[0] == 0xFF && header[1] == 0xD8)
            {
                fs.Position = 2;
                Span<byte> buf = stackalloc byte[9];
                while (fs.Position < fs.Length)
                {
                    int b = fs.ReadByte();
                    if (b < 0) break;
                    if (b != 0xFF) continue;
                    int marker = fs.ReadByte();
                    while (marker == 0xFF) marker = fs.ReadByte();
                    if (marker < 0 || marker == 0xD9 || marker == 0xDA) break;
                    if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;

                    int lenHi = fs.ReadByte();
                    int lenLo = fs.ReadByte();
                    if (lenHi < 0 || lenLo < 0) break;
                    int segLen = (lenHi << 8) | lenLo;
                    if (segLen < 2) break;

                    bool isSof = (marker >= 0xC0 && marker <= 0xC3) ||
                                 (marker >= 0xC5 && marker <= 0xC7) ||
                                 (marker >= 0xC9 && marker <= 0xCB) ||
                                 (marker >= 0xCD && marker <= 0xCF);
                    if (isSof && segLen >= 7)
                    {
                        if (fs.Read(buf[..5]) == 5)
                        {
                            int h = (buf[1] << 8) | buf[2];
                            int w = (buf[3] << 8) | buf[4];
                            if (w > 0 && h > 0) return (w, h);
                        }
                        break;
                    }
                    fs.Position += segLen - 2;
                }
            }
        }
        catch
        {
            // Ignore malformed headers
        }

        return null;
    }

    public static string ReadPdfPreview(string path, int maxPages = 2, int maxChars = 4000)
    {
        if (!File.Exists(path)) return string.Empty;

        PdfiumService.AcquireLibrary();
        bool gateAcquired = false;
        IntPtr doc = IntPtr.Zero;
        try
        {
            PdfiumService.GlobalPdfGate.Wait();
            gateAcquired = true;
            doc = PdfiumNative.FPDF_LoadDocument(path, null);
            if (doc == IntPtr.Zero) return string.Empty;

            int pageCount = PdfiumNative.FPDF_GetPageCount(doc);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"PDF Document • {pageCount} page(s)");
            sb.AppendLine(new string('─', 40));

            int pagesToRead = Math.Min(pageCount, maxPages);
            for (int p = 0; p < pagesToRead; p++)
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

                    int take = Math.Min(charCount, maxChars - sb.Length);
                    if (take <= 0) break;

                    var buffer = new ushort[take + 1];
                    int written = PdfiumNative.FPDFText_GetText(textPage, 0, take, buffer);
                    if (written > 1)
                    {
                        int actual = Math.Min(written - 1, take);
                        for (int i = 0; i < actual; i++)
                        {
                            sb.Append((char)buffer[i]);
                        }
                        sb.AppendLine();
                    }
                }
                finally
                {
                    if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                    PdfiumNative.FPDF_ClosePage(page);
                }

                if (sb.Length >= maxChars) break;
            }

            return sb.ToString().Trim();
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (doc != IntPtr.Zero)
            {
                PdfiumNative.FPDF_CloseDocument(doc);
            }
            if (gateAcquired)
            {
                PdfiumService.GlobalPdfGate.Release();
            }
            PdfiumService.ReleaseLibrary();
        }
    }

    public void OpenWithDefaultApp(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("File not found.", path);
        }
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.GetFullPath(path),
            UseShellExecute = true
        });
    }

    public string MoveItemSafe(string sourcePath, string destinationDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new ArgumentException("Source and destination paths are required.");
        }

        Directory.CreateDirectory(destinationDirectory);

        bool isDir = Directory.Exists(sourcePath);
        if (!isDir && !File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Source item does not exist.", sourcePath);
        }

        string fileName = Path.GetFileName(sourcePath);
        string targetPath = GetCollisionSafePath(destinationDirectory, fileName, isDir);

        if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return sourcePath;
        }

        string? srcRoot = Path.GetPathRoot(Path.GetFullPath(sourcePath));
        string? destRoot = Path.GetPathRoot(Path.GetFullPath(destinationDirectory));
        bool isSameVolume = string.Equals(srcRoot, destRoot, StringComparison.OrdinalIgnoreCase);

        if (isDir)
        {
            string fullSrc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath));
            string fullDest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
            if (string.Equals(fullDest, fullSrc, StringComparison.OrdinalIgnoreCase) ||
                fullDest.StartsWith(fullSrc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Cannot move a folder into itself or one of its subfolders.");
            }

            try
            {
                Directory.Move(sourcePath, targetPath);
            }
            catch (IOException) when (!isSameVolume)
            {
                try
                {
                    CopyDirectoryRecursive(sourcePath, targetPath);
                }
                catch
                {
                    try { if (Directory.Exists(targetPath)) Directory.Delete(targetPath, recursive: true); } catch { }
                    throw;
                }
                Directory.Delete(sourcePath, recursive: true);
            }
        }
        else
        {
            try
            {
                File.Move(sourcePath, targetPath);
            }
            catch (IOException) when (!isSameVolume)
            {
                File.Copy(sourcePath, targetPath, overwrite: false);
                try
                {
                    File.Delete(sourcePath);
                }
                catch
                {
                    try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                    throw;
                }
            }
        }

        return targetPath;
    }

    public static string GetCollisionSafePath(string destinationDirectory, string fileName, bool isDirectory = false)
    {
        string candidate = Path.Combine(destinationDirectory, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        string stem = isDirectory ? fileName : Path.GetFileNameWithoutExtension(fileName);
        string ext = isDirectory ? string.Empty : Path.GetExtension(fileName);

        int counter = 1;
        while (true)
        {
            string nextName = $"{stem} ({counter++}){ext}";
            candidate = Path.Combine(destinationDirectory, nextName);
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    public IReadOnlyList<FileItem> BuildFileItemsFromPaths(IEnumerable<string> paths)
    {
        var list = new List<FileItem>();
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var di = new DirectoryInfo(path);
                    list.Add(new FileItem
                    {
                        Name = di.Name,
                        FullPath = di.FullName,
                        Kind = FileEntryKind.Folder,
                        IsDirectory = true,
                        LastModifiedLocal = di.LastWriteTime,
                        TypeBadge = "FOLDER",
                        ModifiedDisplay = di.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                    });
                }
                else if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    var kind = ClassifyFile(fi.Extension);
                    var badge = string.IsNullOrEmpty(fi.Extension) ? "FILE" : fi.Extension.TrimStart('.').ToUpperInvariant();
                    if (badge.Length > 6) badge = badge[..6];

                    list.Add(new FileItem
                    {
                        Name = fi.Name,
                        FullPath = fi.FullName,
                        Kind = kind,
                        IsDirectory = false,
                        SizeBytes = fi.Length,
                        Extension = fi.Extension,
                        LastModifiedLocal = fi.LastWriteTime,
                        TypeBadge = badge,
                        SizeDisplay = FormatBytes(fi.Length),
                        ModifiedDisplay = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                    });
                }
            }
            catch
            {
                // Skip inaccessible items
            }
        }
        return list;
    }

    public IReadOnlyList<FileItem> GetRecentFiles(IEnumerable<string> roots, int maxCount = 8)
    {
        var collected = new List<FileInfo>();
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*", opts).Take(80))
                {
                    if (fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        fi.Name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
                        fi.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    collected.Add(fi);
                }
            }
            catch
            {
                // Skip
            }
        }

        return collected
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(maxCount)
            .Select(fi =>
            {
                var kind = ClassifyFile(fi.Extension);
                var badge = string.IsNullOrEmpty(fi.Extension) ? "FILE" : fi.Extension.TrimStart('.').ToUpperInvariant();
                if (badge.Length > 6) badge = badge[..6];
                return new FileItem
                {
                    Name = fi.Name,
                    FullPath = fi.FullName,
                    Kind = kind,
                    IsDirectory = false,
                    SizeBytes = fi.Length,
                    Extension = fi.Extension,
                    LastModifiedLocal = fi.LastWriteTime,
                    TypeBadge = badge,
                    SizeDisplay = FormatBytesCompact(fi.Length),
                    ModifiedDisplay = fi.LastWriteTime.ToString("MM-dd HH:mm")
                };
            })
            .ToList();
    }

    public IReadOnlyList<FileItem> GetLatestScreenshots(int maxCount = 6)
    {
        var screenshots = GetScreenshotsPath();
        if (string.IsNullOrWhiteSpace(screenshots) || !Directory.Exists(screenshots))
        {
            return Array.Empty<FileItem>();
        }

        return GetRecentFiles(new[] { screenshots }, maxCount)
            .Where(f => f.Kind == FileEntryKind.Image)
            .ToList();
    }

    public FolderSummary GetFolderSummary(string folderPath, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(folderPath))
        {
            return default;
        }

        int files = 0;
        int dirs = 0;
        long bytes = 0;

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.System
        };

        foreach (var entry in new DirectoryInfo(folderPath).EnumerateFileSystemInfos("*", opts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo)
            {
                dirs++;
            }
            else if (entry is FileInfo fi)
            {
                files++;
                bytes += fi.Length;
            }
        }

        return new FolderSummary(files, dirs, bytes);
    }

    public string ReadTextPreview(string path, int maxBytes = 131072)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int toRead = (int)Math.Min(maxBytes, fs.Length);
        byte[] buffer = new byte[toRead];
        int read = fs.Read(buffer, 0, toRead);
        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        if (fs.Length > maxBytes)
        {
            int kb = Math.Max(1, maxBytes / 1024);
            text += $"\n\n--- Preview truncated at {kb} KB ---";
        }
        return text;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch { continue; }
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: false);
        }
        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            try
            {
                if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch { continue; }
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    public static FileEntryKind ClassifyFile(string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return FileEntryKind.File;
        }
        if (ImageExtensions.Contains(extension))
        {
            return FileEntryKind.Image;
        }
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return FileEntryKind.Pdf;
        }
        if (VideoExtensions.Contains(extension))
        {
            return FileEntryKind.Video;
        }
        if (AudioExtensions.Contains(extension))
        {
            return FileEntryKind.Audio;
        }
        if (DocumentExtensions.Contains(extension))
        {
            return FileEntryKind.Document;
        }
        if (ArchiveExtensions.Contains(extension))
        {
            return FileEntryKind.Archive;
        }
        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return FileEntryKind.Executable;
        }
        if (CodeExtensions.Contains(extension))
        {
            return FileEntryKind.Code;
        }
        return FileEntryKind.File;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        double kb = bytes / 1024.0;
        if (kb < 1024)
        {
            return $"{kb:0.#} KB";
        }
        double mb = kb / 1024.0;
        if (mb < 1024)
        {
            return $"{mb:0.#} MB";
        }
        double gb = mb / 1024.0;
        if (gb < 1024)
        {
            return $"{gb:0.##} GB";
        }
        return $"{gb / 1024.0:0.##} TB";
    }

    public static string FormatBytesCompact(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        double kb = bytes / 1024.0;
        if (kb < 1024)
        {
            return $"{kb:0} KB";
        }
        double mb = kb / 1024.0;
        if (mb < 1024)
        {
            return $"{mb:0.#} MB";
        }
        double gb = mb / 1024.0;
        if (gb < 1024)
        {
            return gb >= 100 ? $"{gb:0} GB" : $"{gb:0.#} GB";
        }
        return $"{gb / 1024.0:0.#} TB";
    }

    private sealed class NaturalNameComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            return NativeMethods.StrCmpLogicalW(x, y);
        }
    }
}
