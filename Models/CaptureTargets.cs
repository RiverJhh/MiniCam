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
