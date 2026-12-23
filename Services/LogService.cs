using System.IO;
using System.Text;

namespace MiniCam.Services;

/// <summary>
/// Size-bounded diagnostics logger and startup temp-file janitor so MiniCam never accumulates disk junk.
/// </summary>
public static class LogService
{
    private const long MaxLogBytes = 256 * 1024;  // Hard cap: 256 KB per log file
    private const int KeepTailBytes = 128 * 1024; // Trim to newest 128 KB when cap is exceeded
    private static readonly object LogLock = new();

    private static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MiniCam");

    public static void WriteCrash(string source, Exception ex)
    {
        AppendBounded("crash.log", $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}");
    }

    public static void WriteFfmpegError(string exePath, string arguments, string stderr)
    {
        AppendBounded("ffmpeg_error.log",
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] EXE={exePath}{Environment.NewLine}ARGS={arguments}{Environment.NewLine}{stderr}{Environment.NewLine}---{Environment.NewLine}");
    }

    /// <summary>
    /// Cleans up orphaned recording segments or aborted FFmpeg downloads left over from crashes/power loss.
    /// Safe to run at startup because MiniCam enforces single-instance execution.
    /// </summary>
    public static void CleanupStaleTempFilesAsync()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var tempRoot = Path.GetTempPath();

                var miniCamTempDir = Path.Combine(tempRoot, "MiniCam");
                if (Directory.Exists(miniCamTempDir))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(miniCamTempDir))
                    {
                        try
                        {
                            if (Directory.Exists(entry))
                                Directory.Delete(entry, recursive: true);
                            else
                                File.Delete(entry);
                        }
                        catch { }
                    }
                }

                foreach (var zip in Directory.EnumerateFiles(tempRoot, "MiniCam_ffmpeg_*.zip"))
                {
                    try { File.Delete(zip); } catch { }
                }

                if (Directory.Exists(FfmpegLocator.ManagedToolsDirectory))
                {
                    foreach (var tmpExe in Directory.EnumerateFiles(FfmpegLocator.ManagedToolsDirectory, "ffmpeg_tmp_*.exe"))
                    {
                        try { File.Delete(tmpExe); } catch { }
                    }
                }
            }
            catch
            {
                // Ignore transient filesystem errors
            }
        });
    }

    private static void AppendBounded(string fileName, string content)
    {
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                var path = Path.Combine(AppDataDir, fileName);

                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                {
                    TrimToTail(path, KeepTailBytes);
                }

                File.AppendAllText(path, content, new UTF8Encoding(false));
            }
            catch
            {
                // Ignore logging IO failures
            }
        }
    }

    private static void TrimToTail(string path, int tailBytes)
    {
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length <= tailBytes) return;

            int start = data.Length - tailBytes;
            // Advance to next newline so we don't split a UTF-8 char or line in half
            while (start < data.Length && data[start] != (byte)'\n')
                start++;
            if (start < data.Length) start++;

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            fs.Write(data, start, data.Length - start);
        }
        catch
        {
            try { File.Delete(path); } catch { }
        }
    }
}
