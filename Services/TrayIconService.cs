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
        _idleIcon = CreateCircleIcon(Color.FromArgb(229, 57, 53), Color.FromArgb(245, 245, 247), filledCenter: false);
        _recordingIcon = CreateCircleIcon(Color.FromArgb(239, 68, 68), Color.FromArgb(254, 202, 202), filledCenter: true);
        _pausedIcon = CreateCircleIcon(Color.FromArgb(245, 158, 11), Color.FromArgb(254, 243, 199), filledCenter: true);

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

    private static Icon CreateCircleIcon(Color accent, Color ring, bool filledCenter)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(24, 24, 30));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var ringPen = new Pen(ring, 2.5f);
            g.DrawEllipse(ringPen, 3, 3, 26, 26);

            using var dotBrush = new SolidBrush(accent);
            if (filledCenter)
                g.FillEllipse(dotBrush, 7, 7, 18, 18);
            else
                g.FillEllipse(dotBrush, 9, 9, 14, 14);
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
