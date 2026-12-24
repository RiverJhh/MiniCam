using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

/// <summary>
/// High-precision 14x nearest-neighbor screen pixel magnifier shown beside the cursor
/// during region corner/edge dragging. Uses GPU-accelerated opaque rendering (zero
/// UpdateLayeredWindow overhead) and reads from an attached in-memory DesktopSnapshot in ~0.002ms.
/// </summary>
public partial class PixelMagnifierWindow : Window
{
    public const int SampleWidth = 17;
    public const int SampleHeight = 13;
    public const int CenterCol = SampleWidth / 2;    // 8
    public const int CenterRow = SampleHeight / 2;   // 6
    public const int ZoomFactor = 14;                // 238 x 182 DIP

    private readonly WriteableBitmap _bitmap;
    private readonly byte[] _patchBuffer;
    private readonly int _stride = SampleWidth * 4;
    private readonly SolidColorBrush _swatchBrush = new(System.Windows.Media.Color.FromRgb(0, 0, 0));

    private DesktopSnapshot? _snapshot;
    private nint _memDc;
    private nint _hDib;
    private nint _oldObj;
    private nint _dibBits;
    private bool _gdiInitialized;
    private bool _disposed;
    private string? _lastGuideMode;
    private int _cachedMagW;
    private int _cachedMagH;

    public PixelMagnifierWindow()
    {
        InitializeComponent();

        _patchBuffer = new byte[SampleWidth * SampleHeight * 4];
        _bitmap = new WriteableBitmap(SampleWidth, SampleHeight, 96, 96, PixelFormats.Bgr32, null);
        ZoomImage.Source = _bitmap;
        ColorSwatch.Background = _swatchBrush;

        BuildPixelGrid();

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => ReleaseGdiResources();
    }

    public void AttachSnapshot(DesktopSnapshot? snapshot)
    {
        _snapshot = snapshot;
    }

    private void BuildPixelGrid()
    {
        // Neutral mid-gray grid remains cleanly visible on both pure dark and pure white backgrounds
        var gridBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, 128, 128, 128));
        gridBrush.Freeze();

        int w = SampleWidth * ZoomFactor;
        int h = SampleHeight * ZoomFactor;

        for (int c = 1; c < SampleWidth; c++)
        {
            double x = c * ZoomFactor;
            OverlayCanvas.Children.Insert(0, new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = h,
                Stroke = gridBrush,
                StrokeThickness = 0.7,
                SnapsToDevicePixels = true
            });
        }

        for (int r = 1; r < SampleHeight; r++)
        {
            double y = r * ZoomFactor;
            OverlayCanvas.Children.Insert(0, new Line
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
        Win32.SetToolWindowNoActivate(hwnd, noActivate: true);
        Win32.SetClickThrough(hwnd, true);
        Win32.SetExcludeFromCapture(hwnd, true);
        Win32.SetRoundedCorners(hwnd);
    }

    private bool EnsureGdiResources()
    {
        if (_gdiInitialized) return true;
        if (_disposed) return false;

        nint screenDc = Win32.GetDC(nint.Zero);
        if (screenDc == nint.Zero) return false;

        try
        {
            _memDc = Win32.CreateCompatibleDC(screenDc);
            if (_memDc == nint.Zero) return false;

            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = SampleWidth,
                    biHeight = -SampleHeight,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            _hDib = Win32.CreateDIBSection(_memDc, ref bmi, Win32.DIB_RGB_COLORS, out _dibBits, nint.Zero, 0);
            if (_hDib == nint.Zero || _dibBits == nint.Zero)
            {
                ReleaseGdiResources();
                return false;
            }

            _oldObj = Win32.SelectObject(_memDc, _hDib);
            _gdiInitialized = true;
            return true;
        }
        finally
        {
            Win32.ReleaseDC(nint.Zero, screenDc);
        }
    }

    /// <summary>
    /// Refreshes the 14x magnified pixel view centered at (<paramref name="samplePhysX"/>, <paramref name="samplePhysY"/>)
    /// and positions the magnifier cleanly next to (<paramref name="cursorPhysX"/>, <paramref name="cursorPhysY"/>).
    /// </summary>
    public void UpdateView(
        int samplePhysX,
        int samplePhysY,
        int cursorPhysX,
        int cursorPhysY,
        int? regionWidthPx = null,
        int? regionHeightPx = null,
        string? guideMode = null)
    {
        if (_disposed) return;

        if (!IsVisible)
        {
            Show();
            UpdateLayout();
            _cachedMagW = 0;
            _cachedMagH = 0;
        }

        // 1. Sample 17x13 physical pixels: prefer zero-stall RAM snapshot (~0.002ms), fallback to BitBlt
        byte r = 0, g = 0, b = 0;
        bool sampled = false;

        if (_snapshot != null)
        {
            // If cursor dragged onto a different monitor outside our single-monitor snapshot, refresh snapshot once
            if (!_snapshot.ContainsRect(samplePhysX - CenterCol, samplePhysY - CenterRow, SampleWidth, SampleHeight))
            {
                var monSnap = DesktopSnapshot.CaptureMonitorAt(samplePhysX, samplePhysY);
                if (monSnap != null) _snapshot = monSnap;
            }

            _snapshot.CopyPatch(samplePhysX, samplePhysY, SampleWidth, SampleHeight, _patchBuffer, out r, out g, out b);
            _bitmap.WritePixels(new Int32Rect(0, 0, SampleWidth, SampleHeight), _patchBuffer, _stride, 0);
            sampled = true;
        }
        else if (EnsureGdiResources())
        {
            nint screenDc = Win32.GetDC(nint.Zero);
            if (screenDc != nint.Zero)
            {
                try
                {
                    Win32.BitBlt(_memDc, 0, 0, SampleWidth, SampleHeight, screenDc,
                        samplePhysX - CenterCol, samplePhysY - CenterRow, Win32.SRCCOPY);
                }
                finally
                {
                    Win32.ReleaseDC(nint.Zero, screenDc);
                }

                _bitmap.WritePixels(new Int32Rect(0, 0, SampleWidth, SampleHeight), _dibBits, _patchBuffer.Length, _stride);
                int cOff = (CenterRow * SampleWidth + CenterCol) * 4;
                b = Marshal.ReadByte(_dibBits, cOff);
                g = Marshal.ReadByte(_dibBits, cOff + 1);
                r = Marshal.ReadByte(_dibBits, cOff + 2);
                sampled = true;
            }
        }

        if (sampled)
        {
            _swatchBrush.Color = System.Windows.Media.Color.FromRgb(r, g, b);
            HexText.Text = $"#{r:X2}{g:X2}{b:X2}";
        }

        // 2. Update readout labels & boundary edge indicator
        SizeText.Text = (regionWidthPx.HasValue && regionHeightPx.HasValue)
            ? $"{regionWidthPx.Value} × {regionHeightPx.Value}"
            : Loc.T("像素对齐", "Pixel Align");
        CoordText.Text = $"({samplePhysX}, {samplePhysY})";
        UpdateBoundaryGuide(guideMode);

        // 3. Position beside cursor with smart multi-monitor edge flipping
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            if (_cachedMagW <= 0 || _cachedMagH <= 0)
            {
                if (Win32.GetWindowRect(hwnd, out var mr) && mr.Width > 0 && mr.Height > 0)
                {
                    _cachedMagW = mr.Width;
                    _cachedMagH = mr.Height;
                }
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            int magW = _cachedMagW > 0 ? _cachedMagW : (int)Math.Round(256 * dpi.DpiScaleX);
            int magH = _cachedMagH > 0 ? _cachedMagH : (int)Math.Round(246 * dpi.DpiScaleY);
            int offset = (int)Math.Round(26 * Math.Max(1.0, dpi.DpiScaleX));
            var monRect = Win32.GetMonitorRectAtPoint(cursorPhysX, cursorPhysY);

            int targetX = cursorPhysX + offset;
            int targetY = cursorPhysY + offset;

            if (targetX + magW > monRect.Right - 8)
                targetX = cursorPhysX - offset - magW;
            if (targetY + magH > monRect.Bottom - 8)
                targetY = cursorPhysY - offset - magH;

            targetX = Math.Clamp(targetX, monRect.Left + 4, Math.Max(monRect.Left + 4, monRect.Right - magW - 4));
            targetY = Math.Clamp(targetY, monRect.Top + 4, Math.Max(monRect.Top + 4, monRect.Bottom - magH - 4));

            Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, targetX, targetY, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }

    private void UpdateBoundaryGuide(string? mode)
    {
        if (mode == _lastGuideMode) return;
        _lastGuideMode = mode;

        const double l = CenterCol * ZoomFactor;           // 112
        const double r = (CenterCol + 1) * ZoomFactor;     // 126
        const double t = CenterRow * ZoomFactor;           // 84
        const double b = (CenterRow + 1) * ZoomFactor;     // 98
        const double w = SampleWidth * ZoomFactor;         // 238
        const double h = SampleHeight * ZoomFactor;        // 182

        string? geomData = mode switch
        {
            "TL" => $"M {w},{t} L {l},{t} L {l},{h}",
            "TR" => $"M 0,{t} L {r},{t} L {r},{h}",
            "BL" => $"M {l},0 L {l},{b} L {w},{b}",
            "BR" => $"M 0,{b} L {r},{b} L {r},0",
            "L" => $"M {l},0 L {l},{h}",
            "R" => $"M {r},0 L {r},{h}",
            "T" => $"M 0,{t} L {w},{t}",
            "B" => $"M 0,{b} L {w},{b}",
            _ => null
        };

        if (geomData != null)
        {
            BoundaryGuidePath.Data = Geometry.Parse(geomData);
            BoundaryGuidePath.Visibility = Visibility.Visible;
        }
        else
        {
            BoundaryGuidePath.Visibility = Visibility.Collapsed;
        }

        HintBadge.Text = mode switch
        {
            "TL" => Loc.T("左上角", "Top-Left"),
            "TR" => Loc.T("右上角", "Top-Right"),
            "BL" => Loc.T("左下角", "Bottom-Left"),
            "BR" => Loc.T("右下角", "Bottom-Right"),
            "L" => Loc.T("左边界", "Left Edge"),
            "R" => Loc.T("右边界", "Right Edge"),
            "T" => Loc.T("上边界", "Top Edge"),
            "B" => Loc.T("下边界", "Bottom Edge"),
            "P1" => Loc.T("点击定起点", "Set Start"),
            "P2" => Loc.T("点击定终点", "Set End"),
            _ => ""
        };
    }

    public void HideMagnifier()
    {
        _snapshot = null;
        if (IsVisible)
        {
            Hide();
        }
    }

    private void ReleaseGdiResources()
    {
        _disposed = true;
        _snapshot = null;
        if (!_gdiInitialized) return;
        _gdiInitialized = false;

        if (_memDc != nint.Zero)
        {
            if (_oldObj != nint.Zero)
            {
                Win32.SelectObject(_memDc, _oldObj);
                _oldObj = nint.Zero;
            }
            if (_hDib != nint.Zero)
            {
                Win32.DeleteObject(_hDib);
                _hDib = nint.Zero;
            }
            Win32.DeleteDC(_memDc);
            _memDc = nint.Zero;
        }
        _dibBits = nint.Zero;
    }
}
