using System.Diagnostics;
using System.IO;
using MiniCam.Models;
using Vortice.DXGI;

namespace MiniCam.Services;

public enum EncoderFamily
{
    Nvenc,
    Amf,
    Qsv,
    CpuX264
}

public sealed class FfmpegCapabilities
{
    public string ExecutablePath { get; init; } = string.Empty;
    public bool IsInstalled => !string.IsNullOrEmpty(ExecutablePath) && File.Exists(ExecutablePath);

    public bool HasDdaGrab { get; init; }
    public bool HasGdiGrab { get; init; }
    public bool SupportsChLayout { get; init; }
    public bool HasNvidiaGpu { get; init; }
    public bool HasAmdGpu { get; init; }
    public bool HasIntelGpu { get; init; }

    public bool HasNvencH264 { get; init; }
    public bool HasNvencHevc { get; init; }
    public bool HasNvencAv1 { get; init; }
    public bool HasAmfH264 { get; init; }
    public bool HasAmfHevc { get; init; }
    public bool HasQsvH264 { get; init; }
    public bool HasQsvHevc { get; init; }
    public bool HasLibX264 { get; init; }

    public string AutoEncoderSummary
    {
        get
        {
            if (HasNvencH264) return Loc.T("自动 · NVIDIA NVENC H.264 (推荐)", "Auto · NVIDIA NVENC H.264 (Recommended)");
            if (HasAmfH264) return Loc.T("自动 · AMD AMF H.264 (硬编)", "Auto · AMD AMF H.264 (GPU)");
            if (HasQsvH264) return Loc.T("自动 · Intel QSV H.264 (核显硬编)", "Auto · Intel QSV H.264 (GPU)");
            return Loc.T("自动 · CPU x264", "Auto · CPU x264");
        }
    }
}

public static class FfmpegLocator
{
    public static string ManagedToolsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MiniCam", "tools");

    public static string ManagedFfmpegPath => Path.Combine(ManagedToolsDirectory, "ffmpeg.exe");

    public static string? FindFfmpegPath()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"),
            ManagedFfmpegPath,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Links", "ffmpeg.exe")
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), "ffmpeg.exe");
                    if (File.Exists(full))
                        return full;
                }
                catch
                {
                    // Skip malformed PATH entries
                }
            }
        }

        return null;
    }

    public static FfmpegCapabilities ProbeCapabilities()
    {
        var (hasNvidia, hasAmd, hasIntel) = DetectHardwareGpus();
        var path = FindFfmpegPath();
        if (string.IsNullOrEmpty(path))
        {
            return new FfmpegCapabilities
            {
                HasNvidiaGpu = hasNvidia,
                HasAmdGpu = hasAmd,
                HasIntelGpu = hasIntel
            };
        }

        var filters = RunQuiet(path, "-hide_banner -filters");
        var encoders = RunQuiet(path, "-hide_banner -encoders");
        var s16Help = RunQuiet(path, "-hide_banner -h demuxer=s16le");
        var gdiHelp = RunQuiet(path, "-hide_banner -h demuxer=gdigrab");

        bool hasDdaGrab = filters.Contains("ddagrab", StringComparison.OrdinalIgnoreCase);
        bool hasGdiGrab = gdiHelp.Contains("gdigrab", StringComparison.OrdinalIgnoreCase);
        bool hasS16Le = s16Help.Contains("s16le", StringComparison.OrdinalIgnoreCase) ||
                        s16Help.Contains("pcm", StringComparison.OrdinalIgnoreCase);
        bool supportsChLayout = s16Help.Contains("-ch_layout", StringComparison.OrdinalIgnoreCase);

        // If a random PATH ffmpeg.exe is stripped/incompatible (cannot capture screen or read PCM),
        // treat as not installed so our one-click installer fetches a full working build
        if ((!hasDdaGrab && !hasGdiGrab) || !hasS16Le)
        {
            return new FfmpegCapabilities
            {
                HasNvidiaGpu = hasNvidia,
                HasAmdGpu = hasAmd,
                HasIntelGpu = hasIntel
            };
        }

        bool hasNvH264 = false, hasNvHevc = false, hasNvAv1 = false;
        bool hasAmfH264 = false, hasAmfHevc = false;
        bool hasQsvH264 = false, hasQsvHevc = false;

        // Probe real 1-frame hardware encoder usability in parallel so unsupported drivers/GPUs
        // (e.g. AV1 on pre-40-series NVIDIA or disabled MFX on desktop iGPU) never fail at record time
        var probeTasks = new List<Task>();

        if (hasNvidia)
        {
            if (encoders.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasNvH264 = ProbeEncoderUsable(path, "h264_nvenc")));
            if (encoders.Contains("hevc_nvenc", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasNvHevc = ProbeEncoderUsable(path, "hevc_nvenc")));
            if (encoders.Contains("av1_nvenc", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasNvAv1 = ProbeEncoderUsable(path, "av1_nvenc")));
        }

        if (hasAmd)
        {
            if (encoders.Contains("h264_amf", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasAmfH264 = ProbeEncoderUsable(path, "h264_amf")));
            if (encoders.Contains("hevc_amf", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasAmfHevc = ProbeEncoderUsable(path, "hevc_amf")));
        }

        if (hasIntel)
        {
            if (encoders.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasQsvH264 = ProbeEncoderUsable(path, "h264_qsv")));
            if (encoders.Contains("hevc_qsv", StringComparison.OrdinalIgnoreCase))
                probeTasks.Add(Task.Run(() => hasQsvHevc = ProbeEncoderUsable(path, "hevc_qsv")));
        }

        if (probeTasks.Count > 0)
        {
            Task.WaitAll(probeTasks.ToArray(), TimeSpan.FromSeconds(4));
        }

        return new FfmpegCapabilities
        {
            ExecutablePath = path,
            HasDdaGrab = hasDdaGrab,
            HasGdiGrab = hasGdiGrab,
            SupportsChLayout = supportsChLayout,
            HasNvidiaGpu = hasNvidia,
            HasAmdGpu = hasAmd,
            HasIntelGpu = hasIntel,
            HasNvencH264 = hasNvH264,
            HasNvencHevc = hasNvHevc,
            HasNvencAv1 = hasNvAv1,
            HasAmfH264 = hasAmfH264,
            HasAmfHevc = hasAmfHevc,
            HasQsvH264 = hasQsvH264,
            HasQsvHevc = hasQsvHevc,
            HasLibX264 = encoders.Contains("libx264", StringComparison.OrdinalIgnoreCase)
        };
    }

    public static string ResolveEncoder(EncoderChoice choice, FfmpegCapabilities caps, out EncoderFamily family)
    {
        switch (choice)
        {
            case EncoderChoice.NvencH264 when caps.HasNvencH264:
                family = EncoderFamily.Nvenc;
                return "h264_nvenc";
            case EncoderChoice.NvencHevc when caps.HasNvencHevc:
                family = EncoderFamily.Nvenc;
                return "hevc_nvenc";
            case EncoderChoice.NvencAv1 when caps.HasNvencAv1:
                family = EncoderFamily.Nvenc;
                return "av1_nvenc";
            case EncoderChoice.AmfH264 when caps.HasAmfH264:
                family = EncoderFamily.Amf;
                return "h264_amf";
            case EncoderChoice.AmfHevc when caps.HasAmfHevc:
                family = EncoderFamily.Amf;
                return "hevc_amf";
            case EncoderChoice.QsvH264 when caps.HasQsvH264:
                family = EncoderFamily.Qsv;
                return "h264_qsv";
            case EncoderChoice.QsvHevc when caps.HasQsvHevc:
                family = EncoderFamily.Qsv;
                return "hevc_qsv";
            case EncoderChoice.CpuX264:
                family = EncoderFamily.CpuX264;
                return "libx264";
            default:
                if (caps.HasNvencH264)
                {
                    family = EncoderFamily.Nvenc;
                    return "h264_nvenc";
                }
                if (caps.HasAmfH264)
                {
                    family = EncoderFamily.Amf;
                    return "h264_amf";
                }
                if (caps.HasQsvH264)
                {
                    family = EncoderFamily.Qsv;
                    return "h264_qsv";
                }
                family = EncoderFamily.CpuX264;
                return "libx264";
        }
    }

    private static (bool hasNvidia, bool hasAmd, bool hasIntel) DetectHardwareGpus()
    {
        bool nv = false, amd = false, intel = false;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var desc = adapter.Description1;
                    if ((desc.Flags & AdapterFlags.Software) != 0)
                        continue;

                    switch (desc.VendorId)
                    {
                        case 0x10DE: nv = true; break;
                        case 0x1002: amd = true; break;
                        case 0x8086: intel = true; break;
                    }
                }
            }
        }
        catch
        {
            // Fall back safely to CPU x264 if DXGI probe fails
        }
        return (nv, amd, intel);
    }

    private static bool ProbeEncoderUsable(string ffmpegExe, string encoderName)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpegExe,
                    Arguments = $"-hide_banner -loglevel error -f lavfi -i \"color=c=black:s=256x256:r=1\" -frames:v 1 -pix_fmt nv12 -c:v {encoderName} -f null -",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            bool exited = proc.WaitForExit(3000);
            if (!exited)
            {
                try { proc.Kill(true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string RunQuiet(string exe, string args)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);
            return output;
        }
        catch
        {
            return string.Empty;
        }
    }
}
