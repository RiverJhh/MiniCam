using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class SettingsPopoverWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly FfmpegCapabilities _ffmpegCaps;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly Action _onSettingsChanged;
    private bool _initializing = true;
    private bool _isBrowsingFolder;
    private bool _isClosing;
    private int _capturingHotkeyTarget; // 0 = none, 1 = start/stop, 2 = pause/resume

    private sealed record NamedOption<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    public SettingsPopoverWindow(
        SettingsService settingsService,
        FfmpegCapabilities ffmpegCaps,
        GlobalHotkeyService hotkeyService,
        Action onSettingsChanged)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _ffmpegCaps = ffmpegCaps;
        _hotkeyService = hotkeyService;
        _onSettingsChanged = onSettingsChanged;

        SourceInitialized += OnSourceInitialized;
        Closing += (_, _) =>
        {
            _isClosing = true;
            _hotkeyService.IsSuspended = false;
        };
        Deactivated += (_, _) =>
        {
            if (!_isBrowsingFolder && !_isClosing)
                Dispatcher.BeginInvoke(SafeClose);
        };
        PreviewKeyDown += OnCapturePreviewKeyDown;

        LoadControls();
    }

    public void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Close(); } catch { }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        // Settings popover only opens while Idle, so keep visible to other screenshot tools
        Win32.SetExcludeFromCapture(hwnd, false);
    }

    private void LoadControls()
    {
        _initializing = true;
        var s = _settingsService.Settings;

        TitleText.Text = Loc.T("录制设置", "Settings");
        SaveDirLabel.Text = Loc.T("保存目录", "Save Folder");
        BrowseDirBtn.Content = Loc.T("更改", "Browse");
        FpsLabel.Text = Loc.T("帧率", "Frame Rate");
        QualityLabel.Text = Loc.T("视频画质", "Video Quality");
        ResolutionLabel.Text = Loc.T("输出分辨率", "Output Resolution");
        FormatLabel.Text = Loc.T("输出格式", "Format");
        EncoderHeaderText.Text = Loc.T("视频编码", "Video Encoder");
        CursorLabel.Text = Loc.T("录制鼠标光标", "Capture Mouse Cursor");
        ExcludeCaptureLabel.Text = Loc.T("录制中隐藏悬浮条与选区框", "Hide Toolbar & Frame While Recording");
        AutoStartLabel.Text = Loc.T("开机自动启动", "Launch at Windows Startup");
        LanguageLabel.Text = Loc.T("语言 / Language", "Language");
        HotkeysHeaderText.Text = Loc.T("全局快捷键 (点击按钮后按新键)", "Global Hotkeys (click to rebind)");
        StartStopLabel.Text = Loc.T("开始 / 停止录制", "Start / Stop Recording");
        PauseResumeLabel.Text = Loc.T("暂停 / 继续录制", "Pause / Resume Recording");

        OutputDirText.Text = s.OutputDirectory;
        OutputDirText.ToolTip = s.OutputDirectory;

        var fpsOptions = new List<NamedOption<int>>
        {
            new(15, Loc.T("15 fps (极省空间)", "15 fps (Smallest)")),
            new(30, "30 fps"),
            new(60, Loc.T("60 fps (推荐)", "60 fps (Recommended)")),
            new(120, "120 fps")
        };
        FpsCombo.ItemsSource = fpsOptions;
        FpsCombo.SelectedItem = fpsOptions.FirstOrDefault(x => x.Value == s.FrameRate) ?? fpsOptions[2];

        var qualityOptions = new List<NamedOption<QualityPreset>>
        {
            new(QualityPreset.UltraHigh, Loc.T("极高画质 (体积大)", "Ultra High (Large)")),
            new(QualityPreset.High, Loc.T("高画质", "High")),
            new(QualityPreset.Standard, Loc.T("标准 (推荐)", "Standard (Recommended)")),
            new(QualityPreset.Compact, Loc.T("省空间 (体积小)", "Compact (Small)")),
            new(QualityPreset.Tiny, Loc.T("超小体积 (发群/分享)", "Tiny (Sharing)"))
        };
        QualityCombo.ItemsSource = qualityOptions;
        QualityCombo.SelectedItem = qualityOptions.FirstOrDefault(x => x.Value == s.Quality) ?? qualityOptions[2];

        var resOptions = new List<NamedOption<OutputResolution>>
        {
            new(OutputResolution.Original, Loc.T("原画 (不缩放)", "Original (No Scale)")),
            new(OutputResolution.Max1440p, Loc.T("最大 2K (1440p)", "Max 1440p (2K)")),
            new(OutputResolution.Max1080p, Loc.T("最大 1080p", "Max 1080p")),
            new(OutputResolution.Max720p, Loc.T("最大 720p (极小)", "Max 720p (Smallest)"))
        };
        ResolutionCombo.ItemsSource = resOptions;
        ResolutionCombo.SelectedItem = resOptions.FirstOrDefault(x => x.Value == s.OutputResolution) ?? resOptions[0];

        var formatOptions = new List<NamedOption<OutputFormat>>
        {
            new(OutputFormat.Mp4, Loc.T("MP4 (.mp4) · 通用", "MP4 (.mp4) · Universal")),
            new(OutputFormat.Mkv, Loc.T("MKV (.mkv) · 防损坏", "MKV (.mkv) · Crash-safe"))
        };
        FormatCombo.ItemsSource = formatOptions;
        FormatCombo.SelectedItem = formatOptions.FirstOrDefault(x => x.Value == s.OutputFormat) ?? formatOptions[0];

        var encoderOptions = new List<NamedOption<EncoderChoice>>
        {
            new(EncoderChoice.Auto, _ffmpegCaps.AutoEncoderSummary)
        };
        if (_ffmpegCaps.HasNvencH264)
            encoderOptions.Add(new(EncoderChoice.NvencH264, Loc.T("NVIDIA NVENC H.264 (最通用/全平台秒开)", "NVIDIA NVENC H.264 (Most Compatible)")));
        if (_ffmpegCaps.HasNvencHevc)
            encoderOptions.Add(new(EncoderChoice.NvencHevc, Loc.T("NVIDIA NVENC H.265 / HEVC (高清更省空间)", "NVIDIA NVENC H.265 / HEVC (Smaller)")));
        if (_ffmpegCaps.HasNvencAv1)
            encoderOptions.Add(new(EncoderChoice.NvencAv1, Loc.T("NVIDIA NVENC AV1 (体积最小/40系硬编)", "NVIDIA NVENC AV1 (Smallest / RTX 40+)")));
        if (_ffmpegCaps.HasAmfH264)
            encoderOptions.Add(new(EncoderChoice.AmfH264, Loc.T("AMD AMF H.264 (显卡硬编/通用)", "AMD AMF H.264 (GPU)")));
        if (_ffmpegCaps.HasAmfHevc)
            encoderOptions.Add(new(EncoderChoice.AmfHevc, Loc.T("AMD AMF H.265 / HEVC (显卡硬编/省空间)", "AMD AMF H.265 / HEVC (GPU)")));
        if (_ffmpegCaps.HasQsvH264)
            encoderOptions.Add(new(EncoderChoice.QsvH264, Loc.T("Intel QSV H.264 (核显硬编/通用)", "Intel QSV H.264 (GPU)")));
        if (_ffmpegCaps.HasQsvHevc)
            encoderOptions.Add(new(EncoderChoice.QsvHevc, Loc.T("Intel QSV H.265 / HEVC (核显硬编/省空间)", "Intel QSV H.265 / HEVC (GPU)")));
        encoderOptions.Add(new(EncoderChoice.CpuX264, Loc.T("CPU x264 (软件编码兜底)", "CPU x264 (Software Fallback)")));

        EncoderCombo.ItemsSource = encoderOptions;
        EncoderCombo.SelectedItem = encoderOptions.FirstOrDefault(x => x.Value == s.Encoder) ?? encoderOptions[0];

        var langOptions = new List<NamedOption<AppLanguage>>
        {
            new(AppLanguage.Auto, Loc.T("跟随系统 (Auto)", "Auto (System)")),
            new(AppLanguage.ZhCn, "简体中文"),
            new(AppLanguage.EnUs, "English")
        };
        LanguageCombo.ItemsSource = langOptions;
        LanguageCombo.SelectedItem = langOptions.FirstOrDefault(x => x.Value == s.Language) ?? langOptions[0];

        CursorCheck.IsChecked = s.CaptureCursor;
        ExcludeCaptureCheck.IsChecked = s.ExcludeToolbarFromCapture;
        AutoStartCheck.IsChecked = StartupService.IsAutoStartEnabled();

        RefreshHotkeyLabels();
        _initializing = false;
    }

    private void RefreshHotkeyLabels()
    {
        var s = _settingsService.Settings;
        StartStopHotkeyBtn.Content = _capturingHotkeyTarget == 1
            ? Loc.T("请按键…", "Press key…")
            : Win32.FormatHotkey(s.StartStopModifiers, s.StartStopKey);
        PauseResumeHotkeyBtn.Content = _capturingHotkeyTarget == 2
            ? Loc.T("请按键…", "Press key…")
            : Win32.FormatHotkey(s.PauseResumeModifiers, s.PauseResumeKey);
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        _isBrowsingFolder = true;
        try
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = Loc.T("选择录屏文件保存目录", "Select folder to save recordings"),
                SelectedPath = _settingsService.Settings.OutputDirectory,
                UseDescriptionForTitle = true
            };
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            {
                _settingsService.Settings.OutputDirectory = dialog.SelectedPath;
                OutputDirText.Text = dialog.SelectedPath;
                OutputDirText.ToolTip = dialog.SelectedPath;
                _settingsService.Save();
                _onSettingsChanged();
            }
        }
        finally
        {
            _isBrowsingFolder = false;
            Activate();
        }
    }

    private void LanguageCombo_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (LanguageCombo.SelectedItem is NamedOption<AppLanguage> opt)
        {
            _settingsService.Settings.Language = opt.Value;
            _settingsService.Save();
            Loc.Apply(opt.Value);
            LoadControls();
            _onSettingsChanged();
        }
    }

    private void FormatCombo_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (FormatCombo.SelectedItem is NamedOption<OutputFormat> fmt)
        {
            _settingsService.Settings.OutputFormat = fmt.Value;
            _settingsService.Save();
            _onSettingsChanged();
        }
    }

    private void SettingCombo_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var s = _settingsService.Settings;
        if (FpsCombo.SelectedItem is NamedOption<int> fps) s.FrameRate = fps.Value;
        if (QualityCombo.SelectedItem is NamedOption<QualityPreset> q) s.Quality = q.Value;
        if (ResolutionCombo.SelectedItem is NamedOption<OutputResolution> res) s.OutputResolution = res.Value;
        if (EncoderCombo.SelectedItem is NamedOption<EncoderChoice> enc) s.Encoder = enc.Value;
        _settingsService.Save();
        _onSettingsChanged();
    }

    private void SettingToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var s = _settingsService.Settings;
        s.CaptureCursor = CursorCheck.IsChecked == true;
        s.ExcludeToolbarFromCapture = ExcludeCaptureCheck.IsChecked == true;
        _settingsService.Save();
        _onSettingsChanged();
    }

    private void AutoStartToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool wantEnable = AutoStartCheck.IsChecked == true;
        if (!StartupService.SetAutoStart(wantEnable))
        {
            _initializing = true;
            AutoStartCheck.IsChecked = StartupService.IsAutoStartEnabled();
            _initializing = false;
        }
    }

    private void CaptureStartStopHotkey_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkeyTarget = _capturingHotkeyTarget == 1 ? 0 : 1;
        _hotkeyService.IsSuspended = _capturingHotkeyTarget != 0;
        RefreshHotkeyLabels();
    }

    private void CapturePauseResumeHotkey_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkeyTarget = _capturingHotkeyTarget == 2 ? 0 : 2;
        _hotkeyService.IsSuspended = _capturingHotkeyTarget != 0;
        RefreshHotkeyLabels();
    }

    private void OnCapturePreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_capturingHotkeyTarget == 0) return;
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            _capturingHotkeyTarget = 0;
            _hotkeyService.IsSuspended = false;
            RefreshHotkeyLabels();
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return; // Wait for the non-modifier key
        }

        uint mods = 0;
        var kbMods = Keyboard.Modifiers;
        if ((kbMods & ModifierKeys.Control) != 0) mods |= Win32.MOD_CONTROL;
        if ((kbMods & ModifierKeys.Alt) != 0) mods |= Win32.MOD_ALT;
        if ((kbMods & ModifierKeys.Shift) != 0) mods |= Win32.MOD_SHIFT;
        if ((kbMods & ModifierKeys.Windows) != 0) mods |= Win32.MOD_WIN;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        var s = _settingsService.Settings;
        if (_capturingHotkeyTarget == 1)
        {
            s.StartStopModifiers = mods;
            s.StartStopKey = vk;
        }
        else if (_capturingHotkeyTarget == 2)
        {
            s.PauseResumeModifiers = mods;
            s.PauseResumeKey = vk;
        }

        _capturingHotkeyTarget = 0;
        _hotkeyService.IsSuspended = false;
        _settingsService.Save();
        RefreshHotkeyLabels();
        _onSettingsChanged();
    }
}
