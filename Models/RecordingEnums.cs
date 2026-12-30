namespace MiniCam.Models;

public enum RecordingMode
{
    FullScreen,
    Region,
    Window
}

public enum RecordingState
{
    Idle,
    Recording,
    Paused,
    Finalizing
}

public enum QualityPreset
{
    High = 0,
    Standard = 1,
    Compact = 2,
    UltraHigh = 3,
    Tiny = 4
}

public enum OutputResolution
{
    Original,
    Max1440p,
    Max1080p,
    Max720p
}

public enum EncoderChoice
{
    Auto,
    NvencH264,
    NvencHevc,
    NvencAv1,
    AmfH264,
    AmfHevc,
    QsvH264,
    QsvHevc,
    CpuX264
}

public enum OutputFormat
{
    Mp4,
    Mkv,
    Gif
}

public enum GifCompressionStrategy
{
    SmoothnessFirst = 0,
    ClarityFirst = 1
}

public enum DockEdge
{
    None,
    Top,
    Left,
    Right
}

public enum AppLanguage
{
    Auto = 0,
    ZhCn = 1,
    EnUs = 2
}
