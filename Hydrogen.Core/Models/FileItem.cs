namespace Hydrogen.Core.Models;

public sealed class FileItem
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public FileEntryKind Kind { get; set; }
    public bool IsDirectory { get; set; }
    public bool IsDrive { get; set; }
    public bool IsCloudOnly { get; set; }
    public long SizeBytes { get; set; }
    public long? DriveFreeBytes { get; set; }
    public long? DriveTotalBytes { get; set; }
    public DateTime LastModifiedLocal { get; set; }
    public string Extension { get; set; } = string.Empty;
    public string TypeBadge { get; set; } = string.Empty;
    public string SizeDisplay { get; set; } = string.Empty;
    public string ModifiedDisplay { get; set; } = string.Empty;

    public string Glyph => Kind switch
    {
        FileEntryKind.Drive => "\uEDA2",
        FileEntryKind.Folder => "\uE8B7",
        FileEntryKind.Image => "\uE91B",
        FileEntryKind.Pdf => "\uEA90",
        FileEntryKind.Video => "\uE714",
        FileEntryKind.Audio => "\uE8D6",
        FileEntryKind.Document => "\uE8A5",
        FileEntryKind.Archive => "\uF012",
        FileEntryKind.Executable => "\uE756",
        FileEntryKind.Code => "\uE943",
        _ => "\uE7C3"
    };
}
