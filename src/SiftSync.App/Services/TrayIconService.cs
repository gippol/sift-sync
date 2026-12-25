using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SiftSync.App.ViewModels;

namespace SiftSync.App.Services;

public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly Font _boldMenuFont;
    private readonly ToolStripMenuItem _pauseMenuItem;
    private Icon? _currentIcon;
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

        _currentIcon = CreateStatusIcon(ProfileHealthState.Synced);
        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "SiftSync",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateState(ProfileHealthState state, string tooltipText, bool isGloballyPaused)
    {
        if (_disposed) return;

        var oldIcon = _currentIcon;
        _currentIcon = CreateStatusIcon(state);
        _notifyIcon.Icon = _currentIcon;
        oldIcon?.Dispose();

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

    private static Icon CreateStatusIcon(ProfileHealthState state)
    {
        var accent = state switch
        {
            ProfileHealthState.Synced => Color.FromArgb(16, 185, 129),   // Emerald
            ProfileHealthState.Pending => Color.FromArgb(245, 158, 11),  // Amber
            ProfileHealthState.Syncing => Color.FromArgb(56, 189, 248),  // Sky
            ProfileHealthState.Error => Color.FromArgb(239, 68, 68),     // Red
            _ => Color.FromArgb(100, 116, 139)                           // Slate
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Dark slate rounded background
            using var bgBrush = new SolidBrush(Color.FromArgb(15, 23, 42));
            using var bgPath = CreateRoundedRect(new Rectangle(1, 1, 30, 30), 8);
            g.FillPath(bgBrush, bgPath);

            // Colored outer ring
            using var borderPen = new Pen(accent, 2.5f);
            g.DrawPath(borderPen, bgPath);

            // Minimalist sync arrows (dual arcs)
            using var arrowPen = new Pen(Color.FromArgb(248, 250, 252), 2.6f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawArc(arrowPen, 7, 7, 18, 18, 200, 135);
            g.DrawArc(arrowPen, 7, 7, 18, 18, 20, 135);

            // Status indicator dot
            using var dotBrush = new SolidBrush(accent);
            g.FillEllipse(dotBrush, 12, 12, 8, 8);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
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
        _currentIcon?.Dispose();
    }
}
