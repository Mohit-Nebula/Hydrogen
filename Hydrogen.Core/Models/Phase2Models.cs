namespace Hydrogen.Core.Models;

public sealed class AutoWatchRule
{
    public long Id { get; set; }
    public string RuleName { get; set; } = string.Empty;
    public string WatchPath { get; set; } = "*";
    public string KeywordPattern { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool? IsEnabledNullable
    {
        get => IsEnabled;
        set => IsEnabled = value == true;
    }
    public string CreatedUtc { get; set; } = string.Empty;
}

public sealed class AutoWatchSource
{
    public long Id { get; set; }
    public string FolderPath { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public bool IncludeSubdirectories { get; set; }
    public bool? IsEnabledNullable
    {
        get => IsEnabled;
        set => IsEnabled = value == true;
    }
    public string CreatedUtc { get; set; } = string.Empty;
}

public sealed class AutoWatchHistoryEntry
{
    public long Id { get; set; }
    public string OriginalPath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public string RuleName { get; set; } = string.Empty;
    public string MovedUtc { get; set; } = string.Empty;
    public bool IsUndone { get; set; }
    public bool CanUndo => !IsUndone;

    public string FileName => Path.GetFileName(DestinationPath);
    public string TargetFolderDisplay
    {
        get
        {
            var dir = Path.GetDirectoryName(DestinationPath) ?? string.Empty;
            var leaf = Path.GetFileName(dir);
            var parent = Path.GetFileName(Path.GetDirectoryName(dir) ?? string.Empty);
            return string.IsNullOrEmpty(parent) ? leaf : $"{parent} / {leaf}";
        }
    }
}

public sealed class FileTagEntry
{
    public long Id { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#60A5FA";
    public string CreatedUtc { get; set; } = string.Empty;
}

public static class BuiltInColorTags
{
    public static readonly (string Name, string Hex)[] All =
    {
        ("Important", "#EF4444"),
        ("Pending", "#F59E0B"),
        ("Revised", "#10B981"),
        ("Formula Sheet", "#6366F1")
    };
}

public sealed class SpotlightSearchResult
{
    public string FileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string VaultName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string SizeDisplay { get; set; } = string.Empty;
    public string DirectoryDisplay => Path.GetDirectoryName(FullPath) ?? string.Empty;
}

public sealed class DuplicateFileInfo
{
    public string FullPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime LastModified { get; set; }
    public bool IsCheckedForDeletion { get; set; }
    public bool? IsCheckedNullable
    {
        get => IsCheckedForDeletion;
        set => IsCheckedForDeletion = value == true;
    }
    public string SizeDisplay { get; set; } = string.Empty;
}

public sealed class DuplicateGroup
{
    public long SizeBytes { get; set; }
    public string SizeDisplay { get; set; } = string.Empty;
    public string PartialHash { get; set; } = string.Empty;
    public List<DuplicateFileInfo> Files { get; set; } = new();
}

public sealed class HeavyFileInfo
{
    public string FullPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string SizeDisplay { get; set; } = string.Empty;
    public DateTime LastModified { get; set; }
}

public sealed class DuplicateScanResult
{
    public int ScannedFiles { get; set; }
    public List<DuplicateGroup> DuplicateGroups { get; set; } = new();
    public List<HeavyFileInfo> HeavyFiles { get; set; } = new();
}

public readonly record struct FolderSummary(
    int FileCount,
    int FolderCount,
    long TotalBytes);

public sealed record UndoableOperation(
    string Description,
    string CurrentPath,
    string PreviousPath,
    long? AutoWatchHistoryId = null);

public sealed record RecycleBinEntry(
    string RecyclePath,
    string Name,
    string OriginalLocation,
    string DeletedDateDisplay,
    bool IsFolder,
    long SizeBytes);
