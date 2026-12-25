using System.ComponentModel;
using System.Windows;
using SiftSync.App.ViewModels;
using SiftSync.App.Views;
using SiftSync.Core.Models;

namespace SiftSync.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _allowRealClose;

    public event EventHandler? MinimizedToTray;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.RequestProfileEditor += ShowProfileEditorDialog;
        _viewModel.RequestConfirmation += ShowConfirmationDialog;
        _viewModel.RequestReverseSyncApproval += ShowReverseSyncDialog;
        _viewModel.RequestNotification += ShowNotificationDialog;
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose && _viewModel.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            MinimizedToTray?.Invoke(this, EventArgs.Empty);
            return;
        }

        base.OnClosing(e);
    }

    private SyncProfile? ShowProfileEditorDialog(SyncProfile? existing)
    {
        var otherProfiles = _viewModel.Profiles.Select(p => p.Profile).ToList();
        var dialog = new ProfileEditorWindow(existing, otherProfiles)
        {
            Owner = this
        };

        return dialog.ShowDialog() == true ? dialog.ResultProfile : null;
    }

    private bool ShowConfirmationDialog(string title, string message)
    {
        var result = MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        return result == MessageBoxResult.Yes;
    }

    private (IReadOnlyList<ReverseSyncApprovedItem> ApprovedItems, bool AutoSelectNewFiles)? ShowReverseSyncDialog(
        SyncProfile profile,
        ReverseSyncPlan plan)
    {
        var dialog = new ReverseSyncWindow(profile, plan)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true && dialog.ResultApproval is { } approval)
        {
            return (approval.ApprovedItems, approval.AutoSelectNewFiles);
        }

        return null;
    }

    private void ShowNotificationDialog(string title, string message, bool isWarning)
    {
        MessageBox.Show(
            this,
            message,
            title,
            MessageBoxButton.OK,
            isWarning ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }
}
