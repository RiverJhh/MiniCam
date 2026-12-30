using System.Diagnostics;
using System.Globalization;
using System.IO;
using MiniCam.Models;

namespace MiniCam.Services;

public enum VideoCompressionTier
{
    Original = 0, // ~100%: trim / remux quality preservation
    Light = 1,    // -40% (~60% of trimmed size)
    Medium = 2,   // -65% (~35% of trimmed size, recommended)
    Extreme = 3   // -80% (~20% of trimmed size)
}

public sealed record VideoCompressionPlan(
    int OutputWidth,
    int OutputHeight,
    long TrimmedSourceBytes,
    long EstimatedOutputBytes,
    int TargetVideoKbps, // > 0 => ABR/VBR target bitrate; <= 0 => CRF/CQ mode (e.g. GIF -> Video)
    int AudioKbps,
    int FallbackCq,
    bool IsGifToVideo);

public sealed record VideoEditRequest(
    string SourcePath,
    string OutputPath,
    OutputFormat TargetFormat,
    double StartSeconds,
    double EndSeconds,
    VideoCompressionTier Tier,
    bool IncludeAudio = true);

public sealed record VideoEditProgress(string StatusText, double ProgressPercent);

public sealed record VideoEditResult(
    bool Success,
    string OutputPath,
    OutputFormat Format,
    long SizeBytes,
    int Width,
    int Height,
    double DurationSeconds,
    bool HasAudio = false,
    string? ErrorMessage = null);

/// <summary>
/// Size-reduction-driven GPU-accelerated video trim & transcode service.
/// Automatically balances target bitrate and smart downscaling (never upscales)
/// so exported MP4/MKV files closely match the estimated target size.
/// </summary>
public static class VideoEditService
{
    public static VideoCompressionPlan ComputePlan(
        string sourcePath,
        long sourceSizeBytes,
        double totalDurationSec,
        int srcWidth,
        int srcHeight,
        bool hasAudio,
        double selectedDurationSec,
        VideoCompressionTier tier)
    {
        double safeTotal = Math.Max(0.2, totalDurationSec);
        double safeClip = Math.Clamp(selectedDurationSec, 0.15, safeTotal);
        long trimmedBytes = sourceSizeBytes > 0
            ? Math.Max(1024, (long)Math.Round(sourceSizeBytes * (safeClip / safeTotal)))
            : 0;

        bool isGifSource = Path.GetExtension(sourcePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

        if (isGifSource)
        {
            int? maxH = tier switch
            {
                VideoCompressionTier.Extreme => 480,
                VideoCompressionTier.Medium => 720,
                VideoCompressionTier.Light => 1080,
                _ => null
            };
            var (gw, gh) = ComputeEvenDimensions(srcWidth, srcHeight, maxH);
            int cq = tier switch
            {
                VideoCompressionTier.Original => 19,
                VideoCompressionTier.Light => 24,
                VideoCompressionTier.Extreme => 34,
                _ => 29
            };
            // H.264 compresses GIF dramatically; estimate realistic MP4/MKV bitrate by pixel area & tier
            double areaFactor = (gw * (double)gh) / (1280.0 * 720.0);
            double estKbps = tier switch
            {
                VideoCompressionTier.Original => Math.Clamp(1600 * areaFactor, 300, 6000),
                VideoCompressionTier.Light => Math.Clamp(950 * areaFactor, 220, 3500),
                VideoCompressionTier.Extreme => Math.Clamp(350 * areaFactor, 120, 1200),
                _ => Math.Clamp(600 * areaFactor, 160, 2200)
            };
            long estBytes = Math.Max(4096, (long)Math.Round((estKbps * 1000.0 / 8.0) * safeClip));
            return new VideoCompressionPlan(gw, gh, trimmedBytes, estBytes, TargetVideoKbps: 0, AudioKbps: 0, FallbackCq: cq, IsGifToVideo: true);
        }

        // Video -> Video: size-reduction ratio logic based on actual source bitrate
        double ratio = tier switch
        {
            VideoCompressionTier.Original => 0.97,
            VideoCompressionTier.Light => 0.59,
            VideoCompressionTier.Extreme => 0.20,
            _ => 0.35
        };

        double sourceTotalKbps = trimmedBytes > 0
            ? (trimmedBytes * 8.0) / (safeClip * 1000.0)
            : 4000.0;
        double desiredTotalKbps = Math.Max(135.0, sourceTotalKbps * ratio);

        int audioKbps = 0;
        if (hasAudio)
        {
            int preferredAudio = tier switch
            {
                VideoCompressionTier.Original => 192,
                VideoCompressionTier.Extreme => 96,
                _ => 128
            };
            // Keep audio <= 35% of total budget on very low-bitrate clips (floor 48 kbps)
            audioKbps = Math.Clamp((int)Math.Round(desiredTotalKbps * 0.35), 48, preferredAudio);
        }

        // Balanced single-pass VBR calibration (midpoint between nominal and conservative)
        double rawVideoKbps = Math.Max(115.0, desiredTotalKbps - audioKbps);
        int targetVideoKbps = Math.Max(105, (int)Math.Round(rawVideoKbps * (tier == VideoCompressionTier.Original ? 0.96 : 0.95)));

        // Smart downscale cap only when high resolution would look blocky at the reduced bitrate (never upscales)
        int? smartMaxH = tier switch
        {
            VideoCompressionTier.Original => null,
            VideoCompressionTier.Light => targetVideoKbps < 2100 ? 1080 : 1440,
            VideoCompressionTier.Medium => targetVideoKbps < 1080 ? 720 : 1080,
            VideoCompressionTier.Extreme => targetVideoKbps < 470 ? 480 : 720,
            _ => 1080
        };

        var (outW, outH) = ComputeEvenDimensions(srcWidth, srcHeight, smartMaxH);
        int fallbackCq = tier switch
        {
            VideoCompressionTier.Original => 19,
            VideoCompressionTier.Light => 24,
            VideoCompressionTier.Extreme => 35,
            _ => 29
        };

        // Balanced real-world estimate (midpoint between V1 optimistic & V2 conservative)
        double realisticTotalKbps = (targetVideoKbps * 1.02) + (audioKbps * 1.02);
        long containerOverhead = 8 * 1024;
        long estimatedBytes = Math.Max(4096, (long)Math.Round((realisticTotalKbps * 1000.0 / 8.0) * safeClip) + containerOverhead);

        return new VideoCompressionPlan(
            outW,
            outH,
            trimmedBytes,
            estimatedBytes,
            targetVideoKbps,
            audioKbps,
            fallbackCq,
            IsGifToVideo: false);
    }

    private static (int w, int h) ComputeEvenDimensions(int srcW, int srcH, int? maxHeight)
    {
        if (maxHeight.HasValue && srcH > maxHeight.Value)
        {
            int h = Math.Max(2, maxHeight.Value & ~1);
            int w = Math.Max(2, ((int)Math.Round(srcW * (h / (double)srcH))) & ~1);
            return (w, h);
        }
        return (Math.Max(2, srcW & ~1), Math.Max(2, srcH & ~1));
    }

    public static async Task<VideoEditResult> ExportAsync(
        FfmpegCapabilities caps,
        VideoEditRequest request,
        IProgress<VideoEditProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(caps.ExecutablePath) || !File.Exists(caps.ExecutablePath))
        {
            return new VideoEditResult(false, request.OutputPath, request.TargetFormat, 0, 0, 0, 0, false,
                Loc.T("未找到 FFmpeg。", "FFmpeg not found."));
        }

        try
        {
            progress?.Report(new VideoEditProgress(Loc.T("正在分析素材…", "Analyzing media…"), 5));
            var probe = await GifEncoderService.ProbeVideoAsync(caps.ExecutablePath, request.SourcePath, ct).ConfigureAwait(false);
            long srcBytes = File.Exists(request.SourcePath) ? new FileInfo(request.SourcePath).Length : 0;

            double start = Math.Clamp(request.StartSeconds, 0, Math.Max(0, probe.DurationSeconds - 0.1));
            double end = request.EndSeconds <= 0
                ? probe.DurationSeconds
                : Math.Clamp(request.EndSeconds, start + 0.1, probe.DurationSeconds);
            double clipDuration = Math.Max(0.15, end - start);

            bool exportAudio = probe.HasAudio && request.IncludeAudio;
            var plan = ComputePlan(
                request.SourcePath, srcBytes, probe.DurationSeconds,
                probe.Width, probe.Height, exportAudio,
                clipDuration, request.Tier);

            string? outDir = Path.GetDirectoryName(request.OutputPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            var encoder = FfmpegLocator.ResolveEncoder(EncoderChoice.Auto, caps, out var family);
            bool allowGpu = family != EncoderFamily.CpuX264 && plan.OutputWidth >= 160 && plan.OutputHeight >= 64;

            string fmtLabel = request.TargetFormat == OutputFormat.Mkv ? "MKV" : "MP4";
            progress?.Report(new VideoEditProgress(
                Loc.T($"正在导出 {fmtLabel}（{plan.OutputWidth}×{plan.OutputHeight}）…", $"Exporting {fmtLabel} ({plan.OutputWidth}×{plan.OutputHeight})…"), 12));

            string? err = null;
            if (allowGpu)
            {
                err = await RunFfmpegVideoEncodeAsync(
                    caps.ExecutablePath, request, start, clipDuration, plan, encoder, family, progress, ct).ConfigureAwait(false);
            }

            if (!allowGpu || err != null)
            {
                ct.ThrowIfCancellationRequested();
                if (allowGpu && err != null)
                {
                    progress?.Report(new VideoEditProgress(
                        Loc.T($"硬件编码回退，使用 CPU 导出 {fmtLabel}…", $"Falling back to CPU x264 for {fmtLabel}…"), 15));
                }
                err = await RunFfmpegVideoEncodeAsync(
                    caps.ExecutablePath, request, start, clipDuration, plan, "libx264", EncoderFamily.CpuX264, progress, ct).ConfigureAwait(false);
            }

            if (err != null || !File.Exists(request.OutputPath))
            {
                return new VideoEditResult(false, request.OutputPath, request.TargetFormat, 0, plan.OutputWidth, plan.OutputHeight, clipDuration, false,
                    err ?? Loc.T("视频导出失败。", "Video export failed."));
            }

            long size = new FileInfo(request.OutputPath).Length;
            if (size < 256)
            {
                return new VideoEditResult(false, request.OutputPath, request.TargetFormat, 0, plan.OutputWidth, plan.OutputHeight, clipDuration, false,
                    Loc.T("导出的视频文件为空。", "Exported video file is empty."));
            }

            progress?.Report(new VideoEditProgress(Loc.T("导出完成！", "Export complete!"), 100));
            return new VideoEditResult(true, request.OutputPath, request.TargetFormat, size, plan.OutputWidth, plan.OutputHeight, clipDuration, exportAudio);
        }
        catch (OperationCanceledException)
        {
            TryDeleteQuiet(request.OutputPath);
            return new VideoEditResult(false, request.OutputPath, request.TargetFormat, 0, 0, 0, 0, false,
                Loc.T("已取消导出。", "Export canceled."));
        }
        catch (Exception ex)
        {
            TryDeleteQuiet(request.OutputPath);
            return new VideoEditResult(false, request.OutputPath, request.TargetFormat, 0, 0, 0, 0, false, ex.Message);
        }
    }

    private static async Task<string?> RunFfmpegVideoEncodeAsync(
        string ffmpegExe,
        VideoEditRequest req,
        double startSec,
        double durationSec,
        VideoCompressionPlan plan,
        string encoder,
        EncoderFamily family,
        IProgress<VideoEditProgress>? progress,
        CancellationToken ct)
    {
        bool isGifSource = Path.GetExtension(req.SourcePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);
        string startStr = startSec.ToString("0.###", CultureInfo.InvariantCulture);
        string durStr = durationSec.ToString("0.###", CultureInfo.InvariantCulture);

        string inputArgs = isGifSource
            ? $"-i \"{req.SourcePath}\" -ss {startStr} -t {durStr}"
            : $"-ss {startStr} -i \"{req.SourcePath}\" -t {durStr}";

        string pixFmt = family is EncoderFamily.Qsv or EncoderFamily.Amf ? "nv12" : "yuv420p";
        string vf = $"scale={plan.OutputWidth}:{plan.OutputHeight}:flags=lanczos,format={pixFmt}";

        string videoCodecArgs;
        if (plan.TargetVideoKbps > 0)
        {
            int kbps = plan.TargetVideoKbps;
            int maxKbps = Math.Max(kbps + 35, (int)Math.Round(kbps * 1.16));
            int bufKbps = Math.Max(maxKbps, (int)Math.Round(kbps * 1.45));

            videoCodecArgs = family switch
            {
                EncoderFamily.Nvenc => $"-c:v {encoder} -preset p4 -rc vbr -b:v {kbps}k -maxrate {maxKbps}k -bufsize {bufKbps}k -pix_fmt {pixFmt}",
                EncoderFamily.Amf => $"-c:v {encoder} -quality balanced -rc vbr_latency -b:v {kbps}k -maxrate {maxKbps}k -bufsize {bufKbps}k -pix_fmt {pixFmt}",
                EncoderFamily.Qsv => $"-c:v {encoder} -preset medium -b:v {kbps}k -maxrate {maxKbps}k -bufsize {bufKbps}k -pix_fmt {pixFmt}",
                _ => $"-c:v libx264 -preset fast -b:v {kbps}k -maxrate {maxKbps}k -bufsize {bufKbps}k -pix_fmt yuv420p"
            };
        }
        else
        {
            int cq = plan.FallbackCq;
            videoCodecArgs = family switch
            {
                EncoderFamily.Nvenc => $"-c:v {encoder} -preset p4 -rc vbr -cq {cq} -b:v 0 -pix_fmt {pixFmt}",
                EncoderFamily.Amf => $"-c:v {encoder} -quality balanced -rc cqp -qp_i {cq} -qp_p {cq} -pix_fmt {pixFmt}",
                EncoderFamily.Qsv => $"-c:v {encoder} -preset medium -global_quality {cq} -pix_fmt {pixFmt}",
                _ => $"-c:v libx264 -preset fast -crf {Math.Max(16, cq - 1)} -pix_fmt yuv420p"
            };
        }

        string audioArgs = plan.AudioKbps > 0
            ? $"-map 0:a? -c:a aac -b:a {plan.AudioKbps}k"
            : "-an";

        string muxArgs = req.TargetFormat == OutputFormat.Mp4 ? "-movflags +faststart" : "";
        string args = $"-y -hide_banner -loglevel error -progress pipe:1 -nostats {inputArgs} " +
                      $"-map 0:v:0 {audioArgs} -vf \"{vf}\" {videoCodecArgs} {muxArgs} \"{req.OutputPath}\"";

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        string fmtLabel = req.TargetFormat == OutputFormat.Mkv ? "MKV" : "MP4";
        double totalUs = Math.Max(100_000.0, durationSec * 1_000_000.0);

        try
        {
            while (!proc.StandardOutput.EndOfStream)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) &&
                    us >= 0)
                {
                    double pct = Math.Clamp(12.0 + (us / totalUs) * 85.0, 12.0, 97.0);
                    progress?.Report(new VideoEditProgress(
                        Loc.T($"正在导出 {fmtLabel}（{plan.OutputWidth}×{plan.OutputHeight}）… {(int)Math.Round(pct)}%",
                              $"Exporting {fmtLabel} ({plan.OutputWidth}×{plan.OutputHeight})… {(int)Math.Round(pct)}%"),
                        pct));
                }
            }
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
            catch { }
            throw;
        }

        string err = (await errTask.ConfigureAwait(false)).Trim();
        if (proc.ExitCode != 0)
        {
            LogService.WriteFfmpegError(ffmpegExe, args, err);
            return string.IsNullOrEmpty(err) ? $"FFmpeg exit code {proc.ExitCode}" : err;
        }

        return null;
    }

    private static void TryDeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
