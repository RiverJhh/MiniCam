using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using MiniCam.Models;

namespace MiniCam.Services;

public sealed record VideoProbeInfo(double DurationSeconds, int Width, int Height, bool HasAudio = false, double Fps = 30.0);

public sealed record GifExportRequest(
    string SourceVideoPath,
    string OutputGifPath,
    double StartSeconds,
    double EndSeconds,
    double TargetSizeMb,
    GifCompressionStrategy Strategy,
    bool Loop = true);

public sealed record GifExportProgress(int Attempt, int MaxAttempts, string StatusText, double ProgressPercent);

public sealed record GifExportResult(
    bool Success,
    string OutputPath,
    long SizeBytes,
    int Width,
    int Height,
    int Fps,
    int Colors,
    bool MetTargetSize,
    bool Loop = true,
    string? ErrorMessage = null);

/// <summary>
/// Intelligent FFmpeg-powered GIF encoder that trims and automatically converges output size
/// within a user-specified MB budget using palettegen/paletteuse adaptive multi-attempt search.
/// </summary>
public static class GifEncoderService
{
    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)",
        RegexOptions.Compiled);

    private static readonly Regex VideoStreamSizeRegex = new(
        @"Stream\s+#\d+:\d+.*?Video:.*?,\s*(\d{2,5})x(\d{2,5})(?:[\s,\[]|$)",
        RegexOptions.Compiled);

    private static readonly Regex AudioStreamRegex = new(
        @"Stream\s+#\d+:\d+[^\r\n]*Audio:",
        RegexOptions.Compiled);

    private static readonly Regex VideoFpsRegex = new(
        @"Stream\s+#\d+:\d+[^\r\n]*Video:[^\r\n]*?,\s*(\d+(?:\.\d+)?)\s*fps",
        RegexOptions.Compiled);

    private sealed record AttemptParams(int MaxWidth, int Fps, int Colors, int BayerScale)
    {
        // BayerScale 2..5 -> bayer:bayer_scale=N; BayerScale >= 6 -> none
        public string DitherArg => BayerScale >= 6 ? "none" : $"bayer:bayer_scale={Math.Clamp(BayerScale, 2, 5)}";
    }

    private sealed record AttemptOutcome(
        string TempPath,
        long SizeBytes,
        int OutWidth,
        int OutHeight,
        AttemptParams Params);

    /// <summary>
    /// Probes video duration and dimensions using ffmpeg.exe directly (no ffprobe.exe dependency).
    /// </summary>
    public static async Task<VideoProbeInfo> ProbeVideoAsync(string ffmpegExe, string videoPath, CancellationToken ct = default)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                Arguments = $"-hide_banner -i \"{videoPath}\"",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1000);
            }
            catch { }
            throw;
        }
        string stderr = await stderrTask.ConfigureAwait(false);

        double duration = 0;
        var dm = DurationRegex.Match(stderr);
        if (dm.Success)
        {
            int hh = int.Parse(dm.Groups[1].Value, CultureInfo.InvariantCulture);
            int mm = int.Parse(dm.Groups[2].Value, CultureInfo.InvariantCulture);
            double ss = double.Parse(dm.Groups[3].Value, CultureInfo.InvariantCulture);
            duration = hh * 3600.0 + mm * 60.0 + ss;
        }

        int width = 1280;
        int height = 720;
        var sm = VideoStreamSizeRegex.Match(stderr);
        if (sm.Success)
        {
            width = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
            height = int.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        bool hasAudio = AudioStreamRegex.IsMatch(stderr);
        double fps = 30.0;
        var fm = VideoFpsRegex.Match(stderr);
        if (fm.Success && double.TryParse(fm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFps) && parsedFps > 0.5)
        {
            fps = Math.Clamp(parsedFps, 1.0, 240.0);
        }

        if ((duration <= 0.05 || !sm.Success) &&
            Path.GetExtension(videoPath).Equals(".gif", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(videoPath))
        {
            var gifInfo = ProbeGifDimensionsAndDuration(videoPath);
            if (gifInfo != null)
            {
                if (duration <= 0.05) duration = gifInfo.DurationSeconds;
                if (!sm.Success)
                {
                    width = gifInfo.Width;
                    height = gifInfo.Height;
                }
            }
        }

        return new VideoProbeInfo(Math.Max(0.1, duration), Math.Max(32, width), Math.Max(32, height), hasAudio, fps);
    }

    private static VideoProbeInfo? ProbeGifDimensionsAndDuration(string gifPath)
    {
        try
        {
            using var fs = new FileStream(gifPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var bmp = new Bitmap(fs);
            int w = bmp.Width;
            int h = bmp.Height;
            int count = bmp.GetFrameCount(FrameDimension.Time);
            double totalMs = 0;

            const int PropertyTagFrameDelay = 0x5100;
            if (count > 1 && bmp.PropertyIdList.Contains(PropertyTagFrameDelay))
            {
                var prop = bmp.GetPropertyItem(PropertyTagFrameDelay);
                if (prop?.Value != null)
                {
                    int n = Math.Min(count, prop.Value.Length / 4);
                    for (int i = 0; i < n; i++)
                    {
                        int cs = BitConverter.ToInt32(prop.Value, i * 4);
                        totalMs += cs >= 2 ? cs * 10 : 100;
                    }
                }
            }
            if (totalMs <= 0) totalMs = Math.Max(100, count * 100.0);
            return new VideoProbeInfo(totalMs / 1000.0, w, h);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<GifExportResult> ExportToTargetSizeAsync(
        string ffmpegExe,
        GifExportRequest request,
        IProgress<GifExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        const int maxAttempts = 5;
        string workDir = Path.Combine(Path.GetTempPath(), "MiniCam", $"gif_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            var probe = await ProbeVideoAsync(ffmpegExe, request.SourceVideoPath, ct).ConfigureAwait(false);
            double start = Math.Clamp(request.StartSeconds, 0, Math.Max(0, probe.DurationSeconds - 0.1));
            double end = request.EndSeconds <= 0
                ? probe.DurationSeconds
                : Math.Clamp(request.EndSeconds, start + 0.1, probe.DurationSeconds);
            double clipDuration = Math.Max(0.15, end - start);

            long targetBytes = (long)Math.Round(Math.Clamp(request.TargetSizeMb, 0.3, 500.0) * 1024.0 * 1024.0);
            var current = EstimateInitialParams(probe.Width, clipDuration, targetBytes, request.Strategy);

            AttemptOutcome? bestUnderTarget = null;
            AttemptOutcome? smallestAny = null;
            var triedSignatures = new HashSet<string>();

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                current = SanitizeParams(current, probe.Width);
                string sig = $"{current.MaxWidth}x{current.Fps}x{current.Colors}x{current.BayerScale}";
                if (!triedSignatures.Add(sig))
                    break;

                int estW = Math.Min(probe.Width, current.MaxWidth) & ~1;
                int estH = Math.Max(2, (int)Math.Round(probe.Height * (estW / (double)probe.Width)) & ~1);

                progress?.Report(new GifExportProgress(
                    attempt,
                    maxAttempts,
                    Loc.T(
                        $"第 {attempt} 轮智能压缩：{estW}×{estH} · {current.Fps}fps · {current.Colors}色…",
                        $"Pass {attempt}: {estW}×{estH} · {current.Fps}fps · {current.Colors} colors…"),
                    Math.Min(92.0, (attempt - 0.5) / maxAttempts * 95.0)));

                string tempGif = Path.Combine(workDir, $"try_{attempt}.gif");
                var err = await RunFfmpegGifEncodeAsync(
                    ffmpegExe,
                    request.SourceVideoPath,
                    tempGif,
                    start,
                    clipDuration,
                    current,
                    request.Loop,
                    ct).ConfigureAwait(false);

                if (err != null || !File.Exists(tempGif))
                {
                    return new GifExportResult(false, string.Empty, 0, 0, 0, 0, 0, false, request.Loop,
                        err ?? Loc.T("GIF 编码失败。", "GIF encoding failed."));
                }

                long bytes = new FileInfo(tempGif).Length;
                var outcome = new AttemptOutcome(tempGif, bytes, estW, estH, current);

                if (smallestAny == null || bytes < smallestAny.SizeBytes)
                {
                    smallestAny = outcome;
                }

                double ratio = bytes / (double)targetBytes;

                if (bytes <= targetBytes)
                {
                    if (bestUnderTarget == null || IsHigherQuality(outcome, bestUnderTarget, request.Strategy))
                    {
                        bestUnderTarget = outcome;
                    }

                    // Sweet spot reached (>= 65% of target budget) or already maxed out source quality
                    bool atQualityCeiling = estW >= probe.Width &&
                                            current.Fps >= GetMaxFps(request.Strategy) &&
                                            current.Colors >= 256 &&
                                            current.BayerScale <= 2;

                    if (ratio >= 0.65 || atQualityCeiling || attempt >= maxAttempts)
                    {
                        break;
                    }

                    // Plenty of unused MB budget: upgrade quality to fill user's target nicely
                    current = ComputeUpgradedParams(current, ratio, probe.Width, request.Strategy);
                }
                else
                {
                    if (attempt >= maxAttempts)
                        break;

                    // Overshot target MB: shrink toward ~88% of target so next attempt lands safely under limit
                    current = ComputeShrunkParams(current, ratio, attempt, probe.Width, request.Strategy);
                }
            }

            var chosen = bestUnderTarget ?? smallestAny;
            if (chosen == null || !File.Exists(chosen.TempPath))
            {
                return new GifExportResult(false, string.Empty, 0, 0, 0, 0, 0, false, request.Loop,
                    Loc.T("未能生成有效的 GIF 文件。", "Failed to produce a valid GIF file."));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(request.OutputGifPath)!);
            File.Move(chosen.TempPath, request.OutputGifPath, overwrite: true);

            progress?.Report(new GifExportProgress(maxAttempts, maxAttempts,
                Loc.T("GIF 导出完成！", "GIF export complete!"), 100.0));

            return new GifExportResult(
                Success: true,
                OutputPath: request.OutputGifPath,
                SizeBytes: chosen.SizeBytes,
                Width: chosen.OutWidth,
                Height: chosen.OutHeight,
                Fps: chosen.Params.Fps,
                Colors: chosen.Params.Colors,
                MetTargetSize: chosen.SizeBytes <= targetBytes,
                Loop: request.Loop);
        }
        catch (OperationCanceledException)
        {
            return new GifExportResult(false, string.Empty, 0, 0, 0, 0, 0, false, request.Loop,
                Loc.T("已取消导出。", "Export canceled."));
        }
        catch (Exception ex)
        {
            return new GifExportResult(false, string.Empty, 0, 0, 0, 0, 0, false, request.Loop, ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup failures
            }
        }
    }

    private static int GetMaxFps(GifCompressionStrategy strategy) =>
        strategy == GifCompressionStrategy.SmoothnessFirst ? 24 : 18;

    private static AttemptParams EstimateInitialParams(
        int srcWidth, double durationSec, long targetBytes, GifCompressionStrategy strategy)
    {
        double mbPerSec = (targetBytes / (1024.0 * 1024.0)) / Math.Max(0.3, durationSec);

        if (strategy == GifCompressionStrategy.SmoothnessFirst)
        {
            return mbPerSec switch
            {
                >= 2.2 => new AttemptParams(Math.Min(srcWidth, 1080), 20, 256, 3),
                >= 1.2 => new AttemptParams(Math.Min(srcWidth, 880), 18, 256, 3),
                >= 0.65 => new AttemptParams(Math.Min(srcWidth, 720), 15, 256, 4),
                >= 0.35 => new AttemptParams(Math.Min(srcWidth, 580), 14, 192, 4),
                >= 0.18 => new AttemptParams(Math.Min(srcWidth, 480), 12, 128, 5),
                _ => new AttemptParams(Math.Min(srcWidth, 380), 10, 96, 5)
            };
        }

        // ClarityFirst (default): preserve sharp width & colors, use moderate FPS
        return mbPerSec switch
        {
            >= 2.2 => new AttemptParams(Math.Min(srcWidth, 1440), 15, 256, 3),
            >= 1.2 => new AttemptParams(Math.Min(srcWidth, 1152), 12, 256, 3),
            >= 0.65 => new AttemptParams(Math.Min(srcWidth, 960), 10, 256, 4),
            >= 0.35 => new AttemptParams(Math.Min(srcWidth, 800), 9, 224, 4),
            >= 0.18 => new AttemptParams(Math.Min(srcWidth, 640), 8, 160, 5),
            _ => new AttemptParams(Math.Min(srcWidth, 500), 6, 112, 5)
        };
    }

    private static AttemptParams ComputeUpgradedParams(
        AttemptParams cur, double ratio, int srcWidth, GifCompressionStrategy strategy)
    {
        // Aim for ~84% of target budget on upgrade so we rarely overshoot
        double gain = Math.Clamp(0.84 / Math.Max(0.12, ratio), 1.12, 2.4);
        int maxFps = GetMaxFps(strategy);

        int newW = cur.MaxWidth;
        int newFps = cur.Fps;
        int newColors = cur.Colors < 256 ? 256 : cur.Colors;
        int newBayer = cur.BayerScale > 3 ? 3 : 2;

        if (strategy == GifCompressionStrategy.ClarityFirst)
        {
            if (newW < srcWidth)
            {
                double wScale = Math.Min(1.42, Math.Sqrt(gain));
                newW = Math.Min(srcWidth, (int)Math.Round(cur.MaxWidth * wScale) & ~1);
                if (newW == cur.MaxWidth && newW < srcWidth)
                    newW = Math.Min(srcWidth, cur.MaxWidth + 64);
                gain /= Math.Pow(newW / (double)Math.Max(1, cur.MaxWidth), 1.8);
            }
            if (gain > 1.15 && newFps < maxFps)
            {
                newFps = Math.Clamp((int)Math.Round(cur.Fps * Math.Min(1.4, gain)), cur.Fps + 1, maxFps);
            }
        }
        else
        {
            if (newFps < maxFps)
            {
                newFps = Math.Clamp((int)Math.Round(cur.Fps * Math.Min(1.45, gain)), cur.Fps + 2, maxFps);
                gain /= (newFps / (double)Math.Max(1, cur.Fps));
            }
            if (gain > 1.12 && newW < srcWidth)
            {
                double wScale = Math.Min(1.38, Math.Sqrt(gain));
                newW = Math.Min(srcWidth, (int)Math.Round(cur.MaxWidth * wScale) & ~1);
            }
        }

        return new AttemptParams(newW, newFps, newColors, newBayer);
    }

    private static AttemptParams ComputeShrunkParams(
        AttemptParams cur, double ratio, int attempt, int srcWidth, GifCompressionStrategy strategy)
    {
        // Need to reduce file size by factor (0.86 / ratio) < 1.0
        double needFactor = Math.Clamp(0.86 / Math.Max(1.01, ratio), 0.15, 0.90);

        int newW = cur.MaxWidth;
        int newFps = cur.Fps;
        int newColors = cur.Colors;
        int newBayer = cur.BayerScale;

        if (strategy == GifCompressionStrategy.ClarityFirst)
        {
            // Step 1: Lower FPS first to preserve sharp resolution
            int fpsFloor = attempt >= 3 ? 5 : 7;
            if (newFps > fpsFloor)
            {
                int targetFps = Math.Clamp((int)Math.Floor(newFps * Math.Max(0.55, needFactor)), fpsFloor, newFps - 1);
                double fpsContrib = targetFps / (double)newFps;
                newFps = targetFps;
                needFactor = Math.Min(0.95, needFactor / fpsContrib);
            }

            // Step 2: Mildly increase Bayer scale / reduce colors if needed
            if (needFactor < 0.88 && newBayer < 5)
            {
                newBayer++;
                needFactor /= 0.90;
            }
            if (needFactor < 0.82 && newColors > 96)
            {
                newColors = newColors > 192 ? 160 : (newColors > 128 ? 112 : 80);
                needFactor /= 0.88;
            }

            // Step 3: Scale resolution width proportionally by sqrt(remaining needFactor)
            if (needFactor < 0.96 && newW > 240)
            {
                double wScale = Math.Clamp(Math.Sqrt(needFactor), 0.45, 0.94);
                int scaledW = ((int)Math.Round(newW * wScale)) & ~1;
                newW = Math.Clamp(Math.Min(scaledW, newW - 24), 240, srcWidth);
            }

            // Step 4: Last-resort extreme push on final attempt
            if (attempt >= 3 && ratio > 1.35)
            {
                newColors = Math.Min(newColors, 64);
                newBayer = 6; // dither=none
            }
        }
        else
        {
            // SmoothnessFirst: shrink resolution width first while preserving fluid FPS >= 12
            if (newBayer < 5)
            {
                newBayer++;
                needFactor /= 0.90;
            }
            if (needFactor < 0.85 && newColors > 96)
            {
                newColors = newColors > 192 ? 160 : (newColors > 128 ? 112 : 80);
                needFactor /= 0.88;
            }

            if (needFactor < 0.96 && newW > 240)
            {
                double wScale = Math.Clamp(Math.Sqrt(needFactor), 0.42, 0.94);
                int scaledW = ((int)Math.Round(newW * wScale)) & ~1;
                int minPreferredW = attempt >= 3 ? 240 : 320;
                newW = Math.Clamp(Math.Min(scaledW, newW - 24), minPreferredW, srcWidth);
                double areaContrib = Math.Pow(newW / (double)Math.Max(1, cur.MaxWidth), 1.85);
                needFactor = Math.Min(0.95, needFactor / Math.Max(0.25, areaContrib));
            }

            int fpsFloor = attempt >= 3 ? 7 : 10;
            if (needFactor < 0.88 && newFps > fpsFloor)
            {
                newFps = Math.Clamp((int)Math.Floor(newFps * Math.Max(0.65, needFactor)), fpsFloor, newFps - 1);
            }

            if (attempt >= 3 && ratio > 1.35)
            {
                newColors = Math.Min(newColors, 64);
                newBayer = 6;
            }
        }

        return new AttemptParams(newW, newFps, newColors, newBayer);
    }

    private static AttemptParams SanitizeParams(AttemptParams p, int srcWidth)
    {
        int maxAllowedW = Math.Max(64, srcWidth & ~1);
        int w = Math.Clamp(p.MaxWidth & ~1, Math.Min(240, maxAllowedW), maxAllowedW);
        int fps = Math.Clamp(p.Fps, 5, 25);
        int colors = Math.Clamp(p.Colors, 32, 256);
        int bayer = Math.Clamp(p.BayerScale, 2, 6);
        return new AttemptParams(w, fps, colors, bayer);
    }

    private static bool IsHigherQuality(AttemptOutcome candidate, AttemptOutcome existing, GifCompressionStrategy strategy)
    {
        // Prefer larger valid file that uses more of the user's MB budget cleanly
        double scoreCand = strategy == GifCompressionStrategy.ClarityFirst
            ? (candidate.OutWidth * 2.0) + (candidate.Params.Fps * 28.0) + candidate.Params.Colors
            : (candidate.Params.Fps * 70.0) + candidate.OutWidth + candidate.Params.Colors;

        double scoreExist = strategy == GifCompressionStrategy.ClarityFirst
            ? (existing.OutWidth * 2.0) + (existing.Params.Fps * 28.0) + existing.Params.Colors
            : (existing.Params.Fps * 70.0) + existing.OutWidth + existing.Params.Colors;

        return scoreCand > scoreExist || (Math.Abs(scoreCand - scoreExist) < 1.0 && candidate.SizeBytes > existing.SizeBytes);
    }

    private static async Task<string?> RunFfmpegGifEncodeAsync(
        string ffmpegExe,
        string srcVideoPath,
        string outputGifPath,
        double startSec,
        double durationSec,
        AttemptParams p,
        bool loop,
        CancellationToken ct)
    {
        string startStr = startSec.ToString("0.###", CultureInfo.InvariantCulture);
        string durStr = durationSec.ToString("0.###", CultureInfo.InvariantCulture);
        int loopFlag = loop ? 0 : -1;
        string filter = $"setpts=PTS-STARTPTS,fps={p.Fps},scale='min({p.MaxWidth},iw)':-2:flags=lanczos,split[s0][s1];" +
                        $"[s0]palettegen=max_colors={p.Colors}:stats_mode=diff[p];" +
                        $"[s1][p]paletteuse=dither={p.DitherArg}:diff_mode=rectangle";

        bool isGifSource = Path.GetExtension(srcVideoPath).Equals(".gif", StringComparison.OrdinalIgnoreCase);
        string inputArgs = isGifSource
            ? $"-i \"{srcVideoPath}\" -ss {startStr} -t {durStr}"
            : $"-ss {startStr} -t {durStr} -i \"{srcVideoPath}\"";

        string args = $"-y -hide_banner -loglevel error {inputArgs} " +
                      $"-filter_complex \"{filter}\" -loop {loopFlag} \"{outputGifPath}\"";

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                Arguments = args,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        var errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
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
}
