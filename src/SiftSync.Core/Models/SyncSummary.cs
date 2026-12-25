namespace SiftSync.Core.Models;

public sealed class SyncSummary
{
    public int TotalSourceFiles { get; set; }
    public int ExcludedFiles { get; set; }
    public int SelectedFiles { get; set; }
    public int SyncedFiles { get; set; }
    public int MissingInTargetFiles { get; set; }
    public int OutOfSyncFiles { get; set; }
    public int ErrorFiles { get; set; }
    public int OrphanFilesInTarget { get; set; }
    public long SelectedTotalBytes { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public bool CleanOrphansPlanned { get; set; }

    public List<string> OrphanRelativePaths { get; set; } = new();
    public List<string> SafetyWarnings { get; set; } = new();
    public bool HasBlockingSafetyError { get; set; }

    public int PendingCopyCount => MissingInTargetFiles + OutOfSyncFiles;
    public int TotalPendingOperations => PendingCopyCount + (CleanOrphansPlanned ? OrphanFilesInTarget : 0);
}
