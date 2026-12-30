using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class ToolbarWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly MonitorService _monitorService;
    private readonly WindowEnumerationService _windowService;
    private readonly AudioCaptureService _audioService;
    private readonly RecordingCoordinator _coordinator;
    private readonly TrayIconService _trayService;
    private readonly GlobalHotkeyService _hotkeyService = new();

    private IReadOnlyList<MonitorInfo> _monitors = [];
    private WindowTarget? _selectedWindow;
    private RegionOverlayWindow? _regionOverlay;
    private TargetPreviewOverlay? _targetPreviewOverlay;

    private AudioPopoverWindow? _audioPopover;
    private SettingsPopoverWindow? _settingsPopover;
    private HistoryPopoverWindow? _historyPopover;
    private DateTime _lastAudioPopoverClosed = DateTime.MinValue;
    private DateTime _lastSettingsPopoverClosed = DateTime.MinValue;
    private DateTime _lastHistoryPopoverClosed = DateTime.MinValue;

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _topmostGuardTimer;
    private string? _toastFilePath;
    private bool _blinkPhase;
    private bool _isExiting;
    private bool _isModalDialogOpen;

    // Edge auto-dock / peek state
    private DockEdge _dockEdge = DockEdge.None;
    private int _dockMonitorIndex;
    private int _dockAnchorCenterX;
    private int _dockAnchorCenterY;
    private bool _isRetracted;
    private bool _isRetractingAnim;
    private int _retractAnimVersion;
    private bool _isDragging;
    private bool _isFirstRunAutoDock;
    private bool _pulsePeekOnNextRetract;

    public ToolbarWindow(
        SettingsService settingsService,
        MonitorService monitorService,
        WindowEnumerationService windowService,
        AudioCaptureService audioService,
        RecordingCoordinator coordinator,
        TrayIconService trayService)
    {
        InitializeComponent();

        _settingsService = settingsService;
        _monitorService = monitorService;
        _windowService = windowService;
        _audioService = audioService;
        _coordinator = coordinator;
        _trayService = trayService;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += OnUiTimerTick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
            _toastFilePath = null;
            ScheduleAutoRetractIfDocked();
        };

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(480) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            TryRetractToDockEdge();
        };

        _topmostGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _topmostGuardTimer.Tick += (_, _) => ReassertTopmostIfNeeded();

        _coordinator.StateChanged += state => Dispatcher.Invoke(() => ApplyRecordingState(state));
        _coordinator.RecordingCompleted += path => Dispatcher.Invoke(() => OnRecordingCompleted(path));
        _coordinator.ErrorOccurred += err => Dispatcher.Invoke(() => ShowToast(err, isError: true));

        _hotkeyService.StartStopPressed += () => Dispatcher.BeginInvoke(() => _ = ToggleStartStopAsync());
        _hotkeyService.PauseResumePressed += () => Dispatcher.BeginInvoke(() => _ = TogglePauseResumeAsync());

        _trayService.ShowToolbarRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _trayService.StartStopRequested += () => Dispatcher.Invoke(() => _ = ToggleStartStopAsync());
        _trayService.OpenFolderRequested += () => Dispatcher.Invoke(OpenOutputFolder);
        _trayService.ExitRequested += () => Dispatcher.Invoke(() => _ = ExitApplicationAsync());
        Loc.LanguageChanged += () => Dispatcher.BeginInvoke(() =>
        {
            RebindHotkeys();
            SyncAllVisuals();
            UpdatePeekIndicatorVisual();
        });

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Deactivated += (_, _) => Dispatcher.BeginInvoke(ReassertTopmostIfNeeded);
        Closing += OnToolbarClosing;
    }

    private void ReassertTopmostIfNeeded()
    {
        if (!IsVisible || _isExiting || _isModalDialogOpen) return;
        if (_audioPopover != null || _settingsPopover != null || _historyPopover != null) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (Win32.NeedsTopmostReassert(hwnd))
        {
            Win32.BringToTopmostNoActivate(hwnd);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        // Keep toolbar visible to other screenshot tools while Idle; hide only during active recording
        Win32.SetExcludeFromCapture(hwnd, false);

        _hotkeyService.Install();
        RebindHotkeys();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshMonitors();
        RestoreToolbarPosition();
        SyncAllVisuals();
        _topmostGuardTimer.Start();

        // If user closed last time in Region mode, restore the region frame cleanly
        if (_settingsService.Settings.Mode == RecordingMode.Region)
        {
            EnsureRegionOverlayVisible();
        }

        // First-run dependency check: offer one-click FFmpeg install if missing
        if (!_coordinator.FfmpegCapabilities.IsInstalled)
        {
            Dispatcher.BeginInvoke(() =>
            {
                EnsureFfmpegInstalledInteractive();
                if (_isFirstRunAutoDock)
                {
                    StartFirstRunDockShowcase();
                }
            });
        }
        else if (_isFirstRunAutoDock)
        {
            Dispatcher.BeginInvoke(StartFirstRunDockShowcase);
        }
    }

    private void StartFirstRunDockShowcase()
    {
        _isFirstRunAutoDock = false;
        _pulsePeekOnNextRetract = true;
        PulseBorderHighlight(PillBorder, System.Windows.Media.Color.FromArgb(0x2B, 0xFF, 0xFF, 0xFF), cycles: 3);
        ShowToast(Loc.T(
            "MiniCam 已贴顶停靠 · 移开鼠标自动收起（拖离边缘可自由悬浮）",
            "MiniCam docked to top edge · Auto-hides on mouse leave (drag away to float)"),
            durationSec: 3.6);
    }

    private static void PulseBorderHighlight(System.Windows.Controls.Border target, System.Windows.Media.Color restColor, int cycles = 3)
    {
        var originalEffect = target.Effect;
        var animBrush = new SolidColorBrush(restColor);
        target.BorderBrush = animBrush;

        var glow = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8),
            BlurRadius = 16,
            ShadowDepth = 0,
            Opacity = 0.0
        };
        target.Effect = glow;

        var dur = TimeSpan.FromMilliseconds(340);
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var repeat = new RepeatBehavior(cycles);

        var borderAnim = new ColorAnimation(restColor, System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8), dur)
        {
            AutoReverse = true,
            RepeatBehavior = repeat,
            EasingFunction = ease
        };
        var glowAnim = new DoubleAnimation(0.0, 0.9, dur)
        {
            AutoReverse = true,
            RepeatBehavior = repeat,
            EasingFunction = ease
        };

        borderAnim.Completed += (_, _) =>
        {
            target.BorderBrush = new SolidColorBrush(restColor);
            target.Effect = originalEffect;
        };

        animBrush.BeginAnimation(SolidColorBrush.ColorProperty, borderAnim);
        glow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, glowAnim);
    }

    private bool EnsureFfmpegInstalledInteractive()
    {
        if (_coordinator.FfmpegCapabilities.IsInstalled)
            return true;

        _coordinator.RefreshFfmpegCapabilities();
        if (_coordinator.FfmpegCapabilities.IsInstalled)
            return true;

        var setup = new FfmpegSetupWindow();
        if (IsVisible) setup.Owner = this;
        _isModalDialogOpen = true;
        bool? ok;
        try { ok = setup.ShowDialog(); }
        finally { _isModalDialogOpen = false; }
        ReassertTopmostIfNeeded();
        if (ok == true && setup.InstalledSuccessfully)
        {
            _coordinator.RefreshFfmpegCapabilities();
            if (_coordinator.FfmpegCapabilities.IsInstalled)
            {
                ShowToast(Loc.T("FFmpeg 组件已就绪，可以随时录屏！", "FFmpeg is ready. You can start recording!"));
                return true;
            }
        }
        return false;
    }

    private void RefreshMonitors()
    {
        _monitors = _monitorService.GetMonitors();
        if (_settingsService.Settings.SelectedMonitorIndex < 0 ||
            _settingsService.Settings.SelectedMonitorIndex >= _monitors.Count)
        {
            _settingsService.Settings.SelectedMonitorIndex = 0;
        }
    }

    private void RestoreToolbarPosition()
    {
        var s = _settingsService.Settings;
        var primary = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors[0];
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;

        bool hasSaved = !double.IsNaN(s.ToolbarLeft) && !double.IsNaN(s.ToolbarTop);
        if (hasSaved)
        {
            double vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN) / sx;
            double vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN) / sx;
            double vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN) / sx;
            double vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN) / sx;

            if (s.ToolbarLeft >= vx - 100 && s.ToolbarLeft <= vx + vw - 80 &&
                s.ToolbarTop >= vy - 20 && s.ToolbarTop <= vy + vh - 40)
            {
                Left = s.ToolbarLeft;
                Top = s.ToolbarTop;

                if (s.ToolbarDockEdge != DockEdge.None)
                {
                    _dockEdge = s.ToolbarDockEdge;
                    _dockMonitorIndex = Math.Clamp(s.ToolbarDockMonitorIndex, 0, _monitors.Count - 1);
                    var dockMon = _monitors[_dockMonitorIndex];
                    _dockAnchorCenterX = (int)Math.Round((Left + ActualWidth / 2.0) * dockMon.DpiScale);
                    _dockAnchorCenterY = (int)Math.Round((Top + ActualHeight / 2.0) * dockMon.DpiScale);
                    ApplyExpandedDockPosition(animate: false);
                    ScheduleAutoRetractIfDocked(delayMs: 1200);
                }
                return;
            }
        }

        // First launch (no saved position): auto-dock to top-center of primary monitor and showcase auto-hide
        _dockEdge = DockEdge.Top;
        _dockMonitorIndex = primary.Index;
        _dockAnchorCenterX = primary.PhysicalLeft + primary.PhysicalWidth / 2;
        _dockAnchorCenterY = primary.PhysicalTop + 40;
        _isFirstRunAutoDock = true;

        ApplyExpandedDockPosition(animate: true);

        s.ToolbarLeft = Left;
        s.ToolbarTop = Top;
        s.ToolbarDockEdge = _dockEdge;
        s.ToolbarDockMonitorIndex = _dockMonitorIndex;
        _settingsService.Save();
    }

    private void RebindHotkeys()
    {
        var s = _settingsService.Settings;
        _hotkeyService.Configure(s.StartStopModifiers, s.StartStopKey, s.PauseResumeModifiers, s.PauseResumeKey);

        string startText = Win32.FormatHotkey(s.StartStopModifiers, s.StartStopKey);
        string pauseText = Win32.FormatHotkey(s.PauseResumeModifiers, s.PauseResumeKey);

        RecordBtnText.Text = Loc.T("录制", "REC");
        FinalizingText.Text = Loc.T("保存中…", "Saving…");
        RecordBtn.ToolTip = Loc.T($"开始录制 ({startText})", $"Start Recording ({startText})");
        StopBtn.ToolTip = Loc.T($"停止并保存 ({startText})", $"Stop & Save ({startText})");
        PauseResumeBtn.ToolTip = Loc.T($"暂停 / 继续 ({pauseText})", $"Pause / Resume ({pauseText})");
        RegionBtn.ToolTip = Loc.T("区域框选录制（显示/隐藏选区框）", "Region Capture (show/hide frame)");
        MicBtn.ToolTip = Loc.T("麦克风（左键开关 · 右键调音/分音轨）", "Microphone (click to toggle · right-click for mixer)");
        AudioPopoverBtn.ToolTip = Loc.T("音量调节 / 设备选择 / 独立分音轨", "Audio Mixer / Devices / Multi-Track");
        HistoryBtn.ToolTip = Loc.T("最近录像与文件夹", "Recent Recordings & Folder");
        SettingsBtn.ToolTip = Loc.T("录制设置（帧率/编码器/保存目录/快捷键）", "Settings (FPS / Encoder / Folder / Hotkeys)");
        MinimizeBtn.ToolTip = Loc.T("最小化到托盘", "Minimize to Tray");
        ExitBtn.ToolTip = Loc.T("退出 MiniCam", "Exit MiniCam");
        PeekExpandZone.ToolTip = Loc.T("悬停或点击展开完整工具条", "Hover or click to expand toolbar");
        _trayService.UpdateState(_coordinator.State, startText);
    }

    private void ApplyCaptureExclusion(bool activeRecording)
    {
        bool shouldExclude = activeRecording && _settingsService.Settings.ExcludeToolbarFromCapture;
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetExcludeFromCapture(hwnd, shouldExclude);
        _regionOverlay?.SetExcludeFromCapture(shouldExclude);
        if (_audioPopover != null)
            Win32.SetExcludeFromCapture(new WindowInteropHelper(_audioPopover).Handle, shouldExclude);
        if (_historyPopover != null)
            Win32.SetExcludeFromCapture(new WindowInteropHelper(_historyPopover).Handle, shouldExclude);
    }

    private void SyncAllVisuals()
    {
        var s = _settingsService.Settings;

        FullScreenBtn.Tag = s.Mode == RecordingMode.FullScreen ? "Active" : null;
        RegionBtn.Tag = s.Mode == RecordingMode.Region ? "Active" : null;
        WindowBtn.Tag = s.Mode == RecordingMode.Window ? "Active" : null;

        if (s.Mode == RecordingMode.FullScreen && _monitors.Count > 1)
        {
            MonitorIndexBadge.Visibility = Visibility.Visible;
            MonitorIndexText.Text = (s.SelectedMonitorIndex + 1).ToString();
            var curMon = _monitors[s.SelectedMonitorIndex];
            FullScreenBtn.ToolTip = Loc.T(
                $"全屏录制：{curMon.DisplayLabel}（再次点击切换显示器）",
                $"Full Screen: {curMon.DisplayLabel} (click again to switch display)");
        }
        else
        {
            MonitorIndexBadge.Visibility = Visibility.Collapsed;
            var curMon = _monitors[Math.Clamp(s.SelectedMonitorIndex, 0, _monitors.Count - 1)];
            FullScreenBtn.ToolTip = _monitors.Count > 1
                ? Loc.T($"全屏录制：{curMon.DisplayLabel}（选中后再次点击切换显示器）", $"Full Screen: {curMon.DisplayLabel} (click again to switch display)")
                : Loc.T($"全屏录制：{curMon.DisplayLabel}", $"Full Screen: {curMon.DisplayLabel}");
        }

        WindowLockedDot.Visibility = s.Mode == RecordingMode.Window && _selectedWindow != null
            ? Visibility.Visible : Visibility.Collapsed;
        WindowBtn.ToolTip = _selectedWindow != null
            ? Loc.T($"窗口录制：{_selectedWindow.Title}（点击重新选择）", $"Window Capture: {_selectedWindow.Title} (click to reselect)")
            : Loc.T("指定单个窗口录制", "Window Capture");

        // Audio visuals
        var green = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
        var muted = (System.Windows.Media.Brush)FindResource("TextMutedBrush");

        SystemAudioPath.Stroke = s.RecordSystemAudio ? green : muted;
        SystemMutedSlash.Visibility = s.RecordSystemAudio ? Visibility.Collapsed : Visibility.Visible;
        SystemAudioBtn.ToolTip = (s.Mode == RecordingMode.Window && s.CaptureTargetWindowAudioOnly && _selectedWindow != null)
            ? Loc.T($"窗口独立音频：仅录制「{_selectedWindow.ShortLabel}」声音（左键开关 · 右键设置）", $"Window Audio Only: \"{_selectedWindow.ShortLabel}\" (click to toggle · right-click for settings)")
            : Loc.T("系统声音（左键开关 · 右键调音/窗口独立音频/分音轨）", "System Audio (click to toggle · right-click for mixer)");

        MicPath.Stroke = s.RecordMicrophone ? green : muted;
        MicMutedSlash.Visibility = s.RecordMicrophone ? Visibility.Collapsed : Visibility.Visible;

        SeparateTrackDot.Visibility = s.SeparateAudioTracks && s.RecordSystemAudio && s.RecordMicrophone
            ? Visibility.Visible : Visibility.Collapsed;

        // Capture exclusion sync (only exclude while actively recording so idle screenshots work normally)
        ApplyCaptureExclusion(_coordinator.State != RecordingState.Idle);
    }

    private void ApplyRecordingState(RecordingState state)
    {
        bool idle = state == RecordingState.Idle;
        bool recording = state == RecordingState.Recording;
        bool paused = state == RecordingState.Paused;
        bool finalizing = state == RecordingState.Finalizing;

        ApplyCaptureExclusion(!idle);

        // Keep ModeGroup enabled so hovering the active FullScreen/Window button still previews the target during recording
        var activeMode = _settingsService.Settings.Mode;
        FullScreenBtn.Opacity = (idle || activeMode == RecordingMode.FullScreen) ? 1.0 : 0.38;
        RegionBtn.Opacity = (idle || activeMode == RecordingMode.Region) ? 1.0 : 0.38;
        WindowBtn.Opacity = (idle || activeMode == RecordingMode.Window) ? 1.0 : 0.38;
        FullScreenBtn.Cursor = idle ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        RegionBtn.Cursor = idle ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        WindowBtn.Cursor = idle ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        SettingsBtn.IsEnabled = idle;

        RecordBtn.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        ActiveRecordingPanel.Visibility = (recording || paused) ? Visibility.Visible : Visibility.Collapsed;
        FinalizingBadge.Visibility = finalizing ? Visibility.Visible : Visibility.Collapsed;

        PauseIcon.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        ResumeIcon.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        RecStatusDot.Fill = paused
            ? (System.Windows.Media.Brush)FindResource("AccentAmberBrush")
            : (System.Windows.Media.Brush)FindResource("RecordRedBrush");
        RecStatusDot.Opacity = 1.0;

        if (recording)
        {
            _uiTimer.Start();
            TimerText.Text = FormatElapsed(_coordinator.Elapsed);
            PeekTimerText.Text = FormatCompactElapsed(_coordinator.Elapsed);
        }
        else
        {
            _uiTimer.Stop();
            if (paused)
            {
                TimerText.Text = FormatElapsed(_coordinator.Elapsed);
                PeekTimerText.Text = FormatCompactElapsed(_coordinator.Elapsed);
            }
            else if (idle)
            {
                TimerText.Text = "00:00:00";
                PeekTimerText.Text = "00:00";
            }
        }

        if (_regionOverlay != null && _regionOverlay.IsVisible)
        {
            _regionOverlay.SetRecordingVisualState(recording, paused);
        }

        UpdatePeekIndicatorVisual();

        var s = _settingsService.Settings;
        _trayService.UpdateState(state, Win32.FormatHotkey(s.StartStopModifiers, s.StartStopKey));
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        var elapsed = _coordinator.Elapsed;
        TimerText.Text = FormatElapsed(elapsed);
        PeekTimerText.Text = FormatCompactElapsed(elapsed);
        _blinkPhase = !_blinkPhase;
        RecStatusDot.Opacity = _blinkPhase ? 1.0 : 0.32;
        if (_isRetracted && _coordinator.State == RecordingState.Recording)
        {
            PeekStopSquare.Opacity = _blinkPhase ? 1.0 : 0.45;
        }
    }

    private static string FormatElapsed(TimeSpan t) =>
        $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";

    private static string FormatCompactElapsed(TimeSpan t) =>
        t.TotalHours >= 1.0
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}";

    private void OnRecordingCompleted(string savedPath)
    {
        var fileName = Path.GetFileName(savedPath);
        if (IsVisible)
        {
            ShowToast(
                Loc.T($"已保存 {fileName}", $"Saved {fileName}"),
                isError: false,
                filePath: savedPath,
                durationSec: 4.5);
        }
        else
        {
            _trayService.ShowBalloon(
                Loc.T("MiniCam 录制完成", "MiniCam Recording Saved"),
                Loc.T($"已保存：{fileName}", $"Saved: {fileName}"));
        }
    }

    private void OpenMediaEditorForFile(string filePath)
    {
        if (_coordinator.State != RecordingState.Idle || !File.Exists(filePath))
            return;

        if (!EnsureFfmpegInstalledInteractive())
            return;

        var caps = _coordinator.FfmpegCapabilities;
        if (!caps.IsInstalled)
        {
            ShowToast(Loc.T("未找到 FFmpeg，无法编辑媒体文件。", "FFmpeg not found; cannot edit media."), isError: true);
            return;
        }

        _autoHideTimer.Stop();
        _isModalDialogOpen = true;
        _hotkeyService.IsSuspended = true;
        MediaEditorSaveSummary? summary = null;
        try
        {
            var dlg = new MediaEditorWindow(caps, filePath, _settingsService);
            if (IsVisible && !_isRetracted) dlg.Owner = this;
            dlg.ShowDialog();
            summary = dlg.SaveSummary;
        }
        finally
        {
            _isModalDialogOpen = false;
            _hotkeyService.IsSuspended = false;
            ReassertTopmostIfNeeded();
            ScheduleAutoRetractIfDocked();
        }

        if (summary != null)
        {
            NotifyMediaEditorSaved(summary);
        }
    }

    private void NotifyMediaEditorSaved(MediaEditorSaveSummary summary)
    {
        if (summary.SavedPaths.Count == 0 || string.IsNullOrEmpty(summary.PrimaryPath))
            return;

        string primaryPath = summary.PrimaryPath;
        string fileName = Path.GetFileName(primaryPath);
        string msg = summary.SavedPaths.Count == 1
            ? Loc.T($"已保存 {fileName} ({summary.PrimaryDetail})", $"Saved {fileName} ({summary.PrimaryDetail})")
            : Loc.T($"已保存 {summary.SavedPaths.Count} 个导出文件 ({fileName})", $"Saved {summary.SavedPaths.Count} exported files ({fileName})");

        if (IsVisible)
        {
            ShowToast(msg, isError: false, filePath: primaryPath, durationSec: 5.5);
        }
        else
        {
            _trayService.ShowBalloon(
                Loc.T("MiniCam 导出完成", "MiniCam Export Saved"),
                msg);
        }
    }

    private void ShowToast(string message, bool isError = false, string? filePath = null, double? durationSec = null)
    {
        if (_isRetracted)
        {
            ExpandFromDock(animate: true);
        }
        _autoHideTimer.Stop();
        _toastFilePath = filePath;
        ToastText.Text = message;

        bool hasFile = !isError && !string.IsNullOrEmpty(filePath);
        bool badgeApplied = hasFile && FormatBadgeHelper.TryApplyFromFilePath(ToastFormatBadge, ToastFormatBadgeText, filePath!);
        if (badgeApplied)
        {
            ToastDot.Visibility = Visibility.Collapsed;
            ToastFormatBadge.Visibility = Visibility.Visible;
        }
        else
        {
            ToastFormatBadge.Visibility = Visibility.Collapsed;
            ToastDot.Visibility = Visibility.Visible;
            ToastDot.Fill = isError
                ? (System.Windows.Media.Brush)FindResource("RecordRedBrush")
                : (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
        }

        ToastActionText.Text = Loc.T("点击打开", "Open");
        ToastActionText.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;

        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(durationSec ?? (isError ? 4.5 : 3.5));
        _toastTimer.Start();
    }

    private void Toast_Click(object sender, MouseButtonEventArgs e)
    {
        if (!string.IsNullOrEmpty(_toastFilePath) && File.Exists(_toastFilePath))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_toastFilePath}\"") { UseShellExecute = true }); } catch { }
        }
        ToastBanner.Visibility = Visibility.Collapsed;
        _toastTimer.Stop();
        ScheduleAutoRetractIfDocked();
    }

    // ==================== Dragging & Smart Edge Auto-Dock ====================

    private void Pill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
        {
            HideTargetPreview();
            ClosePopovers();
            _autoHideTimer.Stop();
            _isDragging = true;
            try { DragMove(); } catch { }
            _isDragging = false;

            EvaluateEdgeSnapAfterDrag();
            _settingsService.Settings.ToolbarLeft = Left;
            _settingsService.Settings.ToolbarTop = Top;
            _settingsService.Settings.ToolbarDockEdge = _dockEdge;
            _settingsService.Settings.ToolbarDockMonitorIndex = _dockMonitorIndex;
            _settingsService.Save();
        }
    }

    private void EvaluateEdgeSnapAfterDrag()
    {
        RefreshMonitors();
        var tl = PillBorder.PointToScreen(new System.Windows.Point(0, 0));
        var br = PillBorder.PointToScreen(new System.Windows.Point(PillBorder.ActualWidth, PillBorder.ActualHeight));

        int pillLeft = (int)Math.Round(tl.X);
        int pillTop = (int)Math.Round(tl.Y);
        int pillRight = (int)Math.Round(br.X);
        int pillBottom = (int)Math.Round(br.Y);
        int centerX = (pillLeft + pillRight) / 2;
        int centerY = (pillTop + pillBottom) / 2;

        var mon = _monitorService.FindMonitorForPoint(centerX, centerY, _monitors);
        int snapPx = (int)Math.Round(22 * mon.DpiScale);

        // Only allow Left/Right dock on outer desktop edges (never on the shared seam between dual monitors)
        bool hasNeighborLeft = _monitors.Any(m => m.Index != mon.Index && Math.Abs(m.PhysicalRight - mon.PhysicalLeft) <= 24);
        bool hasNeighborRight = _monitors.Any(m => m.Index != mon.Index && Math.Abs(m.PhysicalLeft - mon.PhysicalRight) <= 24);

        DockEdge prevEdge = _dockEdge;
        DockEdge detected = DockEdge.None;

        if (pillTop - mon.PhysicalTop <= snapPx)
            detected = DockEdge.Top;
        else if (!hasNeighborLeft && pillLeft - mon.PhysicalLeft <= snapPx)
            detected = DockEdge.Left;
        else if (!hasNeighborRight && mon.PhysicalRight - pillRight <= snapPx)
            detected = DockEdge.Right;

        _dockEdge = detected;
        _dockMonitorIndex = mon.Index;
        _dockAnchorCenterX = centerX;
        _dockAnchorCenterY = centerY;

        if (_dockEdge != DockEdge.None)
        {
            ApplyExpandedDockPosition(animate: false);
            if (prevEdge == DockEdge.None)
            {
                string edgeName = _dockEdge switch
                {
                    DockEdge.Top => Loc.T("顶部", "top"),
                    DockEdge.Left => Loc.T("左侧", "left"),
                    DockEdge.Right => Loc.T("右侧", "right"),
                    _ => ""
                };
                ShowToast(Loc.T($"已吸附到{edgeName}边缘 · 移开鼠标自动收起", $"Docked to {edgeName} edge · Auto-hides on leave"));
            }
        }
        else
        {
            MainPillPanel.Margin = new Thickness(10);
        }
    }

    private void Toolbar_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _autoHideTimer.Stop();
        if (_isRetractingAnim)
        {
            CancelRetractAnimation();
        }
    }

    private void Toolbar_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        HideTargetPreview();
        ScheduleAutoRetractIfDocked();
    }

    private void PeekRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = ToggleStartStopAsync();
    }

    private void PeekExpandZone_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _autoHideTimer.Stop();
        if (_isRetracted)
        {
            ExpandFromDock(animate: true);
        }
    }

    private void PeekExpandZone_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _autoHideTimer.Stop();
        if (_isRetracted)
        {
            ExpandFromDock(animate: true);
        }
    }

    private void ScheduleAutoRetractIfDocked(int delayMs = 480)
    {
        if (_dockEdge == DockEdge.None || _isRetracted || _isRetractingAnim || _isDragging) return;
        if (_audioPopover != null || _settingsPopover != null || _historyPopover != null) return;
        if (ToastBanner.Visibility == Visibility.Visible) return;

        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _autoHideTimer.Stop();
        _autoHideTimer.Start();
    }

    private void CancelRetractAnimation()
    {
        _retractAnimVersion++;
        _isRetractingAnim = false;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(120);
        PillSlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, dur) { EasingFunction = ease });
        PillSlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, dur) { EasingFunction = ease });
        MainPillPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, dur));
    }

    private void TryRetractToDockEdge()
    {
        if (_dockEdge == DockEdge.None || _isRetracted || _isRetractingAnim || _isDragging || !IsVisible) return;
        if (IsMouseOver) return;
        if (_audioPopover != null || _settingsPopover != null || _historyPopover != null) return;
        if (ToastBanner.Visibility == Visibility.Visible) return;

        // Smooth slide-in animation toward the docked edge before switching to the compact peek button
        _isRetractingAnim = true;
        int animVersion = ++_retractAnimVersion;
        var dur = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

        DoubleAnimation slideAnim = _dockEdge switch
        {
            DockEdge.Top => new DoubleAnimation(0, -24, dur) { EasingFunction = ease },
            DockEdge.Left => new DoubleAnimation(0, -28, dur) { EasingFunction = ease },
            _ => new DoubleAnimation(0, 28, dur) { EasingFunction = ease }
        };

        var fadeAnim = new DoubleAnimation(1.0, 0.2, dur) { EasingFunction = ease };
        slideAnim.Completed += (_, _) =>
        {
            if (animVersion != _retractAnimVersion) return;
            _isRetractingAnim = false;

            // Reset transform & opacity cleanly
            PillSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            PillSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            MainPillPanel.BeginAnimation(OpacityProperty, null);
            PillSlideTransform.X = 0;
            PillSlideTransform.Y = 0;
            MainPillPanel.Opacity = 1.0;

            if (_dockEdge == DockEdge.None || IsMouseOver || _isDragging ||
                _audioPopover != null || _settingsPopover != null || _historyPopover != null ||
                ToastBanner.Visibility == Visibility.Visible)
            {
                return;
            }

            CompleteRetractToPeekTab();
        };

        MainPillPanel.BeginAnimation(OpacityProperty, fadeAnim);
        if (_dockEdge == DockEdge.Top)
            PillSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        else
            PillSlideTransform.BeginAnimation(TranslateTransform.XProperty, slideAnim);
    }

    private void CompleteRetractToPeekTab()
    {
        RefreshMonitors();
        var mon = _monitors[Math.Clamp(_dockMonitorIndex, 0, _monitors.Count - 1)];

        // Record current pill center before collapsing so the peek tab stays right where the user parked it
        if (PillBorder.ActualWidth > 0 && PillBorder.ActualHeight > 0)
        {
            var tl = PillBorder.PointToScreen(new System.Windows.Point(0, 0));
            var br = PillBorder.PointToScreen(new System.Windows.Point(PillBorder.ActualWidth, PillBorder.ActualHeight));
            _dockAnchorCenterX = (int)Math.Round((tl.X + br.X) / 2.0);
            _dockAnchorCenterY = (int)Math.Round((tl.Y + br.Y) / 2.0);
        }

        _isRetracted = true;
        MainPillPanel.Visibility = Visibility.Collapsed;

        switch (_dockEdge)
        {
            case DockEdge.Top:
                PeekStack.Orientation = System.Windows.Controls.Orientation.Horizontal;
                PeekTab.Padding = new Thickness(5, 2, 4, 3);
                PeekTab.CornerRadius = new CornerRadius(0, 0, 10, 10);
                PeekTab.BorderThickness = new Thickness(1, 0, 1, 1);
                PeekDivider.Width = 1;
                PeekDivider.Height = 12;
                PeekDivider.Margin = new Thickness(3, 0, 2, 0);
                PeekTimerText.FontSize = 11.5;
                PeekTimerText.Margin = new Thickness(2, 0, 3, 0);
                PeekChevron.Data = Geometry.Parse("M0,0 L4,4 L8,0");
                break;
            case DockEdge.Left:
                PeekStack.Orientation = System.Windows.Controls.Orientation.Vertical;
                PeekTab.Padding = new Thickness(3, 5, 4, 4);
                PeekTab.CornerRadius = new CornerRadius(0, 10, 10, 0);
                PeekTab.BorderThickness = new Thickness(0, 1, 1, 1);
                PeekDivider.Width = 14;
                PeekDivider.Height = 1;
                PeekDivider.Margin = new Thickness(0, 3, 0, 2);
                PeekTimerText.FontSize = 10;
                PeekTimerText.Margin = new Thickness(0, 2, 0, 1);
                PeekChevron.Data = Geometry.Parse("M0,0 L4,4 L0,8");
                break;
            case DockEdge.Right:
                PeekStack.Orientation = System.Windows.Controls.Orientation.Vertical;
                PeekTab.Padding = new Thickness(4, 5, 3, 4);
                PeekTab.CornerRadius = new CornerRadius(10, 0, 0, 10);
                PeekTab.BorderThickness = new Thickness(1, 1, 0, 1);
                PeekDivider.Width = 14;
                PeekDivider.Height = 1;
                PeekDivider.Margin = new Thickness(0, 3, 0, 2);
                PeekTimerText.FontSize = 10;
                PeekTimerText.Margin = new Thickness(0, 2, 0, 1);
                PeekChevron.Data = Geometry.Parse("M4,0 L0,4 L4,8");
                break;
        }

        UpdatePeekIndicatorVisual();
        PeekTab.Visibility = Visibility.Visible;
        RepositionPeekTabFlush();

        PeekTab.BeginAnimation(OpacityProperty, new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(120)));

        if (_pulsePeekOnNextRetract)
        {
            _pulsePeekOnNextRetract = false;
            PulseBorderHighlight(PeekTab, System.Windows.Media.Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF), cycles: 3);
        }
    }

    private void RepositionPeekTabFlush()
    {
        if (!_isRetracted || _dockEdge == DockEdge.None) return;

        RefreshMonitors();
        var mon = _monitors[Math.Clamp(_dockMonitorIndex, 0, _monitors.Count - 1)];
        PeekTab.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        UpdateLayout();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            int tabW = Math.Max(24, (int)Math.Round(PeekTab.DesiredSize.Width * mon.DpiScale));
            int tabH = Math.Max(24, (int)Math.Round(PeekTab.DesiredSize.Height * mon.DpiScale));

            int physX, physY;
            if (_dockEdge == DockEdge.Top)
            {
                physX = Math.Clamp(_dockAnchorCenterX - tabW / 2, mon.PhysicalLeft + 8, mon.PhysicalRight - tabW - 8);
                physY = mon.PhysicalTop;
            }
            else if (_dockEdge == DockEdge.Left)
            {
                physX = mon.PhysicalLeft;
                physY = Math.Clamp(_dockAnchorCenterY - tabH / 2, mon.PhysicalTop + 16, mon.PhysicalBottom - tabH - 16);
            }
            else
            {
                physX = mon.PhysicalRight - tabW;
                physY = Math.Clamp(_dockAnchorCenterY - tabH / 2, mon.PhysicalTop + 16, mon.PhysicalBottom - tabH - 16);
            }

            Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, physX, physY, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }

    private void ExpandFromDock(bool animate)
    {
        if (!_isRetracted) return;
        _retractAnimVersion++;
        _isRetractingAnim = false;
        _isRetracted = false;
        PeekTab.Visibility = Visibility.Collapsed;
        MainPillPanel.Opacity = 1.0;
        MainPillPanel.Visibility = Visibility.Visible;
        ApplyExpandedDockPosition(animate);
    }

    private void ApplyExpandedDockPosition(bool animate)
    {
        if (_dockEdge == DockEdge.None)
        {
            MainPillPanel.Margin = new Thickness(10);
            return;
        }

        MainPillPanel.Margin = _dockEdge switch
        {
            DockEdge.Top => new Thickness(10, 2, 10, 10),
            DockEdge.Left => new Thickness(2, 10, 10, 10),
            DockEdge.Right => new Thickness(10, 10, 2, 10),
            _ => new Thickness(10)
        };

        MainPillPanel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        UpdateLayout();
        RefreshMonitors();
        var mon = _monitors[Math.Clamp(_dockMonitorIndex, 0, _monitors.Count - 1)];
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            int winW = Math.Max(100, (int)Math.Round(MainPillPanel.DesiredSize.Width * mon.DpiScale));
            int winH = Math.Max(46, (int)Math.Round(MainPillPanel.DesiredSize.Height * mon.DpiScale));

            int physX, physY;
            if (_dockEdge == DockEdge.Top)
            {
                physX = Math.Clamp(_dockAnchorCenterX - winW / 2, mon.PhysicalLeft, mon.PhysicalRight - winW);
                physY = mon.PhysicalTop;
            }
            else if (_dockEdge == DockEdge.Left)
            {
                physX = mon.PhysicalLeft;
                physY = Math.Clamp(_dockAnchorCenterY - winH / 2, mon.PhysicalTop, mon.PhysicalBottom - winH);
            }
            else
            {
                physX = mon.PhysicalRight - winW;
                physY = Math.Clamp(_dockAnchorCenterY - winH / 2, mon.PhysicalTop, mon.PhysicalBottom - winH);
            }

            Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, physX, physY, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }

        if (animate)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(160);
            PillSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            PillSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            MainPillPanel.BeginAnimation(OpacityProperty, null);
            PillSlideTransform.X = 0;
            PillSlideTransform.Y = 0;
            MainPillPanel.Opacity = 1.0;

            MainPillPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1.0, dur) { EasingFunction = ease });
            if (_dockEdge == DockEdge.Top)
                PillSlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-20, 0, dur) { EasingFunction = ease });
            else if (_dockEdge == DockEdge.Left)
                PillSlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-24, 0, dur) { EasingFunction = ease });
            else if (_dockEdge == DockEdge.Right)
                PillSlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(24, 0, dur) { EasingFunction = ease });
        }
    }

    private void UpdatePeekIndicatorVisual()
    {
        var state = _coordinator.State;
        bool isActive = state is RecordingState.Recording or RecordingState.Paused;
        bool isFinalizing = state == RecordingState.Finalizing;

        PeekRecordBtn.IsEnabled = !isFinalizing;
        PeekRecDot.Visibility = isActive ? Visibility.Collapsed : Visibility.Visible;
        PeekStopSquare.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        PeekTimerText.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        PeekStopSquare.Opacity = 1.0;

        if (state == RecordingState.Paused)
        {
            PeekStopSquare.Fill = (System.Windows.Media.Brush)FindResource("AccentAmberBrush");
            PeekTimerText.Foreground = (System.Windows.Media.Brush)FindResource("AccentAmberBrush");
            PeekRecordBtn.ToolTip = Loc.T("点击停止并保存（当前已暂停）", "Click to stop & save (Paused)");
        }
        else if (state == RecordingState.Recording)
        {
            PeekStopSquare.Fill = (System.Windows.Media.Brush)FindResource("RecordRedBrush");
            PeekTimerText.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
            PeekRecordBtn.ToolTip = Loc.T("点击停止并保存录制", "Click to stop & save");
        }
        else if (isFinalizing)
        {
            PeekRecDot.Fill = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
            PeekRecordBtn.ToolTip = Loc.T("正在保存…", "Saving…");
        }
        else
        {
            PeekRecDot.Fill = (System.Windows.Media.Brush)FindResource("RecordRedBrush");
            PeekRecordBtn.ToolTip = Loc.T("直接开始录制（无需展开工具条）", "Start recording directly");
        }

        if (_isRetracted && PeekTab.Visibility == Visibility.Visible)
        {
            RepositionPeekTabFlush();
        }
    }

    // ==================== Mode Buttons ====================

    private void FullScreenMode_Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator.State != RecordingState.Idle) return;
        RefreshMonitors();

        var s = _settingsService.Settings;
        bool wasAlreadyFullScreen = s.Mode == RecordingMode.FullScreen;
        s.Mode = RecordingMode.FullScreen;
        HideRegionOverlay();

        if (wasAlreadyFullScreen && _monitors.Count > 1)
        {
            s.SelectedMonitorIndex = (s.SelectedMonitorIndex + 1) % _monitors.Count;
        }

        _settingsService.Save();
        SyncAllVisuals();

        var activeMon = _monitors[s.SelectedMonitorIndex];
        if (FullScreenBtn.IsMouseOver)
        {
            ShowFullScreenHoverPreview();
        }
        else
        {
            new MonitorFlashOverlay(activeMon).Show();
        }
    }

    private void FullScreenBtn_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_settingsService.Settings.Mode != RecordingMode.FullScreen) return;
        ShowFullScreenHoverPreview();
    }

    private void WindowBtn_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_settingsService.Settings.Mode != RecordingMode.Window || _selectedWindow == null) return;
        ShowWindowHoverPreview();
    }

    private void ModeBtn_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        HideTargetPreview();
    }

    private void ShowFullScreenHoverPreview()
    {
        RefreshMonitors();
        var s = _settingsService.Settings;
        var mon = _monitors[Math.Clamp(s.SelectedMonitorIndex, 0, _monitors.Count - 1)];

        string prefix = _coordinator.State switch
        {
            RecordingState.Recording => Loc.T("正在录制全屏", "Recording Full Screen"),
            RecordingState.Paused => Loc.T("已暂停录制", "Paused"),
            _ => Loc.T("当前全屏目标", "Full Screen Target")
        };

        _targetPreviewOverlay ??= new TargetPreviewOverlay();
        _targetPreviewOverlay.ShowTarget(
            mon.PhysicalLeft,
            mon.PhysicalTop,
            mon.PhysicalWidth,
            mon.PhysicalHeight,
            $"{prefix} · {mon.DisplayLabel}",
            _coordinator.State,
            centerBadge: true);

        // Keep toolbar above the preview overlay so hover never flickers
        Win32.BringToTopmostNoActivate(new WindowInteropHelper(this).Handle);
    }

    private void ShowWindowHoverPreview()
    {
        if (_selectedWindow == null || !Win32.IsWindow(_selectedWindow.Hwnd) || Win32.IsIconic(_selectedWindow.Hwnd))
            return;

        if (!WindowEnumerationService.TryGetVisibleRect(_selectedWindow.Hwnd, out var rect))
            return;

        string prefix = _coordinator.State switch
        {
            RecordingState.Recording => Loc.T("正在录制窗口", "Recording Window"),
            RecordingState.Paused => Loc.T("已暂停录制", "Paused"),
            _ => Loc.T("当前窗口目标", "Window Target")
        };

        _targetPreviewOverlay ??= new TargetPreviewOverlay();
        _targetPreviewOverlay.ShowTarget(
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            $"{prefix} · {_selectedWindow.Title} ({rect.Width}×{rect.Height})",
            _coordinator.State,
            centerBadge: false);

        Win32.BringToTopmostNoActivate(new WindowInteropHelper(this).Handle);
    }

    private void HideTargetPreview()
    {
        _targetPreviewOverlay?.HidePreview();
    }

    private void RegionMode_Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator.State != RecordingState.Idle) return;
        HideTargetPreview();
        var s = _settingsService.Settings;

        if (s.Mode == RecordingMode.Region && _regionOverlay != null && _regionOverlay.IsVisible)
        {
            _regionOverlay.Hide();
            return;
        }

        s.Mode = RecordingMode.Region;
        _settingsService.Save();
        EnsureRegionOverlayVisible();
        SyncAllVisuals();
    }

    private void WindowMode_Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator.State != RecordingState.Idle) return;
        HideTargetPreview();
        ClosePopovers();
        HideRegionOverlay();

        var picker = new WindowPickerOverlay(_windowService);
        _isModalDialogOpen = true;
        bool? picked;
        try { picked = picker.ShowDialog(); }
        finally { _isModalDialogOpen = false; }
        ReassertTopmostIfNeeded();
        if (picked == true && picker.SelectedWindow != null)
        {
            _selectedWindow = picker.SelectedWindow;
            _settingsService.Settings.Mode = RecordingMode.Window;
            _settingsService.Save();
            SyncAllVisuals();
            ShowToast(Loc.T($"已锁定窗口：{_selectedWindow.ShortLabel}", $"Window locked: {_selectedWindow.ShortLabel}"));
        }
    }

    private void EnsureRegionOverlayVisible()
    {
        var s = _settingsService.Settings;
        if (_regionOverlay == null)
        {
            _regionOverlay = new RegionOverlayWindow();
            _regionOverlay.SetExcludeFromCapture(s.ExcludeToolbarFromCapture && _coordinator.State != RecordingState.Idle);
            _regionOverlay.SetUserLocked(s.RegionFrameLocked);
            _regionOverlay.LockStateChanged += locked =>
            {
                s.RegionFrameLocked = locked;
                _settingsService.Save();
            };
            _regionOverlay.RegionChanged += rect =>
            {
                s.RegionX = rect.PhysicalLeft;
                s.RegionY = rect.PhysicalTop;
                s.RegionWidth = rect.PhysicalWidth;
                s.RegionHeight = rect.PhysicalHeight;
                _settingsService.Save();
            };
            _regionOverlay.FrameClosedByUser += () =>
            {
                // Keep Region mode selected or allow easy re-open by clicking Region icon
            };
            _regionOverlay.ReselectRequested += OnRegionReselectRequested;
            _regionOverlay.Show();

            // Ensure restored region fits cleanly on a monitor (prevents overflowing 1080p screens)
            var mon = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors[0];
            int w = Math.Clamp(s.RegionWidth, 320, Math.Max(320, mon.PhysicalWidth - 80));
            int h = Math.Clamp(s.RegionHeight, 240, Math.Max(240, mon.PhysicalHeight - 100));
            int x = s.RegionX;
            int y = s.RegionY;

            bool fitsAny = _monitors.Any(m =>
                x >= m.PhysicalLeft && y >= m.PhysicalTop &&
                x + w <= m.PhysicalRight && y + h <= m.PhysicalBottom);
            if (!fitsAny)
            {
                x = mon.PhysicalLeft + (mon.PhysicalWidth - w) / 2;
                y = mon.PhysicalTop + (mon.PhysicalHeight - h) / 2;
            }
            _regionOverlay.SetPhysicalCaptureRect(x, y, w, h);
        }
        _regionOverlay?.Show();
        Win32.BringToTopmostNoActivate(new WindowInteropHelper(this).Handle);
    }

    private void HideRegionOverlay()
    {
        if (_regionOverlay != null && _regionOverlay.IsVisible)
        {
            _regionOverlay.Hide();
        }
    }

    private void OnRegionReselectRequested()
    {
        if (_coordinator.State != RecordingState.Idle || _regionOverlay == null) return;
        HideTargetPreview();
        ClosePopovers();
        _regionOverlay.Hide();

        // Temporarily exclude toolbar from capture, wait 1 DWM frame so hidden region frame is gone,
        // then capture ONE clean full-desktop snapshot for silky 144fps GPU selection!
        var toolbarHwnd = new WindowInteropHelper(this).Handle;
        Win32.SetExcludeFromCapture(toolbarHwnd, true);
        try { Win32.DwmFlush(); Win32.DwmFlush(); } catch { }
        var snapshot = DesktopSnapshot.CaptureVirtualDesktop();

        var selector = new RegionFreeSelectOverlay(snapshot);
        _isModalDialogOpen = true;
        bool? picked;
        try
        {
            picked = selector.ShowDialog();
        }
        finally
        {
            _isModalDialogOpen = false;
            ApplyCaptureExclusion(_coordinator.State != RecordingState.Idle);
        }

        if (picked == true && selector.SelectedRegion is { } r)
        {
            var s = _settingsService.Settings;
            s.RegionX = r.PhysicalLeft;
            s.RegionY = r.PhysicalTop;
            s.RegionWidth = r.PhysicalWidth;
            s.RegionHeight = r.PhysicalHeight;
            _settingsService.Save();

            _regionOverlay.Show();
            _regionOverlay.SetPhysicalCaptureRect(r.PhysicalLeft, r.PhysicalTop, r.PhysicalWidth, r.PhysicalHeight);
        }
        else
        {
            _regionOverlay.Show();
        }

        Win32.BringToTopmostNoActivate(toolbarHwnd);
    }

    // ==================== Audio Controls ====================

    private void SystemAudio_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Settings;
        s.RecordSystemAudio = !s.RecordSystemAudio;
        _audioService.UpdateRuntimeAudioState(s.RecordSystemAudio, s.SystemAudioVolume, s.RecordMicrophone, s.MicrophoneVolume);
        _settingsService.Save();
        SyncAllVisuals();
    }

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Settings;
        s.RecordMicrophone = !s.RecordMicrophone;
        _audioService.UpdateRuntimeAudioState(s.RecordSystemAudio, s.SystemAudioVolume, s.RecordMicrophone, s.MicrophoneVolume);
        _settingsService.Save();
        SyncAllVisuals();
    }

    private void AudioMixer_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenAudioPopover();
    }

    private void AudioPopover_Click(object sender, RoutedEventArgs e)
    {
        OpenAudioPopover();
    }

    private void OpenAudioPopover()
    {
        if (_audioPopover != null)
        {
            _audioPopover.SafeClose();
            return;
        }
        if ((DateTime.UtcNow - _lastAudioPopoverClosed).TotalMilliseconds < 180)
            return;

        ClosePopovers();
        bool isActive = _coordinator.State is RecordingState.Recording or RecordingState.Paused;
        _audioPopover = new AudioPopoverWindow(_settingsService, _audioService, isActive, SyncAllVisuals);
        _audioPopover.Closed += (_, _) =>
        {
            _audioPopover = null;
            _lastAudioPopoverClosed = DateTime.UtcNow;
            ReassertTopmostIfNeeded();
            ScheduleAutoRetractIfDocked();
        };
        PositionAndShowPopover(_audioPopover, AudioPopoverBtn);
    }

    // ==================== Recording Actions ====================

    private void Record_Click(object sender, RoutedEventArgs e) => _ = ToggleStartStopAsync();
    private void Stop_Click(object sender, RoutedEventArgs e) => _ = ToggleStartStopAsync();
    private void PauseResume_Click(object sender, RoutedEventArgs e) => _ = TogglePauseResumeAsync();

    private async Task ToggleStartStopAsync()
    {
        if (_isModalDialogOpen) return;
        ClosePopovers();

        if (_coordinator.State == RecordingState.Idle)
        {
            if (!EnsureFfmpegInstalledInteractive())
                return;

            RefreshMonitors();
            var s = _settingsService.Settings;
            MonitorInfo monitor = _monitors[Math.Clamp(s.SelectedMonitorIndex, 0, _monitors.Count - 1)];

            RegionCaptureRect? region = null;
            if (s.Mode == RecordingMode.Region)
            {
                EnsureRegionOverlayVisible();
                region = _regionOverlay!.GetPhysicalCaptureRect();
                s.RegionX = region.PhysicalLeft;
                s.RegionY = region.PhysicalTop;
                s.RegionWidth = region.PhysicalWidth;
                s.RegionHeight = region.PhysicalHeight;
                _settingsService.Save();
            }
            else if (s.Mode == RecordingMode.Window)
            {
                if (_selectedWindow == null || !Win32.IsWindow(_selectedWindow.Hwnd))
                {
                    WindowMode_Click(this, new RoutedEventArgs());
                    if (_selectedWindow == null) return;
                }
            }

            // Enable capture exclusion BEFORE FFmpeg grabs the very first frame
            ApplyCaptureExclusion(activeRecording: true);
            await _coordinator.StartAsync(monitor, region, _selectedWindow);
            if (_coordinator.State == RecordingState.Idle)
            {
                ApplyCaptureExclusion(activeRecording: false);
            }
        }
        else if (_coordinator.State is RecordingState.Recording or RecordingState.Paused)
        {
            await _coordinator.StopAsync();
        }
    }

    private async Task TogglePauseResumeAsync()
    {
        if (_coordinator.State == RecordingState.Recording)
            await _coordinator.PauseAsync();
        else if (_coordinator.State == RecordingState.Paused)
            await _coordinator.ResumeAsync();
    }

    // ==================== Popovers & Utilities ====================

    private void History_Click(object sender, RoutedEventArgs e)
    {
        if (_historyPopover != null)
        {
            _historyPopover.SafeClose();
            return;
        }
        if ((DateTime.UtcNow - _lastHistoryPopoverClosed).TotalMilliseconds < 180)
            return;

        ClosePopovers();
        bool isActive = _coordinator.State is RecordingState.Recording or RecordingState.Paused;
        _historyPopover = new HistoryPopoverWindow(_settingsService, isActive, OpenMediaEditorForFile);
        _historyPopover.Closed += (_, _) =>
        {
            _historyPopover = null;
            _lastHistoryPopoverClosed = DateTime.UtcNow;
            ReassertTopmostIfNeeded();
            ScheduleAutoRetractIfDocked();
        };
        PositionAndShowPopover(_historyPopover, HistoryBtn);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsPopover != null)
        {
            _settingsPopover.SafeClose();
            return;
        }
        if ((DateTime.UtcNow - _lastSettingsPopoverClosed).TotalMilliseconds < 180)
            return;

        ClosePopovers();
        _settingsPopover = new SettingsPopoverWindow(_settingsService, _coordinator.FfmpegCapabilities, _hotkeyService, () =>
        {
            RebindHotkeys();
            SyncAllVisuals();
        });
        _settingsPopover.Closed += (_, _) =>
        {
            _settingsPopover = null;
            _lastSettingsPopoverClosed = DateTime.UtcNow;
            ReassertTopmostIfNeeded();
            ScheduleAutoRetractIfDocked();
        };
        PositionAndShowPopover(_settingsPopover, SettingsBtn);
    }

    private void PositionAndShowPopover(Window popover, FrameworkElement anchor)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var container = (_isRetracted && PeekTab.Visibility == Visibility.Visible) ? (FrameworkElement)PeekTab : PillBorder;
        var containerTl = container.PointToScreen(new System.Windows.Point(0, 0));
        var anchorCenter = anchor.PointToScreen(new System.Windows.Point(anchor.ActualWidth / 2, anchor.ActualHeight / 2));

        // Position invisibly on the target monitor BEFORE Show() so it never flashes 1 frame at CW_USEDEFAULT
        popover.WindowStartupLocation = WindowStartupLocation.Manual;
        popover.Opacity = 0;
        popover.Left = anchorCenter.X / sx;
        popover.Top = containerTl.Y / sy;
        if (IsVisible) popover.Owner = this;
        popover.Show();
        popover.UpdateLayout();

        var mon = _monitorService.FindMonitorForPoint((int)anchorCenter.X, (int)anchorCenter.Y, _monitors);
        double monLeft = mon.PhysicalLeft / sx;
        double monRight = mon.PhysicalRight / sx;
        double monTop = mon.PhysicalTop / sy;
        double monBottom = mon.PhysicalBottom / sy;

        double targetLeft;
        double targetTop;

        if (_isRetracted && _dockEdge == DockEdge.Left)
        {
            targetLeft = (containerTl.X / sx) + container.ActualWidth + 6;
            targetTop = Math.Clamp((anchorCenter.Y / sy) - popover.ActualHeight / 2.0, monTop + 6, monBottom - popover.ActualHeight - 6);
        }
        else if (_isRetracted && _dockEdge == DockEdge.Right)
        {
            targetLeft = (containerTl.X / sx) - popover.ActualWidth - 6;
            targetTop = Math.Clamp((anchorCenter.Y / sy) - popover.ActualHeight / 2.0, monTop + 6, monBottom - popover.ActualHeight - 6);
        }
        else
        {
            targetLeft = anchorCenter.X / sx - popover.ActualWidth / 2.0;
            targetLeft = Math.Clamp(targetLeft, monLeft + 6, monRight - popover.ActualWidth - 6);

            double belowTop = (containerTl.Y / sy) + container.ActualHeight + 6;
            double aboveTop = (containerTl.Y / sy) - popover.ActualHeight - 6;
            targetTop = belowTop + popover.ActualHeight <= monBottom - 10 ? belowTop : Math.Max(monTop + 6, aboveTop);
        }

        popover.Left = targetLeft;
        popover.Top = targetTop;
        popover.Opacity = 1;
        popover.Activate();
    }

    private void ClosePopovers()
    {
        _audioPopover?.SafeClose();
        _settingsPopover?.SafeClose();
        _historyPopover?.SafeClose();
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        HideTargetPreview();
        ClosePopovers();
        Hide();
        string hk = Win32.FormatHotkey(_settingsService.Settings.StartStopModifiers, _settingsService.Settings.StartStopKey);
        _trayService.ShowBalloon(
            Loc.T("MiniCam 已最小化到托盘", "MiniCam minimized to tray"),
            Loc.T($"按 {hk} 可随时录屏，点击托盘图标唤回悬浮条。", $"Press {hk} anytime to record, or click the tray icon to restore."));
    }

    private void RestoreFromTray()
    {
        Show();
        if (_isRetracted) ExpandFromDock(animate: true);
        Activate();
    }

    private void OpenOutputFolder()
    {
        var dir = _settingsService.Settings.OutputDirectory;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => _ = ExitApplicationAsync();

    private async Task ExitApplicationAsync()
    {
        if (_isExiting) return;
        _isExiting = true;
        ClosePopovers();
        if (_coordinator.State is RecordingState.Recording or RecordingState.Paused)
        {
            await _coordinator.StopAsync();
        }
        try { _regionOverlay?.Close(); } catch { }
        try { _targetPreviewOverlay?.Close(); } catch { }
        _hotkeyService.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private void OnToolbarClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _topmostGuardTimer.Stop();
        _regionOverlay?.Close();
        _targetPreviewOverlay?.Close();
        _hotkeyService.Dispose();
    }
}
