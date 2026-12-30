using System.Collections.ObjectModel;
using SiftSync.Core.Models;
using SiftSync.Core.Services;

namespace SiftSync.App.ViewModels;

public enum TreeFilterMode
{
    All,
    SelectedOnly,
    PendingOnly
}

public sealed class FileNodeViewModel : ObservableObject
{
    private readonly Action<FileNodeViewModel, bool> _onUserSelectionToggled;
    private bool? _isChecked;
    private bool _isExpanded;
    private bool _isVisible = true;
    private bool _suppressSelectionCallback;

    public string Name { get; }
    public string RelativePath { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public long SizeBytes { get; }
    public DateTimeOffset LastWriteTimeUtc { get; }
    public bool IsExcludedByRule { get; }
    public string? MatchedExclusionRule { get; }
    public FileSyncStatus Status { get; }
    public string? ErrorMessage { get; }
    public int SelectedFileCount { get; }
    public int SyncedFileCount { get; }
    public int PendingFileCount { get; }
    public int ErrorFileCount { get; }

    public ObservableCollection<FileNodeViewModel> Children { get; } = new();

    public bool IsSelectable => !IsExcludedByRule;

    public string? ExactExclusionPattern => ExclusionMatcher.BuildExactPathPattern(RelativePath, IsDirectory);

    public string? ExtensionExclusionPattern => IsDirectory ? null : ExclusionMatcher.BuildExtensionPattern(Name);

    public bool HasExtensionExclusionPattern => !string.IsNullOrEmpty(ExtensionExclusionPattern);

    public bool CanExcludePath => !IsExcludedByRule && !string.IsNullOrEmpty(ExactExclusionPattern);

    public bool CanExcludeExtension => !IsExcludedByRule && HasExtensionExclusionPattern;

    public bool CanAddExclusionRule => CanExcludePath || CanExcludeExtension;

    public bool CanSyncNode => !IsExcludedByRule;

    public string ExcludePathMenuHeader => ExactExclusionPattern is not null
        ? $"このパスを除外 ({ExactExclusionPattern})"
        : "このパスを除外";

    public string ExcludeExtensionMenuHeader => ExtensionExclusionPattern is not null
        ? $"この拡張子を除外 ({ExtensionExclusionPattern})"
        : "この拡張子を除外";

    public string SyncNodeMenuHeader
    {
        get
        {
            if (IsExcludedByRule)
            {
                return "この項目だけ今すぐ同期（除外ルール保護中）";
            }

            if (IsDirectory)
            {
                return IsChecked == false
                    ? "選択してこのフォルダだけ同期"
                    : "このフォルダだけ今すぐ同期";
            }

            return IsChecked != true
                ? "選択してこのファイルだけ同期"
                : "このファイルだけ今すぐ同期";
        }
    }

    public string IconGlyph => IsDirectory
        ? (IsExpanded ? "📂" : "📁")
        : IsExcludedByRule ? "🔒" : "📄";

    public string SizeDisplay => IsDirectory
        ? (SelectedFileCount > 0 ? $"{SelectedFileCount}件選択" : string.Empty)
        : FormatBytes(SizeBytes);

    public string LastModifiedDisplay => LastWriteTimeUtc > DateTimeOffset.MinValue
        ? LastWriteTimeUtc.ToLocalTime().ToString("MM/dd HH:mm")
        : string.Empty;

    public string StatusLabel
    {
        get
        {
            if (IsExcludedByRule)
            {
                return "除外ルール";
            }

            if (IsDirectory)
            {
                return Status switch
                {
                    FileSyncStatus.Error => $"エラー ({ErrorFileCount})",
                    FileSyncStatus.OutOfSync => $"未同期 ({PendingFileCount})",
                    FileSyncStatus.Synced => $"同期済 ({SyncedFileCount})",
                    _ => string.Empty
                };
            }

            return Status switch
            {
                FileSyncStatus.Synced => "同期済",
                FileSyncStatus.MissingInTarget => "未コピー",
                FileSyncStatus.OutOfSync => "更新あり",
                FileSyncStatus.Error => "エラー",
                _ => string.Empty
            };
        }
    }

    public bool HasStatusBadge => !string.IsNullOrEmpty(StatusLabel);

    public string TooltipText
    {
        get
        {
            if (IsExcludedByRule && !string.IsNullOrEmpty(MatchedExclusionRule))
            {
                return $"{RelativePath}\n除外理由: {MatchedExclusionRule}";
            }

            if (!string.IsNullOrEmpty(ErrorMessage))
            {
                return $"{RelativePath}\nエラー: {ErrorMessage}";
            }

            return RelativePath;
        }
    }

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (IsExcludedByRule)
            {
                OnPropertyChanged();
                return;
            }

            if (_suppressSelectionCallback)
            {
                if (SetProperty(ref _isChecked, value))
                {
                    OnPropertyChanged(nameof(SyncNodeMenuHeader));
                }
                return;
            }

            // Convert WPF 3-state cycle into intuitive 2-state user intent:
            // true -> click -> false; false/null -> click -> true
            bool targetState = _isChecked == true ? false : true;
            _suppressSelectionCallback = true;
            if (SetProperty(ref _isChecked, targetState))
            {
                OnPropertyChanged(nameof(SyncNodeMenuHeader));
            }
            _suppressSelectionCallback = false;

            _onUserSelectionToggled(this, targetState);
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(IconGlyph));
            }
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public FileNodeViewModel(
        FileTreeNode model,
        Action<FileNodeViewModel, bool> onUserSelectionToggled,
        HashSet<string> expandedRelativePaths,
        bool autoExpandTopLevel,
        int depth = 0)
    {
        _onUserSelectionToggled = onUserSelectionToggled;

        Name = model.Name;
        RelativePath = model.RelativePath;
        FullPath = model.FullPath;
        IsDirectory = model.IsDirectory;
        SizeBytes = model.SizeBytes;
        LastWriteTimeUtc = model.LastWriteTimeUtc;
        IsExcludedByRule = model.IsExcludedByRule;
        MatchedExclusionRule = model.MatchedExclusionRule;
        Status = model.Status;
        ErrorMessage = model.ErrorMessage;
        SelectedFileCount = model.SelectedFileCount;
        SyncedFileCount = model.SyncedFileCount;
        PendingFileCount = model.PendingFileCount;
        ErrorFileCount = model.ErrorFileCount;

        _suppressSelectionCallback = true;
        _isChecked = model.IsChecked;
        _suppressSelectionCallback = false;

        _isExpanded = expandedRelativePaths.Contains(RelativePath)
            || (autoExpandTopLevel && depth == 0 && IsDirectory && !IsExcludedByRule);

        if (depth < SiftSync.Core.Services.SyncEngine.MaxDirectoryDepth)
        {
            foreach (var child in model.Children)
            {
                Children.Add(new FileNodeViewModel(child, onUserSelectionToggled, expandedRelativePaths, autoExpandTopLevel, depth + 1));
            }
        }
    }

    public void CollectExpandedPaths(HashSet<string> target)
    {
        if (IsDirectory && IsExpanded)
        {
            target.Add(RelativePath);
        }

        foreach (var child in Children)
        {
            child.CollectExpandedPaths(target);
        }
    }

    public void SetExpandedRecursive(bool expanded)
    {
        if (IsDirectory && !IsExcludedByRule)
        {
            IsExpanded = expanded;
        }

        foreach (var child in Children)
        {
            child.SetExpandedRecursive(expanded);
        }
    }

    public bool ApplyFilter(string searchText, TreeFilterMode filterMode, bool showExcluded)
    {
        if (IsExcludedByRule && !showExcluded)
        {
            IsVisible = false;
            return false;
        }

        var hasSearch = !string.IsNullOrWhiteSpace(searchText);
        var selfMatchesSearch = !hasSearch
            || Name.Contains(searchText, StringComparison.OrdinalIgnoreCase)
            || RelativePath.Contains(searchText, StringComparison.OrdinalIgnoreCase);

        if (IsDirectory)
        {
            var anyVisibleChild = false;
            foreach (var child in Children)
            {
                if (child.ApplyFilter(searchText, filterMode, showExcluded))
                {
                    anyVisibleChild = true;
                }
            }

            bool visible;
            if (IsExcludedByRule)
            {
                visible = showExcluded && filterMode == TreeFilterMode.All && selfMatchesSearch;
            }
            else if (filterMode == TreeFilterMode.All)
            {
                visible = anyVisibleChild || (selfMatchesSearch && !hasSearch) || (selfMatchesSearch && Children.Count == 0);
            }
            else
            {
                visible = anyVisibleChild;
            }

            if (hasSearch && anyVisibleChild)
            {
                IsExpanded = true;
            }

            IsVisible = visible;
            return visible;
        }
        else
        {
            var matchesMode = filterMode switch
            {
                TreeFilterMode.SelectedOnly => IsChecked == true && !IsExcludedByRule,
                TreeFilterMode.PendingOnly => Status is FileSyncStatus.MissingInTarget or FileSyncStatus.OutOfSync or FileSyncStatus.Error,
                _ => true
            };

            var visible = selfMatchesSearch && matchesMode;
            IsVisible = visible;
            return visible;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        return $"{mb:0.##} MB";
    }
}
