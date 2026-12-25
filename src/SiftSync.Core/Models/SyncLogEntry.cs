namespace SiftSync.Core.Models;

public enum SyncLogAction
{
    Info,
    Copied,
    PulledBack,
    Deleted,
    Skipped,
    Warning,
    Error
}

public sealed class SyncLogEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public Guid ProfileId { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public SyncLogAction Action { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class SyncResult
{
    public int CopiedCount { get; set; }
    public int DeletedCount { get; set; }
    public int SkippedCount { get; set; }
    public int ErrorCount { get; set; }
    public List<SyncLogEntry> Logs { get; set; } = new();
    public DateTimeOffset CompletedAt { get; set; } = DateTimeOffset.Now;
    public bool BlockedBySafetyCheck { get; set; }
    public string? SafetyErrorMessage { get; set; }
}

public sealed class ScanResult
{
    public List<FileTreeNode> RootNodes { get; set; } = new();
    public SyncSummary Summary { get; set; } = new();
}
