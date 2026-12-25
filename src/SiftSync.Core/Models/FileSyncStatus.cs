namespace SiftSync.Core.Models;

public enum FileSyncStatus
{
    Unselected,
    Synced,
    MissingInTarget,
    OutOfSync,
    Excluded,
    Error,
    OrphanInTarget
}
