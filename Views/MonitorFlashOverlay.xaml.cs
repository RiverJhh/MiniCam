using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MiniCam.Models;
using MiniCam.Native;

namespace MiniCam.Views;

public partial class MonitorFlashOverlay : Window
{
    private readonly MonitorInfo _monitor;
    private DispatcherTimer? _closeTimer;
    private bool _isClosing;

    public MonitorFlashOverlay(MonitorInfo monitor)
    {
        InitializeComponent();
        _monitor = monitor;
        LabelText.Text = monitor.DisplayLabel;
        SourceInitialized += OnSourceInitialized;
        Closing += (_, _) =>
        {
            _isClosing = true;
            _closeTimer?.Stop();
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: true);
        Win32.SetClickThrough(hwnd, true);
        Win32.SetExcludeFromCapture(hwnd, true);

        Win32.SetWindowPos(
            hwnd,
            new nint(-1), // HWND_TOPMOST
            _monitor.PhysicalLeft,
            _monitor.PhysicalTop,
            _monitor.PhysicalWidth,
            _monitor.PhysicalHeight,
            Win32.SWP_NOACTIVATE);

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            var anim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(220));
            anim.Completed += (_, _) =>
            {
                if (_isClosing) return;
                _isClosing = true;
                try { Close(); } catch { }
            };
            BeginAnimation(OpacityProperty, anim);
        };
        _closeTimer.Start();
    }
}
