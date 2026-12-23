using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace MiniCam.Services;

public sealed record FfmpegInstallProgress(double Percent, string StatusText);

public static class FfmpegInstallerService
{
    private static readonly string[] DownloadUrls =
    [
        "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip"
    ];

    public static async Task<string> DownloadAndInstallAsync(
        IProgress<FfmpegInstallProgress>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(FfmpegLocator.ManagedToolsDirectory);
        string tempZip = Path.Combine(Path.GetTempPath(), $"MiniCam_ffmpeg_{Guid.NewGuid():N}.zip");
        string tempExe = Path.Combine(FfmpegLocator.ManagedToolsDirectory, $"ffmpeg_tmp_{Guid.NewGuid():N}.exe");

        try
        {
            Exception? lastError = null;
            bool downloaded = false;

            using var http = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MiniCam/1.0");

            for (int i = 0; i < DownloadUrls.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string url = DownloadUrls[i];
                string sourceName = i == 0
                    ? Loc.T("官方源 (gyan.dev)", "official mirror (gyan.dev)")
                    : Loc.T("备用源 (GitHub)", "fallback mirror (GitHub)");

                try
                {
                    progress?.Report(new FfmpegInstallProgress(0, Loc.T($"正在连接{sourceName}…", $"Connecting to {sourceName}…")));
                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();

                    long? totalBytes = resp.Content.Headers.ContentLength;
                    await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                    await using var fileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                    var buffer = new byte[81920];
                    long totalRead = 0;
                    var sw = Stopwatch.StartNew();
                    var lastReport = TimeSpan.Zero;

                    int read;
                    while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                        totalRead += read;

                        if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(120))
                        {
                            lastReport = sw.Elapsed;
                            double mbRead = totalRead / (1024.0 * 1024.0);
                            double speedMb = sw.Elapsed.TotalSeconds > 0.2 ? mbRead / sw.Elapsed.TotalSeconds : 0;

                            if (totalBytes.HasValue && totalBytes.Value > 0)
                            {
                                double mbTotal = totalBytes.Value / (1024.0 * 1024.0);
                                double pct = Math.Min(90.0, (double)totalRead / totalBytes.Value * 90.0);
                                progress?.Report(new FfmpegInstallProgress(
                                    pct,
                                    Loc.T(
                                        $"正在下载 {mbRead:F1} / {mbTotal:F1} MB ({pct / 0.9:F0}%) · {speedMb:F1} MB/s",
                                        $"Downloading {mbRead:F1} / {mbTotal:F1} MB ({pct / 0.9:F0}%) · {speedMb:F1} MB/s")));
                            }
                            else
                            {
                                progress?.Report(new FfmpegInstallProgress(45,
                                    Loc.T($"正在下载 {mbRead:F1} MB · {speedMb:F1} MB/s", $"Downloading {mbRead:F1} MB · {speedMb:F1} MB/s")));
                            }
                        }
                    }

                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            if (!downloaded)
            {
                throw new InvalidOperationException(Loc.T(
                    $"无法下载 FFmpeg：{lastError?.Message ?? "网络连接失败"}",
                    $"Failed to download FFmpeg: {lastError?.Message ?? "Network error"}"));
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report(new FfmpegInstallProgress(92, Loc.T("正在解压 ffmpeg.exe（仅提取核心文件）…", "Extracting ffmpeg.exe…")));

            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(tempZip);
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase));

                if (entry == null)
                    throw new InvalidOperationException(Loc.T("下载的压缩包中未找到 ffmpeg.exe。", "ffmpeg.exe was not found in the downloaded archive."));

                entry.ExtractToFile(tempExe, overwrite: true);
            }, ct);

            string targetExe = FfmpegLocator.ManagedFfmpegPath;
            File.Move(tempExe, targetExe, overwrite: true);

            progress?.Report(new FfmpegInstallProgress(100, Loc.T("安装完成，可以开始录屏了！", "Installation complete. Ready to record!")));
            return targetExe;
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
        }
    }

    public static string InstallFromLocalFile(string sourceExePath)
    {
        if (!File.Exists(sourceExePath))
            throw new FileNotFoundException("未找到指定的 ffmpeg.exe 文件。", sourceExePath);

        Directory.CreateDirectory(FfmpegLocator.ManagedToolsDirectory);
        string targetExe = FfmpegLocator.ManagedFfmpegPath;
        if (!string.Equals(Path.GetFullPath(sourceExePath), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourceExePath, targetExe, overwrite: true);
        }
        return targetExe;
    }
}
