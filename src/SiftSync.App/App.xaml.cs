using System.Threading;
using System.Windows;
using SiftSync.App.Services;
using SiftSync.App.ViewModels;

namespace SiftSync.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\SiftSync_SingleInstance_Mutex";

    private Mutex? _singleInstanceMutex;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private TrayIconService? _trayService;
    private bool _shownTrayHintOnce;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            bool createdNew;
            try
            {
                _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                createdNew = false;
            }

            if (!createdNew)
            {
                _singleInstanceMutex?.Dispose();
                _singleInstanceMutex = null;

                MessageBox.Show(
                    "SiftSync はすでに起動しています。タスクトレイアイコンをご確認ください。",
                    "SiftSync",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown();
                return;
            }

            _viewModel = new MainViewModel();
            _mainWindow = new MainWindow(_viewModel);
            MainWindow = _mainWindow;

            _trayService = new TrayIconService();
            _trayService.OpenRequested += (_, _) => DispatchIfAlive(() => _mainWindow?.RestoreFromTray());
            _trayService.SyncAllRequested += (_, _) => DispatchIfAlive(() => { if (_viewModel is not null) _ = _viewModel.SyncAllProfilesAsync(); });
            _trayService.TogglePauseRequested += (_, _) => DispatchIfAlive(() => { if (_viewModel is not null) _viewModel.GlobalAutoSyncPaused = !_viewModel.GlobalAutoSyncPaused; });
            _trayService.ExitRequested += (_, _) => DispatchIfAlive(ExitApplication);

            _viewModel.AggregateStateChanged += (_, state) =>
                DispatchIfAlive(() =>
                {
                    if (_viewModel is not null)
                    {
                        _trayService?.UpdateState(state, _viewModel.TrayTooltipText, _viewModel.GlobalAutoSyncPaused);
                    }
                });

            _mainWindow.MinimizedToTray += (_, _) =>
            {
                if (!_isExiting && !_shownTrayHintOnce)
                {
                    _shownTrayHintOnce = true;
                    _trayService?.ShowBalloon(
                        "SiftSync はバックグラウンドで動作中",
                        "タスクトレイに常駐してリアルタイム同期を継続しています。アイコンをダブルクリックすると再表示されます。");
                }
            };

            _mainWindow.Closed += (_, _) =>
            {
                // When MinimizeToTrayOnClose is disabled, closing the window exits cleanly
                if (!_isExiting && _viewModel is { MinimizeToTrayOnClose: false })
                {
                    ExitApplication();
                }
            };

            _mainWindow.Show();
            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"SiftSync の起動中にエラーが発生しました:\n{ex.Message}",
                "SiftSync - 起動エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            ExitApplication();
        }
    }

    private void DispatchIfAlive(Action action)
    {
        if (_isExiting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isExiting)
            {
                action();
            }
        });
    }

    private void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;

        var tray = _trayService;
        _trayService = null;
        tray?.Dispose();

        var vm = _viewModel;
        _viewModel = null;
        vm?.Dispose();

        var win = _mainWindow;
        _mainWindow = null;
        if (win is not null && win.IsLoaded)
        {
            win.ForceClose();
        }

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ignore if already released or not owned
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        Shutdown();
    }
}
