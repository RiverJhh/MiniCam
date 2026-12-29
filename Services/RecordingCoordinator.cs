using System.Diagnostics;
using System.IO;
using System.Text;
using MiniCam.Models;
using MiniCam.Native;

namespace MiniCam.Services;

public sealed record RegionCaptureRect(int PhysicalLeft, int PhysicalTop, int PhysicalWidth, int PhysicalHeight);

public sealed class RecordingCoordinator : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly MonitorService _monitorService;
    private readonly AudioCaptureService _audioService;

    private FfmpegCapabilities _ffmpegCaps;
    private Process? _ffmpegProcess;
    private WgcWindowCaptureService? _wgcCapture;
    private CancellationTokenSource? _segmentCts;
    private readonly StringBuilder _ffmpegStderr = new();

    private readonly List<string> _segments = new();
    private string? _sessionTempDir;
    private string? _finalOutputPath;
    private string _activeExtension = "mp4";
    private RegionCaptureRect? _activeRegion;
    private WindowTarget? _activeWindow;
    private MonitorInfo? _activeMonitor;
    private RecordingMode _activeMode;
    private bool _activeSegmentUsesWgc;
    private bool _activeSegmentUsedDda;
    private volatile bool _activeSegmentGotFirstFrame;
    private bool _ddaStalledInSession;
    private string _lastFfmpegArgs = string.Empty;

    private readonly Stopwatch _segmentStopwatch = new();
    private TimeSpan _accumulatedDuration = TimeSpan.Zero;
    private readonly SemaphoreSlim _opLock = new(1, 1);

    public RecordingState State { get; private set; } = RecordingState.Idle;
    public FfmpegCapabilities FfmpegCapabilities => _ffmpegCaps;
    public TimeSpan Elapsed => State == RecordingState.Recording
        ? _accumulatedDuration + _segmentStopwatch.Elapsed
        : _accumulatedDuration;

    public event Action<RecordingState>? StateChanged;
    public event Action<string>? RecordingCompleted;
    public event Action<string>? ErrorOccurred;

    public RecordingCoordinator(
        SettingsService settingsService,
        MonitorService monitorService,
        AudioCaptureService audioService)
    {
        _settingsService = settingsService;
        _monitorService = monitorService;
        _audioService = audioService;
        _ffmpegCaps = FfmpegLocator.ProbeCapabilities();
    }

    public void RefreshFfmpegCapabilities()
    {
        _ffmpegCaps = FfmpegLocator.ProbeCapabilities();
    }

    public async Task StartAsync(MonitorInfo? monitor, RegionCaptureRect? region, WindowTarget? window)
    {
        await _opLock.WaitAsync();
        try
        {
            if (State != RecordingState.Idle) return;

            if (string.IsNullOrEmpty(_ffmpegCaps.ExecutablePath) || !File.Exists(_ffmpegCaps.ExecutablePath))
            {
                _ffmpegCaps = FfmpegLocator.ProbeCapabilities();
                if (string.IsNullOrEmpty(_ffmpegCaps.ExecutablePath))
                {
                    RaiseError(Loc.T("未找到 FFmpeg，请确认系统已安装 ffmpeg 并加入 PATH。", "FFmpeg not found. Please install FFmpeg first."));
                    return;
                }
            }

            var s = _settingsService.Settings;
            Directory.CreateDirectory(s.OutputDirectory);

            _activeMode = s.Mode;
            _activeMonitor = monitor ?? _monitorService.GetMonitors().First();
            _activeRegion = region;
            _activeWindow = window;

            if (_activeMode == RecordingMode.Window && (_activeWindow == null || _activeWindow.Hwnd == nint.Zero))
            {
                RaiseError(Loc.T("请先点击窗口模式选择一个目标窗口。", "Please select a target window first."));
                return;
            }

            _activeExtension = s.OutputFormat == OutputFormat.Mkv ? "mkv" : "mp4";
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            _finalOutputPath = Path.Combine(s.OutputDirectory, $"MiniCam_{timestamp}.{_activeExtension}");
            _sessionTempDir = Path.Combine(Path.GetTempPath(), "MiniCam", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_sessionTempDir);

            _segments.Clear();
            _accumulatedDuration = TimeSpan.Zero;

            await StartNewSegmentInternalAsync();
            SetState(RecordingState.Recording);
        }
        catch (Exception ex)
        {
            CleanupFailedSession();
            SetState(RecordingState.Idle);
            RaiseError(Loc.T($"启动录制失败：{ex.Message}", $"Failed to start recording: {ex.Message}"));
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task PauseAsync()
    {
        await _opLock.WaitAsync();
        try
        {
            if (State != RecordingState.Recording) return;
            _accumulatedDuration += _segmentStopwatch.Elapsed;
            _segmentStopwatch.Reset();

            await StopCurrentSegmentInternalAsync();
            SetState(RecordingState.Paused);
        }
        catch (Exception ex)
        {
            RaiseError(Loc.T($"暂停录制时出错：{ex.Message}", $"Pause failed: {ex.Message}"));
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task ResumeAsync()
    {
        await _opLock.WaitAsync();
        try
        {
            if (State != RecordingState.Paused) return;
            await StartNewSegmentInternalAsync();
            SetState(RecordingState.Recording);
        }
        catch (Exception ex)
        {
            RaiseError(Loc.T($"继续录制失败：{ex.Message}", $"Resume failed: {ex.Message}"));
            SetState(RecordingState.Paused);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _opLock.WaitAsync();
        try
        {
            if (State != RecordingState.Recording && State != RecordingState.Paused) return;

            if (State == RecordingState.Recording)
            {
                _accumulatedDuration += _segmentStopwatch.Elapsed;
                _segmentStopwatch.Reset();
            }

            SetState(RecordingState.Finalizing);
            await StopCurrentSegmentInternalAsync();

            var validSegments = _segments.Where(p => File.Exists(p) && new FileInfo(p).Length > 1024).ToList();
            if (validSegments.Count == 0 || string.IsNullOrEmpty(_finalOutputPath))
            {
                if (_activeSegmentUsedDda && !_activeSegmentGotFirstFrame)
                {
                    _ddaStalledInSession = true;
                }
                string fullErr;
                lock (_ffmpegStderr) { fullErr = _ffmpegStderr.ToString(); }
                LogFfmpegFailure(_ffmpegCaps.ExecutablePath, _lastFfmpegArgs,
                    string.IsNullOrWhiteSpace(fullErr) ? "(no stderr; 0-byte or missing segment)" : fullErr);
                var errTail = ExtractLastErrorLine(fullErr);
                CleanupTempDir();
                SetState(RecordingState.Idle);
                RaiseError(string.IsNullOrEmpty(errTail)
                    ? Loc.T("未能生成有效的视频文件。", "No valid video output was produced.")
                    : Loc.T($"录制异常结束：{errTail}", $"Recording stopped unexpectedly: {errTail}"));
                return;
            }

            if (validSegments.Count == 1)
            {
                File.Move(validSegments[0], _finalOutputPath, overwrite: true);
            }
            else
            {
                await ConcatSegmentsAsync(validSegments, _finalOutputPath);
            }

            var savedPath = _finalOutputPath;
            CleanupTempDir();
            _accumulatedDuration = TimeSpan.Zero;
            SetState(RecordingState.Idle);
            RecordingCompleted?.Invoke(savedPath);
        }
        catch (Exception ex)
        {
            CleanupTempDir();
            SetState(RecordingState.Idle);
            RaiseError(Loc.T($"保存视频失败：{ex.Message}", $"Failed to save recording: {ex.Message}"));
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task StartNewSegmentInternalAsync()
    {
        // Under RDP (Microsoft Remote Display Adapter), ddagrab opens without error yet emits 0 frames forever.
        // Skip ddagrab proactively in remote sessions (or after a confirmed 0-frame stall) and go straight to gdigrab.
        bool isRemoteSession = Win32.GetSystemMetrics(Win32.SM_REMOTESESSION) != 0;
        bool canTryDda = _activeMode != RecordingMode.Window &&
                         _ffmpegCaps.HasDdaGrab &&
                         !isRemoteSession &&
                         !_ddaStalledInSession;

        if (!canTryDda)
        {
            await StartSegmentCoreAsync(forceGdiFallback: true);
            return;
        }

        try
        {
            await StartSegmentCoreAsync(forceGdiFallback: false);
        }
        catch (Exception ddaEx) when (_ffmpegCaps.HasGdiGrab)
        {
            // Automatic fallback from ddagrab to gdigrab (e.g. hybrid GPU mismatch or unsupported output)
            CleanupSegmentResources();
            string ddaStderr;
            lock (_ffmpegStderr) { ddaStderr = _ffmpegStderr.ToString(); }
            LogFfmpegFailure("ddagrab failed, retrying with gdigrab", _lastFfmpegArgs, ddaEx.Message + "\n" + ddaStderr);
            if (_segments.Count > 0)
            {
                try { if (File.Exists(_segments[^1])) File.Delete(_segments[^1]); } catch { }
                _segments.RemoveAt(_segments.Count - 1);
            }
            await StartSegmentCoreAsync(forceGdiFallback: true);
        }
    }

    private async Task StartSegmentCoreAsync(bool forceGdiFallback)
    {
        var s = _settingsService.Settings;
        var segPath = Path.Combine(_sessionTempDir!, $"part_{_segments.Count + 1:D3}.{_activeExtension}");
        _segments.Add(segPath);
        lock (_ffmpegStderr) { _ffmpegStderr.Clear(); }
        _segmentCts = new CancellationTokenSource();

        // Prepare audio named pipes BEFORE spawning FFmpeg
        uint? targetAudioPid = (_activeMode == RecordingMode.Window &&
                                s.CaptureTargetWindowAudioOnly &&
                                _activeWindow != null &&
                                _activeWindow.ProcessId != 0)
            ? _activeWindow.ProcessId
            : null;

        var (sysPipe, micPipe) = _audioService.PrepareRecordingChannels(
            s.RecordSystemAudio, s.SystemAudioDeviceId, s.SystemAudioVolume,
            s.RecordMicrophone, s.MicrophoneDeviceId, s.MicrophoneVolume,
            targetAudioPid);

        // Prepare WGC if in Window mode
        _activeSegmentUsesWgc = _activeMode == RecordingMode.Window;
        if (_activeSegmentUsesWgc)
        {
            _wgcCapture = new WgcWindowCaptureService();
            _wgcCapture.Initialize(_activeWindow!.Hwnd, s.CaptureCursor);
            _wgcCapture.TargetWindowClosed += () =>
            {
                _ = Task.Run(async () =>
                {
                    if (State == RecordingState.Recording)
                    {
                        await StopAsync();
                    }
                });
            };
        }

        string ffmpegArgs = BuildFfmpegArguments(segPath, sysPipe, micPipe, forceGdiFallback, out bool usedDda);
        _lastFfmpegArgs = ffmpegArgs;
        _activeSegmentUsedDda = usedDda;
        _activeSegmentGotFirstFrame = false;

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegCaps.ExecutablePath,
            Arguments = ffmpegArgs,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = usedDda,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var firstFrameTcs = usedDda
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _ffmpegProcess = proc;
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                lock (_ffmpegStderr)
                {
                    if (_ffmpegStderr.Length < 16384)
                        _ffmpegStderr.AppendLine(e.Data);
                }
            }
        };

        if (usedDda && firstFrameTcs != null)
        {
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null &&
                    e.Data.StartsWith("frame=", StringComparison.Ordinal) &&
                    int.TryParse(e.Data.AsSpan(6).Trim(), out int frameNum) &&
                    frameNum > 0)
                {
                    _activeSegmentGotFirstFrame = true;
                    firstFrameTcs.TrySetResult(true);
                }
            };
        }

        // Start waiting for FFmpeg to connect to audio pipes
        _audioService.StartStreamingPipes(_segmentCts.Token);

        if (!proc.Start())
            throw new InvalidOperationException("无法启动 ffmpeg 进程。");

        proc.BeginErrorReadLine();
        if (usedDda)
        {
            proc.BeginOutputReadLine();
        }

        if (_activeSegmentUsesWgc && _wgcCapture != null)
        {
            _wgcCapture.StartStreaming(proc.StandardInput.BaseStream, s.FrameRate, _segmentCts.Token);
        }

        // Quick sanity wait to detect immediate startup syntax/hardware failures without adding start lag
        await Task.Delay(350);
        if (proc.HasExited)
        {
            string fullErr;
            lock (_ffmpegStderr) { fullErr = _ffmpegStderr.ToString(); }
            LogFfmpegFailure(_ffmpegCaps.ExecutablePath, ffmpegArgs, fullErr);
            var err = ExtractBestErrorLine(fullErr);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                ? $"FFmpeg 立即退出（代码 {proc.ExitCode}）。"
                : err);
        }

        _segmentStopwatch.Restart();

        // Background non-blocking 0-frame watchdog for non-RDP virtual/remote displays that accept
        // ddagrab without error yet silently emit 0 frames forever.
        if (usedDda && firstFrameTcs != null && _ffmpegCaps.HasGdiGrab)
        {
            _ = WatchDdaFirstFrameAsync(proc, firstFrameTcs, _segmentCts.Token);
        }
    }

    private async Task WatchDdaFirstFrameAsync(
        Process ddaProc,
        TaskCompletionSource<bool> firstFrameTcs,
        CancellationToken segToken)
    {
        try
        {
            // 3500ms gives >2x headroom for slow encoder lookahead (e.g. x264 -preset fast @ 30fps ~1.7s)
            // while still auto-recovering broken virtual/remote displays silently stalling at 0 frames.
            var delayTask = Task.Delay(3500, segToken);
            var completed = await Task.WhenAny(firstFrameTcs.Task, delayTask).ConfigureAwait(false);
            if (completed == firstFrameTcs.Task || segToken.IsCancellationRequested)
                return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State != RecordingState.Recording ||
                !ReferenceEquals(_ffmpegProcess, ddaProc) ||
                firstFrameTcs.Task.IsCompletedSuccessfully ||
                segToken.IsCancellationRequested)
            {
                return;
            }

            _ddaStalledInSession = true;
            CleanupSegmentResources();

            string ddaStderr;
            lock (_ffmpegStderr) { ddaStderr = _ffmpegStderr.ToString(); }
            LogFfmpegFailure(
                "ddagrab produced 0 frames within 3500ms, switching to gdigrab",
                _lastFfmpegArgs,
                string.IsNullOrWhiteSpace(ddaStderr) ? "(0 frames emitted before watchdog timeout)" : ddaStderr);

            if (_segments.Count > 0)
            {
                try { if (File.Exists(_segments[^1])) File.Delete(_segments[^1]); } catch { }
                _segments.RemoveAt(_segments.Count - 1);
            }

            await StartSegmentCoreAsync(forceGdiFallback: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CleanupFailedSession();
            SetState(RecordingState.Idle);
            RaiseError(Loc.T($"切换兼容录屏引擎失败：{ex.Message}", $"Fallback capture start failed: {ex.Message}"));
        }
        finally
        {
            _opLock.Release();
        }
    }

    private void CleanupSegmentResources()
    {
        try { _wgcCapture?.Dispose(); } catch { }
        _wgcCapture = null;
        try { _audioService.StopRecordingChannels(); } catch { }
        try
        {
            if (_ffmpegProcess != null && !_ffmpegProcess.HasExited)
                _ffmpegProcess.Kill(true);
            _ffmpegProcess?.Dispose();
        }
        catch { }
        _ffmpegProcess = null;
        _segmentCts?.Cancel();
        _segmentCts?.Dispose();
        _segmentCts = null;
    }

    private async Task StopCurrentSegmentInternalAsync()
    {
        var proc = _ffmpegProcess;
        _ffmpegProcess = null;

        if (_activeSegmentUsesWgc)
        {
            // Closing WGC closes FFmpeg stdin (rawvideo EOF)
            _wgcCapture?.StopStreaming();
            _wgcCapture?.Dispose();
            _wgcCapture = null;
            _segmentCts?.Cancel();
            _audioService.StopRecordingChannels();
        }
        else
        {
            // Send 'q' to FFmpeg stdin for clean MP4 moov flush, then stop audio pipes
            if (proc != null && !proc.HasExited)
            {
                try
                {
                    await proc.StandardInput.WriteAsync("q\n");
                    await proc.StandardInput.FlushAsync();
                }
                catch
                {
                    // Stdin may already be closed
                }
            }

            // Let FFmpeg begin its graceful flush briefly before closing audio pipes
            if (proc != null && !proc.HasExited)
            {
                await Task.WhenAny(proc.WaitForExitAsync(), Task.Delay(600));
            }

            _segmentCts?.Cancel();
            _audioService.StopRecordingChannels();
        }

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    var exited = await Task.WhenAny(proc.WaitForExitAsync(), Task.Delay(8000));
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync();
                    }
                }
            }
            catch
            {
                // Ignore process cleanup error
            }
            finally
            {
                proc.Dispose();
            }
        }

        _segmentCts?.Dispose();
        _segmentCts = null;
    }

    private string BuildFfmpegArguments(string outputPath, string? sysPipe, string? micPipe, bool forceGdiFallback, out bool useDda)
    {
        var s = _settingsService.Settings;
        var encoder = FfmpegLocator.ResolveEncoder(s.Encoder, _ffmpegCaps, out var encoderFamily);
        int? maxOutHeight = s.OutputResolution switch
        {
            OutputResolution.Max1440p => 1440,
            OutputResolution.Max1080p => 1080,
            OutputResolution.Max720p => 720,
            _ => null
        };
        string downloadPixFmt = encoderFamily is EncoderFamily.Qsv or EncoderFamily.Amf
            || (_activeSegmentUsesWgc && _wgcCapture?.IsNv12 == true && encoderFamily == EncoderFamily.Nvenc)
            ? "nv12"
            : "yuv420p";
        bool directD3d11Encode = encoderFamily == EncoderFamily.Nvenc && !maxOutHeight.HasValue;
        bool allowDda = _ffmpegCaps.HasDdaGrab && !forceGdiFallback;
        var args = new List<string> { "-y", "-hide_banner", "-loglevel warning" };

        useDda = false;
        string? videoFilterExpr = null;
        int nextInputIndex = 0;
        string videoMapTarget;

        if (_activeSegmentUsesWgc && _wgcCapture != null)
        {
            // Stamp real wall-clock timestamps on rawvideo frames + normalize with setpts/fps
            // so heavy 4K/high-load captures never speed up or desync from audio even if capture fps dips.
            string colorMeta = _wgcCapture.IsNv12
                ? " -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709"
                : string.Empty;
            args.Add($"-use_wallclock_as_timestamps 1 -f rawvideo -pix_fmt {_wgcCapture.PixelFormat} -s {_wgcCapture.CaptureWidth}x{_wgcCapture.CaptureHeight}{colorMeta} -i pipe:0");

            if (maxOutHeight.HasValue)
            {
                videoFilterExpr = $"[0:v]setpts=PTS-STARTPTS,scale=w=-2:h='min(ih,{maxOutHeight.Value})':flags=fast_bilinear,format={downloadPixFmt},fps={s.FrameRate}[v]";
            }
            else
            {
                videoFilterExpr = $"[0:v]setpts=PTS-STARTPTS,fps={s.FrameRate}[v]";
            }
            videoMapTarget = "\"[v]\"";
            nextInputIndex = 1;
        }
        else if (_activeMode == RecordingMode.Region && _activeRegion != null)
        {
            var monitors = _monitorService.GetMonitors();
            int centerX = _activeRegion.PhysicalLeft + _activeRegion.PhysicalWidth / 2;
            int centerY = _activeRegion.PhysicalTop + _activeRegion.PhysicalHeight / 2;
            var mon = _monitorService.FindMonitorForPoint(centerX, centerY, monitors);

            bool fitsSingleMonitor =
                _activeRegion.PhysicalLeft >= mon.PhysicalLeft &&
                _activeRegion.PhysicalTop >= mon.PhysicalTop &&
                _activeRegion.PhysicalLeft + _activeRegion.PhysicalWidth <= mon.PhysicalRight &&
                _activeRegion.PhysicalTop + _activeRegion.PhysicalHeight <= mon.PhysicalBottom;

            if (allowDda && fitsSingleMonitor)
            {
                useDda = true;
                int relX = Math.Max(0, _activeRegion.PhysicalLeft - mon.PhysicalLeft);
                int relY = Math.Max(0, _activeRegion.PhysicalTop - mon.PhysicalTop);
                int w = Math.Min(_activeRegion.PhysicalWidth, mon.PhysicalWidth - relX) & ~1;
                int h = Math.Min(_activeRegion.PhysicalHeight, mon.PhysicalHeight - relY) & ~1;
                w = Math.Max(64, w);
                h = Math.Max(64, h);

                args.Add($"-init_hw_device d3d11va=dda:{mon.AdapterIndex} -filter_hw_device dda");
                string drawMouse = s.CaptureCursor ? "1" : "0";
                string ddaBase = $"ddagrab=output_idx={mon.OutputIndex}:framerate={s.FrameRate}:offset_x={relX}:offset_y={relY}:video_size={w}x{h}:allow_fallback=1:draw_mouse={drawMouse}:dup_frames=1";
                videoFilterExpr = BuildDdaVideoFilter(ddaBase, directD3d11Encode, maxOutHeight, downloadPixFmt);
                videoMapTarget = "\"[v]\"";
            }
            else
            {
                // Clamp strictly inside Windows virtual screen so gdigrab never fails out-of-bounds
                var (gx, gy, gw, gh) = ClampToVirtualScreen(
                    _activeRegion.PhysicalLeft, _activeRegion.PhysicalTop,
                    _activeRegion.PhysicalWidth, _activeRegion.PhysicalHeight);
                string drawMouse = s.CaptureCursor ? "1" : "0";
                args.Add($"-f gdigrab -framerate {s.FrameRate} -draw_mouse {drawMouse} -offset_x {gx} -offset_y {gy} -video_size {gw}x{gh} -i desktop");
                if (maxOutHeight.HasValue)
                {
                    videoFilterExpr = $"[0:v]scale=w=-2:h='min(ih,{maxOutHeight.Value})':flags=fast_bilinear,format={downloadPixFmt}[v]";
                    videoMapTarget = "\"[v]\"";
                }
                else
                {
                    videoMapTarget = "0:v";
                }
                nextInputIndex = 1;
            }
        }
        else
        {
            // FullScreen mode
            var mon = _activeMonitor ?? _monitorService.GetMonitors().First();
            if (allowDda)
            {
                useDda = true;
                args.Add($"-init_hw_device d3d11va=dda:{mon.AdapterIndex} -filter_hw_device dda");
                string drawMouse = s.CaptureCursor ? "1" : "0";
                string ddaBase = $"ddagrab=output_idx={mon.OutputIndex}:framerate={s.FrameRate}:allow_fallback=1:draw_mouse={drawMouse}:dup_frames=1";
                videoFilterExpr = BuildDdaVideoFilter(ddaBase, directD3d11Encode, maxOutHeight, downloadPixFmt);
                videoMapTarget = "\"[v]\"";
            }
            else
            {
                var (gx, gy, gw, gh) = ClampToVirtualScreen(
                    mon.PhysicalLeft, mon.PhysicalTop, mon.PhysicalWidth, mon.PhysicalHeight);
                string drawMouse = s.CaptureCursor ? "1" : "0";
                args.Add($"-f gdigrab -framerate {s.FrameRate} -draw_mouse {drawMouse} -offset_x {gx} -offset_y {gy} -video_size {gw}x{gh} -i desktop");
                if (maxOutHeight.HasValue)
                {
                    videoFilterExpr = $"[0:v]scale=w=-2:h='min(ih,{maxOutHeight.Value})':flags=fast_bilinear,format={downloadPixFmt}[v]";
                    videoMapTarget = "\"[v]\"";
                }
                else
                {
                    videoMapTarget = "0:v";
                }
                nextInputIndex = 1;
            }
        }

        // Audio named pipe inputs (low-latency raw PCM; use modern -sample_rate/-ch_layout on FFmpeg 5.1+)
        int? sysAudioIdx = null;
        int? micAudioIdx = null;
        string pcmFormatArgs = _ffmpegCaps.SupportsChLayout
            ? $"-f s16le -sample_rate {AudioCaptureService.TargetSampleRate} -ch_layout stereo"
            : $"-f s16le -ar {AudioCaptureService.TargetSampleRate} -ac {AudioCaptureService.TargetChannels}";

        if (!string.IsNullOrEmpty(sysPipe))
        {
            sysAudioIdx = nextInputIndex++;
            args.Add($@"-probesize 1024 -analyzeduration 0 {pcmFormatArgs} -i \\.\pipe\{sysPipe}");
        }

        if (!string.IsNullOrEmpty(micPipe))
        {
            micAudioIdx = nextInputIndex++;
            args.Add($@"-probesize 1024 -analyzeduration 0 {pcmFormatArgs} -i \\.\pipe\{micPipe}");
        }

        // Compose filter_complex (video + optional audio mix)
        var filterParts = new List<string>();
        if (!string.IsNullOrEmpty(videoFilterExpr))
        {
            filterParts.Add(videoFilterExpr);
        }

        bool bothAudio = sysAudioIdx.HasValue && micAudioIdx.HasValue;
        bool mixBothAudio = bothAudio && !s.SeparateAudioTracks;
        if (mixBothAudio)
        {
            filterParts.Add($"[{sysAudioIdx}:a][{micAudioIdx}:a]amix=inputs=2:duration=shortest:dropout_transition=0:normalize=0,alimiter=limit=0.95[aout]");
        }

        if (filterParts.Count > 0)
        {
            args.Add($"-filter_complex \"{string.Join(";", filterParts)}\"");
        }

        // Stream mappings
        args.Add($"-map {videoMapTarget}");

        if (mixBothAudio)
        {
            args.Add("-map \"[aout]\"");
            args.Add("-metadata:s:a:0 title=\"Mixed Audio\"");
        }
        else if (bothAudio && s.SeparateAudioTracks)
        {
            args.Add($"-map {sysAudioIdx}:a");
            args.Add($"-map {micAudioIdx}:a");
            args.Add("-metadata:s:a:0 title=\"System Audio\"");
            args.Add("-metadata:s:a:1 title=\"Microphone\"");
        }
        else if (sysAudioIdx.HasValue)
        {
            args.Add($"-map {sysAudioIdx}:a");
            args.Add("-metadata:s:a:0 title=\"System Audio\"");
        }
        else if (micAudioIdx.HasValue)
        {
            args.Add($"-map {micAudioIdx}:a");
            args.Add("-metadata:s:a:0 title=\"Microphone\"");
        }

        // Video encoder parameters (5 quality tiers: UltraHigh -> Tiny)
        int cq = s.Quality switch
        {
            QualityPreset.UltraHigh => 15,
            QualityPreset.High => 20,
            QualityPreset.Compact => 31,
            QualityPreset.Tiny => 37,
            _ => 25
        };

        switch (encoderFamily)
        {
            case EncoderFamily.Nvenc:
            {
                string preset = s.Quality switch
                {
                    QualityPreset.UltraHigh => "p6",
                    QualityPreset.High => "p5",
                    _ => "p4"
                };
                args.Add($"-c:v {encoder} -preset {preset} -rc vbr -cq {cq} -b:v 0");
                if (!directD3d11Encode || !useDda)
                    args.Add($"-pix_fmt {downloadPixFmt}");
                break;
            }
            case EncoderFamily.Amf:
            {
                string quality = s.Quality switch
                {
                    QualityPreset.UltraHigh or QualityPreset.High => "quality",
                    _ => "balanced"
                };
                args.Add($"-c:v {encoder} -usage transcoding -quality {quality} -rc cqp -qp_i {cq} -qp_p {cq} -pix_fmt nv12");
                break;
            }
            case EncoderFamily.Qsv:
            {
                string preset = s.Quality switch
                {
                    QualityPreset.UltraHigh or QualityPreset.High => "slower",
                    _ => "medium"
                };
                args.Add($"-c:v {encoder} -preset {preset} -global_quality {cq} -pix_fmt nv12");
                break;
            }
            default:
            {
                string preset = s.Quality switch
                {
                    QualityPreset.UltraHigh or QualityPreset.High => "fast",
                    _ => "veryfast"
                };
                args.Add($"-c:v {encoder} -preset {preset} -crf {cq} -pix_fmt yuv420p");
                break;
            }
        }

        if (sysAudioIdx.HasValue || micAudioIdx.HasValue)
        {
            string audioBitrate = s.Quality switch
            {
                QualityPreset.Tiny => "96k",
                QualityPreset.Compact => "128k",
                _ => "192k"
            };
            args.Add($"-c:a aac -b:a {audioBitrate}");
        }

        if (useDda)
        {
            args.Insert(3, "-stats_period 0.2 -progress pipe:1");
        }

        args.Add($"\"{outputPath}\"");
        return string.Join(" ", args);
    }

    private static string BuildDdaVideoFilter(string ddaBase, bool directD3d11Encode, int? maxOutHeight, string downloadPixFmt)
    {
        if (directD3d11Encode)
            return $"{ddaBase}[v]";

        if (maxOutHeight.HasValue)
            return $"{ddaBase},hwdownload,format=bgra,scale=w=-2:h='min(ih,{maxOutHeight.Value})':flags=fast_bilinear,format={downloadPixFmt}[v]";

        return $"{ddaBase},hwdownload,format=bgra,format={downloadPixFmt}[v]";
    }

    private async Task ConcatSegmentsAsync(List<string> segments, string finalPath)
    {
        var listFile = Path.Combine(_sessionTempDir!, "concat_list.txt");
        var lines = segments.Select(p => $"file '{p.Replace("'", "'\\''")}'");
        await File.WriteAllLinesAsync(listFile, lines, new UTF8Encoding(false));

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ffmpegCaps.ExecutablePath,
                Arguments = $"-y -hide_banner -loglevel warning -f concat -safe 0 -i \"{listFile}\" -map 0 -c copy \"{finalPath}\"",
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0 || !File.Exists(finalPath))
        {
            throw new InvalidOperationException($"合并暂停分段失败：{ExtractLastErrorLine(err)}");
        }
    }

    private void CleanupFailedSession()
    {
        try { _wgcCapture?.Dispose(); } catch { }
        _wgcCapture = null;
        try { _audioService.StopRecordingChannels(); } catch { }
        try
        {
            if (_ffmpegProcess != null && !_ffmpegProcess.HasExited)
                _ffmpegProcess.Kill(true);
            _ffmpegProcess?.Dispose();
        }
        catch { }
        _ffmpegProcess = null;
        _segmentCts?.Cancel();
        _segmentCts?.Dispose();
        _segmentCts = null;
        CleanupTempDir();
    }

    private void CleanupTempDir()
    {
        try
        {
            if (!string.IsNullOrEmpty(_sessionTempDir) && Directory.Exists(_sessionTempDir))
            {
                Directory.Delete(_sessionTempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore locked temp file cleanup failure
        }
        _sessionTempDir = null;
    }

    private static (int x, int y, int w, int h) ClampToVirtualScreen(int x, int y, int w, int h)
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(64, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

        int left = Math.Clamp(x, vx, vx + vw - 64);
        int top = Math.Clamp(y, vy, vy + vh - 64);
        int maxW = (vx + vw) - left;
        int maxH = (vy + vh) - top;
        int clampedW = Math.Max(64, Math.Min(w, maxW) & ~1);
        int clampedH = Math.Max(64, Math.Min(h, maxH) & ~1);
        return (left, top, clampedW, clampedH);
    }

    private static string ExtractBestErrorLine(string stderr)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        if (lines.Count == 0) return string.Empty;

        // Prefer specific diagnostic line over generic summary lines
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!line.StartsWith("Error opening input files:", StringComparison.OrdinalIgnoreCase) &&
                !line.StartsWith("Error opening input file ", StringComparison.OrdinalIgnoreCase) &&
                !line.StartsWith("Error parsing options for input file ", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }
        }
        return lines[^1];
    }

    private static string ExtractLastErrorLine(string stderr) => ExtractBestErrorLine(stderr);

    private static void LogFfmpegFailure(string exePath, string arguments, string stderr)
    {
        LogService.WriteFfmpegError(exePath, arguments, stderr);
    }

    private void SetState(RecordingState newState)
    {
        State = newState;
        StateChanged?.Invoke(newState);
    }

    private void RaiseError(string message)
    {
        ErrorOccurred?.Invoke(message);
    }

    public void Dispose()
    {
        CleanupFailedSession();
        _opLock.Dispose();
    }
}
