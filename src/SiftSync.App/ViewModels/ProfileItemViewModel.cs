using SiftSync.Core.Models;

namespace SiftSync.App.ViewModels;

public enum ProfileHealthState
{
    Paused,
    Synced,
    Pending,
    Syncing,
    Error
}

public sealed class ProfileItemViewModel : ObservableObject
{
    private ProfileHealthState _health = ProfileHealthState.Paused;
    private string _statusSubtitle = "未スキャン";
    private bool _isSyncing;
    private SyncSummary _summary = new();

    public SyncProfile Profile { get; }

    public Guid Id => Profile.Id;

    public string Name
    {
        get => Profile.Name;
        set
        {
            if (Profile.Name != value)
            {
                Profile.Name = value;
                OnPropertyChanged();
            }
        }
    }

    public string SourcePath => Profile.SourcePath;
    public string DestinationPath => Profile.DestinationPath;
    public bool AutoSyncEnabled => Profile.AutoSyncEnabled;

    public ProfileHealthState Health
    {
        get => _health;
        private set => SetProperty(ref _health, value);
    }

    public string StatusSubtitle
    {
        get => _statusSubtitle;
        private set => SetProperty(ref _statusSubtitle, value);
    }

    public bool IsSyncing
    {
        get => _isSyncing;
        set
        {
            if (SetProperty(ref _isSyncing, value))
            {
                RecalculateHealth(_globalPaused);
            }
        }
    }

    public SyncSummary Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    private bool _globalPaused;

    public ProfileItemViewModel(SyncProfile profile)
    {
        Profile = profile;
    }

    public void RefreshMetadata()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(SourcePath));
        OnPropertyChanged(nameof(DestinationPath));
        OnPropertyChanged(nameof(AutoSyncEnabled));
    }

    public void UpdateSummary(SyncSummary summary, bool globalPaused)
    {
        _globalPaused = globalPaused;
        Summary = summary;
        RecalculateHealth(globalPaused);
    }

    public void UpdatePauseState(bool globalPaused)
    {
        _globalPaused = globalPaused;
        RecalculateHealth(globalPaused);
    }

    private void RecalculateHealth(bool globalPaused)
    {
        if (IsSyncing)
        {
            Health = ProfileHealthState.Syncing;
            StatusSubtitle = "同期中...";
            return;
        }

        if (Summary.HasBlockingSafetyError || Summary.ErrorFiles > 0)
        {
            Health = ProfileHealthState.Error;
            StatusSubtitle = Summary.HasBlockingSafetyError
                ? "パス設定エラー"
                : $"エラー {Summary.ErrorFiles}件";
            return;
        }

        if (Summary.TotalPendingOperations > 0)
        {
            Health = ProfileHealthState.Pending;
            StatusSubtitle = $"未同期 {Summary.TotalPendingOperations}件";
            return;
        }

        if (globalPaused || !Profile.AutoSyncEnabled)
        {
            Health = ProfileHealthState.Paused;
            StatusSubtitle = Summary.SelectedFiles > 0
                ? $"停止中 ({Summary.SyncedFiles}/{Summary.SelectedFiles})"
                : "自動同期OFF";
            return;
        }

        Health = ProfileHealthState.Synced;
        StatusSubtitle = Summary.SelectedFiles > 0
            ? $"同期済 ({Summary.SyncedFiles}件)"
            : "対象ファイル未選択";
    }
}
