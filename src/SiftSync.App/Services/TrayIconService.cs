using System.Drawing;
using System.IO;
using System.Windows.Forms;
using SiftSync.App.ViewModels;

namespace SiftSync.App.Services;

public sealed class TrayIconService : IDisposable
{
    private static readonly Uri AppIconUri = new("pack://application:,,,/Resources/app.ico", UriKind.Absolute);

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly Font _boldMenuFont;
    private readonly ToolStripMenuItem _pauseMenuItem;
    private readonly Icon? _appIcon;
    private bool _disposed;

    public event EventHandler? OpenRequested;
    public event EventHandler? SyncAllRequested;
    public event EventHandler? TogglePauseRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        _contextMenu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("SiftSync を開く");
        _boldMenuFont = new Font(openItem.Font, FontStyle.Bold);
        openItem.Font = _boldMenuFont;
        openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        var syncAllItem = new ToolStripMenuItem("全プロファイルを今すぐ同期");
        syncAllItem.Click += (_, _) => SyncAllRequested?.Invoke(this, EventArgs.Empty);

        _pauseMenuItem = new ToolStripMenuItem("自動同期を一時停止");
        _pauseMenuItem.Click += (_, _) => TogglePauseRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new ToolStripMenuItem("終了");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _contextMenu.Items.Add(openItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(syncAllItem);
        _contextMenu.Items.Add(_pauseMenuItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(exitItem);

        _appIcon = LoadAppIcon();
        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon ?? SystemIcons.Application,
            Text = "SiftSync",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateState(ProfileHealthState state, string tooltipText, bool isGloballyPaused)
    {
        if (_disposed) return;

        // NotifyIcon.Text is limited to 63 chars on Windows
        _notifyIcon.Text = TruncateNotifyIconText(tooltipText, 63);
        _pauseMenuItem.Text = isGloballyPaused ? "自動同期を再開" : "自動同期を一時停止";
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(2500, title, message, ToolTipIcon.Info);
    }

    private static string TruncateNotifyIconText(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text ?? string.Empty;
        }

        var cut = maxLength - 3;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut] + "...";
    }

    private static Icon? LoadAppIcon()
    {
        var resourceInfo = System.Windows.Application.GetResourceStream(AppIconUri);
        if (resourceInfo?.Stream is null)
        {
            return null;
        }

        using var stream = resourceInfo.Stream;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.Position = 0;

        using var icon = new Icon(ms, SystemInformation.SmallIconSize);
        return (Icon)icon.Clone();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip = null;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _boldMenuFont.Dispose();
        _appIcon?.Dispose();
    }
}
