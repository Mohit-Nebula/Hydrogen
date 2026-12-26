namespace Hydrogen.Core.Models;

public sealed class PinnedFolder
{
    public long Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public string CreatedUtc { get; set; } = string.Empty;
}
