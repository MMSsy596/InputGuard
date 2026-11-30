using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace InputGuard.App.Services;

/// <summary>
/// System Tray controller with lazy WinForms/GDI+ allocation:
/// When HideFromSystemTray is enabled (default), zero NotifyIcon, ContextMenuStrip, or HICON handles are allocated.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    private Forms.NotifyIcon? _notifyIcon;
    private Forms.ToolStripMenuItem? _paletteMenuItem;
    private Forms.ToolStripMenuItem? _lockMenuItem;
    private Forms.ToolStripMenuItem? _openMenuItem;
    private Forms.ToolStripMenuItem? _exitMenuItem;

    private Icon? _unlockedIcon;
    private Icon? _lockedIcon;

    public event Action? OpenCommandPaletteRequested;
    public event Action? OpenDashboardRequested;
    public event Action? LockNowRequested;
    public event Action? ExitRequested;

    public void UpdateState(bool isLocked, bool hideFromTray, string hotkeyDisplay)
    {
        if (hideFromTray)
        {
            if (_notifyIcon is { Visible: true })
            {
                _notifyIcon.Visible = false;
            }
            return;
        }

        EnsureNotifyIconCreated();
        if (_notifyIcon is null)
        {
            return;
        }

        _notifyIcon.Icon = isLocked ? _lockedIcon : _unlockedIcon;
        if (_lockMenuItem is not null) _lockMenuItem.Text = $"Khóa ngay ({hotkeyDisplay})";

        string rawText = isLocked
            ? $"InputGuard — Đang khóa ({hotkeyDisplay})"
            : $"InputGuard — Bấm {hotkeyDisplay} để khóa";

        _notifyIcon.Text = rawText.Length > 63 ? rawText[..63] : rawText;

        if (_paletteMenuItem is not null) _paletteMenuItem.Enabled = !isLocked;
        if (_openMenuItem is not null) _openMenuItem.Enabled = !isLocked;
        if (_lockMenuItem is not null) _lockMenuItem.Enabled = !isLocked;
        if (_exitMenuItem is not null) _exitMenuItem.Enabled = !isLocked;

        if (!_notifyIcon.Visible)
        {
            _notifyIcon.Visible = true;
        }
    }

    public void ShowBalloon(string title, string message)
    {
        if (_notifyIcon is { Visible: true })
        {
            _notifyIcon.ShowBalloonTip(2500, title, message, Forms.ToolTipIcon.Info);
        }
    }

    private void EnsureNotifyIconCreated()
    {
        if (_notifyIcon is not null)
        {
            return;
        }

        _unlockedIcon = CreateLiquidGlassPadlockIcon(
            Color.FromArgb(255, 15, 29, 62),
            Color.FromArgb(255, 37, 99, 235),
            Color.FromArgb(220, 125, 211, 252),
            isLocked: false);

        _lockedIcon = CreateLiquidGlassPadlockIcon(
            Color.FromArgb(255, 69, 26, 3),
            Color.FromArgb(255, 217, 119, 6),
            Color.FromArgb(230, 253, 224, 71),
            isLocked: true);

        var menu = new Forms.ContextMenuStrip();
        _paletteMenuItem = new Forms.ToolStripMenuItem("⚡ Thanh lệnh nhanh (Command Palette)");
        _paletteMenuItem.Click += (_, _) => OpenCommandPaletteRequested?.Invoke();

        _lockMenuItem = new Forms.ToolStripMenuItem("Khóa ngay");
        _lockMenuItem.Click += (_, _) => LockNowRequested?.Invoke();

        _openMenuItem = new Forms.ToolStripMenuItem("Mở cài đặt InputGuard");
        _openMenuItem.Click += (_, _) => OpenDashboardRequested?.Invoke();

        _exitMenuItem = new Forms.ToolStripMenuItem("Thoát ứng dụng");
        _exitMenuItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(_paletteMenuItem);
        menu.Items.Add(_lockMenuItem);
        menu.Items.Add(_openMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exitMenuItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _unlockedIcon,
            Text = "InputGuard — Sẵn sàng",
            ContextMenuStrip = menu,
            Visible = false
        };

        _notifyIcon.DoubleClick += (_, _) => OpenDashboardRequested?.Invoke();
    }

    private static Icon CreateLiquidGlassPadlockIcon(Color topBg, Color bottomBg, Color rimColor, bool isLocked)
    {
        const int size = 48;
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            using var squircle = CreateRoundedRectPath(3f, 3f, 42f, 42f, 11f);
            using var bgBrush = new LinearGradientBrush(new PointF(0, 0), new PointF(size, size), topBg, bottomBg);
            g.FillPath(bgBrush, squircle);

            using var rimPen = new Pen(rimColor, 1.8f);
            g.DrawPath(rimPen, squircle);

            using var shacklePen = new Pen(Color.White, 3.6f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };

            if (isLocked)
            {
                g.DrawArc(shacklePen, 17f, 11f, 14f, 14f, 180f, 180f);
                g.DrawLine(shacklePen, 17f, 18f, 17f, 23f);
                g.DrawLine(shacklePen, 31f, 18f, 31f, 23f);
            }
            else
            {
                g.DrawArc(shacklePen, 20f, 9f, 14f, 14f, 180f, 155f);
                g.DrawLine(shacklePen, 20f, 16f, 20f, 23f);
            }

            using var bodyPath = CreateRoundedRectPath(13f, 22f, 22f, 16f, 4.2f);
            using var bodyBrush = new SolidBrush(Color.White);
            g.FillPath(bodyBrush, bodyPath);
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = r * 2f;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _unlockedIcon?.Dispose();
        _lockedIcon?.Dispose();
        _unlockedIcon = null;
        _lockedIcon = null;
    }
}
