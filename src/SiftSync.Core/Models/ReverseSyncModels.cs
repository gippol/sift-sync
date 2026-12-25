namespace SiftSync.Core.Models;

public enum ReverseSyncChangeKind
{
    NewInSource,
    UpdateSource,
    ConflictSourceNewer
}

public sealed record ReverseSyncApprovedItem(
    string RelativePath,
    string? ExpectedDestinationSha256 = null,
    string? ExpectedSourceSha256 = null,
    ReverseSyncChangeKind? ExpectedKind = null);

public sealed class ReverseSyncCandidate
{
    public string RelativePath { get; set; } = string.Empty;
    public string DestinationFullPath { get; set; } = string.Empty;
    public string SourceFullPath { get; set; } = string.Empty;
    public ReverseSyncChangeKind Kind { get; set; }
    public long DestinationSizeBytes { get; set; }
    public long? SourceSizeBytes { get; set; }
    public DateTimeOffset DestinationLastWriteTimeUtc { get; set; }
    public DateTimeOffset? SourceLastWriteTimeUtc { get; set; }
    public string DestinationSha256 { get; set; } = string.Empty;
    public string? SourceSha256 { get; set; }
    public bool IsAlreadySelectedInProfile { get; set; }
    public bool IsHighRiskFile { get; set; }
    public string? HighRiskReason { get; set; }

    public bool DefaultSelected => Kind != ReverseSyncChangeKind.ConflictSourceNewer && !IsHighRiskFile;
}

public sealed class ReverseSyncSkippedItem
{
    public string RelativePath { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class ReverseSyncPlan
{
    public bool BlockedBySafetyCheck { get; set; }
    public string? SafetyErrorMessage { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<ReverseSyncCandidate> Candidates { get; set; } = new();
    public List<ReverseSyncSkippedItem> SkippedItems { get; set; } = new();

    public int NewFileCount => Candidates.Count(c => c.Kind == ReverseSyncChangeKind.NewInSource);
    public int UpdateFileCount => Candidates.Count(c => c.Kind == ReverseSyncChangeKind.UpdateSource);
    public int ConflictFileCount => Candidates.Count(c => c.Kind == ReverseSyncChangeKind.ConflictSourceNewer);
    public int HighRiskFileCount => Candidates.Count(c => c.IsHighRiskFile);
}

public sealed class ReverseSyncResult
{
    public int CopiedCount { get; set; }
    public int SkippedCount { get; set; }
    public int ErrorCount { get; set; }
    public List<string> AppliedRelativePaths { get; set; } = new();
    public List<string> NewlyCreatedRelativePaths { get; set; } = new();
    public List<SyncLogEntry> Logs { get; set; } = new();
    public DateTimeOffset CompletedAt { get; set; } = DateTimeOffset.Now;
    public bool BlockedBySafetyCheck { get; set; }
    public string? SafetyErrorMessage { get; set; }
}
