namespace MiniCam.Models;

public sealed class MonitorInfo
{
    public int Index { get; init; }
    public int AdapterIndex { get; init; }
    public int OutputIndex { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public bool IsPrimary { get; init; }

    // Exact physical pixel coordinates on the Windows virtual desktop
    public int PhysicalLeft { get; init; }
    public int PhysicalTop { get; init; }
    public int PhysicalWidth { get; init; }
    public int PhysicalHeight { get; init; }

    public double DpiScale { get; init; } = 1.0;

    public int PhysicalRight => PhysicalLeft + PhysicalWidth;
    public int PhysicalBottom => PhysicalTop + PhysicalHeight;

    public double DipLeft => PhysicalLeft / DpiScale;
    public double DipTop => PhysicalTop / DpiScale;
    public double DipWidth => PhysicalWidth / DpiScale;
    public double DipHeight => PhysicalHeight / DpiScale;

    public string DisplayLabel => Services.Loc.IsEnglish
        ? $"Display {Index + 1}{(IsPrimary ? " (Primary)" : "")} · {PhysicalWidth}×{PhysicalHeight}"
        : $"显示器 {Index + 1}{(IsPrimary ? " (主)" : "")} · {PhysicalWidth}×{PhysicalHeight}";
}

public sealed class WindowTarget
{
    public nint Hwnd { get; init; }
    public uint ProcessId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public int PhysicalLeft { get; init; }
    public int PhysicalTop { get; init; }
    public int PhysicalWidth { get; init; }
    public int PhysicalHeight { get; init; }

    public string ShortLabel
    {
        get
        {
            var baseName = string.IsNullOrWhiteSpace(Title) ? ProcessName : Title;
            return baseName.Length > 18 ? baseName[..17] + "…" : baseName;
        }
    }
}

public sealed class RecordingItem
{
    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public long SizeBytes { get; init; }
    public bool CanEdit { get; init; } = true;

    public bool IsVideo => !System.IO.Path.GetExtension(FilePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    public string FormatBadgeText => Services.FormatBadgeHelper.GetStyleForFilePath(FilePath).Text;
    public System.Windows.Media.Brush FormatBadgeBackground => Services.FormatBadgeHelper.GetStyleForFilePath(FilePath).Background;
    public System.Windows.Media.Brush FormatBadgeBorder => Services.FormatBadgeHelper.GetStyleForFilePath(FilePath).Border;
    public System.Windows.Media.Brush FormatBadgeForeground => Services.FormatBadgeHelper.GetStyleForFilePath(FilePath).Foreground;

    public string PlayToolTip => Services.Loc.T(IsVideo ? "播放视频" : "查看 GIF", IsVideo ? "Play video" : "Open GIF");
    public string EditToolTip => CanEdit
        ? Services.Loc.T("编辑 / 裁剪 / 转格式", "Edit / Trim / Export")
        : Services.Loc.T("录制期间暂不支持编辑", "Unavailable while recording");
    public string RevealToolTip => Services.Loc.T("在资源管理器中定位", "Show in Explorer");
    public string DeleteToolTip => Services.Loc.T("删除文件", "Delete file");

    public string FormattedSize
    {
        get
        {
            if (SizeBytes >= 1024L * 1024 * 1024)
                return $"{SizeBytes / (1024.0 * 1024 * 1024):F2} GB";
            if (SizeBytes >= 1024L * 1024)
                return $"{SizeBytes / (1024.0 * 1024):F1} MB";
            return $"{Math.Max(1, SizeBytes / 1024.0):F0} KB";
        }
    }

    public string FormattedTime => CreatedAt.ToString("MM-dd HH:mm");
}

public sealed class AudioDeviceOption
{
    public string? DeviceId { get; init; } // null means system default
    public string DisplayName { get; init; } = string.Empty;
    public override string ToString() => DisplayName;
}
