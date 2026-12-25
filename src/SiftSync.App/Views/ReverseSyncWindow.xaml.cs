using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SiftSync.App.ViewModels;
using SiftSync.Core.Models;

namespace SiftSync.App.Views;

public sealed record ReverseSyncApproval(
    IReadOnlyList<ReverseSyncApprovedItem> ApprovedItems,
    bool AutoSelectNewFiles);

public partial class ReverseSyncWindow : Window
{
    private readonly ObservableCollection<ReverseSyncCandidateItem> _items = new();

    public ReverseSyncApproval? ResultApproval { get; private set; }

    public ReverseSyncWindow(SyncProfile profile, ReverseSyncPlan plan)
    {
        InitializeComponent();

        ProfileHeaderGroup.Header = $"同期先 → 同期元へ反映（{profile.Name}）";
        DestinationPathText.Text = profile.DestinationPath;
        DestinationPathText.ToolTip = profile.DestinationPath;
        SourcePathText.Text = profile.SourcePath;
        SourcePathText.ToolTip = profile.SourcePath;

        UpdateCountText.Text = $"更新: {plan.UpdateFileCount} 件";
        NewCountText.Text = $"新規取り込み: {plan.NewFileCount} 件";

        if (plan.ConflictFileCount > 0 || plan.HighRiskFileCount > 0)
        {
            ConflictBadge.Visibility = Visibility.Visible;
            ConflictCountText.Text = (plan.ConflictFileCount, plan.HighRiskFileCount) switch
            {
                (> 0, > 0) => $"要注意: 競合 {plan.ConflictFileCount}件 / 危険ファイル {plan.HighRiskFileCount}件",
                (> 0, 0) => $"同期元が新しい: {plan.ConflictFileCount} 件",
                _ => $"要注意ファイル: {plan.HighRiskFileCount} 件"
            };
            ConflictWarningBanner.Visibility = Visibility.Visible;
        }

        if (plan.SkippedItems.Count > 0)
        {
            SkippedBadge.Visibility = Visibility.Visible;
            SkippedCountText.Text = $"除外ルール等で保護スキップ: {plan.SkippedItems.Count} 件";

            var previewLines = plan.SkippedItems
                .Take(20)
                .Select(s => $"• {s.RelativePath} — {s.Reason}")
                .ToList();
            if (plan.SkippedItems.Count > 20)
            {
                previewLines.Add($"...他 {plan.SkippedItems.Count - 20} 件");
            }
            SkippedBadge.ToolTip = string.Join("\n", previewLines);
        }

        AutoSelectNewCheck.Visibility = plan.NewFileCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var candidate in plan.Candidates)
        {
            var item = new ReverseSyncCandidateItem(candidate, UpdateSelectionSummary);
            _items.Add(item);
        }

        CandidatesGrid.ItemsSource = _items;
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        var selectedCount = _items.Count(i => i.IsSelected);
        SelectedSummaryText.Text = $"選択中: {selectedCount} / {_items.Count} 件";
        ApplyButton.Content = selectedCount > 0
            ? $"選択した {selectedCount} 件を同期元へ反映"
            : "同期元へ反映";
        ApplyButton.IsEnabled = selectedCount > 0;
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
        {
            item.SetSelectedSilent(true);
        }
        UpdateSelectionSummary();
    }

    private void OnSelectRecommendedClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
        {
            item.SetSelectedSilent(item.Model.DefaultSelected);
        }
        UpdateSelectionSummary();
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
        {
            item.SetSelectedSilent(false);
        }
        UpdateSelectionSummary();
    }

    private void OnCandidatesGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space &&
            e.OriginalSource is not CheckBox &&
            CandidatesGrid.SelectedItem is ReverseSyncCandidateItem item)
        {
            item.IsSelected = !item.IsSelected;
            e.Handled = true;
        }
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        var approvedItems = _items
            .Where(i => i.IsSelected)
            .Select(i => new ReverseSyncApprovedItem(
                i.Model.RelativePath,
                i.Model.DestinationSha256,
                i.Model.SourceSha256,
                i.Model.Kind))
            .ToList();

        if (approvedItems.Count == 0)
        {
            return;
        }

        ResultApproval = new ReverseSyncApproval(
            approvedItems,
            AutoSelectNewCheck.IsChecked == true);
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

public sealed class ReverseSyncCandidateItem : ObservableObject
{
    private static readonly SolidColorBrush NewBg = CreateFrozenBrush("#E6F4EA");
    private static readonly SolidColorBrush NewFg = CreateFrozenBrush("#006400");
    private static readonly SolidColorBrush UpdateBg = CreateFrozenBrush("#E8EEF9");
    private static readonly SolidColorBrush UpdateFg = CreateFrozenBrush("#000080");
    private static readonly SolidColorBrush ConflictBg = CreateFrozenBrush("#FFF4CC");
    private static readonly SolidColorBrush ConflictFg = CreateFrozenBrush("#804000");

    private readonly Action _onSelectionChanged;
    private bool _isSelected;

    public ReverseSyncCandidate Model { get; }

    public string RelativePath => Model.RelativePath;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged();
            }
        }
    }

    public string KindLabel => Model.IsHighRiskFile
        ? (Model.Kind == ReverseSyncChangeKind.ConflictSourceNewer ? "競合・要注意" : "要注意ファイル")
        : Model.Kind switch
        {
            ReverseSyncChangeKind.NewInSource => "新規取り込み",
            ReverseSyncChangeKind.ConflictSourceNewer => "同期元が新しい",
            _ => "更新 (上書き)"
        };

    public Brush KindBadgeBackground => Model.IsHighRiskFile
        ? ConflictBg
        : Model.Kind switch
        {
            ReverseSyncChangeKind.NewInSource => NewBg,
            ReverseSyncChangeKind.ConflictSourceNewer => ConflictBg,
            _ => UpdateBg
        };

    public Brush KindBadgeForeground => Model.IsHighRiskFile
        ? ConflictFg
        : Model.Kind switch
        {
            ReverseSyncChangeKind.NewInSource => NewFg,
            ReverseSyncChangeKind.ConflictSourceNewer => ConflictFg,
            _ => UpdateFg
        };

    public string SizeSummary => Model.Kind == ReverseSyncChangeKind.NewInSource
        ? FormatBytes(Model.DestinationSizeBytes)
        : $"{FormatBytes(Model.SourceSizeBytes ?? 0)} → {FormatBytes(Model.DestinationSizeBytes)}";

    public string TimestampDisplay =>
        Model.DestinationLastWriteTimeUtc.ToLocalTime().ToString("MM/dd HH:mm:ss");

    public string TooltipText
    {
        get
        {
            var destTime = Model.DestinationLastWriteTimeUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss");
            var highRiskNote = Model.IsHighRiskFile
                ? $"\n⚠ 要注意: {Model.HighRiskReason ?? "設定または実行可能ファイル"}（初期状態でチェックを外しています）"
                : string.Empty;

            if (Model.Kind == ReverseSyncChangeKind.NewInSource)
            {
                return $"{RelativePath}\n種別: 新規取り込み（同期元に存在しません）\n同期先サイズ: {FormatBytes(Model.DestinationSizeBytes)}\n同期先更新日時: {destTime}{highRiskNote}";
            }

            var srcTime = Model.SourceLastWriteTimeUtc?.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss") ?? "-";
            var conflictNote = Model.Kind == ReverseSyncChangeKind.ConflictSourceNewer
                ? "\n⚠ 注意: 同期元ファイルのほうが新しい更新日時です。"
                : string.Empty;
            var selectionNote = !Model.IsAlreadySelectedInProfile
                ? "\n※ このファイルは現在プロファイルの同期選択対象外です。"
                : string.Empty;

            return $"{RelativePath}\n同期元: {FormatBytes(Model.SourceSizeBytes ?? 0)} ({srcTime})\n同期先: {FormatBytes(Model.DestinationSizeBytes)} ({destTime}){conflictNote}{highRiskNote}{selectionNote}";
        }
    }

    public ReverseSyncCandidateItem(ReverseSyncCandidate model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = model.DefaultSelected;
    }

    public void SetSelectedSilent(bool value)
    {
        SetProperty(ref _isSelected, value, nameof(IsSelected));
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        return $"{mb:0.##} MB";
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}
