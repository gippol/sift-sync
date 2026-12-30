using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using SiftSync.Core.Models;
using SiftSync.Core.Services;

namespace SiftSync.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxLogEntries = 500;

    private readonly ProfileStore _store;
    private readonly SyncEngine _engine = new();
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<Guid, ProfileWatcher> _watchers = new();
    private readonly Dictionary<Guid, EventHandler<string>> _watcherErrorHandlers = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _profileLocks = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _selectionSyncDebouncers = new();
    private readonly ConcurrentDictionary<Guid, byte> _profilesInReverseReview = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly AppSettings _settings;

    private ProfileItemViewModel? _selectedProfile;
    private Guid? _loadedTreeProfileId;
    private string _searchText = string.Empty;
    private TreeFilterMode _filterMode = TreeFilterMode.All;
    private bool _showExcludedItems = true;
    private bool _globalAutoSyncPaused;
    private bool _minimizeToTrayOnClose = true;
    private string _newExcludePattern = string.Empty;
    private string _statusMessage = "準備完了";
    private int _busyCount;
    private bool _isBusy;
    private bool _disposed;

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = new();
    public ObservableCollection<FileNodeViewModel> TreeNodes { get; } = new();
    public ObservableCollection<string> ExcludePatterns { get; } = new();
    public ObservableCollection<SyncLogEntry> Logs { get; } = new();

    public IReadOnlyList<string> QuickPresetPatterns { get; } =
    [
        ".env",
        ".env.*",
        "node_modules",
        ".git",
        "bin",
        "obj",
        "dist",
        "*.key",
        "*.pem",
        "*.log",
        "__pycache__",
        ".venv"
    ];

    public event EventHandler<ProfileHealthState>? AggregateStateChanged;
    public event Func<SyncProfile?, SyncProfile?>? RequestProfileEditor;
    public event Func<string, string, bool>? RequestConfirmation;
    public event Func<SyncProfile, ReverseSyncPlan, (IReadOnlyList<ReverseSyncApprovedItem> ApprovedItems, bool AutoSelectNewFiles)?>? RequestReverseSyncApproval;
    public event Action<string, string, bool>? RequestNotification;

    public ProfileItemViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                _settings.SelectedProfileId = value?.Id;
                SaveSettings();
                LoadExcludePatternsForActiveProfile();
                NotifyActiveProfilePropertiesChanged();
                _ = RefreshActiveProfileAsync();
            }
        }
    }

    public bool HasSelectedProfile => SelectedProfile is not null;
    public bool HasNoProfiles => Profiles.Count == 0;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyTreeFilter();
            }
        }
    }

    public TreeFilterMode FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterSelected));
                OnPropertyChanged(nameof(IsFilterPending));
                ApplyTreeFilter();
            }
        }
    }

    public bool IsFilterAll
    {
        get => FilterMode == TreeFilterMode.All;
        set { if (value) FilterMode = TreeFilterMode.All; }
    }

    public bool IsFilterSelected
    {
        get => FilterMode == TreeFilterMode.SelectedOnly;
        set { if (value) FilterMode = TreeFilterMode.SelectedOnly; }
    }

    public bool IsFilterPending
    {
        get => FilterMode == TreeFilterMode.PendingOnly;
        set { if (value) FilterMode = TreeFilterMode.PendingOnly; }
    }

    public bool ShowExcludedItems
    {
        get => _showExcludedItems;
        set
        {
            if (SetProperty(ref _showExcludedItems, value))
            {
                _settings.ShowExcludedItems = value;
                SaveSettings();
                ApplyTreeFilter();
            }
        }
    }

    public bool GlobalAutoSyncPaused
    {
        get => _globalAutoSyncPaused;
        set
        {
            if (SetProperty(ref _globalAutoSyncPaused, value))
            {
                _settings.GlobalAutoSyncPaused = value;
                SaveSettings();
                OnPropertyChanged(nameof(GlobalPauseButtonText));
                OnPropertyChanged(nameof(ActiveWatchStateLabel));
                foreach (var p in Profiles)
                {
                    p.UpdatePauseState(value);
                }

                UpdateAllWatchers();
                RaiseAggregateStateChanged();
                AddLog(Guid.Empty, "システム", SyncLogAction.Info, string.Empty,
                    value ? "全プロファイルのリアルタイム自動同期を一時停止しました" : "リアルタイム自動同期を再開しました");

                if (!value && SelectedProfile is not null)
                {
                    _ = RefreshActiveProfileAsync();
                }
            }
        }
    }

    public string GlobalPauseButtonText => GlobalAutoSyncPaused ? "自動同期を再開" : "自動同期を一時停止";

    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set
        {
            if (SetProperty(ref _minimizeToTrayOnClose, value))
            {
                _settings.MinimizeToTrayOnClose = value;
                SaveSettings();
            }
        }
    }

    public string NewExcludePattern
    {
        get => _newExcludePattern;
        set => SetProperty(ref _newExcludePattern, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    // Active profile convenience properties for bindings
    public SyncSummary ActiveSummary => SelectedProfile?.Summary ?? new SyncSummary();
    public bool ActiveRespectGitIgnore
    {
        get => SelectedProfile?.Profile.RespectGitIgnore ?? true;
        set
        {
            if (SelectedProfile is null || SelectedProfile.Profile.RespectGitIgnore == value) return;
            SelectedProfile.Profile.RespectGitIgnore = value;
            SaveSettings();
            OnPropertyChanged();
            RestartWatcherFor(SelectedProfile.Profile);
            _ = RefreshActiveProfileAsync();
        }
    }

    public bool ActiveAutoSyncEnabled
    {
        get => SelectedProfile?.Profile.AutoSyncEnabled ?? false;
        set
        {
            if (SelectedProfile is null || SelectedProfile.Profile.AutoSyncEnabled == value) return;
            SelectedProfile.Profile.AutoSyncEnabled = value;
            SaveSettings();
            SelectedProfile.RefreshMetadata();
            SelectedProfile.UpdatePauseState(GlobalAutoSyncPaused);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveWatchStateLabel));
            RestartWatcherFor(SelectedProfile.Profile);
            RaiseAggregateStateChanged();
        }
    }

    public bool ActiveCleanOrphans
    {
        get => SelectedProfile?.Profile.CleanOrphansInDestination ?? true;
        set
        {
            if (SelectedProfile is null || SelectedProfile.Profile.CleanOrphansInDestination == value) return;
            SelectedProfile.Profile.CleanOrphansInDestination = value;
            SaveSettings();
            OnPropertyChanged();
            _ = RefreshActiveProfileAsync();
        }
    }

    public string ActiveWatchStateLabel
    {
        get
        {
            if (SelectedProfile is null) return "プロファイル未選択";
            if (SelectedProfile.IsSyncing) return "同期実行中...";
            if (GlobalAutoSyncPaused) return "全体一時停止中";
            if (!SelectedProfile.Profile.AutoSyncEnabled) return "手動モード";
            return "リアルタイム監視中";
        }
    }

    public string ActiveLastSyncedDisplay =>
        SelectedProfile?.Profile.LastSyncedAt is { } dt
            ? dt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss")
            : "未実行";

    public string ActiveSelectedSizeDisplay => FormatBytes(ActiveSummary.SelectedTotalBytes);

    public string ActiveSafetyWarningText =>
        ActiveSummary.SafetyWarnings.Count > 0
            ? string.Join(" / ", ActiveSummary.SafetyWarnings)
            : string.Empty;

    public bool HasActiveSafetyWarning => ActiveSummary.SafetyWarnings.Count > 0;

    public ProfileHealthState AggregateState
    {
        get
        {
            if (Profiles.Any(p => p.IsSyncing)) return ProfileHealthState.Syncing;
            if (Profiles.Any(p => p.Health == ProfileHealthState.Error)) return ProfileHealthState.Error;
            if (Profiles.Any(p => p.Health == ProfileHealthState.Pending)) return ProfileHealthState.Pending;
            if (GlobalAutoSyncPaused || Profiles.All(p => !p.Profile.AutoSyncEnabled)) return ProfileHealthState.Paused;
            return ProfileHealthState.Synced;
        }
    }

    public string TrayTooltipText
    {
        get
        {
            if (Profiles.Count == 0) return "SiftSync - プロファイル未登録";
            var pending = Profiles.Sum(p => p.Summary.TotalPendingOperations);
            var errors = Profiles.Count(p => p.Health == ProfileHealthState.Error);
            if (errors > 0) return $"SiftSync - エラーあり ({errors}件)";
            if (GlobalAutoSyncPaused) return $"SiftSync - 一時停止中 (未同期 {pending}件)";
            if (pending > 0) return $"SiftSync - 未同期 {pending}件";
            return $"SiftSync - すべて同期済み ({Profiles.Count}プロファイル監視中)";
        }
    }

    // Commands
    public RelayCommand AddProfileCommand { get; }
    public RelayCommand EditProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public AsyncRelayCommand SyncNowCommand { get; }
    public AsyncRelayCommand ReverseSyncCommand { get; }
    public AsyncRelayCommand SyncAllProfilesCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand ToggleGlobalPauseCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand ExpandAllCommand { get; }
    public RelayCommand CollapseAllCommand { get; }
    public RelayCommand OpenSourceFolderCommand { get; }
    public RelayCommand OpenDestinationFolderCommand { get; }
    public RelayCommand AddExcludePatternCommand { get; }
    public RelayCommand RemoveExcludePatternCommand { get; }
    public RelayCommand AddPresetPatternCommand { get; }
    public RelayCommand ResetExcludePatternsCommand { get; }
    public RelayCommand ClearLogsCommand { get; }
    public AsyncRelayCommand SyncNodeCommand { get; }
    public RelayCommand ExcludeNodePathCommand { get; }
    public RelayCommand ExcludeNodeExtensionCommand { get; }
    public RelayCommand OpenNodeSourceInExplorerCommand { get; }
    public RelayCommand OpenNodeDestinationInExplorerCommand { get; }
    public RelayCommand CopyNodeRelativePathCommand { get; }

    public MainViewModel(ProfileStore? store = null)
    {
        _store = store ?? new ProfileStore();
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _settings = _store.Load();

        _minimizeToTrayOnClose = _settings.MinimizeToTrayOnClose;
        _globalAutoSyncPaused = _settings.GlobalAutoSyncPaused;
        _showExcludedItems = _settings.ShowExcludedItems;

        AddProfileCommand = new RelayCommand(AddProfile);
        EditProfileCommand = new RelayCommand(EditSelectedProfile, () => SelectedProfile is not null);
        DeleteProfileCommand = new RelayCommand(DeleteSelectedProfile, () => SelectedProfile is not null);
        SyncNowCommand = new AsyncRelayCommand(SyncActiveProfileAsync, () => SelectedProfile is not null, OnCommandException);
        ReverseSyncCommand = new AsyncRelayCommand(ReverseSyncActiveProfileAsync, () => SelectedProfile is not null, OnCommandException);
        SyncAllProfilesCommand = new AsyncRelayCommand(SyncAllProfilesAsync, () => Profiles.Count > 0, OnCommandException);
        RefreshCommand = new AsyncRelayCommand(RefreshActiveProfileAsync, () => SelectedProfile is not null, OnCommandException);
        ToggleGlobalPauseCommand = new RelayCommand(() => GlobalAutoSyncPaused = !GlobalAutoSyncPaused);
        SelectAllCommand = new RelayCommand(SelectAllInActiveProfile, () => SelectedProfile is not null);
        ClearSelectionCommand = new RelayCommand(ClearSelectionInActiveProfile, () => SelectedProfile is not null);
        ExpandAllCommand = new RelayCommand(() => SetAllExpanded(true), () => TreeNodes.Count > 0);
        CollapseAllCommand = new RelayCommand(() => SetAllExpanded(false), () => TreeNodes.Count > 0);
        OpenSourceFolderCommand = new RelayCommand(() => OpenFolder(SelectedProfile?.SourcePath), () => SelectedProfile is not null);
        OpenDestinationFolderCommand = new RelayCommand(() => OpenFolder(SelectedProfile?.DestinationPath), () => SelectedProfile is not null);
        AddExcludePatternCommand = new RelayCommand(AddExcludePattern, () => SelectedProfile is not null);
        RemoveExcludePatternCommand = new RelayCommand(RemoveExcludePattern, p => SelectedProfile is not null && p is string);
        AddPresetPatternCommand = new RelayCommand(AddPresetPattern, p => SelectedProfile is not null && p is string);
        ResetExcludePatternsCommand = new RelayCommand(ResetExcludePatterns, () => SelectedProfile is not null);
        ClearLogsCommand = new RelayCommand(() => Logs.Clear());
        SyncNodeCommand = new AsyncRelayCommand(
            SyncNodeAsync,
            p => SelectedProfile is not null &&
                 !_profilesInReverseReview.ContainsKey(SelectedProfile.Id) &&
                 p is FileNodeViewModel node &&
                 node.CanSyncNode,
            OnCommandException);
        ExcludeNodePathCommand = new RelayCommand(
            ExcludeNodePath,
            p => SelectedProfile is not null && p is FileNodeViewModel node && node.CanExcludePath);
        ExcludeNodeExtensionCommand = new RelayCommand(
            ExcludeNodeExtension,
            p => SelectedProfile is not null && p is FileNodeViewModel node && node.CanExcludeExtension);
        OpenNodeSourceInExplorerCommand = new RelayCommand(
            OpenNodeSourceInExplorer,
            p => SelectedProfile is not null && p is FileNodeViewModel);
        OpenNodeDestinationInExplorerCommand = new RelayCommand(
            OpenNodeDestinationInExplorer,
            CanOpenNodeDestination);
        CopyNodeRelativePathCommand = new RelayCommand(
            CopyNodeRelativePath,
            p => p is FileNodeViewModel node && !string.IsNullOrEmpty(node.RelativePath));

        foreach (var profile in _settings.Profiles)
        {
            Profiles.Add(new ProfileItemViewModel(profile));
        }

        if (Profiles.Count > 0)
        {
            var initial = Profiles.FirstOrDefault(p => p.Id == _settings.SelectedProfileId) ?? Profiles[0];
            _selectedProfile = initial;
            LoadExcludePatternsForActiveProfile();
        }
    }

    public async Task InitializeAsync()
    {
        NotifyActiveProfilePropertiesChanged();
        UpdateAllWatchers();

        foreach (var profileVm in Profiles.ToList())
        {
            await ScanProfileAsync(profileVm, updateActiveTree: profileVm == SelectedProfile);
        }

        RaiseAggregateStateChanged();
    }

    private void AddProfile()
    {
        var created = RequestProfileEditor?.Invoke(null);
        if (created is null)
        {
            return;
        }

        _settings.Profiles.Add(created);
        var vm = new ProfileItemViewModel(created);
        Profiles.Add(vm);
        OnPropertyChanged(nameof(HasNoProfiles));
        SyncAllProfilesCommand.RaiseCanExecuteChanged();
        SaveSettings();

        SelectedProfile = vm;
        RestartWatcherFor(created);
        AddLog(created.Id, created.Name, SyncLogAction.Info, string.Empty, "新しいプロファイルを作成しました");
    }

    private void EditSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var updated = RequestProfileEditor?.Invoke(SelectedProfile.Profile.Clone());
        if (updated is null)
        {
            return;
        }

        var target = SelectedProfile.Profile;
        var sourceChanged = !PathNormalizer.IsSamePath(target.SourcePath, updated.SourcePath);
        var destinationChanged = !PathNormalizer.IsSamePath(target.DestinationPath, updated.DestinationPath);

        target.Name = updated.Name;
        target.SourcePath = updated.SourcePath;
        target.DestinationPath = updated.DestinationPath;
        target.AutoSyncEnabled = updated.AutoSyncEnabled;
        target.CleanOrphansInDestination = updated.CleanOrphansInDestination;
        target.RespectGitIgnore = updated.RespectGitIgnore;
        target.UseContentHashCheck = updated.UseContentHashCheck;

        if (sourceChanged)
        {
            // Security: clear prior folder's selection rules so files in the new source folder are never auto-synced unintentionally
            SelectionResolver.ClearAllSelections(target);
            target.LastSyncedAt = null;
            AddLog(target.Id, target.Name, SyncLogAction.Warning, string.Empty,
                "同期元フォルダが変更されたため、安全のため選択状態をリセットしました");
        }
        else if (destinationChanged)
        {
            target.LastSyncedAt = null;
        }

        SaveSettings();
        SelectedProfile.RefreshMetadata();
        NotifyActiveProfilePropertiesChanged();
        RestartWatcherFor(target);
        _ = RefreshActiveProfileAsync();
        AddLog(target.Id, target.Name, SyncLogAction.Info, string.Empty, "プロファイル設定を更新しました");
    }

    private void DeleteSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var name = SelectedProfile.Name;
        var confirmed = RequestConfirmation?.Invoke(
            "プロファイルの削除",
            $"プロファイル「{name}」を削除しますか？\n（フォルダ内の実際のファイルは削除されません）") ?? true;

        if (!confirmed)
        {
            return;
        }

        var removing = SelectedProfile;
        StopWatcherFor(removing.Id);
        CancelSelectionSyncDebounce(removing.Id);
        _profileLocks.TryRemove(removing.Id, out _);
        _settings.Profiles.RemoveAll(p => p.Id == removing.Id);
        Profiles.Remove(removing);
        OnPropertyChanged(nameof(HasNoProfiles));
        SyncAllProfilesCommand.RaiseCanExecuteChanged();

        SelectedProfile = Profiles.FirstOrDefault();
        if (SelectedProfile is null)
        {
            _loadedTreeProfileId = null;
        }
        SaveSettings();
        RaiseAggregateStateChanged();
        AddLog(removing.Id, name, SyncLogAction.Info, string.Empty, "プロファイルを削除しました");
    }

    public async Task RefreshActiveProfileAsync()
    {
        if (SelectedProfile is null)
        {
            _loadedTreeProfileId = null;
            TreeNodes.Clear();
            NotifyActiveProfilePropertiesChanged();
            return;
        }

        await ScanProfileAsync(SelectedProfile, updateActiveTree: true);
    }

    public async Task SyncActiveProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await SynchronizeProfileAsync(SelectedProfile, triggeredByAutoWatch: false);
    }

    public async Task ReverseSyncActiveProfileAsync()
    {
        var profileVm = SelectedProfile;
        if (profileVm is null || _disposed)
        {
            return;
        }

        var gate = _profileLocks.GetOrAdd(profileVm.Id, _ => new SemaphoreSlim(1, 1));
        var ct = _disposeCts.Token;

        // Security: mark reverse review active and pause watcher BEFORE acquiring/releasing Phase 1 lock
        // so queued forward syncs (tray "Sync All" or watcher bursts) cannot race in between Plan and Preview.
        _profilesInReverseReview[profileVm.Id] = 0;

        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                CancelSelectionSyncDebounce(profileVm.Id);
                StopWatcherFor(profileVm.Id);
            });

            // Phase 1: Plan reverse sync under per-profile lock, then release before showing modal UI
            SyncProfile planSnapshot = null!;
            List<SyncProfile> otherSnapshots = [];
            ReverseSyncPlan plan;
            var planTrackedBusy = false;

            try
            {
                await gate.WaitAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (_disposed) return;

                var stillExists = false;
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    stillExists = Profiles.Any(p => p.Id == profileVm.Id);
                    if (!stillExists) return;

                    planSnapshot = profileVm.Profile.Clone();
                    otherSnapshots = SnapshotOtherProfiles(profileVm.Id);
                    IncrementBusy();
                    planTrackedBusy = true;
                    StatusMessage = $"同期先の変更を確認中: {profileVm.Name}...";
                });

                if (!stillExists) return;

                plan = await Task.Run(() => _engine.PlanReverseSync(planSnapshot, otherSnapshots, ct), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (_disposed) return;
                        AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Error, string.Empty,
                            $"同期先の確認中にエラーが発生しました: {ex.Message}");
                        StatusMessage = $"逆反映の確認エラー: {ex.Message}";
                        RequestNotification?.Invoke("同期先 → 同期元へ反映", $"同期先の確認中にエラーが発生しました:\n{ex.Message}", true);
                    });
                }
                return;
            }
            finally
            {
                if (!_disposed && planTrackedBusy)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (!_disposed) DecrementBusy();
                    });
                }

                try
                {
                    gate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed during shutdown
                }
            }

            if (_disposed) return;

            // Phase 2: Handle safety block, no-op, or user preview & selection on UI thread
            (IReadOnlyList<ReverseSyncApprovedItem> ApprovedItems, bool AutoSelectNewFiles)? approval = null;

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || !Profiles.Any(p => p.Id == profileVm.Id)) return;

                if (plan.BlockedBySafetyCheck)
                {
                    var errMsg = plan.SafetyErrorMessage ?? "安全チェックにより同期元への反映をブロックしました。";
                    AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Error, string.Empty, errMsg);
                    StatusMessage = $"安全チェックにより停止: {errMsg}";
                    RequestNotification?.Invoke("同期元への反映をブロックしました", errMsg, true);
                    return;
                }

                if (plan.Candidates.Count == 0)
                {
                    var baseMessage = plan.Warnings.FirstOrDefault(w => w.Contains("まだ存在しない", StringComparison.Ordinal))
                        ?? "同期先から同期元へ反映する変更・新規ファイルはありません。";
                    var skippedNote = plan.SkippedItems.Count > 0
                        ? $"\n\n※ 除外ルール等により保護・スキップされた項目: {plan.SkippedItems.Count} 件"
                        : string.Empty;

                    StatusMessage = "同期先から同期元へ反映する変更はありません";
                    RequestNotification?.Invoke("同期先 → 同期元へ反映", baseMessage + skippedNote, false);
                    return;
                }

                approval = RequestReverseSyncApproval?.Invoke(planSnapshot, plan);
                if (approval is null || approval.Value.ApprovedItems.Count == 0)
                {
                    StatusMessage = "同期元への反映をキャンセルしました";
                }
            });

            if (_disposed || approval is null || approval.Value.ApprovedItems.Count == 0)
            {
                return;
            }

            // Phase 3: Apply selected reverse changes under per-profile lock while watcher remains paused
            await ApplyReverseSyncProfileAsync(
                profileVm,
                approval.Value.ApprovedItems,
                approval.Value.AutoSelectNewFiles);
        }
        finally
        {
            _profilesInReverseReview.TryRemove(profileVm.Id, out _);
            if (!_disposed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed && Profiles.Any(p => p.Id == profileVm.Id))
                    {
                        RestartWatcherFor(profileVm.Profile);
                    }
                });
            }
        }
    }

    private async Task ApplyReverseSyncProfileAsync(
        ProfileItemViewModel profileVm,
        IReadOnlyList<ReverseSyncApprovedItem> approvedItems,
        bool autoSelectNewFiles)
    {
        if (_disposed) return;

        var gate = _profileLocks.GetOrAdd(profileVm.Id, _ => new SemaphoreSlim(1, 1));
        var ct = _disposeCts.Token;

        try
        {
            await gate.WaitAsync(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        var trackedBusy = false;
        try
        {
            if (_disposed) return;

            var stillExists = false;
            SyncProfile applySnapshot = null!;
            List<SyncProfile> otherSnapshots = [];
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                stillExists = Profiles.Any(p => p.Id == profileVm.Id);
                if (!stillExists) return;

                applySnapshot = profileVm.Profile.Clone();
                otherSnapshots = SnapshotOtherProfiles(profileVm.Id);
                profileVm.IsSyncing = true;
                IncrementBusy();
                trackedBusy = true;
                if (SelectedProfile?.Id == profileVm.Id)
                {
                    StatusMessage = $"同期元へ反映中: {profileVm.Name}...";
                    OnPropertyChanged(nameof(ActiveWatchStateLabel));
                }
                RaiseAggregateStateChanged();
            });

            if (!stillExists) return;

            var reverseResult = await Task.Run(
                () => _engine.ApplyReverseSyncAsync(applySnapshot, approvedItems, otherSnapshots, ct),
                ct);

            SyncProfile postScanSnapshot = null!;
            List<SyncProfile> postOtherSnapshots = [];
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;

                if (autoSelectNewFiles && reverseResult.NewlyCreatedRelativePaths.Count > 0)
                {
                    foreach (var newRel in reverseResult.NewlyCreatedRelativePaths)
                    {
                        if (!SelectionResolver.IsPathSelected(profileVm.Profile, newRel))
                        {
                            SelectionResolver.SetSelection(profileVm.Profile, newRel, true);
                        }
                    }
                }

                if (reverseResult.ErrorCount == 0 && !reverseResult.BlockedBySafetyCheck && reverseResult.CopiedCount > 0)
                {
                    profileVm.Profile.LastSyncedAt = reverseResult.CompletedAt;
                }

                SaveSettings();
                postScanSnapshot = profileVm.Profile.Clone();
                postOtherSnapshots = SnapshotOtherProfiles(profileVm.Id);
            });

            var postScan = await Task.Run(() => _engine.Scan(postScanSnapshot, postOtherSnapshots, ct), ct);

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                profileVm.IsSyncing = false;
                profileVm.UpdateSummary(postScan.Summary, GlobalAutoSyncPaused);

                foreach (var entry in reverseResult.Logs)
                {
                    InsertLog(entry);
                }

                if (SelectedProfile?.Id == profileVm.Id)
                {
                    RebuildTreePreservingExpansion(profileVm.Id, postScan.RootNodes);
                    NotifyActiveProfilePropertiesChanged();
                    StatusMessage = reverseResult.BlockedBySafetyCheck
                        ? $"安全チェックにより停止: {reverseResult.SafetyErrorMessage}"
                        : $"同期元へ反映完了 (反映: {reverseResult.CopiedCount}件 / スキップ: {reverseResult.SkippedCount}件 / エラー: {reverseResult.ErrorCount}件)";
                }

                RaiseAggregateStateChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Error, string.Empty,
                        $"同期元への反映処理中にエラーが発生しました: {ex.Message}");
                    if (SelectedProfile?.Id == profileVm.Id)
                    {
                        StatusMessage = $"逆反映エラー: {ex.Message}";
                    }
                });
            }
        }
        finally
        {
            if (!_disposed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    profileVm.IsSyncing = false;
                    if (trackedBusy)
                    {
                        DecrementBusy();
                    }
                    if (SelectedProfile?.Id == profileVm.Id)
                    {
                        OnPropertyChanged(nameof(ActiveWatchStateLabel));
                    }
                    RaiseAggregateStateChanged();
                });
            }

            try
            {
                gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed during shutdown
            }
        }
    }

    public async Task SyncAllProfilesAsync()
    {
        foreach (var profileVm in Profiles.ToList())
        {
            await SynchronizeProfileAsync(profileVm, triggeredByAutoWatch: false);
        }
    }

    private async Task ScanProfileAsync(ProfileItemViewModel profileVm, bool updateActiveTree)
    {
        if (_disposed) return;

        var gate = _profileLocks.GetOrAdd(profileVm.Id, _ => new SemaphoreSlim(1, 1));
        var ct = _disposeCts.Token;

        try
        {
            await gate.WaitAsync(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        var trackedBusy = false;
        try
        {
            if (_disposed) return;

            SyncProfile profileSnapshot = null!;
            List<SyncProfile> otherSnapshots = [];
            var stillExists = false;
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                stillExists = Profiles.Any(p => p.Id == profileVm.Id);
                if (!stillExists) return;

                profileSnapshot = profileVm.Profile.Clone();
                otherSnapshots = SnapshotOtherProfiles(profileVm.Id);
                if (updateActiveTree && SelectedProfile?.Id == profileVm.Id)
                {
                    IncrementBusy();
                    trackedBusy = true;
                    StatusMessage = $"スキャン中: {profileVm.Name}...";
                }
            });

            if (!stillExists) return;

            var scanResult = await Task.Run(() => _engine.Scan(profileSnapshot, otherSnapshots, ct), ct);

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                profileVm.UpdateSummary(scanResult.Summary, GlobalAutoSyncPaused);

                if (updateActiveTree && SelectedProfile?.Id == profileVm.Id)
                {
                    RebuildTreePreservingExpansion(profileVm.Id, scanResult.RootNodes);
                    NotifyActiveProfilePropertiesChanged();
                    StatusMessage = $"スキャン完了 ({scanResult.Summary.SelectedFiles}件選択 / 未同期 {scanResult.Summary.TotalPendingOperations}件)";
                }

                RaiseAggregateStateChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Error, string.Empty, $"スキャン中にエラーが発生しました: {ex.Message}");
                    if (SelectedProfile?.Id == profileVm.Id)
                    {
                        StatusMessage = $"スキャンエラー: {ex.Message}";
                    }
                });
            }
        }
        finally
        {
            if (!_disposed && trackedBusy)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed) DecrementBusy();
                });
            }

            try
            {
                gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed during shutdown
            }
        }
    }

    private async Task SynchronizeProfileAsync(
        ProfileItemViewModel profileVm,
        bool triggeredByAutoWatch,
        string? scopeRelativePath = null)
    {
        if (_disposed || _profilesInReverseReview.ContainsKey(profileVm.Id)) return;

        var gate = _profileLocks.GetOrAdd(profileVm.Id, _ => new SemaphoreSlim(1, 1));
        var ct = _disposeCts.Token;

        try
        {
            await gate.WaitAsync(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        var trackedBusy = false;
        try
        {
            // Re-check after acquiring lock to prevent queued forward syncs racing with Reverse Sync review
            if (_disposed || _profilesInReverseReview.ContainsKey(profileVm.Id)) return;

            var stillExists = false;
            SyncProfile syncSnapshot = null!;
            List<SyncProfile> otherSnapshots = [];
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _profilesInReverseReview.ContainsKey(profileVm.Id)) return;
                stillExists = Profiles.Any(p => p.Id == profileVm.Id);
                if (!stillExists) return;

                syncSnapshot = profileVm.Profile.Clone();
                otherSnapshots = SnapshotOtherProfiles(profileVm.Id);
                profileVm.IsSyncing = true;
                IncrementBusy();
                trackedBusy = true;
                if (SelectedProfile?.Id == profileVm.Id)
                {
                    StatusMessage = string.IsNullOrEmpty(scopeRelativePath)
                        ? $"同期中: {profileVm.Name}..."
                        : $"個別同期中: {scopeRelativePath}...";
                    OnPropertyChanged(nameof(ActiveWatchStateLabel));
                }
                RaiseAggregateStateChanged();
            });

            if (!stillExists) return;

            var syncResult = await Task.Run(
                () => string.IsNullOrEmpty(scopeRelativePath)
                    ? _engine.SynchronizeAsync(syncSnapshot, otherSnapshots, ct)
                    : _engine.SynchronizePathAsync(syncSnapshot, scopeRelativePath, otherSnapshots, ct),
                ct);

            // Re-capture latest selection snapshot for post-scan so any checkbox click during sync is reflected
            SyncProfile postScanSnapshot = null!;
            List<SyncProfile> postOtherSnapshots = [];
            await _dispatcher.InvokeAsync(() =>
            {
                if (string.IsNullOrEmpty(scopeRelativePath) && syncResult.ErrorCount == 0 && !syncResult.BlockedBySafetyCheck)
                {
                    profileVm.Profile.LastSyncedAt = syncSnapshot.LastSyncedAt;
                }
                postScanSnapshot = profileVm.Profile.Clone();
                postOtherSnapshots = SnapshotOtherProfiles(profileVm.Id);
            });

            var postScan = await Task.Run(() => _engine.Scan(postScanSnapshot, postOtherSnapshots, ct), ct);

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                profileVm.IsSyncing = false;
                profileVm.UpdateSummary(postScan.Summary, GlobalAutoSyncPaused);

                foreach (var entry in syncResult.Logs)
                {
                    // Avoid flooding logs on idle auto-watch scans with "already up-to-date" messages
                    if (triggeredByAutoWatch && entry.Action == SyncLogAction.Info && syncResult.CopiedCount == 0 && syncResult.DeletedCount == 0)
                    {
                        continue;
                    }

                    InsertLog(entry);
                }

                SaveSettings();

                if (SelectedProfile?.Id == profileVm.Id)
                {
                    RebuildTreePreservingExpansion(profileVm.Id, postScan.RootNodes);
                    NotifyActiveProfilePropertiesChanged();
                    var label = string.IsNullOrEmpty(scopeRelativePath) ? "同期完了" : $"個別同期完了 ({scopeRelativePath})";
                    StatusMessage = syncResult.BlockedBySafetyCheck
                        ? $"安全チェックにより停止: {syncResult.SafetyErrorMessage}"
                        : $"{label} (コピー: {syncResult.CopiedCount} / 削除: {syncResult.DeletedCount} / エラー: {syncResult.ErrorCount})";
                }

                RaiseAggregateStateChanged();
            });
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Error, string.Empty, $"同期処理中にエラーが発生しました: {ex.Message}");
                    if (SelectedProfile?.Id == profileVm.Id)
                    {
                        StatusMessage = $"同期エラー: {ex.Message}";
                    }
                });
            }
        }
        finally
        {
            if (!_disposed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    profileVm.IsSyncing = false;
                    if (trackedBusy)
                    {
                        DecrementBusy();
                    }
                    if (SelectedProfile?.Id == profileVm.Id)
                    {
                        OnPropertyChanged(nameof(ActiveWatchStateLabel));
                    }
                    RaiseAggregateStateChanged();
                });
            }

            try
            {
                gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed during shutdown
            }
        }
    }

    private void OnNodeSelectionToggled(FileNodeViewModel node, bool isSelected)
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var active = SelectedProfile;
        SelectionResolver.SetSelection(active.Profile, node.RelativePath, isSelected);
        SaveSettings();

        _ = RefreshAndScheduleAutoSyncAfterSelectionChangeAsync(active);
    }

    private async Task RefreshAndScheduleAutoSyncAfterSelectionChangeAsync(ProfileItemViewModel profileVm)
    {
        await ScanProfileAsync(profileVm, updateActiveTree: SelectedProfile?.Id == profileVm.Id);

        if (GlobalAutoSyncPaused || !profileVm.Profile.AutoSyncEnabled)
        {
            return;
        }

        // Short debounce so rapid checkbox toggling batches cleanly into one sync
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _selectionSyncDebouncers.AddOrUpdate(profileVm.Id, cts, (_, old) =>
        {
            try
            {
                old.Cancel();
                old.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed
            }
            return cts;
        });

        try
        {
            await Task.Delay(500, token);
            if (_disposed || token.IsCancellationRequested || GlobalAutoSyncPaused || !profileVm.Profile.AutoSyncEnabled)
            {
                return;
            }

            // Ensure the profile was not deleted while debouncing
            var stillExists = await _dispatcher.InvokeAsync(() => !_disposed && Profiles.Any(p => p.Id == profileVm.Id));
            if (stillExists)
            {
                await SynchronizeProfileAsync(profileVm, triggeredByAutoWatch: true);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Superseded by another checkbox click, profile deletion, or shutdown
        }
    }

    private void SelectAllInActiveProfile()
    {
        if (SelectedProfile is null) return;
        SelectionResolver.SetSelection(SelectedProfile.Profile, ".", true);
        SaveSettings();
        _ = RefreshAndScheduleAutoSyncAfterSelectionChangeAsync(SelectedProfile);
    }

    private void ClearSelectionInActiveProfile()
    {
        if (SelectedProfile is null) return;
        SelectionResolver.ClearAllSelections(SelectedProfile.Profile);
        SaveSettings();
        _ = RefreshAndScheduleAutoSyncAfterSelectionChangeAsync(SelectedProfile);
    }

    private void SetAllExpanded(bool expanded)
    {
        foreach (var node in TreeNodes)
        {
            node.SetExpandedRecursive(expanded);
        }
    }

    private void RebuildTreePreservingExpansion(Guid profileId, List<FileTreeNode> rootNodes)
    {
        var isSameProfile = _loadedTreeProfileId == profileId && TreeNodes.Count > 0;
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (isSameProfile)
        {
            foreach (var existing in TreeNodes)
            {
                existing.CollectExpandedPaths(expanded);
            }
        }

        _loadedTreeProfileId = profileId;
        var autoExpandTopLevel = !isSameProfile;

        TreeNodes.Clear();
        foreach (var model in rootNodes)
        {
            TreeNodes.Add(new FileNodeViewModel(model, OnNodeSelectionToggled, expanded, autoExpandTopLevel, depth: 0));
        }

        ApplyTreeFilter();
        ExpandAllCommand.RaiseCanExecuteChanged();
        CollapseAllCommand.RaiseCanExecuteChanged();
    }

    private void ApplyTreeFilter()
    {
        foreach (var node in TreeNodes)
        {
            node.ApplyFilter(SearchText, FilterMode, ShowExcludedItems);
        }
    }

    private void LoadExcludePatternsForActiveProfile()
    {
        ExcludePatterns.Clear();
        if (SelectedProfile is null) return;
        foreach (var pattern in SelectedProfile.Profile.ExcludePatterns)
        {
            ExcludePatterns.Add(pattern);
        }
    }

    private async Task SyncNodeAsync(object? parameter)
    {
        if (_disposed ||
            SelectedProfile is not { } profileVm ||
            _profilesInReverseReview.ContainsKey(profileVm.Id) ||
            parameter is not FileNodeViewModel node ||
            !node.CanSyncNode)
        {
            return;
        }

        // If the target file or folder is currently unchecked, select it so it is synced and won't be pruned as an orphan
        var shouldSelect = node.IsDirectory ? node.IsChecked == false : node.IsChecked != true;
        if (shouldSelect)
        {
            SelectionResolver.SetSelection(profileVm.Profile, node.RelativePath, true);
            SaveSettings();
        }

        await SynchronizeProfileAsync(profileVm, triggeredByAutoWatch: false, scopeRelativePath: node.RelativePath);
    }

    private void ExcludeNodePath(object? parameter)
    {
        if (SelectedProfile is not { } profileVm || parameter is not FileNodeViewModel node)
        {
            return;
        }

        var pattern = node.ExactExclusionPattern;
        if (string.IsNullOrEmpty(pattern))
        {
            StatusMessage = "この項目に対する除外パターンを生成できませんでした。";
            return;
        }

        var alreadyExists = profileVm.Profile.ExcludePatterns.Any(
            p => string.Equals(p, pattern, StringComparison.OrdinalIgnoreCase));

        if (AddPatternToActiveProfile(pattern))
        {
            if (alreadyExists)
            {
                StatusMessage = $"除外ルールはすでに登録されています: {pattern}";
            }
            else
            {
                StatusMessage = $"除外ルールを追加しました: {pattern}";
                AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Info, node.RelativePath, $"除外ルールを追加: {pattern}");
            }
        }
    }

    private void ExcludeNodeExtension(object? parameter)
    {
        if (SelectedProfile is not { } profileVm || parameter is not FileNodeViewModel node)
        {
            return;
        }

        var pattern = node.ExtensionExclusionPattern;
        if (string.IsNullOrEmpty(pattern))
        {
            StatusMessage = "このファイルから拡張子除外パターンを生成できません。";
            return;
        }

        var alreadyExists = profileVm.Profile.ExcludePatterns.Any(
            p => string.Equals(p, pattern, StringComparison.OrdinalIgnoreCase));

        if (AddPatternToActiveProfile(pattern))
        {
            if (alreadyExists)
            {
                StatusMessage = $"除外ルールはすでに登録されています: {pattern}";
            }
            else
            {
                StatusMessage = $"拡張子の除外ルールを追加しました: {pattern}";
                AddLog(profileVm.Id, profileVm.Name, SyncLogAction.Info, node.RelativePath, $"除外ルールを追加: {pattern}");
            }
        }
    }

    private void OpenNodeSourceInExplorer(object? parameter)
    {
        if (SelectedProfile is not { } profileVm || parameter is not FileNodeViewModel node)
        {
            return;
        }

        if (!PathNormalizer.TryNormalizeFullPath(profileVm.SourcePath, out var sourceRoot, out _) ||
            !PathNormalizer.TryCombineUnderRoot(sourceRoot, node.RelativePath, out var targetPath))
        {
            StatusMessage = "同期元パスが無効です。";
            return;
        }

        OpenPathInExplorer(
            sourceRoot,
            targetPath,
            node.IsDirectory,
            "同期元のファイルまたはフォルダが見つかりません。");
    }

    private bool CanOpenNodeDestination(object? parameter)
    {
        if (SelectedProfile is not { } profileVm || parameter is not FileNodeViewModel node || node.IsExcludedByRule)
        {
            return false;
        }

        if (!PathNormalizer.TryNormalizeFullPath(profileVm.DestinationPath, out var destRoot, out _) ||
            !PathNormalizer.TryCombineUnderRoot(destRoot, node.RelativePath, out var targetPath))
        {
            return false;
        }

        return node.IsDirectory ? Directory.Exists(targetPath) : File.Exists(targetPath);
    }

    private void OpenNodeDestinationInExplorer(object? parameter)
    {
        if (SelectedProfile is not { } profileVm || parameter is not FileNodeViewModel node)
        {
            return;
        }

        if (!PathNormalizer.TryNormalizeFullPath(profileVm.DestinationPath, out var destRoot, out _) ||
            !PathNormalizer.TryCombineUnderRoot(destRoot, node.RelativePath, out var targetPath))
        {
            StatusMessage = "同期先パスが無効です。";
            return;
        }

        OpenPathInExplorer(
            destRoot,
            targetPath,
            node.IsDirectory,
            "同期先にこの項目はまだ存在しません（未同期または除外対象です）。");
    }

    private void CopyNodeRelativePath(object? parameter)
    {
        if (parameter is not FileNodeViewModel node || string.IsNullOrEmpty(node.RelativePath))
        {
            return;
        }

        try
        {
            Clipboard.SetText(node.RelativePath);
            StatusMessage = $"相対パスをコピーしました: {node.RelativePath}";
        }
        catch
        {
            StatusMessage = "クリップボードへのコピーに失敗しました。";
        }
    }

    private void AddExcludePattern()
    {
        if (SelectedProfile is null) return;
        var trimmed = NewExcludePattern.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        if (AddPatternToActiveProfile(trimmed))
        {
            NewExcludePattern = string.Empty;
        }
    }

    private void AddPresetPattern(object? parameter)
    {
        if (SelectedProfile is null || parameter is not string pattern) return;
        AddPatternToActiveProfile(pattern);
    }

    private bool AddPatternToActiveProfile(string pattern)
    {
        if (SelectedProfile is null) return false;

        if (!ExclusionMatcher.ValidateUserPattern(pattern, out var validationError))
        {
            StatusMessage = validationError ?? "無効な除外パターンです。";
            return false;
        }

        var trimmed = pattern.Trim();
        if (SelectedProfile.Profile.ExcludePatterns.Any(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (SelectedProfile.Profile.ExcludePatterns.Count >= ExclusionMatcher.MaxRulesPerScope)
        {
            StatusMessage = $"除外パターンは最大 {ExclusionMatcher.MaxRulesPerScope} 件まで登録できます。";
            return false;
        }

        var active = SelectedProfile;
        active.Profile.ExcludePatterns.Add(trimmed);
        ExcludePatterns.Add(trimmed);
        SaveSettings();
        RestartWatcherFor(active.Profile);

        // If auto-sync is enabled, also trigger debounced cleanup so newly excluded files are purged from destination
        _ = RefreshAndScheduleAutoSyncAfterSelectionChangeAsync(active);
        return true;
    }

    private void RemoveExcludePattern(object? parameter)
    {
        if (SelectedProfile is null || parameter is not string pattern) return;
        SelectedProfile.Profile.ExcludePatterns.RemoveAll(p => string.Equals(p, pattern, StringComparison.OrdinalIgnoreCase));
        ExcludePatterns.Remove(pattern);
        SaveSettings();
        RestartWatcherFor(SelectedProfile.Profile);
        _ = RefreshActiveProfileAsync();
    }

    private void ResetExcludePatterns()
    {
        if (SelectedProfile is null) return;
        SelectedProfile.Profile.ExcludePatterns = SyncProfile.CreateDefaultExcludePatterns();
        LoadExcludePatternsForActiveProfile();
        SaveSettings();
        RestartWatcherFor(SelectedProfile.Profile);
        _ = RefreshActiveProfileAsync();
    }

    private void UpdateAllWatchers()
    {
        foreach (var vm in Profiles)
        {
            RestartWatcherFor(vm.Profile);
        }
    }

    private void RestartWatcherFor(SyncProfile profile)
    {
        StopWatcherFor(profile.Id);

        if (_disposed || GlobalAutoSyncPaused || !profile.AutoSyncEnabled || _profilesInReverseReview.ContainsKey(profile.Id))
        {
            return;
        }

        var watcher = new ProfileWatcher(profile.Id);
        watcher.ChangesDetected += OnWatcherChangesDetected;
        EventHandler<string> errorHandler = (_, msg) =>
        {
            if (_disposed) return;
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                AddLog(profile.Id, profile.Name, SyncLogAction.Warning, string.Empty, msg);
            });
        };
        watcher.WatcherError += errorHandler;

        _watchers[profile.Id] = watcher;
        _watcherErrorHandlers[profile.Id] = errorHandler;
        watcher.Start(profile);
    }

    private void StopWatcherFor(Guid profileId)
    {
        if (_watchers.TryGetValue(profileId, out var watcher))
        {
            watcher.ChangesDetected -= OnWatcherChangesDetected;
            if (_watcherErrorHandlers.TryGetValue(profileId, out var errorHandler))
            {
                watcher.WatcherError -= errorHandler;
                _watcherErrorHandlers.Remove(profileId);
            }
            watcher.Dispose();
            _watchers.Remove(profileId);
        }
    }

    private void CancelSelectionSyncDebounce(Guid profileId)
    {
        if (_selectionSyncDebouncers.TryRemove(profileId, out var cts))
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed
            }
        }
    }

    private void IncrementBusy()
    {
        _busyCount++;
        IsBusy = _busyCount > 0;
    }

    private void DecrementBusy()
    {
        _busyCount = Math.Max(0, _busyCount - 1);
        IsBusy = _busyCount > 0;
    }

    private void OnCommandException(Exception ex)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            AddLog(SelectedProfile?.Id ?? Guid.Empty, SelectedProfile?.Name ?? "システム", SyncLogAction.Error, string.Empty,
                $"操作中にエラーが発生しました: {ex.Message}");
            StatusMessage = $"エラー: {ex.Message}";
        });
    }

    private void OnWatcherChangesDetected(object? sender, Guid profileId)
    {
        if (_disposed || _profilesInReverseReview.ContainsKey(profileId)) return;

        // Marshal lookup and UI-bound state checks onto the WPF UI thread
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            var profileVm = Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profileVm is null) return;

            if (!GlobalAutoSyncPaused && profileVm.Profile.AutoSyncEnabled)
            {
                _ = SynchronizeProfileAsync(profileVm, triggeredByAutoWatch: true);
            }
            else
            {
                _ = ScanProfileAsync(profileVm, updateActiveTree: SelectedProfile?.Id == profileId);
            }
        });
    }

    private void NotifyActiveProfilePropertiesChanged()
    {
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(HasNoProfiles));
        OnPropertyChanged(nameof(ActiveSummary));
        OnPropertyChanged(nameof(ActiveRespectGitIgnore));
        OnPropertyChanged(nameof(ActiveAutoSyncEnabled));
        OnPropertyChanged(nameof(ActiveCleanOrphans));
        OnPropertyChanged(nameof(ActiveWatchStateLabel));
        OnPropertyChanged(nameof(ActiveLastSyncedDisplay));
        OnPropertyChanged(nameof(ActiveSelectedSizeDisplay));
        OnPropertyChanged(nameof(ActiveSafetyWarningText));
        OnPropertyChanged(nameof(HasActiveSafetyWarning));

        EditProfileCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        SyncNowCommand.RaiseCanExecuteChanged();
        ReverseSyncCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        OpenSourceFolderCommand.RaiseCanExecuteChanged();
        OpenDestinationFolderCommand.RaiseCanExecuteChanged();
        AddExcludePatternCommand.RaiseCanExecuteChanged();
        ResetExcludePatternsCommand.RaiseCanExecuteChanged();
        RefreshNodeContextMenuCommands();
    }

    public void RefreshNodeContextMenuCommands()
    {
        SyncNodeCommand.RaiseCanExecuteChanged();
        ExcludeNodePathCommand.RaiseCanExecuteChanged();
        ExcludeNodeExtensionCommand.RaiseCanExecuteChanged();
        OpenNodeSourceInExplorerCommand.RaiseCanExecuteChanged();
        OpenNodeDestinationInExplorerCommand.RaiseCanExecuteChanged();
        CopyNodeRelativePathCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAggregateStateChanged()
    {
        OnPropertyChanged(nameof(AggregateState));
        OnPropertyChanged(nameof(TrayTooltipText));
        AggregateStateChanged?.Invoke(this, AggregateState);
    }

    private void AddLog(Guid profileId, string profileName, SyncLogAction action, string relativePath, string message)
    {
        InsertLog(new SyncLogEntry
        {
            Timestamp = DateTimeOffset.Now,
            ProfileId = profileId,
            ProfileName = profileName,
            Action = action,
            RelativePath = relativePath,
            Message = message
        });
    }

    private void InsertLog(SyncLogEntry entry)
    {
        Logs.Insert(0, entry);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(Logs.Count - 1);
        }
    }

    private void SaveSettings()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            StatusMessage = $"設定の保存に失敗: {ex.Message}";
        }
    }

    private List<SyncProfile> SnapshotOtherProfiles(Guid excludeProfileId)
    {
        return Profiles
            .Where(p => p.Id != excludeProfileId)
            .Select(p => p.Profile.Clone())
            .ToList();
    }

    private void OpenFolder(string? path)
    {
        if (!PathNormalizer.TryNormalizeFullPath(path, out var fullPath, out _))
        {
            StatusMessage = "フォルダパスが無効です。";
            return;
        }

        // Security: never pass arbitrary files/URLs or symlinks pointing to UNC shares to explorer.exe.
        if (!Directory.Exists(fullPath))
        {
            StatusMessage = "フォルダはまだ存在しません（同期先フォルダは初回同期時に作成されます）。";
            return;
        }

        if (PathNormalizer.HasReparsePointInPathOrAncestors(fullPath) ||
            !PathNormalizer.TryResolveRealPath(fullPath, out var realPath) ||
            !Directory.Exists(realPath))
        {
            StatusMessage = "安全のため、シンボリックリンク／ジャンクションまたは実体検証に失敗したフォルダは開けません。";
            return;
        }

        try
        {
            // Security: invoke explorer.exe via absolute Windows path to prevent CWD binary hijacking
            var explorerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");

            var psi = new ProcessStartInfo(explorerPath)
            {
                UseShellExecute = false
            };
            psi.ArgumentList.Add(realPath);
            using var _ = Process.Start(psi);
        }
        catch
        {
            StatusMessage = "エクスプローラーの起動に失敗しました。";
        }
    }

    private void OpenPathInExplorer(string rootFullPath, string targetFullPath, bool isDirectory, string missingMessage)
    {
        if (!PathNormalizer.IsSubPathOf(targetFullPath, rootFullPath))
        {
            StatusMessage = "許可されたフォルダ外のパスは開けません。";
            return;
        }

        var exists = isDirectory ? Directory.Exists(targetFullPath) : File.Exists(targetFullPath);
        if (!exists)
        {
            StatusMessage = missingMessage;
            return;
        }

        if (PathNormalizer.HasReparsePointInPathOrAncestors(targetFullPath) ||
            !PathNormalizer.TryResolveRealPath(rootFullPath, out var realRoot) ||
            !PathNormalizer.TryResolveRealPath(targetFullPath, out var realTarget))
        {
            StatusMessage = "安全のため、シンボリックリンク／ジャンクションまたは実体検証に失敗した項目は開けません。";
            return;
        }

        if (!PathNormalizer.IsSamePath(realTarget, realRoot) && !PathNormalizer.IsSubPathOf(realTarget, realRoot))
        {
            StatusMessage = "安全のため、実体パスが基準フォルダ外を指す項目は開けません。";
            return;
        }

        try
        {
            if (!isDirectory && TrySelectFileInExplorer(realTarget))
            {
                return;
            }

            var explorerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");

            var psi = new ProcessStartInfo(explorerPath)
            {
                UseShellExecute = false
            };

            if (isDirectory)
            {
                if (!realTarget.Contains('"') && !realTarget.EndsWith('\\'))
                {
                    psi.Arguments = $"\"{realTarget}\"";
                }
                else
                {
                    psi.ArgumentList.Add(realTarget);
                }
            }
            else if (!realTarget.Contains('"') && !realTarget.EndsWith('\\'))
            {
                psi.Arguments = $"/select,\"{realTarget}\"";
            }
            else
            {
                psi.ArgumentList.Add("/select,");
                psi.ArgumentList.Add(realTarget);
            }

            using var _ = Process.Start(psi);
        }
        catch
        {
            StatusMessage = "エクスプローラーの起動に失敗しました。";
        }
    }

    private static bool TrySelectFileInExplorer(string fileFullPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var pidl = NativeExplorerShell.ILCreateFromPathW(fileFullPath);
        if (pidl == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return NativeExplorerShell.SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0) >= 0;
        }
        finally
        {
            NativeExplorerShell.ILFree(pidl);
        }
    }

    private static class NativeExplorerShell
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern IntPtr ILCreateFromPathW(string pszPath);

        [DllImport("shell32.dll", ExactSpelling = true)]
        public static extern void ILFree(IntPtr pidl);

        [DllImport("shell32.dll", ExactSpelling = true)]
        public static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        return $"{mb:0.##} MB";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _disposeCts.Cancel();

        foreach (var watcher in _watchers.Values)
        {
            watcher.Dispose();
        }
        _watchers.Clear();
        _watcherErrorHandlers.Clear();

        foreach (var cts in _selectionSyncDebouncers.Values)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed
            }
        }
        _selectionSyncDebouncers.Clear();

        _disposeCts.Dispose();
    }
}
