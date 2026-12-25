using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using SiftSync.Core.Models;
using SiftSync.Core.Services;

namespace SiftSync.App.Views;

public partial class ProfileEditorWindow : Window
{
    private static readonly Brush ErrorBgBrush = CreateFrozenBrush("#FFE4E4");
    private static readonly Brush WarningBgBrush = CreateFrozenBrush("#FFFFE1");
    private static readonly Brush ErrorBorderBrush = CreateFrozenBrush("#A00000");
    private static readonly Brush WarningBorderBrush = CreateFrozenBrush("#804000");

    private readonly SyncEngine _engine = new();
    private readonly SyncProfile _workingCopy;
    private readonly IReadOnlyList<SyncProfile> _otherProfiles;

    public SyncProfile? ResultProfile { get; private set; }

    public ProfileEditorWindow(SyncProfile? existingProfile, IReadOnlyList<SyncProfile>? otherProfiles = null)
    {
        InitializeComponent();

        if (existingProfile is null)
        {
            HeaderTitle.Text = "新規同期プロファイルの作成";
            _workingCopy = new SyncProfile();
        }
        else
        {
            HeaderTitle.Text = "同期プロファイルの編集";
            _workingCopy = existingProfile.Clone();
        }

        _otherProfiles = otherProfiles ?? [];

        NameBox.Text = _workingCopy.Name;
        SourcePathBox.Text = _workingCopy.SourcePath;
        DestinationPathBox.Text = _workingCopy.DestinationPath;
        AutoSyncCheck.IsChecked = _workingCopy.AutoSyncEnabled;
        CleanOrphansCheck.IsChecked = _workingCopy.CleanOrphansInDestination;
        RespectGitIgnoreCheck.IsChecked = _workingCopy.RespectGitIgnore;
        UseHashCheck.IsChecked = _workingCopy.UseContentHashCheck;

        ValidateLive();
    }

    private void OnBrowseSourceClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "同期元フォルダを選択"
        };

        var current = SourcePathBox.Text.Trim();
        if (PathNormalizer.TryNormalizeFullPath(current, out var normCurrent, out _) && Directory.Exists(normCurrent))
        {
            dialog.InitialDirectory = normCurrent;
        }

        if (dialog.ShowDialog(this) == true)
        {
            SourcePathBox.Text = dialog.FolderName;
            if (string.IsNullOrWhiteSpace(NameBox.Text) || NameBox.Text == "新しいプロファイル")
            {
                var folderName = Path.GetFileName(dialog.FolderName.TrimEnd(Path.DirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(folderName))
                {
                    NameBox.Text = folderName;
                }
            }
        }
    }

    private void OnBrowseDestinationClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "同期先フォルダを選択"
        };

        var current = DestinationPathBox.Text.Trim();
        if (PathNormalizer.TryNormalizeFullPath(current, out var normCurrent, out _) && Directory.Exists(normCurrent))
        {
            dialog.InitialDirectory = normCurrent;
        }

        if (dialog.ShowDialog(this) == true)
        {
            DestinationPathBox.Text = dialog.FolderName;
        }
    }

    private void OnPathOrNameChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ValidateLive();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        ValidateLive();
    }

    private bool ValidateCurrentInput(out List<string> errors, out List<string> warnings)
    {
        errors = new List<string>();
        warnings = new List<string>();

        var temp = new SyncProfile
        {
            Id = _workingCopy.Id,
            Name = NameBox.Text.Trim(),
            SourcePath = SourcePathBox.Text.Trim(),
            DestinationPath = DestinationPathBox.Text.Trim()
        };

        if (string.IsNullOrWhiteSpace(temp.Name))
        {
            errors.Add("プロファイル名を入力してください。");
            return false;
        }

        var check = _engine.ValidatePaths(temp);
        if (check.IsBlocked)
        {
            errors.AddRange(check.Warnings);
            return false;
        }

        warnings.AddRange(check.Warnings);

        // Security / data-safety: prevent two profiles from sharing or nesting destination folders
        // (otherwise CleanOrphansInDestination would delete each other's synced files)
        if (PathNormalizer.TryNormalizeFullPath(temp.DestinationPath, out var normDest, out _))
        {
            foreach (var other in _otherProfiles)
            {
                if (other.Id == _workingCopy.Id) continue;
                if (!PathNormalizer.TryNormalizeFullPath(other.DestinationPath, out var otherDest, out _)) continue;

                if (PathNormalizer.IsSamePath(normDest, otherDest) ||
                    PathNormalizer.IsSubPathOf(normDest, otherDest) ||
                    PathNormalizer.IsSubPathOf(otherDest, normDest))
                {
                    errors.Add($"別のプロファイル「{other.Name}」と同期先フォルダが重複または包含関係にあるため、誤削除防止のため設定できません。専用の別フォルダを指定してください。");
                    return false;
                }
            }

            // Warn when targeting a non-empty existing destination folder with orphan cleanup enabled
            if (CleanOrphansCheck.IsChecked == true && Directory.Exists(normDest))
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(normDest).Any())
                    {
                        warnings.Add("注意: 同期先フォルダには既存のファイル／フォルダが含まれています。「選択解除・削除されたファイルを自動削除する」が有効な場合、未選択のファイルは同期時に削除されます。");
                    }
                }
                catch
                {
                    // Ignore enumeration error
                }
            }
        }

        return true;
    }

    private void ValidateLive()
    {
        if (SaveButton is null || ValidationBanner is null) return;

        if (!ValidateCurrentInput(out var errors, out var warnings))
        {
            ShowBanner(string.Join("\n", errors), isError: true);
            SaveButton.IsEnabled = false;
            return;
        }

        if (warnings.Count > 0)
        {
            ShowBanner(string.Join("\n", warnings), isError: false);
            SaveButton.IsEnabled = true;
            return;
        }

        ValidationBanner.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = true;
    }

    private void ShowBanner(string message, bool isError)
    {
        ValidationText.Text = message;
        ValidationBanner.Background = isError ? ErrorBgBrush : WarningBgBrush;
        ValidationBanner.BorderBrush = isError ? ErrorBorderBrush : WarningBorderBrush;
        ValidationBanner.Visibility = Visibility.Visible;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        // Re-validate immediately before saving to prevent stale validation state
        if (!ValidateCurrentInput(out var errors, out _))
        {
            ShowBanner(string.Join("\n", errors), isError: true);
            SaveButton.IsEnabled = false;
            return;
        }

        _workingCopy.Name = NameBox.Text.Trim();
        _workingCopy.SourcePath = PathNormalizer.NormalizeFullPath(SourcePathBox.Text.Trim());
        _workingCopy.DestinationPath = PathNormalizer.NormalizeFullPath(DestinationPathBox.Text.Trim());
        _workingCopy.AutoSyncEnabled = AutoSyncCheck.IsChecked == true;
        _workingCopy.CleanOrphansInDestination = CleanOrphansCheck.IsChecked == true;
        _workingCopy.RespectGitIgnore = RespectGitIgnoreCheck.IsChecked == true;
        _workingCopy.UseContentHashCheck = UseHashCheck.IsChecked == true;

        ResultProfile = _workingCopy;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static Brush CreateFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
