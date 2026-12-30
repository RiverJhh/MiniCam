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
    private bool _isRecording;
    private bool _isPaused;
    private bool _isRecordingLocked;
    private bool _isUserLocked;
    private HwndSource? _hwndSource;
    private PixelMagnifierWindow? _magnifier;
    private RegionLockedHeaderWindow? _lockedHeaderWindow;
    private UIElement? _dragCaptureTarget;
    private bool _dragDirty;
    private bool _dragRenderingHooked;
    private int _dragHeaderPx;
    private int _dragBx;
    private int _dragBy;
    private int _dragMinWinW;
    private int _dragMinWinH;
    private int _lastDragCurX = int.MinValue;
    private int _lastDragCurY = int.MinValue;

    private static readonly Geometry UnlockedPadlockGeometry = CreateFrozenGeometry(
        "M3.5,5.5 L3.5,3.5 A2.5,2.5 0 0 1 8.5,3.5 M2.5,5.5 L9.5,5.5 A1,1 0 0 1 10.5,6.5 L10.5,10.5 A1,1 0 0 1 9.5,11.5 L2.5,11.5 A1,1 0 0 1 1.5,10.5 L1.5,6.5 A1,1 0 0 1 2.5,5.5 Z");

    private static readonly Geometry LockedPadlockGeometry = CreateFrozenGeometry(
        "M3.5,5.5 L3.5,3.5 A2.5,2.5 0 0 1 8.5,3.5 L8.5,5.5 M2.5,5.5 L9.5,5.5 A1,1 0 0 1 10.5,6.5 L10.5,10.5 A1,1 0 0 1 9.5,11.5 L2.5,11.5 A1,1 0 0 1 1.5,10.5 L1.5,6.5 A1,1 0 0 1 2.5,5.5 Z");

    private static readonly DoubleCollection LockedDashArray = CreateFrozenDashArray(5.0, 3.5);

    private static Geometry CreateFrozenGeometry(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    private static DoubleCollection CreateFrozenDashArray(params double[] values)
    {
        var dc = new DoubleCollection(values);
        dc.Freeze();
        return dc;
    }

    public bool IsUserLocked => _isUserLocked;

    public event Action? FrameClosedByUser;
    public event Action? ReselectRequested;
    public event Action<RegionCaptureRect>? RegionChanged;
    public event Action<bool>? LockStateChanged;

    public RegionOverlayWindow()
    {
        InitializeComponent();
        RefreshLanguage();
        Loc.LanguageChanged += OnLanguageChanged;
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            Loc.LanguageChanged -= OnLanguageChanged;
            UnhookDragRendering();
            _hwndSource?.RemoveHook(WndProc);
            try { _magnifier?.Close(); } catch { }
            _magnifier = null;
            try { _lockedHeaderWindow?.Close(); } catch { }
            _lockedHeaderWindow = null;
        };
        IsVisibleChanged += (_, _) => SyncLockedHeaderWindow();
        SizeChanged += (_, _) => UpdateReadout();
        LocationChanged += (_, _) => UpdateReadout();
    }

    private void OnLanguageChanged()
    {
        Dispatcher.BeginInvoke(RefreshLanguage);
    }

    private void RefreshLanguage()
    {
        ReselectBtnText.Text = Loc.T("框选", "Select");
        ReselectBtn.ToolTip = _isUserLocked
            ? Loc.T("已锁定，请先解锁再重新框选", "Locked — unlock first to reselect")
            : Loc.T("两点自由框选区域", "Freely select a region (two-click)");
        HideFrameBtn.ToolTip = Loc.T("隐藏选区框", "Hide region frame");
        RefreshLockButtonVisual();
    }

    private void RefreshLockButtonVisual()
    {
        if (_isUserLocked)
        {
            LockIconPath.Data = LockedPadlockGeometry;
            LockIconPath.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(251, 191, 36));
            LockBtnText.Text = Loc.T("已锁定", "Locked");
            LockBtnText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(254, 243, 199));
            LockBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(46, 245, 158, 11));
            LockBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(130, 245, 158, 11));
            LockBtn.ToolTip = Loc.T("点击解锁选区边框以调整位置和大小", "Click to unlock frame for moving/resizing");
        }
        else
        {
            LockIconPath.Data = UnlockedPadlockGeometry;
            LockIconPath.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(161, 161, 170));
            LockBtnText.Text = Loc.T("锁定", "Lock");
            LockBtnText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(228, 228, 231));
            LockBtn.ClearValue(BackgroundProperty);
            LockBtn.ClearValue(BorderBrushProperty);
            LockBtn.ToolTip = Loc.T("锁定选区边框（点击穿透，仅保留左上角按钮）", "Lock frame border (click-through, top-left buttons only)");
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        Win32.SetExcludeFromCapture(hwnd, _excludeFromCapture);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        if (_isRecordingLocked || _isUserLocked)
        {
            Win32.SetClickThrough(hwnd, true);
        }
        UpdateReadout();
        SyncLockedHeaderWindow();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32.WM_NCHITTEST && (_isRecordingLocked || _isUserLocked))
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
        _lockedHeaderWindow?.SetExcludeFromCapture(exclude);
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

    public void SetUserLocked(bool locked, bool notify = false)
    {
        if (_isUserLocked == locked) return;
        _isUserLocked = locked;
        if (_isUserLocked)
        {
            FinishPhysicalDrag(notifyChanged: false);
        }
        ApplyVisualState();
        if (notify)
        {
            LockStateChanged?.Invoke(_isUserLocked);
        }
    }

    public void SetRecordingVisualState(bool isRecording, bool isPaused = false)
    {
        _isRecording = isRecording;
        _isPaused = isPaused;
        _isRecordingLocked = isRecording || isPaused;
        if (_isRecordingLocked)
        {
            FinishPhysicalDrag(notifyChanged: false);
        }
        ApplyVisualState();
    }

    private void ApplyVisualState()
    {
        // Kernel-level cross-process click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE) when either
        // recording/paused OR user-locked, so UE/games/browsers never hit the frame border or lose focus.
        bool frameClickThrough = _isRecordingLocked || _isUserLocked;
        bool canMoveOrResize = !frameClickThrough;

        RootGrid.IsHitTestVisible = canMoveOrResize;
        HeaderBorder.Cursor = canMoveOrResize ? System.Windows.Input.Cursors.SizeAll : System.Windows.Input.Cursors.Arrow;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            Win32.SetClickThrough(hwnd, frameClickThrough);
        }

        // While user-locked in Idle, hide this window's own HeaderBar (keeping its 28 DIP row height!)
        // and show the tiny independent RegionLockedHeaderWindow solely for Unlock / Close clicks.
        bool useFloatingLockPill = _isUserLocked && !_isRecordingLocked;
        HeaderBar.Visibility = useFloatingLockPill ? Visibility.Hidden : Visibility.Visible;

        PresetPanel.Visibility = _isRecordingLocked ? Visibility.Collapsed : Visibility.Visible;
        Preset720Btn.IsEnabled = canMoveOrResize;
        Preset1080Btn.IsEnabled = canMoveOrResize;
        Preset1440Btn.IsEnabled = canMoveOrResize;
        ReselectBtn.IsEnabled = canMoveOrResize;

        var handleVis = canMoveOrResize ? Visibility.Visible : Visibility.Collapsed;
        EdgeTop.Visibility = handleVis;
        EdgeBottom.Visibility = handleVis;
        EdgeLeft.Visibility = handleVis;
        EdgeRight.Visibility = handleVis;
        CornerTL.Visibility = handleVis;
        CornerTR.Visibility = handleVis;
        CornerBL.Visibility = handleVis;
        CornerBR.Visibility = handleVis;

        if (_isPaused)
        {
            var amber = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
            OuterFrameRect.Stroke = amber;
            OuterFrameRect.StrokeDashArray = null;
            OuterFrameRect.Opacity = 1.0;
            HeaderBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF0, 0x16, 0x17, 0x1C));
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 245, 158, 11));
            StatusDot.Fill = amber;
        }
        else if (_isRecording)
        {
            var red = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
            OuterFrameRect.Stroke = red;
            OuterFrameRect.StrokeDashArray = null;
            OuterFrameRect.Opacity = 1.0;
            HeaderBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF0, 0x16, 0x17, 0x1C));
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(150, 239, 68, 68));
            StatusDot.Fill = red;
        }
        else if (_isUserLocked)
        {
            // Locked idle visual: clearly visible softened dashed sky-blue border with hidden handles & full OS click-through
            var blue = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
            OuterFrameRect.Stroke = blue;
            OuterFrameRect.StrokeDashArray = LockedDashArray;
            OuterFrameRect.Opacity = 0.68;
            HeaderBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD8, 0x16, 0x17, 0x1C));
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(95, 56, 189, 248));
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(180, 56, 189, 248));
        }
        else
        {
            var blue = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
            OuterFrameRect.Stroke = blue;
            OuterFrameRect.StrokeDashArray = null;
            OuterFrameRect.Opacity = 1.0;
            HeaderBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF0, 0x16, 0x17, 0x1C));
            HeaderBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(120, 56, 189, 248));
            StatusDot.Fill = blue;
        }

        RefreshLanguage();
        SyncLockedHeaderWindow();
    }

    private void SyncLockedHeaderWindow()
    {
        bool shouldShow = IsVisible && _isUserLocked && !_isRecordingLocked;
        if (!shouldShow)
        {
            if (_lockedHeaderWindow != null && _lockedHeaderWindow.IsVisible)
            {
                _lockedHeaderWindow.Hide();
            }
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero || !Win32.GetWindowRect(hwnd, out var r))
            return;

        if (_lockedHeaderWindow == null)
        {
            _lockedHeaderWindow = new RegionLockedHeaderWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000
            };
            _lockedHeaderWindow.SetExcludeFromCapture(_excludeFromCapture);
            _lockedHeaderWindow.UnlockRequested += () => SetUserLocked(false, notify: true);
            _lockedHeaderWindow.HideFrameRequested += () =>
            {
                Hide();
                FrameClosedByUser?.Invoke();
            };
        }

        _lockedHeaderWindow.UpdateReadout(SizeReadout.Text);
        if (!_lockedHeaderWindow.IsVisible)
        {
            _lockedHeaderWindow.Show();
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        int marginLeftPx = (int)Math.Round(2.0 * (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0));
        _lockedHeaderWindow.PositionAtPhysical(r.Left + marginLeftPx, r.Top);
    }

    private void UpdateReadout()
    {
        if (!IsLoaded || _dragMode != null) return;
        var rect = GetPhysicalCaptureRect();
        SizeReadout.Text = $"{rect.PhysicalWidth} × {rect.PhysicalHeight}";
        SyncLockedHeaderWindow();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isRecordingLocked || _isUserLocked) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        BeginPhysicalDrag("MOVE", (UIElement)sender);
        e.Handled = true;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void Resize_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isRecordingLocked || _isUserLocked) return;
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

        var dpi = VisualTreeHelper.GetDpi(this);
        _dragHeaderPx = (int)Math.Round(HeaderHeightDip * dpi.DpiScaleY);
        _dragBx = (int)Math.Round(BorderThicknessDip * dpi.DpiScaleX);
        _dragBy = (int)Math.Round(BorderThicknessDip * dpi.DpiScaleY);
        _dragMinWinW = MinCaptureWidthPx + _dragBx * 2;
        _dragMinWinH = MinCaptureHeightPx + _dragHeaderPx + _dragBy * 2;

        Win32.GetCursorPos(out _dragStartCursor);
        _lastDragCurX = int.MinValue;
        _lastDragCurY = int.MinValue;
        _dragMode = mode;
        _dragCaptureTarget = captureTarget;
        captureTarget.CaptureMouse();
        captureTarget.MouseMove += OnDragMouseMove;
        captureTarget.MouseLeftButtonUp += OnDragMouseUp;
        captureTarget.LostMouseCapture += OnDragLostCapture;

        if (_dragMode != "MOVE")
        {
            // Exclude the frame from capture, wait 1 DWM frame (~8ms), then grab ONE fast monitor snapshot into RAM
            // so the 14x magnifier reads pixels in ~0.002ms with zero BitBlt DWM stalls during the entire drag!
            Win32.SetExcludeFromCapture(hwnd, true);
            try { Win32.DwmFlush(); Win32.DwmFlush(); } catch { }
            var snap = DesktopSnapshot.CaptureMonitorAt(_dragStartCursor.X, _dragStartCursor.Y);
            _magnifier ??= new PixelMagnifierWindow();
            _magnifier.AttachSnapshot(snap);
            UpdateDragMagnifier(_dragStartRect.Left, _dragStartRect.Top, _dragStartRect.Right, _dragStartRect.Bottom, _dragStartCursor);
        }

        HookDragRendering();
    }

    private void HookDragRendering()
    {
        if (_dragRenderingHooked) return;
        _dragRenderingHooked = true;
        CompositionTarget.Rendering += OnDragRendering;
    }

    private void UnhookDragRendering()
    {
        if (!_dragRenderingHooked) return;
        _dragRenderingHooked = false;
        CompositionTarget.Rendering -= OnDragRendering;
    }

    private void OnDragMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragMode == null) return;
        // Coalesce high-polling-rate mouse moves to display vsync
        _dragDirty = true;
    }

    private void OnDragRendering(object? sender, EventArgs e)
    {
        if (!_dragDirty || _dragMode == null) return;
        _dragDirty = false;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;
        if (!Win32.GetCursorPos(out var cur)) return;
        if (cur.X == _lastDragCurX && cur.Y == _lastDragCurY) return;
        _lastDragCurX = cur.X;
        _lastDragCurY = cur.Y;

        int dx = cur.X - _dragStartCursor.X;
        int dy = cur.Y - _dragStartCursor.Y;

        int left = _dragStartRect.Left;
        int top = _dragStartRect.Top;
        int right = _dragStartRect.Right;
        int bottom = _dragStartRect.Bottom;

        if (_dragMode == "MOVE")
        {
            left += dx;
            right += dx;
            top += dy;
            bottom += dy;
        }
        else
        {
            if (_dragMode.Contains('L')) left = Math.Min(right - _dragMinWinW, left + dx);
            if (_dragMode.Contains('R')) right = Math.Max(left + _dragMinWinW, right + dx);
            if (_dragMode.Contains('T')) top = Math.Min(bottom - _dragMinWinH, top + dy);
            if (_dragMode.Contains('B')) bottom = Math.Max(top + _dragMinWinH, bottom + dy);
        }

        Win32.SetWindowPos(hwnd, new nint(-1), left, top, right - left, bottom - top, Win32.SWP_NOACTIVATE);

        int capW = Math.Max(MinCaptureWidthPx, ((right - _dragBx) - (left + _dragBx)) & ~1);
        int capH = Math.Max(MinCaptureHeightPx, ((bottom - _dragBy) - (top + _dragHeaderPx + _dragBy)) & ~1);
        SizeReadout.Text = $"{capW} × {capH}";

        if (_dragMode != "MOVE")
        {
            UpdateDragMagnifier(left, top, right, bottom, cur);
        }
    }

    private void UpdateDragMagnifier(int winLeft, int winTop, int winRight, int winBottom, Win32.POINT cur)
    {
        if (_dragMode == null || _dragMode == "MOVE") return;

        int capLeft = winLeft + _dragBx;
        int capTop = winTop + _dragHeaderPx + _dragBy;
        int capRightExcl = winRight - _dragBx;
        int capBottomExcl = winBottom - _dragBy;
        int capW = Math.Max(MinCaptureWidthPx, (capRightExcl - capLeft) & ~1);
        int capH = Math.Max(MinCaptureHeightPx, (capBottomExcl - capTop) & ~1);

        int sampleX = _dragMode switch
        {
            "L" or "TL" or "BL" => capLeft,
            "R" or "TR" or "BR" => capRightExcl - 1,
            _ => cur.X
        };
        int sampleY = _dragMode switch
        {
            "T" or "TL" or "TR" => capTop,
            "B" or "BL" or "BR" => capBottomExcl - 1,
            _ => cur.Y
        };

        _magnifier ??= new PixelMagnifierWindow();
        _magnifier.UpdateView(sampleX, sampleY, cur.X, cur.Y, capW, capH, guideMode: _dragMode);
    }

    private void OnDragMouseUp(object sender, MouseButtonEventArgs e)
    {
        FinishPhysicalDrag(notifyChanged: true);
    }

    private void OnDragLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        FinishPhysicalDrag(notifyChanged: true);
    }

    private void FinishPhysicalDrag(bool notifyChanged)
    {
        if (_dragMode == null) return;
        if (_dragDirty)
        {
            OnDragRendering(null, EventArgs.Empty);
        }
        bool wasResize = _dragMode != "MOVE";
        _dragDirty = false;
        UnhookDragRendering();
        _dragMode = null;

        if (_dragCaptureTarget != null)
        {
            var el = _dragCaptureTarget;
            _dragCaptureTarget = null;
            el.MouseMove -= OnDragMouseMove;
            el.MouseLeftButtonUp -= OnDragMouseUp;
            el.LostMouseCapture -= OnDragLostCapture;
            if (el.IsMouseCaptured) el.ReleaseMouseCapture();
        }

        if (wasResize)
        {
            _magnifier?.HideMagnifier();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
            {
                Win32.SetExcludeFromCapture(hwnd, _excludeFromCapture);
            }
        }

        UpdateReadout();
        if (notifyChanged)
        {
            RegionChanged?.Invoke(GetPhysicalCaptureRect());
        }
    }

    private void LockBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingLocked) return;
        SetUserLocked(!_isUserLocked, notify: true);
    }

    private void Reselect_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingLocked || _isUserLocked) return;
        ReselectRequested?.Invoke();
    }

    private void Preset720_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingLocked || _isUserLocked) return;
        ApplyCenteredPreset(1280, 720);
    }

    private void Preset1080_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingLocked || _isUserLocked) return;
        ApplyCenteredPreset(1920, 1080);
    }

    private void Preset1440_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingLocked || _isUserLocked) return;
        ApplyCenteredPreset(2560, 1440);
    }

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
