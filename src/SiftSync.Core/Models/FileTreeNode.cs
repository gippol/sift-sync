namespace SiftSync.Core.Models;

public sealed class FileTreeNode
{
    public string Name { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset LastWriteTimeUtc { get; set; }

    public bool IsExcludedByRule { get; set; }
    public string? MatchedExclusionRule { get; set; }
    public bool? IsChecked { get; set; } = false;
    public FileSyncStatus Status { get; set; } = FileSyncStatus.Unselected;
    public string? ErrorMessage { get; set; }

    public int SelectedFileCount { get; set; }
    public int SyncedFileCount { get; set; }
    public int PendingFileCount { get; set; }
    public int ExcludedFileCount { get; set; }
    public int ErrorFileCount { get; set; }

    public List<FileTreeNode> Children { get; set; } = new();
}
