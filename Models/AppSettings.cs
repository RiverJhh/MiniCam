using System.IO;

namespace MiniCam.Models;

public sealed class AppSettings
{
    public string OutputDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "MiniCam");

    public RecordingMode Mode { get; set; } = RecordingMode.FullScreen;
    public int SelectedMonitorIndex { get; set; } = 0;

    // Region saved in physical pixels (optional persistence)
    public int RegionX { get; set; } = 200;
    public int RegionY { get; set; } = 140;
    public int RegionWidth { get; set; } = 1280;
    public int RegionHeight { get; set; } = 720;
    public bool RegionFrameLocked { get; set; } = false;

    // Video
    public int FrameRate { get; set; } = 60;
    public OutputFormat OutputFormat { get; set; } = OutputFormat.Mp4;
    public OutputResolution OutputResolution { get; set; } = OutputResolution.Original;
    public double GifTargetSizeMb { get; set; } = 10.0;
    public GifCompressionStrategy GifStrategy { get; set; } = GifCompressionStrategy.SmoothnessFirst;
    public bool GifLoop { get; set; } = true;
    public EncoderChoice Encoder { get; set; } = EncoderChoice.Auto;
    public QualityPreset Quality { get; set; } = QualityPreset.Standard;
    public bool CaptureCursor { get; set; } = true;
    public bool ExcludeToolbarFromCapture { get; set; } = true;

    // Audio
    public bool RecordSystemAudio { get; set; } = true;
    public bool RecordMicrophone { get; set; } = false;
    public float SystemAudioVolume { get; set; } = 1.0f;
    public float MicrophoneVolume { get; set; } = 1.0f;
    public string? SystemAudioDeviceId { get; set; } // null = system default
    public string? MicrophoneDeviceId { get; set; }  // null = system default
    public bool SeparateAudioTracks { get; set; } = false;
    public bool CaptureTargetWindowAudioOnly { get; set; } = true;

    // UI Language (Auto detects Windows UI language on first launch)
    public AppLanguage Language { get; set; } = AppLanguage.Auto;

    // Toolbar position in WPF DIPs (NaN = auto top-center on primary screen)
    public double ToolbarLeft { get; set; } = double.NaN;
    public double ToolbarTop { get; set; } = double.NaN;
    public DockEdge ToolbarDockEdge { get; set; } = DockEdge.None;
    public int ToolbarDockMonitorIndex { get; set; } = 0;

    // Global hotkeys (Win32 VK codes + modifiers)
    public uint StartStopModifiers { get; set; } = 0;       // None
    public uint StartStopKey { get; set; } = 0x7B;          // VK_F12
    public uint PauseResumeModifiers { get; set; } = 0x0004; // MOD_SHIFT
    public uint PauseResumeKey { get; set; } = 0x7B;        // VK_F12
}
