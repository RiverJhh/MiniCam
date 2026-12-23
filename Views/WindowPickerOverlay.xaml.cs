using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class WindowHighlightOverlay : Window
{
    public WindowHighlightOverlay()
    {
        InitializeComponent();
        HintText.Text = Loc.T("  ·  点击锁定 / Esc 取消", "  ·  Click to lock / Esc to cancel");
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: true);
        Win32.SetClickThrough(hwnd, true);
        Win32.SetExcludeFromCapture(hwnd, true);
    }

    public void MoveToWindow(WindowTarget target)
    {
        TitleText.Text = $"{target.Title} ({target.PhysicalWidth}×{target.PhysicalHeight})";
        if (!IsVisible) Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            Win32.SetWindowPos(
                hwnd,
                new nint(-1),
                target.PhysicalLeft,
                target.PhysicalTop,
                target.PhysicalWidth,
                target.PhysicalHeight,
                Win32.SWP_NOACTIVATE);
        }
    }
}

/// <summary>
/// Full-virtual-desktop transparent input catcher paired with WindowHighlightOverlay
/// for pixel-accurate multi-monitor window selection.
/// </summary>
public sealed class WindowPickerOverlay : Window
{
    private readonly WindowEnumerationService _windowService;
    private readonly List<WindowTarget> _windows;
    private readonly WindowHighlightOverlay _highlight;
    private WindowTarget? _hovered;
    private bool _isClosing;

    public WindowTarget? SelectedWindow { get; private set; }

    public WindowPickerOverlay(WindowEnumerationService windowService)
    {
        _windowService = windowService;
        _windows = _windowService.GetCapturableWindows();
        _highlight = new WindowHighlightOverlay();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(18, 0, 0, 0));
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Cursor = System.Windows.Input.Cursors.Cross;

        SourceInitialized += OnSourceInitialized;
        MouseMove += OnPickerMouseMove;
        MouseLeftButtonDown += OnPickerLeftClick;
        MouseRightButtonDown += (_, _) => CancelAndClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) CancelAndClose();
        };
        Closed += (_, _) =>
        {
            try { _highlight.Close(); } catch { }
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        Win32.SetExcludeFromCapture(hwnd, true);

        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);

        Win32.SetWindowPos(hwnd, new nint(-1), vx, vy, vw, vh, 0);
        UpdateHoverUnderCursor();
    }

    private void OnPickerMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        UpdateHoverUnderCursor();
    }

    private void UpdateHoverUnderCursor()
    {
        Win32.GetCursorPos(out var pt);
        var match = _windowService.FindWindowAtPoint(pt.X, pt.Y, _windows);
        if (match?.Hwnd == _hovered?.Hwnd) return;

        _hovered = match;
        if (_hovered != null)
        {
            _highlight.MoveToWindow(_hovered);
        }
        else
        {
            _highlight.Hide();
        }
    }

    private void OnPickerLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing) return;
        UpdateHoverUnderCursor();
        if (_hovered != null)
        {
            _isClosing = true;
            SelectedWindow = _hovered;
            try { DialogResult = true; } catch { }
            try { Close(); } catch { }
        }
    }

    private void CancelAndClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        SelectedWindow = null;
        try { DialogResult = false; } catch { }
        try { Close(); } catch { }
    }
}
