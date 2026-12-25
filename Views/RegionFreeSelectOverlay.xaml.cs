using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

/// <summary>
/// Full-virtual-desktop GPU-accelerated (AllowsTransparency=False) two-click and drag-compatible
/// free region selector with an embedded 14x nearest-neighbor pixel magnifier driven by
/// CompositionTarget.Rendering vsync coalescing and zero-stall RAM pixel sampling.
/// </summary>
public partial class RegionFreeSelectOverlay : Window
{
    private const int MinCaptureWidthPx = 160;
    private const int MinCaptureHeightPx = 120;

    private const int MagSampleW = PixelMagnifierWindow.SampleWidth;   // 17
    private const int MagSampleH = PixelMagnifierWindow.SampleHeight;  // 13
    private const int MagCenterCol = PixelMagnifierWindow.CenterCol;   // 8
    private const int MagCenterRow = PixelMagnifierWindow.CenterRow;   // 6
    private const int MagZoom = PixelMagnifierWindow.ZoomFactor;       // 14

    private static readonly SolidColorBrush CyanBrush = CreateFrozenBrush(56, 189, 248);
    private static readonly SolidColorBrush GreenBrush = CreateFrozenBrush(34, 197, 94);
    private static readonly SolidColorBrush AmberBrush = CreateFrozenBrush(245, 158, 11);

    private readonly DesktopSnapshot? _snapshot;
    private readonly WriteableBitmap _magBitmap;
    private readonly byte[] _magPatchBuf;
    private readonly int _magStride = MagSampleW * 4;
    private readonly SolidColorBrush _swatchBrush = new(System.Windows.Media.Color.FromRgb(0, 0, 0));

    private int _virtLeft;
    private int _virtTop;
    private int _virtWidth;
    private int _virtHeight;

    private Win32.POINT _firstPoint;
    private bool _hasFirstPoint;
    private bool _pressedOnFirstPoint;
    private bool _isClosing;
    private bool _initializedBounds;
    private bool _needsRedraw;
    private bool _renderingHooked;

    private int _lastCurX = int.MinValue;
    private int _lastCurY = int.MinValue;
    private string? _lastGuideMode;
    private double _cachedBannerW = 360;
    private double _cachedMagW = 256;
    private double _cachedMagH = 248;
    private Win32.RECT _cachedMonRect;
    private bool _hasCachedMon;

    public RegionCaptureRect? SelectedRegion { get; private set; }

    public RegionFreeSelectOverlay(DesktopSnapshot? snapshot = null)
    {
        InitializeComponent();

        _snapshot = snapshot ?? DesktopSnapshot.CaptureVirtualDesktop();
        _magPatchBuf = new byte[MagSampleW * MagSampleH * 4];
        _magBitmap = new WriteableBitmap(MagSampleW, MagSampleH, 96, 96, PixelFormats.Bgr32, null);
        MagZoomImage.Source = _magBitmap;
        MagColorSwatch.Background = _swatchBrush;

        if (_snapshot != null)
        {
            BackdropImage.Source = _snapshot.CreateFrozenBitmapSource();
        }

        BuildMagnifierGrid();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SizeChanged += OnOverlaySizeChanged;
        MouseMove += OnOverlayMouseMove;
        MouseLeftButtonDown += OnOverlayLeftDown;
        MouseLeftButtonUp += OnOverlayLeftUp;
        MouseRightButtonDown += OnOverlayRightDown;
        PreviewKeyDown += OnOverlayKeyDown;
        Closed += (_, _) => UnhookRendering();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private void BuildMagnifierGrid()
    {
        var gridBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, 128, 128, 128));
        gridBrush.Freeze();

        int w = MagSampleW * MagZoom;
        int h = MagSampleH * MagZoom;

        for (int c = 1; c < MagSampleW; c++)
        {
            double x = c * MagZoom;
            MagOverlayCanvas.Children.Insert(0, new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = h,
                Stroke = gridBrush,
                StrokeThickness = 0.7,
                SnapsToDevicePixels = true
            });
        }

        for (int r = 1; r < MagSampleH; r++)
        {
            double y = r * MagZoom;
            MagOverlayCanvas.Children.Insert(0, new Line
            {
                X1 = 0, Y1 = y, X2 = w, Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 0.7,
                SnapsToDevicePixels = true
            });
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        Win32.SetExcludeFromCapture(hwnd, true);

        _virtLeft = _snapshot?.OriginX ?? Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        _virtTop = _snapshot?.OriginY ?? Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        _virtWidth = _snapshot?.Width ?? Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        _virtHeight = _snapshot?.Height ?? Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);

        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, _virtLeft, _virtTop, _virtWidth, _virtHeight, 0);
        _initializedBounds = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncBackdropSize();
        Activate();
        Focus();
        UpdateHintText();

        // Measure static card dimensions once (never call Measure inside per-frame MouseMove!)
        MagCard.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        if (MagCard.DesiredSize.Width > 50) _cachedMagW = MagCard.DesiredSize.Width;
        if (MagCard.DesiredSize.Height > 50) _cachedMagH = MagCard.DesiredSize.Height;

        HookRendering();
        ForceRedrawNow();
    }

    private void OnOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncBackdropSize();
        _needsRedraw = true;
    }

    private void SyncBackdropSize()
    {
        if (RootCanvas.ActualWidth > 0 && RootCanvas.ActualHeight > 0)
        {
            BackdropImage.Width = RootCanvas.ActualWidth;
            BackdropImage.Height = RootCanvas.ActualHeight;
        }
    }

    private void HookRendering()
    {
        if (_renderingHooked) return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked) return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_needsRedraw || _isClosing) return;
        _needsRedraw = false;
        RenderFrame();
    }

    private void ForceRedrawNow()
    {
        _needsRedraw = false;
        _lastCurX = int.MinValue;
        _lastCurY = int.MinValue;
        RenderFrame();
    }

    private void UpdateHintText()
    {
        if (!_hasFirstPoint)
        {
            HintDot.Fill = CyanBrush;
            HintText.Text = Loc.T(
                "两点自由框选：点击左键定起点 · 方向键 1px 精调 · 右键 / Esc 取消",
                "Free Region Select: Click start corner · Arrows 1px nudge · Right-click / Esc cancel");
        }
        else
        {
            HintDot.Fill = GreenBrush;
            HintText.Text = Loc.T(
                "移动鼠标框选区域，再次点击左键确认 · 右键重选起点 · Esc 取消",
                "Move to size region, click again to confirm · Right-click to reset · Esc cancel");
        }

        HintBanner.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        if (HintBanner.DesiredSize.Width > 50)
            _cachedBannerW = HintBanner.DesiredSize.Width;
    }

    private void OnOverlayMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isClosing) return;
        // Coalesce high-polling-rate (500Hz–1000Hz) mouse events into single display vsync frame
        _needsRedraw = true;
    }

    private void OnOverlayLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing) return;
        Win32.GetCursorPos(out var cur);

        if (!_hasFirstPoint)
        {
            _firstPoint = cur;
            _hasFirstPoint = true;
            _pressedOnFirstPoint = true;
            CaptureMouse();
            UpdateHintText();
            ForceRedrawNow();
        }
        else
        {
            ConfirmSelection(_firstPoint, cur);
        }
        e.Handled = true;
    }

    private void OnOverlayLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing || !_pressedOnFirstPoint) return;

        _pressedOnFirstPoint = false;
        if (IsMouseCaptured) ReleaseMouseCapture();

        Win32.GetCursorPos(out var cur);
        int dragW = Math.Abs(cur.X - _firstPoint.X);
        int dragH = Math.Abs(cur.Y - _firstPoint.Y);

        if (dragW >= 24 && dragH >= 24)
        {
            ConfirmSelection(_firstPoint, cur);
        }
        else
        {
            ForceRedrawNow();
        }
        e.Handled = true;
    }

    private void OnOverlayRightDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing) return;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (_hasFirstPoint)
        {
            _hasFirstPoint = false;
            _pressedOnFirstPoint = false;
            UpdateHintText();
            ForceRedrawNow();
        }
        else
        {
            CancelAndClose();
        }
        e.Handled = true;
    }

    private void OnOverlayKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_isClosing) return;

        if (e.Key == Key.Escape)
        {
            CancelAndClose();
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.Enter || e.Key == Key.Space) && _hasFirstPoint)
        {
            Win32.GetCursorPos(out var cur);
            ConfirmSelection(_firstPoint, cur);
            e.Handled = true;
            return;
        }

        int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
        int dx = 0, dy = 0;
        switch (e.Key)
        {
            case Key.Left: dx = -step; break;
            case Key.Right: dx = step; break;
            case Key.Up: dy = -step; break;
            case Key.Down: dy = step; break;
            default: return;
        }

        if (Win32.GetCursorPos(out var pt))
        {
            Win32.SetCursorPos(pt.X + dx, pt.Y + dy);
            ForceRedrawNow();
        }
        e.Handled = true;
    }

    private void RenderFrame()
    {
        if (!_initializedBounds || !IsLoaded || _isClosing) return;
        if (!Win32.GetCursorPos(out var cur)) return;
        if (cur.X == _lastCurX && cur.Y == _lastCurY) return;
        _lastCurX = cur.X;
        _lastCurY = cur.Y;

        double canvasW = RootCanvas.ActualWidth;
        double canvasH = RootCanvas.ActualHeight;
        if (canvasW <= 0 || canvasH <= 0 || _virtWidth <= 0 || _virtHeight <= 0) return;

        double scaleX = canvasW / _virtWidth;
        double scaleY = canvasH / _virtHeight;

        double curDipX = (cur.X - _virtLeft) * scaleX;
        double curDipY = (cur.Y - _virtTop) * scaleY;

        // Only query Win32 monitor bounds when cursor crosses out of cached monitor
        if (!_hasCachedMon ||
            cur.X < _cachedMonRect.Left || cur.X >= _cachedMonRect.Right ||
            cur.Y < _cachedMonRect.Top || cur.Y >= _cachedMonRect.Bottom)
        {
            _cachedMonRect = Win32.GetMonitorRectAtPoint(cur.X, cur.Y);
            _hasCachedMon = true;
        }

        double monL = (_cachedMonRect.Left - _virtLeft) * scaleX;
        double monT = (_cachedMonRect.Top - _virtTop) * scaleY;
        double monR = (_cachedMonRect.Right - _virtLeft) * scaleX;
        double monB = (_cachedMonRect.Bottom - _virtTop) * scaleY;

        // 1. Precision crosshair lines across current monitor (backing halo + vibrant cyan foreground)
        CrossHBack.X1 = CrossH.X1 = monL;
        CrossHBack.X2 = CrossH.X2 = monR;
        CrossHBack.Y1 = CrossH.Y1 = curDipY;
        CrossHBack.Y2 = CrossH.Y2 = curDipY;

        CrossVBack.X1 = CrossV.X1 = curDipX;
        CrossVBack.X2 = CrossV.X2 = curDipX;
        CrossVBack.Y1 = CrossV.Y1 = monT;
        CrossVBack.Y2 = CrossV.Y2 = monB;

        // 2. Top instruction banner centered on active monitor
        Canvas.SetLeft(HintBanner, monL + ((monR - monL) - _cachedBannerW) * 0.5);
        Canvas.SetTop(HintBanner, monT + 20.0);

        int? selWOut = null;
        int? selHOut = null;
        string guideMode = "P1";

        if (!_hasFirstPoint)
        {
            Canvas.SetLeft(DimTop, 0);
            Canvas.SetTop(DimTop, 0);
            DimTop.Width = canvasW;
            DimTop.Height = canvasH;
            DimTop.Visibility = Visibility.Visible;

            DimBottom.Visibility = Visibility.Collapsed;
            DimLeft.Visibility = Visibility.Collapsed;
            DimRight.Visibility = Visibility.Collapsed;
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            int physL = Math.Min(_firstPoint.X, cur.X);
            int physT = Math.Min(_firstPoint.Y, cur.Y);
            int physR = Math.Max(_firstPoint.X, cur.X) + 1;
            int physB = Math.Max(_firstPoint.Y, cur.Y) + 1;
            int physW = physR - physL;
            int physH = physB - physT;
            selWOut = physW;
            selHOut = physH;

            double x1 = Math.Clamp((physL - _virtLeft) * scaleX, 0, canvasW);
            double y1 = Math.Clamp((physT - _virtTop) * scaleY, 0, canvasH);
            double x2 = Math.Clamp((physR - _virtLeft) * scaleX, x1, canvasW);
            double y2 = Math.Clamp((physB - _virtTop) * scaleY, y1, canvasH);
            double sw = Math.Max(1, x2 - x1);
            double sh = Math.Max(1, y2 - y1);

            Canvas.SetLeft(DimTop, 0);
            Canvas.SetTop(DimTop, 0);
            DimTop.Width = canvasW;
            DimTop.Height = Math.Max(0, y1);
            DimTop.Visibility = Visibility.Visible;

            Canvas.SetLeft(DimBottom, 0);
            Canvas.SetTop(DimBottom, y2);
            DimBottom.Width = canvasW;
            DimBottom.Height = Math.Max(0, canvasH - y2);
            DimBottom.Visibility = Visibility.Visible;

            Canvas.SetLeft(DimLeft, 0);
            Canvas.SetTop(DimLeft, y1);
            DimLeft.Width = Math.Max(0, x1);
            DimLeft.Height = sh;
            DimLeft.Visibility = Visibility.Visible;

            Canvas.SetLeft(DimRight, x2);
            Canvas.SetTop(DimRight, y1);
            DimRight.Width = Math.Max(0, canvasW - x2);
            DimRight.Height = sh;
            DimRight.Visibility = Visibility.Visible;

            Canvas.SetLeft(SelectionBorder, x1 - 2);
            Canvas.SetTop(SelectionBorder, y1 - 2);
            SelectionBorder.Width = sw + 4;
            SelectionBorder.Height = sh + 4;
            SelectionBorder.Visibility = Visibility.Visible;

            bool tooSmall = physW < MinCaptureWidthPx || physH < MinCaptureHeightPx;
            SizeBadgeText.Text = tooSmall
                ? $"{physW} × {physH}  ({Loc.T($"最小 {MinCaptureWidthPx}×{MinCaptureHeightPx}", $"min {MinCaptureWidthPx}×{MinCaptureHeightPx}")})"
                : $"{physW} × {physH}";
            SizeBadge.BorderBrush = tooSmall ? AmberBrush : CyanBrush;

            double badgeW = SizeBadge.ActualWidth > 40 ? SizeBadge.ActualWidth : 100;
            double badgeH = SizeBadge.ActualHeight > 16 ? SizeBadge.ActualHeight : 24;
            double badgeX = Math.Clamp(x1, monL + 6, Math.Max(monL + 6, monR - badgeW - 6));
            double badgeY = y1 - badgeH - 8 >= monT + 6 ? y1 - badgeH - 8 : y1 + 8;
            Canvas.SetLeft(SizeBadge, badgeX);
            Canvas.SetTop(SizeBadge, badgeY);
            SizeBadge.Visibility = Visibility.Visible;

            guideMode = (cur.X >= _firstPoint.X, cur.Y >= _firstPoint.Y) switch
            {
                (true, true) => "BR",
                (false, true) => "BL",
                (true, false) => "TR",
                (false, false) => "TL"
            };
        }

        // 3. Update embedded GPU 14x pixel magnifier directly from RAM snapshot (~0.002ms!)
        UpdateEmbeddedMagnifier(cur.X, cur.Y, curDipX, curDipY, monL, monT, monR, monB, selWOut, selHOut, guideMode);
    }

    private void UpdateEmbeddedMagnifier(
        int physX, int physY,
        double curDipX, double curDipY,
        double monL, double monT, double monR, double monB,
        int? selW, int? selH, string guideMode)
    {
        if (_snapshot != null)
        {
            _snapshot.CopyPatch(physX, physY, MagSampleW, MagSampleH, _magPatchBuf, out byte r, out byte g, out byte b);
            _magBitmap.WritePixels(new Int32Rect(0, 0, MagSampleW, MagSampleH), _magPatchBuf, _magStride, 0);
            _swatchBrush.Color = System.Windows.Media.Color.FromRgb(r, g, b);
            MagHexText.Text = $"#{r:X2}{g:X2}{b:X2}";
        }

        MagSizeText.Text = (selW.HasValue && selH.HasValue)
            ? $"{selW.Value} × {selH.Value}"
            : Loc.T("像素对齐", "Pixel Align");
        MagCoordText.Text = $"({physX}, {physY})";

        if (guideMode != _lastGuideMode)
        {
            _lastGuideMode = guideMode;
            const double l = MagCenterCol * MagZoom;
            const double r = (MagCenterCol + 1) * MagZoom;
            const double t = MagCenterRow * MagZoom;
            const double b = (MagCenterRow + 1) * MagZoom;
            const double w = MagSampleW * MagZoom;
            const double h = MagSampleH * MagZoom;

            string? geomData = guideMode switch
            {
                "TL" => $"M {w},{t} L {l},{t} L {l},{h}",
                "TR" => $"M 0,{t} L {r},{t} L {r},{h}",
                "BL" => $"M {l},0 L {l},{b} L {w},{b}",
                "BR" => $"M 0,{b} L {r},{b} L {r},0",
                _ => null
            };

            if (geomData != null)
            {
                MagBoundaryGuide.Data = Geometry.Parse(geomData);
                MagBoundaryGuide.Visibility = Visibility.Visible;
            }
            else
            {
                MagBoundaryGuide.Visibility = Visibility.Collapsed;
            }

            MagHintBadge.Text = guideMode switch
            {
                "TL" => Loc.T("左上角", "Top-Left"),
                "TR" => Loc.T("右上角", "Top-Right"),
                "BL" => Loc.T("左下角", "Bottom-Left"),
                "BR" => Loc.T("右下角", "Bottom-Right"),
                "P1" => Loc.T("点击定起点", "Set Start"),
                _ => ""
            };
        }

        double magW = MagCard.ActualWidth > 50 ? MagCard.ActualWidth : _cachedMagW;
        double magH = MagCard.ActualHeight > 50 ? MagCard.ActualHeight : _cachedMagH;
        const double offset = 24.0;

        double targetX = curDipX + offset;
        double targetY = curDipY + offset;
        if (targetX + magW > monR - 8) targetX = curDipX - offset - magW;
        if (targetY + magH > monB - 8) targetY = curDipY - offset - magH;

        targetX = Math.Clamp(targetX, monL + 4, Math.Max(monL + 4, monR - magW - 4));
        targetY = Math.Clamp(targetY, monT + 4, Math.Max(monT + 4, monB - magH - 4));

        Canvas.SetLeft(MagCard, targetX);
        Canvas.SetTop(MagCard, targetY);
    }

    private void ConfirmSelection(Win32.POINT p1, Win32.POINT p2)
    {
        if (_isClosing) return;
        _isClosing = true;
        UnhookRendering();
        if (IsMouseCaptured) ReleaseMouseCapture();

        int left = Math.Min(p1.X, p2.X);
        int top = Math.Min(p1.Y, p2.Y);
        int rawW = Math.Abs(p2.X - p1.X) + 1;
        int rawH = Math.Abs(p2.Y - p1.Y) + 1;

        int w = Math.Max(MinCaptureWidthPx, rawW & ~1);
        int h = Math.Max(MinCaptureHeightPx, rawH & ~1);

        left = Math.Clamp(left, _virtLeft, Math.Max(_virtLeft, _virtLeft + _virtWidth - w));
        top = Math.Clamp(top, _virtTop, Math.Max(_virtTop, _virtTop + _virtHeight - h));

        SelectedRegion = new RegionCaptureRect(left, top, w, h);
        try { DialogResult = true; } catch { }
        try { Close(); } catch { }
    }

    private void CancelAndClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        UnhookRendering();
        if (IsMouseCaptured) ReleaseMouseCapture();
        SelectedRegion = null;
        try { DialogResult = false; } catch { }
        try { Close(); } catch { }
    }
}
