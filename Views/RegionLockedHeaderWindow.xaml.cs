using System.Windows;
using System.Windows.Interop;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

/// <summary>
/// Tiny independent no-activate header pill shown ONLY while the region frame is user-locked.
/// Because the frame window itself switches to kernel-level WS_EX_TRANSPARENT (cross-process
/// click-through for Unreal Engine / games / browsers), this small pill outside the capture rect
/// remains the sole clickable surface for unlocking or hiding the region frame.
/// </summary>
public partial class RegionLockedHeaderWindow : Window
{
    private bool _excludeFromCapture;

    public event Action? UnlockRequested;
    public event Action? HideFrameRequested;

    public RegionLockedHeaderWindow()
    {
        InitializeComponent();
        RefreshLanguage();
        Loc.LanguageChanged += OnLanguageChanged;
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => Loc.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged()
    {
        Dispatcher.BeginInvoke(RefreshLanguage);
    }

    public void RefreshLanguage()
    {
        UnlockBtnText.Text = Loc.T("已锁定", "Locked");
        UnlockBtn.ToolTip = Loc.T("点击解锁选区边框以调整位置和大小", "Click to unlock frame for moving/resizing");
        HideFrameBtn.ToolTip = Loc.T("隐藏选区框", "Hide region frame");
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE so clicking/hovering never steals focus from UE/games
        Win32.SetToolWindowNoActivate(hwnd, noActivate: true);
        Win32.SetExcludeFromCapture(hwnd, _excludeFromCapture);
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

    public void UpdateReadout(string text)
    {
        SizeReadout.Text = text;
    }

    public void PositionAtPhysical(int physX, int physY)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            Win32.SetWindowPos(
                hwnd,
                new nint(-1),
                physX,
                physY,
                0,
                0,
                Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
        else
        {
            Left = physX;
            Top = physY;
        }
    }

    private void UnlockBtn_Click(object sender, RoutedEventArgs e)
    {
        UnlockRequested?.Invoke();
    }

    private void HideFrame_Click(object sender, RoutedEventArgs e)
    {
        HideFrameRequested?.Invoke();
    }
}
