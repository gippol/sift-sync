namespace SiftSync.Core.Models;

public sealed class AppSettings
{
    public List<SyncProfile> Profiles { get; set; } = new();
    public Guid? SelectedProfileId { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool GlobalAutoSyncPaused { get; set; } = false;
    public bool ShowExcludedItems { get; set; } = true;
}
