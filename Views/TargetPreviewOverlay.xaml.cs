using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MiniCam.Models;
using MiniCam.Native;

namespace MiniCam.Views;

/// <summary>
/// Reusable click-through, capture-excluded border overlay shown while hovering the active
/// FullScreen or Window mode button so the user immediately sees their active capture target.
/// </summary>
public partial class TargetPreviewOverlay : Window
{
    public TargetPreviewOverlay()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: true);
        Win32.SetClickThrough(hwnd, true);
        // Always exclude preview frame from recordings so hovering mid-recording never appears in video
        Win32.SetExcludeFromCapture(hwnd, true);
    }

    public void ShowTarget(int physLeft, int physTop, int physWidth, int physHeight, string label, RecordingState state, bool centerBadge)
    {
        if (physWidth < 16 || physHeight < 16) return;

        LabelText.Text = label;
        BadgeBorder.VerticalAlignment = centerBadge ? VerticalAlignment.Center : VerticalAlignment.Top;
        BadgeBorder.Margin = centerBadge ? new Thickness(0) : new Thickness(0, 18, 0, 0);

        System.Windows.Media.Color accent = state switch
        {
            RecordingState.Recording => System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44),
            RecordingState.Paused => System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B),
            _ => System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8)
        };

        FrameBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xD8, accent.R, accent.G, accent.B));
        FrameBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x14, accent.R, accent.G, accent.B));
        BadgeBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x88, accent.R, accent.G, accent.B));
        BadgeDot.Fill = new SolidColorBrush(accent);

        if (!IsVisible)
        {
            Show();
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            Win32.SetWindowPos(
                hwnd,
                Win32.HWND_TOPMOST,
                physLeft,
                physTop,
                physWidth,
                physHeight,
                Win32.SWP_NOACTIVATE);
        }
    }

    public void HidePreview()
    {
        if (IsVisible)
        {
            Hide();
        }
    }
}
