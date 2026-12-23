using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class AudioPopoverWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly AudioCaptureService _audioService;
    private readonly Action _onSettingsChanged;
    private readonly bool _isRecording;
    private readonly DispatcherTimer _meterTimer;
    private bool _initializing = true;
    private bool _isClosing;

    public AudioPopoverWindow(
        SettingsService settingsService,
        AudioCaptureService audioService,
        bool isRecording,
        Action onSettingsChanged)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _audioService = audioService;
        _isRecording = isRecording;
        _onSettingsChanged = onSettingsChanged;

        SourceInitialized += OnSourceInitialized;
        Closing += (_, _) => _isClosing = true;
        Deactivated += (_, _) =>
        {
            if (!_isClosing)
                Dispatcher.BeginInvoke(SafeClose);
        };
        Closed += OnPopoverClosed;

        LoadControlsImmediate();

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _meterTimer.Tick += (_, _) => UpdateMeters();
        _meterTimer.Start();

        // Enumerate devices & initialize WASAPI preview meters off the UI thread so the popover opens in 0ms
        RefreshDevicesAndPreviewAsync();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        Win32.SetExcludeFromCapture(hwnd, _isRecording && _settingsService.Settings.ExcludeToolbarFromCapture);
    }

    private void LoadControlsImmediate()
    {
        _initializing = true;
        TitleText.Text = Loc.T("音频设置", "Audio Settings");
        SystemAudioLabel.Text = Loc.T("系统声音 (内录)", "System Audio");
        MicLabel.Text = Loc.T("麦克风", "Microphone");
        WindowAudioTitle.Text = Loc.T("单窗口模式仅录目标窗口声音", "Capture Target Window Audio Only");
        WindowAudioSub.Text = Loc.T("录制指定窗口时屏蔽其他软件与系统提示音", "Isolates the selected window's audio in Window mode");
        SeparateTracksTitle.Text = Loc.T("独立分音轨保存", "Separate Audio Tracks");
        SeparateTracksSub.Text = Loc.T("开启后系统声与麦克风分别存为独立音轨，便于后期剪辑", "Save system audio & mic as separate tracks for editing");

        var s = _settingsService.Settings;

        SystemAudioCheck.IsChecked = s.RecordSystemAudio;
        MicCheck.IsChecked = s.RecordMicrophone;
        WindowAudioOnlyCheck.IsChecked = s.CaptureTargetWindowAudioOnly;
        SeparateTracksCheck.IsChecked = s.SeparateAudioTracks;

        // Device selection & track layout cannot change mid-recording, but mute & volume work live!
        SystemDeviceCombo.IsEnabled = !_isRecording;
        MicDeviceCombo.IsEnabled = !_isRecording;
        WindowAudioOnlyCheck.IsEnabled = !_isRecording;
        SeparateTracksCheck.IsEnabled = !_isRecording;

        var cachedPlay = AudioCaptureService.CachedPlaybackDevices;
        SystemDeviceCombo.ItemsSource = cachedPlay;
        SystemDeviceCombo.SelectedItem = cachedPlay.FirstOrDefault(d => d.DeviceId == s.SystemAudioDeviceId) ?? cachedPlay[0];

        var cachedMic = AudioCaptureService.CachedMicrophoneDevices;
        MicDeviceCombo.ItemsSource = cachedMic;
        MicDeviceCombo.SelectedItem = cachedMic.FirstOrDefault(d => d.DeviceId == s.MicrophoneDeviceId) ?? cachedMic[0];

        SystemVolumeSlider.Value = Math.Round(s.SystemAudioVolume * 100);
        MicVolumeSlider.Value = Math.Round(s.MicrophoneVolume * 100);
        SystemVolumeText.Text = $"{(int)SystemVolumeSlider.Value}%";
        MicVolumeText.Text = $"{(int)MicVolumeSlider.Value}%";

        _initializing = false;
    }

    private void RefreshDevicesAndPreviewAsync()
    {
        var s = _settingsService.Settings;
        bool wantSys = s.RecordSystemAudio;
        bool wantMic = s.RecordMicrophone;
        string? sysId = s.SystemAudioDeviceId;
        string? micId = s.MicrophoneDeviceId;
        float sysVol = s.SystemAudioVolume;
        float micVol = s.MicrophoneVolume;

        _ = Task.Run(() =>
        {
            var playDevices = AudioCaptureService.GetPlaybackDevices();
            var micDevices = AudioCaptureService.GetMicrophoneDevices();

            if (!_isClosing)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosing) return;
                    _initializing = true;
                    SystemDeviceCombo.ItemsSource = playDevices;
                    SystemDeviceCombo.SelectedItem = playDevices.FirstOrDefault(d => d.DeviceId == _settingsService.Settings.SystemAudioDeviceId) ?? playDevices[0];
                    MicDeviceCombo.ItemsSource = micDevices;
                    MicDeviceCombo.SelectedItem = micDevices.FirstOrDefault(d => d.DeviceId == _settingsService.Settings.MicrophoneDeviceId) ?? micDevices[0];
                    _initializing = false;
                });
            }

            if (!_isRecording && !_isClosing)
            {
                _audioService.UpdateRuntimeAudioState(wantSys, sysVol, wantMic, micVol);
                _audioService.StartPreviewMeters(wantSys, sysId, wantMic, micId);
            }
        });
    }

    private void RestartPreviewMetersAsync()
    {
        if (_isRecording || _isClosing) return;
        var s = _settingsService.Settings;
        bool wantSys = s.RecordSystemAudio;
        bool wantMic = s.RecordMicrophone;
        string? sysId = s.SystemAudioDeviceId;
        string? micId = s.MicrophoneDeviceId;

        _ = Task.Run(() =>
        {
            if (!_isClosing)
                _audioService.StartPreviewMeters(wantSys, sysId, wantMic, micId);
        });
    }

    private void UpdateMeters()
    {
        const double maxWidth = 266.0;
        double sysTarget = Math.Clamp(_audioService.SystemPeakLevel, 0f, 1f) * maxWidth;
        double micTarget = Math.Clamp(_audioService.MicrophonePeakLevel, 0f, 1f) * maxWidth;

        // Smooth decay for clean visual feel
        SystemMeterFill.Width = sysTarget > SystemMeterFill.Width ? sysTarget : SystemMeterFill.Width * 0.72 + sysTarget * 0.28;
        MicMeterFill.Width = micTarget > MicMeterFill.Width ? micTarget : MicMeterFill.Width * 0.72 + micTarget * 0.28;
    }

    private void AudioToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var s = _settingsService.Settings;
        s.RecordSystemAudio = SystemAudioCheck.IsChecked == true;
        s.RecordMicrophone = MicCheck.IsChecked == true;
        _audioService.UpdateRuntimeAudioState(s.RecordSystemAudio, s.SystemAudioVolume, s.RecordMicrophone, s.MicrophoneVolume);
        _settingsService.Save();
        RestartPreviewMetersAsync();
        _onSettingsChanged();
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        var s = _settingsService.Settings;
        s.SystemAudioVolume = (float)(SystemVolumeSlider.Value / 100.0);
        s.MicrophoneVolume = (float)(MicVolumeSlider.Value / 100.0);
        SystemVolumeText.Text = $"{(int)Math.Round(SystemVolumeSlider.Value)}%";
        MicVolumeText.Text = $"{(int)Math.Round(MicVolumeSlider.Value)}%";
        _audioService.UpdateRuntimeAudioState(s.RecordSystemAudio, s.SystemAudioVolume, s.RecordMicrophone, s.MicrophoneVolume);
        _settingsService.Save();
        _onSettingsChanged();
    }

    private void Device_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var s = _settingsService.Settings;
        if (SystemDeviceCombo.SelectedItem is AudioDeviceOption sysOpt)
            s.SystemAudioDeviceId = sysOpt.DeviceId;
        if (MicDeviceCombo.SelectedItem is AudioDeviceOption micOpt)
            s.MicrophoneDeviceId = micOpt.DeviceId;

        _settingsService.Save();
        RestartPreviewMetersAsync();
        _onSettingsChanged();
    }

    private void WindowAudioOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settingsService.Settings.CaptureTargetWindowAudioOnly = WindowAudioOnlyCheck.IsChecked == true;
        _settingsService.Save();
        _onSettingsChanged();
    }

    private void SeparateTracks_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settingsService.Settings.SeparateAudioTracks = SeparateTracksCheck.IsChecked == true;
        _settingsService.Save();
        _onSettingsChanged();
    }

    public void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Close(); } catch { }
    }

    private void OnPopoverClosed(object? sender, EventArgs e)
    {
        _isClosing = true;
        _meterTimer.Stop();
        if (!_isRecording)
        {
            _ = Task.Run(_audioService.StopPreviewMeters);
        }
    }
}
