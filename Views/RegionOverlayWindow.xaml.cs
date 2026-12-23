using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class RegionOverlayWindow : Window
{
    private const double HeaderHeightDip = 28.0;
    private const double BorderThicknessDip = 3.0;
    private const int MinCaptureWidthPx = 160;
    private const int MinCaptureHeightPx = 120;

    private string? _dragMode; // "MOVE", "L", "R", "T", "B", "TL", "TR", "BL", "BR"
    private Win32.POINT _dragStartCursor;
    private Win32.RECT _dragStartRect;
    private bool _excludeFromCapture;
    private bool _isRecordingLocked;
    private HwndSource? _hwndSource;

    public event Action? FrameClosedByUser;
    public event Action<RegionCaptureRect>? RegionChanged;

    public RegionOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => _hwndSource?.RemoveHook(WndProc);
        SizeChanged += (_, _) => UpdateReadout();
        LocationChanged += (_, _) => UpdateReadout();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        Win32.SetExcludeFromCapture(hwnd, _excludeFromCapture);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        if (_isRecordingLocked)
        {
            Win32.SetClickThrough(hwnd, true);
        }
        UpdateReadout();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32.WM_NCHITTEST && _isRecordingLocked)
        {
            handled = true;
            return new nint(Win32.HTTRANSPARENT);
        }
        return nint.Zero;
    }

    public void SetExcludeFromCapture(bool exclude)
    {
        _excludeFromCapture = exclude;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            Win32.SetExcludeFromCapture(hwnd, exclude);
        }
    }

    public void SetPhysicalCaptureRect(int physX, int physY, int physW, int physH)
    {
        physW = Math.Max(MinCaptureWidthPx, physW & ~1);
        physH = Math.Max(MinCaptureHeightPx, physH & ~1);

        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        int headerPx = (int)Math.Round(HeaderHeightDip * sy);
        int borderPxX = (int)Math.Round(BorderThicknessDip * sx);
        int borderPxY = (int)Math.Round(BorderThicknessDip * sy);

        int winX = physX - borderPxX;
        int winY = physY - headerPx - borderPxY;
        int winW = physW + borderPxX * 2;
        int winH = physH + headerPx + borderPxY * 2;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            Win32.SetWindowPos(hwnd, new nint(-1), winX, winY, winW, winH, Win32.SWP_NOACTIVATE);
            UpdateReadout();
        }
        else
        {
            Left = winX / sx;
            Top = winY / sy;
            Width = winW / sx;
            Height = winH / sy;
        }
    }

    public RegionCaptureRect GetPhysicalCaptureRect()
    {
        try
        {
            if (IsLoaded && InnerHole.ActualWidth > 0 && InnerHole.ActualHeight > 0)
            {
                var tl = InnerHole.PointToScreen(new System.Windows.Point(0, 0));
                var br = InnerHole.PointToScreen(new System.Windows.Point(InnerHole.ActualWidth, InnerHole.ActualHeight));
                int w = Math.Max(MinCaptureWidthPx, (int)Math.Round(br.X - tl.X) & ~1);
                int h = Math.Max(MinCaptureHeightPx, (int)Math.Round(br.Y - tl.Y) & ~1);
                return new RegionCaptureRect((int)Math.Round(tl.X), (int)Math.Round(tl.Y), w, h);
            }
        }
        catch
        {
            // Fall back to Win32 rect math
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero && Win32.GetWindowRect(hwnd, out var r))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int headerPx = (int)Math.Round(HeaderHeightDip * dpi.DpiScaleY);
            int bx = (int)Math.Round(BorderThicknessDip * dpi.DpiScaleX);
            int by = (int)Math.Round(BorderThicknessDip * dpi.DpiScaleY);
            int w = Math.Max(MinCaptureWidthPx, (r.Width - bx * 2) & ~1);
            int h = Math.Max(MinCaptureHeightPx, (r.Height - headerPx - by * 2) & ~1);
            return new RegionCaptureRect(r.Left + bx, r.Top + headerPx + by, w, h);
        }

        return new RegionCaptureRect(200, 150, 1920, 1080);
    }

    public void SetRecordingVisualState(bool isRecording, bool isPaused = false)
    {
        _isRecordingLocked = isRecording || isPaused;

        // Completely disable hit-testing across the entire overlay & collapse all resize/drag handles
        RootGrid.IsHitTestVisible = !_isRecordingLocked;
        HeaderBorder.Cursor = _isRecordingLocked ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.SizeAll;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            // OS-level WS_EX_TRANSPARENT | WS_EX_NOACTIVATE + SWP_FRAMECHANGED (+ WM_NCHITTEST HTTRANSPARENT)
            Win32.SetClickThrough(hwnd, _isRecordingLocked);
        }

        PresetPanel.Visibility = _isRecordingLocked ? Visibility.Collapsed : Visibility.Visible;
        var handleVis = _isRecordingLocked ? Visibility.Collapsed : Visibility.Visible;
        EdgeTop.Visibility = handleVis;
        EdgeBottom.Visibility = handleVis;
        EdgeLeft.Visibility = handleVis;
        EdgeRight.Visibility = handleVis;
        CornerTL.Visibility = handleVis;
        CornerTR.Visibility = handleVis;
        CornerBL.Visibility = handleVis;
        CornerBR.Visibility = handleVis;

        if (isPaused)
        {
            var amber = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
            OuterFrameBorder.BorderBrush = amber;
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 245, 158, 11));
            StatusDot.Fill = amber;
        }
        else if (isRecording)
        {
            var red = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
            OuterFrameBorder.BorderBrush = red;
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(150, 239, 68, 68));
            StatusDot.Fill = red;
        }
        else
        {
            var blue = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
            OuterFrameBorder.BorderBrush = blue;
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(120, 56, 189, 248));
            StatusDot.Fill = blue;
        }
    }

    private void UpdateReadout()
    {
        if (!IsLoaded) return;
        var rect = GetPhysicalCaptureRect();
        SizeReadout.Text = $"{rect.PhysicalWidth} × {rect.PhysicalHeight}";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isRecordingLocked) return;
        if (e.OriginalSource is System.Windows.Controls.Button) return;
        BeginPhysicalDrag("MOVE", (UIElement)sender);
        e.Handled = true;
    }

    private void Resize_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isRecordingLocked) return;
        if (sender is FrameworkElement fe && fe.Tag is string mode)
        {
            BeginPhysicalDrag(mode, fe);
            e.Handled = true;
        }
    }

    private void BeginPhysicalDrag(string mode, UIElement captureTarget)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero || !Win32.GetWindowRect(hwnd, out _dragStartRect)) return;

        Win32.GetCursorPos(out _dragStartCursor);
        _dragMode = mode;
        captureTarget.CaptureMouse();
        captureTarget.MouseMove += OnDragMouseMove;
        captureTarget.MouseLeftButtonUp += OnDragMouseUp;
    }

    private void OnDragMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragMode == null) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;

        Win32.GetCursorPos(out var cur);
        int dx = cur.X - _dragStartCursor.X;
        int dy = cur.Y - _dragStartCursor.Y;

        int left = _dragStartRect.Left;
        int top = _dragStartRect.Top;
        int right = _dragStartRect.Right;
        int bottom = _dragStartRect.Bottom;

        var dpi = VisualTreeHelper.GetDpi(this);
        int minWinW = MinCaptureWidthPx + (int)Math.Round(BorderThicknessDip * 2 * dpi.DpiScaleX);
        int minWinH = MinCaptureHeightPx + (int)Math.Round((HeaderHeightDip + BorderThicknessDip * 2) * dpi.DpiScaleY);

        if (_dragMode == "MOVE")
        {
            left += dx;
            right += dx;
            top += dy;
            bottom += dy;
        }
        else
        {
            if (_dragMode.Contains('L')) left = Math.Min(right - minWinW, left + dx);
            if (_dragMode.Contains('R')) right = Math.Max(left + minWinW, right + dx);
            if (_dragMode.Contains('T')) top = Math.Min(bottom - minWinH, top + dy);
            if (_dragMode.Contains('B')) bottom = Math.Max(top + minWinH, bottom + dy);
        }

        Win32.SetWindowPos(hwnd, new nint(-1), left, top, right - left, bottom - top, Win32.SWP_NOACTIVATE);
        UpdateReadout();
    }

    private void OnDragMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el)
        {
            el.MouseMove -= OnDragMouseMove;
            el.MouseLeftButtonUp -= OnDragMouseUp;
            el.ReleaseMouseCapture();
        }
        _dragMode = null;
        UpdateReadout();
        RegionChanged?.Invoke(GetPhysicalCaptureRect());
    }

    private void Preset720_Click(object sender, RoutedEventArgs e) => ApplyCenteredPreset(1280, 720);
    private void Preset1080_Click(object sender, RoutedEventArgs e) => ApplyCenteredPreset(1920, 1080);
    private void Preset1440_Click(object sender, RoutedEventArgs e) => ApplyCenteredPreset(2560, 1440);

    private void ApplyCenteredPreset(int targetW, int targetH)
    {
        var current = GetPhysicalCaptureRect();
        int centerX = current.PhysicalLeft + current.PhysicalWidth / 2;
        int centerY = current.PhysicalTop + current.PhysicalHeight / 2;
        SetPhysicalCaptureRect(centerX - targetW / 2, centerY - targetH / 2, targetW, targetH);
        RegionChanged?.Invoke(GetPhysicalCaptureRect());
    }

    private void HideFrame_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        FrameClosedByUser?.Invoke();
    }
}
