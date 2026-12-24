using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using MiniCam.Models;

namespace MiniCam.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _idleIcon;
    private readonly Icon _recordingIcon;
    private readonly Icon _pausedIcon;
    private readonly ToolStripMenuItem _showMenuItem;
    private readonly ToolStripMenuItem _recordMenuItem;
    private readonly ToolStripMenuItem _folderMenuItem;
    private readonly ToolStripMenuItem _exitMenuItem;
    private RecordingState _lastState = RecordingState.Idle;
    private string _lastHotkeyText = "F12";
    private bool _disposed;

    public event Action? ShowToolbarRequested;
    public event Action? StartStopRequested;
    public event Action? OpenFolderRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _idleIcon = LoadEmbeddedAppIcon() ?? CreateBrandIcon(
            Color.FromArgb(56, 189, 248),
            Color.FromArgb(2, 132, 199),
            Color.FromArgb(239, 68, 68),
            TrayIconGlyph.IdleDot);
        _recordingIcon = CreateBrandIcon(
            Color.FromArgb(255, 92, 84),
            Color.FromArgb(220, 38, 38),
            Color.FromArgb(255, 78, 72),
            TrayIconGlyph.RecordingStop);
        _pausedIcon = CreateBrandIcon(
            Color.FromArgb(251, 191, 36),
            Color.FromArgb(217, 119, 6),
            Color.FromArgb(251, 191, 36),
            TrayIconGlyph.PausedBars);

        var menu = new ContextMenuStrip();
        _showMenuItem = new ToolStripMenuItem();
        _showMenuItem.Click += (_, _) => ShowToolbarRequested?.Invoke();

        _recordMenuItem = new ToolStripMenuItem();
        _recordMenuItem.Click += (_, _) => StartStopRequested?.Invoke();

        _folderMenuItem = new ToolStripMenuItem();
        _folderMenuItem.Click += (_, _) => OpenFolderRequested?.Invoke();

        _exitMenuItem = new ToolStripMenuItem();
        _exitMenuItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(_showMenuItem);
        menu.Items.Add(_recordMenuItem);
        menu.Items.Add(_folderMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitMenuItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = Loc.T("MiniCam · 极简录屏", "MiniCam · Screen Recorder"),
            Visible = true,
            ContextMenuStrip = menu
        };

        RefreshLanguage();
        Loc.LanguageChanged += RefreshLanguage;

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowToolbarRequested?.Invoke();
        };
    }

    public void RefreshLanguage()
    {
        _showMenuItem.Text = Loc.T("显示悬浮条", "Show Toolbar");
        _folderMenuItem.Text = Loc.T("打开录像文件夹", "Open Recordings Folder");
        _exitMenuItem.Text = Loc.T("退出 MiniCam", "Exit MiniCam");
        UpdateState(_lastState, _lastHotkeyText);
    }

    public void UpdateState(RecordingState state, string startStopHotkeyText)
    {
        _lastState = state;
        _lastHotkeyText = startStopHotkeyText;

        _notifyIcon.Icon = state switch
        {
            RecordingState.Recording => _recordingIcon,
            RecordingState.Paused => _pausedIcon,
            _ => _idleIcon
        };

        _notifyIcon.Text = state switch
        {
            RecordingState.Recording => Loc.T("MiniCam · 正在录制", "MiniCam · Recording"),
            RecordingState.Paused => Loc.T("MiniCam · 已暂停", "MiniCam · Paused"),
            RecordingState.Finalizing => Loc.T("MiniCam · 正在保存", "MiniCam · Saving"),
            _ => Loc.T("MiniCam · 极简录屏", "MiniCam · Screen Recorder")
        };

        _recordMenuItem.Text = state is RecordingState.Recording or RecordingState.Paused
            ? Loc.T($"停止录制 ({startStopHotkeyText})", $"Stop Recording ({startStopHotkeyText})")
            : Loc.T($"开始录制 ({startStopHotkeyText})", $"Start Recording ({startStopHotkeyText})");
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(2500, title, text, ToolTipIcon.None);
        }
        catch
        {
            // Ignore tray notification failure
        }
    }

    private enum TrayIconGlyph { IdleDot, RecordingStop, PausedBars }

    private static Icon? LoadEmbeddedAppIcon()
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Resources/MiniCam.ico", UriKind.Absolute));
            if (info?.Stream is null) return null;
            using var stream = info.Stream;
            return new Icon(stream, 32, 32);
        }
        catch
        {
            return null;
        }
    }

    private static Icon CreateBrandIcon(Color frameTop, Color frameBottom, Color centerColor, TrayIconGlyph glyph)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            // Frameless E2 silhouette: transparent outer, dark obsidian screen interior, state-colored bezel
            using var screenPath = CreateRoundedRect(2.0f, 4.2f, 28.0f, 23.6f, 6.0f);
            using var screenFill = new LinearGradientBrush(
                new RectangleF(2f, 4f, 28f, 24f),
                Color.FromArgb(34, 38, 52),
                Color.FromArgb(18, 20, 28),
                LinearGradientMode.Vertical);
            g.FillPath(screenFill, screenPath);

            using var bezelBrush = new LinearGradientBrush(
                new RectangleF(1f, 3f, 30f, 26f),
                frameTop,
                frameBottom,
                LinearGradientMode.ForwardDiagonal);
            using var bezelPen = new Pen(bezelBrush, 2.8f)
            {
                LineJoin = LineJoin.Round
            };
            g.DrawPath(bezelPen, screenPath);

            using var glyphBrush = new SolidBrush(centerColor);
            switch (glyph)
            {
                case TrayIconGlyph.RecordingStop:
                    using (var stopPath = CreateRoundedRect(11.4f, 11.4f, 9.2f, 9.2f, 2.0f))
                        g.FillPath(glyphBrush, stopPath);
                    break;
                case TrayIconGlyph.PausedBars:
                    using (var leftBar = CreateRoundedRect(11.6f, 11.2f, 3.2f, 9.6f, 1.1f))
                    using (var rightBar = CreateRoundedRect(17.2f, 11.2f, 3.2f, 9.6f, 1.1f))
                    {
                        g.FillPath(glyphBrush, leftBar);
                        g.FillPath(glyphBrush, rightBar);
                    }
                    break;
                default:
                    g.FillEllipse(glyphBrush, 10.6f, 10.6f, 10.8f, 10.8f);
                    break;
            }
        }

        nint hIcon = bmp.GetHicon();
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

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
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

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loc.LanguageChanged -= RefreshLanguage;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _recordingIcon.Dispose();
        _pausedIcon.Dispose();
    }
}
