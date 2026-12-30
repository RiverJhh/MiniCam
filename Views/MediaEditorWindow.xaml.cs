using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public sealed record MediaEditorSaveSummary(
    IReadOnlyList<string> SavedPaths,
    string? PrimaryPath,
    string PrimaryDetail);

public partial class MediaEditorWindow : Window
{
    private const double ThumbWidth = 12.0;
    private const double MinTrimDurationSec = 0.3;
    private const int VideoSeekThrottleMs = 65;

    private static readonly SolidColorBrush SelectedThumbBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush NormalThumbBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly System.Windows.Media.Effects.DropShadowEffect SelectedThumbGlow = FreezeGlow();
    private static readonly SolidColorBrush SevereWarnBg = FreezeBrush(System.Windows.Media.Color.FromArgb(0x28, 0xEF, 0x44, 0x44));
    private static readonly SolidColorBrush SevereWarnBorder = FreezeBrush(System.Windows.Media.Color.FromArgb(0x75, 0xF8, 0x71, 0x71));
    private static readonly SolidColorBrush SevereWarnFg = FreezeBrush(System.Windows.Media.Color.FromRgb(0xFC, 0xA5, 0xA5));
    private static readonly SolidColorBrush ModWarnBg = FreezeBrush(System.Windows.Media.Color.FromArgb(0x22, 0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush ModWarnBorder = FreezeBrush(System.Windows.Media.Color.FromArgb(0x66, 0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush ModWarnFg = FreezeBrush(System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24));

    private static SolidColorBrush FreezeBrush(System.Windows.Media.Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static System.Windows.Media.Effects.DropShadowEffect FreezeGlow()
    {
        var e = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24),
            BlurRadius = 10,
            ShadowDepth = 0,
            Opacity = 0.85
        };
        e.Freeze();
        return e;
    }

    private readonly FfmpegCapabilities _ffmpegCaps;
    private readonly string _sourcePath;
    private readonly string _sourceDir;
    private readonly string _sourceStem;
    private readonly string _sourceExt;
    private readonly bool _sourceIsGif;
    private readonly long _sourceSizeBytes;
    private readonly SettingsService _settingsService;
    private readonly string _previewTempDir;

    private double _totalDuration = 1.0;
    private int _sourceWidth = 1280;
    private int _sourceHeight = 720;
    private double _sourceFps = 30.0;
    private bool _sourceHasAudio;
    private double _startSec;
    private double _endSec = 1.0;
    private double _sourceCurrentSec;

    // Export parameters
    private OutputFormat _exportFormat = OutputFormat.Mp4;
    private VideoCompressionTier _compressionTier = VideoCompressionTier.Medium;
    private bool _includeAudio = true;
    private double _targetMb = 10.0;
    private GifCompressionStrategy _strategy = GifCompressionStrategy.SmoothnessFirst;
    private bool _loopGif = true;

    private bool _isSourcePlaying;
    private bool _sourcePreviewFailed;
    private bool _isResultVideoPlaying;
    private bool _isResultGifPlaying;
    private bool _resultVideoFailed;
    private bool _isResultMuted;
    private bool _isDraggingResultScrub;
    private bool _wasResultPlayingBeforeScrub;
    private double _resultTotalDuration = 1.0;
    private double _resultCurrentSec;
    private bool _isGenerating;
    private bool _initializing = true;
    private int _nextVariantNumber = 1;
    private string? _dragTarget; // "START", "END", "PLAYHEAD"
    private string? _selectedTrimTarget; // "START", "END", or null (playhead)
    private readonly DispatcherTimer _playbackTimer;
    private readonly DispatcherTimer _resultPlaybackTimer;
    private readonly DispatcherTimer _sourceSeekTimer;
    private readonly DispatcherTimer _resultSeekTimer;
    private double? _pendingSourceSeekSec;
    private long _lastSourceSeekTickMs;
    private double? _pendingResultSeekSec;
    private long _lastResultSeekTickMs;
    private CancellationTokenSource? _generateCts;

    // Left-side source GIF animator (used when editing an existing .gif file)
    private MemoryStream? _srcGifMemStream;
    private Bitmap? _srcGifBitmap;
    private Bitmap? _srcGifCanvasBitmap;
    private Graphics? _srcGifCanvasGraphics;
    private WriteableBitmap? _srcGifWriteable;
    private int[] _srcGifFrameDelaysMs = [];
    private double[] _srcGifFrameStartsSec = [];
    private int _srcGifFrameCount;
    private int _srcGifCurrentFrame;
    private readonly DispatcherTimer _srcGifAnimTimer;

    // Tracks everything saved across individual "Save" clicks and/or "Save All"
    private readonly List<string> _savedPaths = new();
    private string? _primarySavedDetail;

    // Generated variants list & right-side animated GIF renderer
    private readonly ObservableCollection<GeneratedMediaVariant> _variants = new();
    private GeneratedMediaVariant? _activePreviewVariant;
    private MemoryStream? _gifMemStream;
    private Bitmap? _gifBitmap;
    private Bitmap? _gifCanvasBitmap;
    private Graphics? _gifCanvasGraphics;
    private WriteableBitmap? _gifWriteable;
    private int[] _gifFrameDelaysMs = [];
    private double[] _gifFrameStartsSec = [];
    private int _gifFrameCount;
    private int _gifCurrentFrame;
    private bool _gifCurrentLoops = true;
    private readonly DispatcherTimer _gifAnimTimer;

    public MediaEditorSaveSummary? SaveSummary =>
        _savedPaths.Count > 0
            ? new MediaEditorSaveSummary(_savedPaths.AsReadOnly(), _savedPaths[0], _primarySavedDetail ?? string.Empty)
            : null;

    public MediaEditorWindow(
        FfmpegCapabilities ffmpegCaps,
        string sourcePath,
        SettingsService settingsService)
    {
        InitializeComponent();
        _ffmpegCaps = ffmpegCaps;
        _sourcePath = sourcePath;
        _settingsService = settingsService;

        _sourceDir = Path.GetDirectoryName(sourcePath) ?? settingsService.Settings.OutputDirectory;
        _sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
        _sourceExt = Path.GetExtension(sourcePath).ToLowerInvariant();
        _sourceIsGif = _sourceExt == ".gif";
        _sourceSizeBytes = File.Exists(sourcePath) ? new FileInfo(sourcePath).Length : 0;
        // Optimistically assume non-GIF videos have audio until probe finishes so the switch defaults ON without flashing disabled
        _sourceHasAudio = !_sourceIsGif;
        _includeAudio = !_sourceIsGif;

        _exportFormat = _sourceExt switch
        {
            ".mkv" => OutputFormat.Mkv,
            ".gif" => OutputFormat.Gif,
            _ => OutputFormat.Mp4
        };

        _previewTempDir = Path.Combine(Path.GetTempPath(), "MiniCam", $"media_editor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_previewTempDir);

        var s = _settingsService.Settings;
        _targetMb = Math.Clamp(s.GifTargetSizeMb, 0.5, 200.0);
        _strategy = s.GifStrategy;
        _loopGif = s.GifLoop;

        VariantsList.ItemsSource = _variants;

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _playbackTimer.Tick += OnSourcePlaybackTick;

        _resultPlaybackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _resultPlaybackTimer.Tick += OnResultVideoPlaybackTick;

        _sourceSeekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(VideoSeekThrottleMs) };
        _sourceSeekTimer.Tick += (_, _) => FlushPendingSourceSeek();

        _resultSeekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(VideoSeekThrottleMs) };
        _resultSeekTimer.Tick += (_, _) => FlushPendingResultSeek();

        _srcGifAnimTimer = new DispatcherTimer();
        _srcGifAnimTimer.Tick += OnSourceGifAnimTick;

        _gifAnimTimer = new DispatcherTimer();
        _gifAnimTimer.Tick += OnResultGifAnimTick;

        FormatBadgeHelper.TryApplyFromFilePath(SourceFormatBadge, SourceFormatBadgeText, _sourcePath);
        ApplyLocalizedLabels();
        CustomSizeBox.Text = FormatMbNumber(_targetMb);
        LoopCheck.IsChecked = _loopGif;

        RefreshExportFormatUi();
        RefreshIncludeAudioUi();
        RefreshVideoTierStyles();
        RefreshSizeButtonStyles();
        RefreshStrategyStyles();
        RefreshSaveSummary();
        _initializing = false;

        ApplyAdaptiveInitialBounds();

        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Loaded += OnLoaded;
        PreviewKeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetRoundedCorners(hwnd);
        ApplyAdaptiveInitialBounds();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        RootBorder.Padding = WindowState == WindowState.Maximized
            ? new Thickness(23, 17, 23, 21)
            : new Thickness(16, 10, 16, 14);
    }

    public static (double width, double height, double minW, double minH) ComputeAdaptiveDimensions(double workAreaWidthDip, double workAreaHeightDip)
    {
        double safeMaxW = Math.Max(640, workAreaWidthDip - 32);
        double safeMaxH = Math.Max(440, workAreaHeightDip - 28);

        double minW = Math.Min(820, safeMaxW);
        double minH = Math.Min(500, safeMaxH);

        double targetW = Math.Clamp(Math.Round(workAreaWidthDip * 0.84), minW, Math.Min(1640, safeMaxW));
        double targetH = Math.Clamp(Math.Round(workAreaHeightDip * 0.88), minH, Math.Min(980, safeMaxH));
        return (targetW, targetH, minW, minH);
    }

    private void ApplyAdaptiveInitialBounds()
    {
        try
        {
            Win32.GetCursorPos(out var cur);
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cur.X, cur.Y));
            var waPx = screen.WorkingArea;
            var mon = new MonitorService().FindMonitorForPoint(cur.X, cur.Y);
            double scale = mon.DpiScale > 0 ? mon.DpiScale : 1.0;

            double waW = waPx.Width / scale;
            double waH = waPx.Height / scale;
            var (targetW, targetH, minW, minH) = ComputeAdaptiveDimensions(waW, waH);

            MinWidth = minW;
            MinHeight = minH;
            Width = targetW;
            Height = targetH;

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
            {
                // Use physical pixels on Win32 so mixed-DPI multi-monitor placement is always pixel-exact
                int physW = (int)Math.Round(targetW * scale);
                int physH = (int)Math.Round(targetH * scale);
                int physX = waPx.Left + Math.Max(0, (waPx.Width - physW) / 2);
                int physY = waPx.Top + Math.Max(0, (waPx.Height - physH) / 2);
                Win32.SetWindowPos(hwnd, nint.Zero, physX, physY, physW, physH,
                    Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                return;
            }

            Left = (waPx.Left / scale) + Math.Max(0, (waW - targetW) / 2.0);
            Top = (waPx.Top / scale) + Math.Max(0, (waH - targetH) / 2.0);
            return;
        }
        catch { }

        var wa = SystemParameters.WorkArea;
        var (fw, fh, fMinW, fMinH) = ComputeAdaptiveDimensions(wa.Width, wa.Height);
        MinWidth = fMinW;
        MinHeight = fMinH;
        Width = fw;
        Height = fh;
        Left = wa.Left + Math.Max(0, (wa.Width - fw) / 2.0);
        Top = wa.Top + Math.Max(0, (wa.Height - fh) / 2.0);
    }

    private void ApplyLocalizedLabels()
    {
        string fileName = Path.GetFileName(_sourcePath);
        TitleText.Text = Loc.T($"视频编辑 · {fileName}", $"Edit Media · {fileName}");
        CloseBtn.ToolTip = Loc.T("关闭", "Close");
        LeftSectionHeader.Text = Loc.T("原素材与裁剪（点击画面播放/暂停）", "Source & Trim (click to play/pause)");
        RightSectionHeader.Text = Loc.T("已生成效果预览", "Generated Output Preview");
        FallbackHintText.Text = Loc.T("静态预览 · 仍可正常裁剪与导出", "Static preview · Trimming & export work normally");
        ResetTrimBtn.Content = Loc.T("重置全长", "Reset");
        UpdateFrameStepTooltips();

        ExportFormatLabel.Text = Loc.T("导出格式", "Export Format");
        VideoCompressLabel.Text = Loc.T("体积压缩", "Size Compression");
        TierOrigTitle.Text = Loc.T("原画裁剪", "Original");
        TierOrigSub.Text = Loc.T("保持原画", "Keep quality");
        TierLightTitle.Text = Loc.T("轻度压缩", "Light");
        TierLightSub.Text = Loc.T("约省 40%", "~40% smaller");
        TierMediumTitle.Text = Loc.T("中度压缩", "Medium");
        TierMediumSub.Text = Loc.T("约省 65%", "~65% smaller");
        TierExtremeTitle.Text = Loc.T("极限压缩", "Extreme");
        TierExtremeSub.Text = Loc.T("约省 80%", "~80% smaller");
        EstimateSizeTitle.Text = Loc.T("预估导出体积", "Estimated Size");
        OpenSavedFolderBtn.Content = Loc.T("打开文件夹", "Open Folder");
        ResultTransportPlayBtn.ToolTip = Loc.T("播放 / 暂停", "Play / Pause");

        TargetSizeLabel.Text = Loc.T("目标大小", "Target Size");
        CustomPrefixLabel.Text = Loc.T("自定义", "Custom");
        StrategyLabel.Text = Loc.T("压缩策略", "Priority");
        SmoothnessFirstBtn.Content = Loc.T("流畅度优先", "Smoothness First");
        ClarityFirstBtn.Content = Loc.T("清晰度优先", "Clarity First");
        LoopLabel.Text = Loc.T("GIF 循环播放", "Loop GIF");
        AbortGenBtn.Content = Loc.T("中止生成", "Abort");

        EmptyTitle.Text = Loc.T("暂无已生成的预览", "No generated preview yet");
        EmptySub.Text = Loc.T(
            "在左侧设置裁剪长度、压缩档位与目标格式后点击生成预览\n生成的多个版本将横向排列在下方，可自由对比并保存",
            "Set trim range, compression & export format on the left, then generate a preview\nGenerated variants appear below for instant comparison & saving");
        GifReplayText.Text = Loc.T("↻ 重播（单次播放）", "↻ Replay (play once)");
        VariantsHeaderText.Text = Loc.T("已生成版本（点击切换预览）", "Generated Variants (click to preview)");
        StripEmptyHint.Text = Loc.T(
            "生成的多个版本将横向排列在这里，支持 MP4 / MKV / GIF 混合对比与保存",
            "Generated variants appear here — compare MP4, MKV & GIF side by side");
        UpdateResultMuteButton();
    }

    // ==================== Source Media Loading & Playback ====================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_sourceIsGif)
            {
                _sourceHasAudio = false;
                RefreshIncludeAudioUi();
                LoadSourceGifDecoder();
                UpdateTrimVisuals();
                return;
            }

            var probe = await GifEncoderService.ProbeVideoAsync(_ffmpegCaps.ExecutablePath, _sourcePath);
            _totalDuration = Math.Max(0.2, probe.DurationSeconds);
            _sourceWidth = probe.Width;
            _sourceHeight = probe.Height;
            _sourceFps = probe.Fps;
            _sourceHasAudio = probe.HasAudio;
            _includeAudio = _sourceHasAudio;
            _startSec = 0;
            _endSec = _totalDuration;
            _sourceCurrentSec = 0;
            RefreshIncludeAudioUi();

            PreviewPlayer.Source = new Uri(_sourcePath, UriKind.Absolute);
            PreviewPlayer.Position = TimeSpan.Zero;
            PreviewPlayer.Pause();

            UpdateTrimVisuals();
        }
        catch (Exception ex)
        {
            SourceInfoText.Text = Loc.T($"读取预览失败：{ex.Message}", $"Preview load failed: {ex.Message}");
        }
    }

    private void LoadSourceGifDecoder()
    {
        byte[] bytes = File.ReadAllBytes(_sourcePath);
        _srcGifMemStream = new MemoryStream(bytes, writable: false);
        _srcGifBitmap = new Bitmap(_srcGifMemStream);

        _sourceWidth = _srcGifBitmap.Width;
        _sourceHeight = _srcGifBitmap.Height;
        _srcGifFrameCount = _srcGifBitmap.GetFrameCount(FrameDimension.Time);
        _srcGifFrameDelaysMs = ExtractGifFrameDelays(_srcGifBitmap, _srcGifFrameCount, 12);

        _srcGifFrameStartsSec = new double[_srcGifFrameCount];
        double acc = 0;
        for (int i = 0; i < _srcGifFrameCount; i++)
        {
            _srcGifFrameStartsSec[i] = acc;
            acc += _srcGifFrameDelaysMs[i] / 1000.0;
        }

        _totalDuration = Math.Max(0.2, acc);
        _startSec = 0;
        _endSec = _totalDuration;

        _srcGifCanvasBitmap = new Bitmap(_sourceWidth, _sourceHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        _srcGifCanvasGraphics = Graphics.FromImage(_srcGifCanvasBitmap);
        _srcGifWriteable = new WriteableBitmap(_sourceWidth, _sourceHeight, 96, 96, PixelFormats.Bgra32, null);

        PreviewPlayer.Visibility = Visibility.Collapsed;
        SourceImageFallback.Source = _srcGifWriteable;
        SourceImageFallback.Visibility = Visibility.Visible;

        _srcGifCurrentFrame = 0;
        RenderGifFrameToTarget(_srcGifBitmap, _srcGifCanvasBitmap, _srcGifCanvasGraphics, _srcGifWriteable, 0);
        if (_srcGifFrameCount <= 1)
        {
            PlayOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSourceGifAnimTick(object? sender, EventArgs e)
    {
        if (!_isSourcePlaying || _srcGifBitmap == null || _srcGifFrameCount <= 1)
        {
            _srcGifAnimTimer.Stop();
            return;
        }

        int next = _srcGifCurrentFrame + 1;
        if (next >= _srcGifFrameCount || _srcGifFrameStartsSec[next] >= _endSec - 0.01)
        {
            next = SecondsToSourceGifFrame(_startSec);
        }

        _srcGifCurrentFrame = next;
        RenderGifFrameToTarget(_srcGifBitmap, _srcGifCanvasBitmap!, _srcGifCanvasGraphics!, _srcGifWriteable!, next);
        _sourceCurrentSec = Math.Clamp(_srcGifFrameStartsSec[next], _startSec, _endSec);
        UpdatePlayheadPosition(_sourceCurrentSec);
        _srcGifAnimTimer.Interval = TimeSpan.FromMilliseconds(_srcGifFrameDelaysMs[next]);
    }

    private int SecondsToSourceGifFrame(double seconds)
    {
        if (_srcGifFrameCount <= 1) return 0;
        for (int i = _srcGifFrameCount - 1; i >= 0; i--)
        {
            if (_srcGifFrameStartsSec[i] <= seconds + 0.005)
                return i;
        }
        return 0;
    }

    private void PreviewPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            double mediaDur = PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            if (mediaDur > 0.1)
            {
                bool wasFull = Math.Abs(_endSec - _totalDuration) < 0.05;
                _totalDuration = mediaDur;
                if (wasFull || _endSec > _totalDuration)
                    _endSec = _totalDuration;
            }
        }
        PreviewPlayer.Position = TimeSpan.FromSeconds(_startSec);
        PreviewPlayer.Pause();
        UpdateTrimVisuals();
    }

    private void PreviewPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_isSourcePlaying)
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(_startSec);
            PreviewPlayer.Play();
        }
    }

    private async void PreviewPlayer_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _sourcePreviewFailed = true;
        _isSourcePlaying = false;
        _playbackTimer.Stop();
        PlayOverlay.Visibility = Visibility.Collapsed;
        PrevFrameBtn.IsEnabled = false;
        NextFrameBtn.IsEnabled = false;
        FallbackHintPill.Visibility = Visibility.Visible;
        UpdateTrimVisuals();
        await ExtractPosterFrameToImageAsync(_sourcePath, SourceImageFallback, "source_poster.png");
    }

    private async Task ExtractPosterFrameToImageAsync(string mediaPath, System.Windows.Controls.Image targetImage, string fileName)
    {
        string posterPath = Path.Combine(_previewTempDir, fileName);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegCaps.ExecutablePath,
                Arguments = $"-y -hide_banner -loglevel error -ss 0 -i \"{mediaPath}\" -vframes 1 -q:v 2 \"{posterPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await proc.WaitForExitAsync(cts.Token);
            }

            if (File.Exists(posterPath) && new FileInfo(posterPath).Length > 0 && IsLoaded)
            {
                byte[] bytes = await File.ReadAllBytesAsync(posterPath);
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                }
                targetImage.Source = bmp;
                targetImage.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private void OnSourcePlaybackTick(object? sender, EventArgs e)
    {
        if (!_isSourcePlaying) return;
        double pos = PreviewPlayer.Position.TotalSeconds;
        if (pos >= _endSec - 0.03)
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(_startSec);
            pos = _startSec;
        }
        _sourceCurrentSec = Math.Clamp(pos, _startSec, _endSec);
        UpdatePlayheadPosition(_sourceCurrentSec);
    }

    private void ToggleSourcePlayback()
    {
        if (_isGenerating || _sourcePreviewFailed) return;

        if (!_isSourcePlaying && _selectedTrimTarget != null)
        {
            SetSelectedTrimTarget(null);
        }

        if (_sourceIsGif)
        {
            if (_srcGifFrameCount <= 1) return;
            if (_isSourcePlaying)
            {
                PauseSourcePlayback();
            }
            else
            {
                PauseResultVideoPlayback();
                double curSec = _srcGifFrameStartsSec[_srcGifCurrentFrame];
                if (curSec < _startSec || curSec >= _endSec - 0.02)
                {
                    _srcGifCurrentFrame = SecondsToSourceGifFrame(_startSec);
                    RenderGifFrameToTarget(_srcGifBitmap!, _srcGifCanvasBitmap!, _srcGifCanvasGraphics!, _srcGifWriteable!, _srcGifCurrentFrame);
                }
                _isSourcePlaying = true;
                PlayOverlay.Visibility = Visibility.Collapsed;
                _srcGifAnimTimer.Interval = TimeSpan.FromMilliseconds(_srcGifFrameDelaysMs[_srcGifCurrentFrame]);
                _srcGifAnimTimer.Start();
            }
            return;
        }

        if (_isSourcePlaying)
        {
            PauseSourcePlayback();
        }
        else
        {
            PauseResultVideoPlayback();
            double pos = PreviewPlayer.Position.TotalSeconds;
            if (pos < _startSec || pos >= _endSec - 0.05)
                PreviewPlayer.Position = TimeSpan.FromSeconds(_startSec);
            PreviewPlayer.Play();
            _isSourcePlaying = true;
            PlayOverlay.Visibility = Visibility.Collapsed;
            _playbackTimer.Start();
        }
    }

    private void PauseSourcePlayback()
    {
        _isSourcePlaying = false;
        _playbackTimer.Stop();
        _srcGifAnimTimer.Stop();
        _sourceSeekTimer.Stop();
        _pendingSourceSeekSec = null;
        if (!_sourceIsGif)
        {
            try { PreviewPlayer.Pause(); } catch { }
        }
        if (!_sourcePreviewFailed && (!_sourceIsGif || _srcGifFrameCount > 1))
        {
            PlayOverlay.Visibility = Visibility.Visible;
        }
    }

    private void Preview_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => ToggleSourcePlayback();

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_isGenerating) _generateCts?.Cancel();
            else Close();
        }
        else if (e.Key == Key.Space && !CustomSizeBox.IsKeyboardFocused && !_isGenerating)
        {
            e.Handled = true;
            ToggleSourcePlayback();
        }
        else if (e.Key == Key.Left && !CustomSizeBox.IsKeyboardFocused && !_isGenerating)
        {
            e.Handled = true;
            StepSourceFrame(-1);
        }
        else if (e.Key == Key.Right && !CustomSizeBox.IsKeyboardFocused && !_isGenerating)
        {
            e.Handled = true;
            StepSourceFrame(1);
        }
    }

    private void PrevFrame_Click(object sender, RoutedEventArgs e) => StepSourceFrame(-1);

    private void NextFrame_Click(object sender, RoutedEventArgs e) => StepSourceFrame(1);

    private void SetSelectedTrimTarget(string? target)
    {
        _selectedTrimTarget = target;
        RefreshTrimThumbSelectionVisuals();
        UpdateFrameStepTooltips();
    }

    private void RefreshTrimThumbSelectionVisuals()
    {
        ApplyThumbVisual(StartThumb, _selectedTrimTarget == "START");
        ApplyThumbVisual(EndThumb, _selectedTrimTarget == "END");
    }

    private static void ApplyThumbVisual(Border thumb, bool selected)
    {
        if (selected)
        {
            thumb.Background = SelectedThumbBrush;
            thumb.BorderBrush = System.Windows.Media.Brushes.White;
            thumb.BorderThickness = new Thickness(2);
            thumb.Effect = SelectedThumbGlow;
        }
        else
        {
            thumb.Background = NormalThumbBrush;
            thumb.BorderBrush = System.Windows.Media.Brushes.White;
            thumb.BorderThickness = new Thickness(1.5);
            thumb.Effect = null;
        }
    }

    private void UpdateFrameStepTooltips()
    {
        if (_selectedTrimTarget == "START")
        {
            PrevFrameBtn.ToolTip = Loc.T("起点前移一帧 (←)", "Nudge start -1 frame (←)");
            NextFrameBtn.ToolTip = Loc.T("起点后移一帧 (→)", "Nudge start +1 frame (→)");
        }
        else if (_selectedTrimTarget == "END")
        {
            PrevFrameBtn.ToolTip = Loc.T("终点前移一帧 (←)", "Nudge end -1 frame (←)");
            NextFrameBtn.ToolTip = Loc.T("终点后移一帧 (→)", "Nudge end +1 frame (→)");
        }
        else
        {
            PrevFrameBtn.ToolTip = Loc.T("上一帧 (←)", "Previous frame (←)");
            NextFrameBtn.ToolTip = Loc.T("下一帧 (→)", "Next frame (→)");
        }
    }

    private double StepTimestampByFrames(double currentSec, int deltaFrames)
    {
        if (_sourceIsGif && _srcGifFrameCount > 0)
        {
            // Build exact GIF boundary timestamps [frame0..frameN-1, totalDuration]
            int curIdx;
            if (currentSec >= _totalDuration - 0.005)
                curIdx = _srcGifFrameCount;
            else
                curIdx = SecondsToSourceGifFrame(currentSec);

            int nextIdx = Math.Clamp(curIdx + deltaFrames, 0, _srcGifFrameCount);
            return nextIdx >= _srcGifFrameCount ? _totalDuration : _srcGifFrameStartsSec[nextIdx];
        }

        double stepSec = 1.0 / Math.Clamp(_sourceFps, 5.0, 120.0);
        return currentSec + deltaFrames * stepSec;
    }

    private void StepSourceFrame(int deltaFrames)
    {
        if (_isGenerating || _sourcePreviewFailed) return;
        PauseSourcePlayback();

        double minSpan = Math.Min(MinTrimDurationSec, _totalDuration);

        if (_selectedTrimTarget == "START")
        {
            double candidate = StepTimestampByFrames(_startSec, deltaFrames);
            _startSec = Math.Clamp(candidate, 0, Math.Max(0, _endSec - minSpan));
            SeekSourcePreview(_startSec);
            UpdateTrimVisuals();
            return;
        }

        if (_selectedTrimTarget == "END")
        {
            double candidate = StepTimestampByFrames(_endSec, deltaFrames);
            _endSec = Math.Clamp(candidate, Math.Min(_totalDuration, _startSec + minSpan), _totalDuration);
            SeekSourcePreview(_endSec);
            UpdateTrimVisuals();
            return;
        }

        // Playhead stepping
        if (_sourceIsGif)
        {
            if (_srcGifBitmap == null || _srcGifFrameCount <= 1) return;
            int minFrame = SecondsToSourceGifFrame(_startSec);
            int maxFrame = SecondsToSourceGifFrame(_endSec);
            int nextFrame = Math.Clamp(_srcGifCurrentFrame + deltaFrames, minFrame, Math.Max(minFrame, maxFrame));
            _srcGifCurrentFrame = nextFrame;
            RenderGifFrameToTarget(_srcGifBitmap, _srcGifCanvasBitmap!, _srcGifCanvasGraphics!, _srcGifWriteable!, nextFrame);
            _sourceCurrentSec = Math.Clamp(_srcGifFrameStartsSec[nextFrame], _startSec, _endSec);
            UpdatePlayheadPosition(_sourceCurrentSec);
            return;
        }

        double stepSec = 1.0 / Math.Clamp(_sourceFps, 5.0, 120.0);
        double targetSec = Math.Clamp(_sourceCurrentSec + deltaFrames * stepSec, _startSec, _endSec);
        SeekSourcePreview(targetSec);
        UpdatePlayheadPosition(_sourceCurrentSec);
    }

    // ==================== Dual-Thumb Trim Logic ====================

    private void TrimCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTrimVisuals();

    private void StartThumb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isGenerating) return;
        SetSelectedTrimTarget("START");
        SeekSourcePreview(_startSec);
        UpdatePlayheadPosition(_startSec);
        BeginTrimDrag("START", StartThumb);
        e.Handled = true;
    }

    private void EndThumb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isGenerating) return;
        SetSelectedTrimTarget("END");
        SeekSourcePreview(_endSec);
        UpdatePlayheadPosition(_endSec);
        BeginTrimDrag("END", EndThumb);
        e.Handled = true;
    }

    private void TrimCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isGenerating) return;
        SetSelectedTrimTarget(null);
        double sec = Math.Clamp(PixelToSeconds(e.GetPosition(TrimCanvas).X), _startSec, _endSec);
        PauseSourcePlayback();
        SeekSourcePreview(sec);
        BeginTrimDrag("PLAYHEAD", TrimCanvas);
        e.Handled = true;
    }

    private void BeginTrimDrag(string target, UIElement captureEl)
    {
        PauseSourcePlayback();
        _dragTarget = target;
        captureEl.CaptureMouse();
        captureEl.MouseMove += OnTrimDragMove;
        captureEl.MouseLeftButtonUp += OnTrimDragEnd;
        captureEl.LostMouseCapture += OnTrimDragEnd;
    }

    private void OnTrimDragMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragTarget == null) return;
        double sec = PixelToSeconds(e.GetPosition(TrimCanvas).X);
        double minSpan = Math.Min(MinTrimDurationSec, _totalDuration);

        if (_dragTarget == "START")
        {
            _startSec = Math.Clamp(sec, 0, Math.Max(0, _endSec - minSpan));
            SeekSourcePreview(_startSec, throttleVideo: true);
            UpdateTrimVisuals();
        }
        else if (_dragTarget == "END")
        {
            _endSec = Math.Clamp(sec, Math.Min(_totalDuration, _startSec + minSpan), _totalDuration);
            SeekSourcePreview(_endSec, throttleVideo: true);
            UpdateTrimVisuals();
        }
        else if (_dragTarget == "PLAYHEAD")
        {
            double clamped = Math.Clamp(sec, _startSec, _endSec);
            SeekSourcePreview(clamped, throttleVideo: true);
        }
    }

    private void OnTrimDragEnd(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is UIElement el)
        {
            el.MouseMove -= OnTrimDragMove;
            el.MouseLeftButtonUp -= OnTrimDragEnd;
            el.LostMouseCapture -= OnTrimDragEnd;
            if (el.IsMouseCaptured) el.ReleaseMouseCapture();
        }
        _dragTarget = null;
        FlushPendingSourceSeek();
    }

    private void SeekSourcePreview(double seconds, bool throttleVideo = false)
    {
        double clamped = Math.Clamp(seconds, 0, _totalDuration);
        _sourceCurrentSec = clamped;
        UpdatePlayheadPosition(Math.Clamp(clamped, _startSec, _endSec));

        if (_sourceIsGif)
        {
            if (_srcGifBitmap != null && _srcGifFrameCount > 0)
            {
                int frame = SecondsToSourceGifFrame(clamped);
                if (frame != _srcGifCurrentFrame)
                {
                    _srcGifCurrentFrame = frame;
                    RenderGifFrameToTarget(_srcGifBitmap, _srcGifCanvasBitmap!, _srcGifCanvasGraphics!, _srcGifWriteable!, frame);
                }
            }
            return;
        }

        if (_sourcePreviewFailed) return;

        if (!throttleVideo)
        {
            _sourceSeekTimer.Stop();
            _pendingSourceSeekSec = null;
            _lastSourceSeekTickMs = Environment.TickCount64;
            try { PreviewPlayer.Position = TimeSpan.FromSeconds(clamped); } catch { }
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastSourceSeekTickMs >= VideoSeekThrottleMs)
        {
            _sourceSeekTimer.Stop();
            _pendingSourceSeekSec = null;
            _lastSourceSeekTickMs = now;
            try { PreviewPlayer.Position = TimeSpan.FromSeconds(clamped); } catch { }
        }
        else
        {
            _pendingSourceSeekSec = clamped;
            if (!_sourceSeekTimer.IsEnabled) _sourceSeekTimer.Start();
        }
    }

    private void FlushPendingSourceSeek()
    {
        _sourceSeekTimer.Stop();
        if (_pendingSourceSeekSec is { } target)
        {
            _pendingSourceSeekSec = null;
            _lastSourceSeekTickMs = Environment.TickCount64;
            if (!_sourceIsGif && !_sourcePreviewFailed)
            {
                try { PreviewPlayer.Position = TimeSpan.FromSeconds(target); } catch { }
            }
        }
    }

    private double UsableTrackWidth => Math.Max(1.0, TrimCanvas.ActualWidth - ThumbWidth);

    private double SecondsToPixel(double seconds)
    {
        double frac = _totalDuration > 0 ? Math.Clamp(seconds / _totalDuration, 0, 1) : 0;
        return (ThumbWidth / 2.0) + frac * UsableTrackWidth;
    }

    private double PixelToSeconds(double x)
    {
        double frac = Math.Clamp((x - ThumbWidth / 2.0) / UsableTrackWidth, 0, 1);
        return frac * _totalDuration;
    }

    private void UpdateTrimVisuals()
    {
        double w = TrimCanvas.ActualWidth;
        if (w <= ThumbWidth) return;

        double trackStart = ThumbWidth / 2.0;
        double trackW = UsableTrackWidth;
        TrackBg.Width = trackW;
        Canvas.SetLeft(TrackBg, trackStart);

        double startPx = SecondsToPixel(_startSec);
        double endPx = SecondsToPixel(_endSec);

        Canvas.SetLeft(StartThumb, startPx - ThumbWidth / 2.0);
        Canvas.SetLeft(EndThumb, endPx - ThumbWidth / 2.0);

        Canvas.SetLeft(RangeBar, startPx);
        RangeBar.Width = Math.Max(2.0, endPx - startPx);

        Canvas.SetLeft(LeftMask, trackStart);
        LeftMask.Width = Math.Max(0, startPx - trackStart);

        Canvas.SetLeft(RightMask, endPx);
        RightMask.Width = Math.Max(0, (trackStart + trackW) - endPx);

        _sourceCurrentSec = Math.Clamp(_sourceCurrentSec, _startSec, _endSec);
        UpdatePlayheadPosition(_sourceCurrentSec);

        double selectedDur = Math.Max(0.1, _endSec - _startSec);
        TrimReadoutText.Text = Loc.T(
            $"起点 {FormatSecPrecise(_startSec)} · 终点 {FormatSecPrecise(_endSec)} · {selectedDur:F1}s",
            $"{FormatSecPrecise(_startSec)} – {FormatSecPrecise(_endSec)} · {selectedDur:F1}s");
        SourceInfoText.Text = $"{_sourceWidth} × {_sourceHeight} · {selectedDur:F1}s";

        bool isTrimmed = _startSec > 0.05 || (_totalDuration - _endSec) > 0.05;
        ResetTrimBtn.IsEnabled = isTrimmed && !_isGenerating;
        PrevFrameBtn.IsEnabled = !_isGenerating && !_sourcePreviewFailed;
        NextFrameBtn.IsEnabled = !_isGenerating && !_sourcePreviewFailed;
        UpdateVideoSizeEstimate();
        UpdateGifQualityWarning();
    }

    private void UpdatePlayheadPosition(double seconds)
    {
        Canvas.SetLeft(PlayheadLine, SecondsToPixel(seconds) - 1.0);
    }

    private void ResetTrim_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        PauseSourcePlayback();
        SetSelectedTrimTarget(null);
        _startSec = 0;
        _endSec = _totalDuration;
        SeekSourcePreview(0);
        UpdateTrimVisuals();
    }

    // ==================== Export Format & Parameter Controls ====================

    private void ExportFormat_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            _exportFormat = tag switch
            {
                "Mkv" => OutputFormat.Mkv,
                "Gif" => OutputFormat.Gif,
                _ => OutputFormat.Mp4
            };
            RefreshExportFormatUi();
        }
    }

    private void RefreshExportFormatUi()
    {
        bool isMp4 = _exportFormat == OutputFormat.Mp4;
        bool isMkv = _exportFormat == OutputFormat.Mkv;
        bool isGif = _exportFormat == OutputFormat.Gif;

        ApplyColoredSegment(FormatMp4Btn, isMp4, System.Windows.Media.Color.FromArgb(0x34, 0x38, 0xBD, 0xF8), System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
        ApplyColoredSegment(FormatMkvBtn, isMkv, System.Windows.Media.Color.FromArgb(0x34, 0xA8, 0x55, 0xF7), System.Windows.Media.Color.FromRgb(0xC0, 0x84, 0xFC));
        ApplyColoredSegment(FormatGifBtn, isGif, System.Windows.Media.Color.FromArgb(0x34, 0xF5, 0x9E, 0x0B), System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24));

        VideoSettingsPanel.Visibility = isGif ? Visibility.Collapsed : Visibility.Visible;
        GifSettingsPanel.Visibility = isGif ? Visibility.Visible : Visibility.Collapsed;

        string fmtName = FormatBadgeHelper.GetFormatDisplayName(_exportFormat);
        GenerateBtn.Content = Loc.T($"生成 {fmtName} 预览", $"Generate {fmtName} Preview");
        UpdateVideoSizeEstimate();
        UpdateGifQualityWarning();
    }

    private void VideoTier_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            _compressionTier = tag switch
            {
                "Original" => VideoCompressionTier.Original,
                "Light" => VideoCompressionTier.Light,
                "Extreme" => VideoCompressionTier.Extreme,
                _ => VideoCompressionTier.Medium
            };
            RefreshVideoTierStyles();
        }
    }

    private void RefreshVideoTierStyles()
    {
        ApplyActivePill(TierOrigBtn, _compressionTier == VideoCompressionTier.Original);
        ApplyActivePill(TierLightBtn, _compressionTier == VideoCompressionTier.Light);
        ApplyActivePill(TierMediumBtn, _compressionTier == VideoCompressionTier.Medium);
        ApplyActivePill(TierExtremeBtn, _compressionTier == VideoCompressionTier.Extreme);
        UpdateVideoSizeEstimate();
    }

    private void IncludeAudioToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing || !_sourceHasAudio) return;
        _includeAudio = IncludeAudioCheck.IsChecked == true;
        UpdateVideoSizeEstimate();
    }

    private void RefreshIncludeAudioUi()
    {
        bool prevInit = _initializing;
        _initializing = true;
        if (_sourceHasAudio)
        {
            IncludeAudioCheck.IsEnabled = true;
            IncludeAudioCheck.IsChecked = _includeAudio;
            IncludeAudioLabel.Opacity = 1.0;
            IncludeAudioLabel.Text = Loc.T("导出音频", "Export Audio");
            IncludeAudioRow.ToolTip = null;
        }
        else
        {
            IncludeAudioCheck.IsEnabled = false;
            IncludeAudioCheck.IsChecked = false;
            IncludeAudioLabel.Opacity = 0.45;
            IncludeAudioLabel.Text = Loc.T("导出音频（无音轨）", "Export Audio (No track)");
            IncludeAudioRow.ToolTip = Loc.T("当前原素材不包含音轨", "Source media contains no audio track");
        }
        _initializing = prevInit;
    }

    private void UpdateVideoSizeEstimate()
    {
        double selectedDur = Math.Max(0.15, _endSec - _startSec);
        bool willExportAudio = _sourceHasAudio && _includeAudio;
        var plan = VideoEditService.ComputePlan(
            _sourcePath, _sourceSizeBytes, _totalDuration,
            _sourceWidth, _sourceHeight, willExportAudio,
            selectedDur, _compressionTier);

        // Always display the fixed original file size on the left so trimming only updates the estimated export size
        EstimateSourceSizeText.Text = FormatBytes(_sourceSizeBytes);
        EstimateOutputSizeText.Text = Loc.T($"约 {FormatBytes(plan.EstimatedOutputBytes)}", $"~{FormatBytes(plan.EstimatedOutputBytes)}");

        bool scaled = plan.OutputWidth < (_sourceWidth & ~1) || plan.OutputHeight < (_sourceHeight & ~1);
        string resNote = scaled
            ? Loc.T($"智能缩放 {_sourceWidth}×{_sourceHeight} → {plan.OutputWidth}×{plan.OutputHeight}",
                    $"Auto-scale {_sourceWidth}×{_sourceHeight} → {plan.OutputWidth}×{plan.OutputHeight}")
            : Loc.T($"保持原分辨率 {plan.OutputWidth}×{plan.OutputHeight}",
                    $"Keep resolution {plan.OutputWidth}×{plan.OutputHeight}");

        string audioNote = plan.IsGifToVideo
            ? Loc.T("GIF 转视频体积将大幅缩小", "Video compresses much smaller than GIF")
            : (!_sourceHasAudio
                ? Loc.T("原素材无音轨", "No audio track")
                : (willExportAudio ? Loc.T("导出音频", "Audio included") : Loc.T("静音导出（不含音频）", "Muted (no audio)")));

        EstimateMetaHintText.Text = $"{resNote} · {audioNote}";
    }

    private void UpdateGifQualityWarning()
    {
        double selectedDur = Math.Max(0.15, _endSec - _startSec);
        double mbPerSec = _targetMb / selectedDur;

        // Severe: < 0.16 MB/s or > 60s under tight budget -> heavy blur / very choppy FPS
        if (mbPerSec < 0.16 || (selectedDur > 60.0 && mbPerSec < 0.30))
        {
            GifQualityWarningBanner.Background = SevereWarnBg;
            GifQualityWarningBanner.BorderBrush = SevereWarnBorder;
            GifQualityWarningText.Foreground = SevereWarnFg;
            GifQualityWarningText.Text = Loc.T(
                $"⚠ 当前片段较长（{selectedDur:F0}s）而目标仅 {FormatMbNumber(_targetMb)} MB，压成 GIF 后画质会明显模糊且帧率偏低，建议缩短裁剪时长或改为导出 MP4。",
                $"⚠ Long clip ({selectedDur:F0}s) for a {FormatMbNumber(_targetMb)} MB GIF — expect visible blur & low FPS. Trim shorter or export MP4 instead.");
            GifQualityWarningBanner.Visibility = Visibility.Visible;
        }
        // Moderate: 0.16..0.35 MB/s or > 30s with < 0.50 MB/s -> noticeable compromise
        else if (mbPerSec < 0.35 || (selectedDur > 30.0 && mbPerSec < 0.50))
        {
            GifQualityWarningBanner.Background = ModWarnBg;
            GifQualityWarningBanner.BorderBrush = ModWarnBorder;
            GifQualityWarningText.Foreground = ModWarnFg;
            GifQualityWarningText.Text = Loc.T(
                $"⚠ 片段偏长（{selectedDur:F0}s）且目标体积偏小，GIF 清晰度或流畅度会有所下降，可适当缩短长度或调大目标体积。",
                $"⚠ Tight size budget for a {selectedDur:F0}s clip — GIF sharpness or smoothness may drop. Consider trimming shorter or raising target size.");
            GifQualityWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            GifQualityWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void PresetSize_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        if (sender is System.Windows.Controls.Button btn &&
            btn.Tag is string tag &&
            double.TryParse(tag, CultureInfo.InvariantCulture, out double mb))
        {
            _targetMb = mb;
            _initializing = true;
            CustomSizeBox.Text = FormatMbNumber(mb);
            _initializing = false;
            SaveGifPreferences();
            RefreshSizeButtonStyles();
            UpdateGifQualityWarning();
        }
    }

    private void CustomSizeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        if (double.TryParse(CustomSizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) &&
            mb >= 0.3 && mb <= 500.0)
        {
            _targetMb = mb;
            SaveGifPreferences();
            RefreshSizeButtonStyles();
            UpdateGifQualityWarning();
        }
    }

    private void CustomSizeBox_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => RefreshSizeButtonStyles();

    private void Strategy_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            _strategy = tag == "Clarity"
                ? GifCompressionStrategy.ClarityFirst
                : GifCompressionStrategy.SmoothnessFirst;
            SaveGifPreferences();
            RefreshStrategyStyles();
        }
    }

    private void LoopToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _loopGif = LoopCheck.IsChecked == true;
        SaveGifPreferences();
    }

    private void SaveGifPreferences()
    {
        var s = _settingsService.Settings;
        s.GifTargetSizeMb = _targetMb;
        s.GifStrategy = _strategy;
        s.GifLoop = _loopGif;
        _settingsService.Save();
    }

    private void RefreshSizeButtonStyles()
    {
        bool is5 = Math.Abs(_targetMb - 5.0) < 0.01;
        bool is10 = Math.Abs(_targetMb - 10.0) < 0.01;
        bool is20 = Math.Abs(_targetMb - 20.0) < 0.01;
        ApplyActivePill(Preset5Btn, is5);
        ApplyActivePill(Preset10Btn, is10);
        ApplyActivePill(Preset20Btn, is20);

        bool customHighlighted = CustomSizeBox.IsKeyboardFocused || (!is5 && !is10 && !is20);
        CustomSizeContainer.BorderBrush = customHighlighted
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x88, 0x38, 0xBD, 0xF8))
            : (System.Windows.Media.Brush)FindResource("HairlineBorderBrush");
    }

    private void RefreshStrategyStyles()
    {
        bool smooth = _strategy == GifCompressionStrategy.SmoothnessFirst;
        ApplyColoredSegment(SmoothnessFirstBtn, smooth, System.Windows.Media.Color.FromArgb(0x34, 0x38, 0xBD, 0xF8), System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
        ApplyColoredSegment(ClarityFirstBtn, !smooth, System.Windows.Media.Color.FromArgb(0x34, 0x38, 0xBD, 0xF8), System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
        StrategyHintText.Text = smooth
            ? Loc.T("优先保留高帧率流畅度，超体积时先缩分辨率再降帧率", "Preserves higher FPS first; scales down resolution earlier")
            : Loc.T("优先保留高分辨率与色彩，超体积时先降帧率再缩分辨率", "Preserves sharpness & colors first; lowers FPS before resolution");
    }

    private static void ApplyActivePill(System.Windows.Controls.Button btn, bool active)
    {
        if (active)
        {
            btn.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x38, 0xBD, 0xF8));
            btn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x88, 0x38, 0xBD, 0xF8));
            btn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x38, 0xBD, 0xF8));
        }
        else
        {
            btn.ClearValue(BackgroundProperty);
            btn.ClearValue(BorderBrushProperty);
            btn.ClearValue(ForegroundProperty);
        }
    }

    private static void ApplyColoredSegment(System.Windows.Controls.Button btn, bool active, System.Windows.Media.Color bg, System.Windows.Media.Color fg)
    {
        if (active)
        {
            btn.Background = new SolidColorBrush(bg);
            btn.Foreground = new SolidColorBrush(fg);
        }
        else
        {
            btn.Background = System.Windows.Media.Brushes.Transparent;
            btn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
        }
    }

    // ==================== Generate Preview Variant (Video or GIF) ====================

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;

        if (_exportFormat == OutputFormat.Gif)
        {
            await GenerateGifVariantAsync();
        }
        else
        {
            await GenerateVideoVariantAsync();
        }
    }

    private async Task GenerateGifVariantAsync()
    {
        if (!double.TryParse(CustomSizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) ||
            mb < 0.3 || mb > 500.0)
        {
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressStatusText.Text = Loc.T("请输入有效的目标大小（0.3 – 500 MB）。", "Please enter a valid target size (0.3 – 500 MB).");
            return;
        }

        _targetMb = mb;
        SaveGifPreferences();
        PauseSourcePlayback();
        PauseResultVideoPlayback();

        _isGenerating = true;
        SetGeneratingUiState(true);
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStatusText.Text = Loc.T("正在分析素材并计算最佳压缩参数…", "Analyzing clip & estimating optimal GIF parameters…");
        SetProgressPercent(10);

        int idx = _nextVariantNumber++;
        string tempGifOut = Path.Combine(_previewTempDir, $"variant_{idx:D2}.gif");
        double startSnapshot = _startSec;
        double endSnapshot = _endSec;
        var strategySnapshot = _strategy;
        bool loopSnapshot = _loopGif;
        double targetSnapshot = _targetMb;

        _generateCts = new CancellationTokenSource();
        var req = new GifExportRequest(
            SourceVideoPath: _sourcePath,
            OutputGifPath: tempGifOut,
            StartSeconds: startSnapshot,
            EndSeconds: endSnapshot,
            TargetSizeMb: targetSnapshot,
            Strategy: strategySnapshot,
            Loop: loopSnapshot);

        var progress = new Progress<GifExportProgress>(p =>
        {
            ProgressStatusText.Text = p.StatusText;
            SetProgressPercent(p.ProgressPercent);
        });

        try
        {
            var res = await GifEncoderService.ExportToTargetSizeAsync(_ffmpegCaps.ExecutablePath, req, progress, _generateCts.Token);
            if (res.Success)
            {
                var item = GeneratedMediaVariant.FromGif(idx, res, strategySnapshot);
                _variants.Add(item);
                SelectPreviewVariant(item);
                RefreshSaveSummary();
                VariantsScroll.ScrollToRightEnd();
                ProgressPanel.Visibility = Visibility.Collapsed;
            }
            else if (!_generateCts.IsCancellationRequested)
            {
                ProgressStatusText.Text = res.ErrorMessage ?? Loc.T("GIF 生成失败。", "GIF generation failed.");
            }
            else
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _isGenerating = false;
            _generateCts?.Dispose();
            _generateCts = null;
            if (IsLoaded) SetGeneratingUiState(false);
        }
    }

    private async Task GenerateVideoVariantAsync()
    {
        PauseSourcePlayback();
        PauseResultVideoPlayback();

        _isGenerating = true;
        SetGeneratingUiState(true);
        ProgressPanel.Visibility = Visibility.Visible;
        string fmtLabel = FormatBadgeHelper.GetFormatDisplayName(_exportFormat);
        ProgressStatusText.Text = Loc.T($"正在导出 {fmtLabel} 预览…", $"Exporting {fmtLabel} preview…");
        SetProgressPercent(8);

        int idx = _nextVariantNumber++;
        string ext = _exportFormat == OutputFormat.Mkv ? ".mkv" : ".mp4";
        string tempOut = Path.Combine(_previewTempDir, $"variant_{idx:D2}{ext}");
        var fmtSnapshot = _exportFormat;
        var tierSnapshot = _compressionTier;

        _generateCts = new CancellationTokenSource();
        var req = new VideoEditRequest(
            SourcePath: _sourcePath,
            OutputPath: tempOut,
            TargetFormat: fmtSnapshot,
            StartSeconds: _startSec,
            EndSeconds: _endSec,
            Tier: tierSnapshot,
            IncludeAudio: _sourceHasAudio && _includeAudio);

        var progress = new Progress<VideoEditProgress>(p =>
        {
            ProgressStatusText.Text = p.StatusText;
            SetProgressPercent(p.ProgressPercent);
        });

        try
        {
            var res = await VideoEditService.ExportAsync(_ffmpegCaps, req, progress, _generateCts.Token);
            if (res.Success)
            {
                var item = GeneratedMediaVariant.FromVideo(idx, res, tierSnapshot, _sourceSizeBytes);
                _variants.Add(item);
                SelectPreviewVariant(item);
                RefreshSaveSummary();
                VariantsScroll.ScrollToRightEnd();
                ProgressPanel.Visibility = Visibility.Collapsed;
            }
            else if (!_generateCts.IsCancellationRequested)
            {
                ProgressStatusText.Text = res.ErrorMessage ?? Loc.T("视频导出失败。", "Video export failed.");
            }
            else
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _isGenerating = false;
            _generateCts?.Dispose();
            _generateCts = null;
            if (IsLoaded) SetGeneratingUiState(false);
        }
    }

    private void AbortGen_Click(object sender, RoutedEventArgs e) => _generateCts?.Cancel();

    private void SetGeneratingUiState(bool generating)
    {
        ControlsPanel.IsEnabled = !generating;
        TrimCanvas.IsEnabled = !generating;
        PrevFrameBtn.IsEnabled = !generating && !_sourcePreviewFailed;
        NextFrameBtn.IsEnabled = !generating && !_sourcePreviewFailed;
        ResetTrimBtn.IsEnabled = !generating && (_startSec > 0.05 || (_totalDuration - _endSec) > 0.05);
        GenerateBtn.Visibility = generating ? Visibility.Collapsed : Visibility.Visible;
        AbortGenBtn.Visibility = generating ? Visibility.Visible : Visibility.Collapsed;
        SaveAllBtn.IsEnabled = !generating && CanSaveAll();
    }

    private void SetProgressPercent(double percent)
    {
        double clamped = Math.Clamp(percent, 0, 100);
        if (ProgressFill.Parent is FrameworkElement parent && parent.ActualWidth > 0)
        {
            ProgressFill.Width = parent.ActualWidth * (clamped / 100.0);
        }
    }

    // ==================== Right-Column Preview & Horizontal Variant Cards ====================

    private void VariantCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;
        if (sender is FrameworkElement fe && fe.DataContext is GeneratedMediaVariant v)
        {
            SelectPreviewVariant(v);
        }
    }

    private static bool IsInsideButton(DependencyObject? dep)
    {
        while (dep != null)
        {
            if (dep is System.Windows.Controls.Primitives.ButtonBase) return true;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return false;
    }

    private void SaveVariant_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is GeneratedMediaVariant v)
        {
            if (v.IsSaved) return;
            try
            {
                string savedPath = SaveSingleVariantToDisk(v);
                RefreshSaveSummary(Loc.T($"已保存 {Path.GetFileName(savedPath)}", $"Saved {Path.GetFileName(savedPath)}"));
            }
            catch (Exception ex)
            {
                SaveSummaryText.Text = Loc.T($"保存失败：{ex.Message}", $"Save failed: {ex.Message}");
            }
        }
    }

    private void DeleteVariant_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is GeneratedMediaVariant v)
        {
            bool wasActive = ReferenceEquals(_activePreviewVariant, v);
            if (wasActive)
            {
                // Release video player handle BEFORE attempting to delete temp file
                ClearOutputPreview();
            }
            _variants.Remove(v);
            try { if (File.Exists(v.TempOutputPath)) File.Delete(v.TempOutputPath); } catch { }

            if (wasActive && _variants.Count > 0)
            {
                SelectPreviewVariant(_variants[^1]);
            }
            RefreshSaveSummary();
        }
    }

    private void SaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating || !CanSaveAll()) return;

        try
        {
            foreach (var v in _variants)
            {
                if (!v.IsSaved)
                {
                    SaveSingleVariantToDisk(v);
                }
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SaveSummaryText.Text = Loc.T($"保存失败：{ex.Message}", $"Save failed: {ex.Message}");
        }
    }

    private string SaveSingleVariantToDisk(GeneratedMediaVariant v)
    {
        Directory.CreateDirectory(_sourceDir);

        string targetExt = v.Format switch
        {
            OutputFormat.Mkv => ".mkv",
            OutputFormat.Gif => ".gif",
            _ => ".mp4"
        };

        // Never overwrite source file or any previously exported file:
        // Same extension -> stem_edit.ext, stem_edit_2.ext...
        // Different extension -> stem.ext, stem_2.ext...
        string baseStem = string.Equals(targetExt, _sourceExt, StringComparison.OrdinalIgnoreCase)
            ? $"{_sourceStem}_edit"
            : _sourceStem;

        string destPath = Path.Combine(_sourceDir, $"{baseStem}{targetExt}");
        int suffix = 2;
        while (File.Exists(destPath))
        {
            destPath = Path.Combine(_sourceDir, $"{baseStem}_{suffix}{targetExt}");
            suffix++;
        }

        File.Copy(v.TempOutputPath, destPath, overwrite: false);
        v.IsSaved = true;
        _savedPaths.Add(destPath);
        _primarySavedDetail ??= $"{v.SizeDisplay} · {v.Width}×{v.Height} · {v.RightMetric}";
        return destPath;
    }

    private void OpenSavedFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? target = _savedPaths.Count > 0 ? _savedPaths[^1] : null;
            if (!string.IsNullOrEmpty(target) && File.Exists(target))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
            }
            else
            {
                Directory.CreateDirectory(_sourceDir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_sourceDir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private bool CanSaveAll() => _variants.Any(v => !v.IsSaved);

    private void RefreshSaveSummary(string? customStatus = null)
    {
        int total = _variants.Count;
        int unsaved = _variants.Count(v => !v.IsSaved);

        VariantsCountText.Text = total.ToString(CultureInfo.InvariantCulture);
        StripEmptyHint.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenSavedFolderBtn.Visibility = _savedPaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrEmpty(customStatus))
        {
            SaveSummaryText.Text = customStatus;
        }
        else if (total == 0)
        {
            SaveSummaryText.Text = Loc.T("请先在左侧生成预览", "Generate a preview on the left");
        }
        else if (unsaved == 0)
        {
            SaveSummaryText.Text = Loc.T($"已全部保存（共 {_savedPaths.Count} 个文件）", $"All saved ({_savedPaths.Count} file(s))");
        }
        else
        {
            SaveSummaryText.Text = Loc.T($"待保存：{unsaved} 个版本", $"Pending: {unsaved} variant(s)");
        }

        SaveAllBtn.Content = unsaved > 0
            ? Loc.T($"保存全部 ({unsaved})", $"Save All ({unsaved})")
            : Loc.T("保存全部", "Save All");
        SaveAllBtn.IsEnabled = !_isGenerating && CanSaveAll();
    }

    private void SelectPreviewVariant(GeneratedMediaVariant variant)
    {
        foreach (var v in _variants)
            v.IsActivePreview = ReferenceEquals(v, variant);
        _activePreviewVariant = variant;

        SelectedMetaTop.Foreground = variant.SizeBrush;
        SelectedMetaTop.Text = variant.TopMetaSummary;

        if (variant.Format == OutputFormat.Gif)
        {
            ReleaseResultVideoPlayer();
            ResultVideoContainer.Visibility = Visibility.Collapsed;
            ResultMuteBtn.Visibility = Visibility.Collapsed;
            LoadAnimatedGifPreview(variant);
        }
        else
        {
            StopAndDisposeResultGifAnimator();
            GifPreviewImage.Source = null;
            GifPreviewImage.Visibility = Visibility.Collapsed;
            GifReplayOverlay.Visibility = Visibility.Collapsed;
            ResultMuteBtn.Visibility = variant.HasAudio ? Visibility.Visible : Visibility.Collapsed;
            LoadGeneratedVideoPreview(variant);
        }
        ResultTransportBar.Visibility = Visibility.Visible;
        UpdateResultPlayIcon();
    }

    private void LoadGeneratedVideoPreview(GeneratedMediaVariant variant)
    {
        ReleaseResultVideoPlayer();
        _resultVideoFailed = false;
        _resultTotalDuration = Math.Max(0.2, variant.DurationSeconds);
        _resultCurrentSec = 0;
        EmptyPlaceholder.Visibility = Visibility.Collapsed;
        ResultVideoFallbackImage.Source = null;
        ResultVideoFallbackImage.Visibility = Visibility.Collapsed;
        ResultVideoContainer.Visibility = Visibility.Visible;
        ResultPlayOverlay.Visibility = Visibility.Visible;
        UpdateResultScrubVisuals(0, _resultTotalDuration);

        try
        {
            ResultVideoPlayer.IsMuted = _isResultMuted;
            ResultVideoPlayer.Source = new Uri(variant.TempOutputPath, UriKind.Absolute);
            ResultVideoPlayer.Position = TimeSpan.Zero;
            ResultVideoPlayer.Pause();
        }
        catch
        {
            _resultVideoFailed = true;
            ResultPlayOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void ResultVideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (ResultVideoPlayer.NaturalDuration.HasTimeSpan)
        {
            double dur = ResultVideoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            if (dur > 0.05) _resultTotalDuration = dur;
        }
        ResultVideoPlayer.Position = TimeSpan.Zero;
        ResultVideoPlayer.Pause();
        _isResultVideoPlaying = false;
        _resultCurrentSec = 0;
        ResultPlayOverlay.Visibility = Visibility.Visible;
        UpdateResultScrubVisuals(0, _resultTotalDuration);
        UpdateResultPlayIcon();
    }

    private void ResultVideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _resultPlaybackTimer.Stop();
        ResultVideoPlayer.Position = TimeSpan.Zero;
        ResultVideoPlayer.Pause();
        _isResultVideoPlaying = false;
        _resultCurrentSec = 0;
        ResultPlayOverlay.Visibility = Visibility.Visible;
        UpdateResultScrubVisuals(0, _resultTotalDuration);
        UpdateResultPlayIcon();
    }

    private async void ResultVideoPlayer_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _resultPlaybackTimer.Stop();
        _resultVideoFailed = true;
        _isResultVideoPlaying = false;
        ResultPlayOverlay.Visibility = Visibility.Collapsed;
        UpdateResultPlayIcon();
        if (_activePreviewVariant != null && File.Exists(_activePreviewVariant.TempOutputPath))
        {
            await ExtractPosterFrameToImageAsync(
                _activePreviewVariant.TempOutputPath,
                ResultVideoFallbackImage,
                $"result_poster_{_activePreviewVariant.Index}.png");
        }
    }

    private void OnResultVideoPlaybackTick(object? sender, EventArgs e)
    {
        if (!_isResultVideoPlaying || _isDraggingResultScrub) return;
        double pos = ResultVideoPlayer.Position.TotalSeconds;
        _resultCurrentSec = Math.Clamp(pos, 0, _resultTotalDuration);
        UpdateResultScrubVisuals(_resultCurrentSec, _resultTotalDuration);
    }

    private void ResultVideo_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;
        ToggleResultPlayback();
    }

    private void ResultTransportPlay_Click(object sender, RoutedEventArgs e) => ToggleResultPlayback();

    private void ToggleResultPlayback()
    {
        if (_activePreviewVariant == null) return;

        if (_activePreviewVariant.Format == OutputFormat.Gif)
        {
            if (_gifBitmap == null || _gifFrameCount <= 1) return;
            if (_isResultGifPlaying)
            {
                PauseResultGifPlayback();
            }
            else
            {
                PauseSourcePlayback();
                GifReplayOverlay.Visibility = Visibility.Collapsed;
                if (_gifCurrentFrame >= _gifFrameCount - 1)
                {
                    _gifCurrentFrame = 0;
                    RenderGifFrameToTarget(_gifBitmap, _gifCanvasBitmap!, _gifCanvasGraphics!, _gifWriteable!, 0);
                    _resultCurrentSec = 0;
                    UpdateResultScrubVisuals(0, _resultTotalDuration);
                }
                _isResultGifPlaying = true;
                _gifAnimTimer.Interval = TimeSpan.FromMilliseconds(_gifFrameDelaysMs[_gifCurrentFrame]);
                _gifAnimTimer.Start();
                UpdateResultPlayIcon();
            }
            return;
        }

        if (_resultVideoFailed) return;
        if (_isResultVideoPlaying)
        {
            PauseResultVideoPlayback();
        }
        else
        {
            PauseSourcePlayback();
            if (_resultCurrentSec >= _resultTotalDuration - 0.05)
            {
                ResultVideoPlayer.Position = TimeSpan.Zero;
                _resultCurrentSec = 0;
            }
            ResultVideoPlayer.IsMuted = _isResultMuted;
            ResultVideoPlayer.Play();
            _isResultVideoPlaying = true;
            ResultPlayOverlay.Visibility = Visibility.Collapsed;
            _resultPlaybackTimer.Start();
            UpdateResultPlayIcon();
        }
    }

    private void PauseResultVideoPlayback()
    {
        _resultPlaybackTimer.Stop();
        if (!_isResultVideoPlaying) return;
        _isResultVideoPlaying = false;
        try { ResultVideoPlayer.Pause(); } catch { }
        if (!_resultVideoFailed) ResultPlayOverlay.Visibility = Visibility.Visible;
        UpdateResultPlayIcon();
    }

    private void PauseResultGifPlayback()
    {
        _gifAnimTimer.Stop();
        _isResultGifPlaying = false;
        UpdateResultPlayIcon();
    }

    private void UpdateResultPlayIcon()
    {
        bool playing = _isResultVideoPlaying || _isResultGifPlaying;
        ResultPlayIcon.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        ResultPauseIcon.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== Right Preview Interactive Scrub Bar ====================

    private void ResultScrubCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResultScrubVisuals(_resultCurrentSec, _resultTotalDuration);
    }

    private void ResultScrubCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_activePreviewVariant == null) return;
        if (_activePreviewVariant.Format != OutputFormat.Gif && _resultVideoFailed) return;

        _wasResultPlayingBeforeScrub = _isResultVideoPlaying || _isResultGifPlaying;
        if (_activePreviewVariant.Format == OutputFormat.Gif)
            PauseResultGifPlayback();
        else
            PauseResultVideoPlayback();

        _isDraggingResultScrub = true;
        ResultScrubCanvas.CaptureMouse();
        ResultScrubCanvas.MouseMove += OnResultScrubMove;
        ResultScrubCanvas.MouseLeftButtonUp += OnResultScrubEnd;
        ResultScrubCanvas.LostMouseCapture += OnResultScrubEnd;

        SeekResultByPixel(e.GetPosition(ResultScrubCanvas).X);
        e.Handled = true;
    }

    private void OnResultScrubMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingResultScrub) return;
        SeekResultByPixel(e.GetPosition(ResultScrubCanvas).X, throttleVideo: true);
    }

    private void OnResultScrubEnd(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingResultScrub) return;
        _isDraggingResultScrub = false;
        ResultScrubCanvas.MouseMove -= OnResultScrubMove;
        ResultScrubCanvas.MouseLeftButtonUp -= OnResultScrubEnd;
        ResultScrubCanvas.LostMouseCapture -= OnResultScrubEnd;
        if (ResultScrubCanvas.IsMouseCaptured) ResultScrubCanvas.ReleaseMouseCapture();

        FlushPendingResultSeek();

        if (_wasResultPlayingBeforeScrub && _activePreviewVariant != null)
        {
            if (_resultCurrentSec < _resultTotalDuration - 0.05)
                ToggleResultPlayback();
        }
    }

    private void SeekResultByPixel(double x, bool throttleVideo = false)
    {
        const double thumbW = 12.0;
        double usable = Math.Max(1.0, ResultScrubCanvas.ActualWidth - thumbW);
        double frac = Math.Clamp((x - thumbW / 2.0) / usable, 0, 1);
        double targetSec = frac * _resultTotalDuration;
        _resultCurrentSec = targetSec;

        if (_activePreviewVariant?.Format == OutputFormat.Gif)
        {
            if (_gifBitmap != null && _gifFrameCount > 0)
            {
                GifReplayOverlay.Visibility = Visibility.Collapsed;
                int frame = SecondsToResultGifFrame(targetSec);
                if (frame != _gifCurrentFrame)
                {
                    _gifCurrentFrame = frame;
                    RenderGifFrameToTarget(_gifBitmap, _gifCanvasBitmap!, _gifCanvasGraphics!, _gifWriteable!, frame);
                }
            }
        }
        else if (!_resultVideoFailed)
        {
            if (!throttleVideo)
            {
                _resultSeekTimer.Stop();
                _pendingResultSeekSec = null;
                _lastResultSeekTickMs = Environment.TickCount64;
                try { ResultVideoPlayer.Position = TimeSpan.FromSeconds(targetSec); } catch { }
            }
            else
            {
                long now = Environment.TickCount64;
                if (now - _lastResultSeekTickMs >= VideoSeekThrottleMs)
                {
                    _resultSeekTimer.Stop();
                    _pendingResultSeekSec = null;
                    _lastResultSeekTickMs = now;
                    try { ResultVideoPlayer.Position = TimeSpan.FromSeconds(targetSec); } catch { }
                }
                else
                {
                    _pendingResultSeekSec = targetSec;
                    if (!_resultSeekTimer.IsEnabled) _resultSeekTimer.Start();
                }
            }
        }

        UpdateResultScrubVisuals(targetSec, _resultTotalDuration);
    }

    private void FlushPendingResultSeek()
    {
        _resultSeekTimer.Stop();
        if (_pendingResultSeekSec is { } target)
        {
            _pendingResultSeekSec = null;
            _lastResultSeekTickMs = Environment.TickCount64;
            if (_activePreviewVariant?.Format != OutputFormat.Gif && !_resultVideoFailed)
            {
                try { ResultVideoPlayer.Position = TimeSpan.FromSeconds(target); } catch { }
            }
        }
    }

    private int SecondsToResultGifFrame(double seconds)
    {
        if (_gifFrameCount <= 1 || _gifFrameStartsSec.Length == 0) return 0;
        for (int i = _gifFrameCount - 1; i >= 0; i--)
        {
            if (_gifFrameStartsSec[i] <= seconds + 0.005)
                return i;
        }
        return 0;
    }

    private void UpdateResultScrubVisuals(double currentSec, double totalSec)
    {
        double safeTotal = Math.Max(0.1, totalSec);
        double clamped = Math.Clamp(currentSec, 0, safeTotal);
        ResultCurTimeText.Text = FormatSec(clamped);
        ResultTotalTimeText.Text = FormatSec(safeTotal);

        const double thumbW = 12.0;
        double w = ResultScrubCanvas.ActualWidth;
        if (w <= thumbW) return;

        double usable = w - thumbW;
        double frac = clamped / safeTotal;
        double thumbCenter = thumbW / 2.0 + frac * usable;

        Canvas.SetLeft(ResultScrubTrackBg, thumbW / 2.0);
        ResultScrubTrackBg.Width = usable;

        Canvas.SetLeft(ResultScrubFill, thumbW / 2.0);
        ResultScrubFill.Width = Math.Max(0, frac * usable);

        Canvas.SetLeft(ResultScrubThumb, thumbCenter - thumbW / 2.0);
    }

    private void ResultMute_Click(object sender, RoutedEventArgs e)
    {
        _isResultMuted = !_isResultMuted;
        ResultVideoPlayer.IsMuted = _isResultMuted;
        UpdateResultMuteButton();
    }

    private void UpdateResultMuteButton()
    {
        ResultMuteBtn.Content = _isResultMuted
            ? Loc.T("🔇 静音", "🔇 Muted")
            : Loc.T("🔊 有声", "🔊 Sound");
    }

    private void ReleaseResultVideoPlayer()
    {
        _resultPlaybackTimer.Stop();
        _resultSeekTimer.Stop();
        _pendingResultSeekSec = null;
        _isResultVideoPlaying = false;
        try
        {
            ResultVideoPlayer.Stop();
            ResultVideoPlayer.Close();
            ResultVideoPlayer.Source = null;
        }
        catch { }
    }

    private void LoadAnimatedGifPreview(GeneratedMediaVariant variant)
    {
        StopAndDisposeResultGifAnimator();

        try
        {
            byte[] fileBytes = File.ReadAllBytes(variant.TempOutputPath);
            _gifMemStream = new MemoryStream(fileBytes, writable: false);
            _gifBitmap = new Bitmap(_gifMemStream);

            _gifFrameCount = _gifBitmap.GetFrameCount(FrameDimension.Time);
            _gifFrameDelaysMs = ExtractGifFrameDelays(_gifBitmap, _gifFrameCount, variant.GifFps);
            _gifFrameStartsSec = new double[_gifFrameCount];
            double acc = 0;
            for (int i = 0; i < _gifFrameCount; i++)
            {
                _gifFrameStartsSec[i] = acc;
                acc += _gifFrameDelaysMs[i] / 1000.0;
            }

            _resultTotalDuration = Math.Max(0.2, acc);
            _resultCurrentSec = 0;
            _gifCurrentFrame = 0;
            _gifCurrentLoops = variant.GifLoop;

            int w = _gifBitmap.Width;
            int h = _gifBitmap.Height;
            _gifCanvasBitmap = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            _gifCanvasGraphics = Graphics.FromImage(_gifCanvasBitmap);
            _gifWriteable = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);

            GifPreviewImage.Source = _gifWriteable;
            GifPreviewImage.Visibility = Visibility.Visible;
            EmptyPlaceholder.Visibility = Visibility.Collapsed;
            GifReplayOverlay.Visibility = Visibility.Collapsed;

            RenderGifFrameToTarget(_gifBitmap, _gifCanvasBitmap, _gifCanvasGraphics, _gifWriteable, 0);
            UpdateResultScrubVisuals(0, _resultTotalDuration);

            if (_gifFrameCount > 1)
            {
                _isResultGifPlaying = true;
                _gifAnimTimer.Interval = TimeSpan.FromMilliseconds(_gifFrameDelaysMs[0]);
                _gifAnimTimer.Start();
            }
            else
            {
                _isResultGifPlaying = false;
            }
            UpdateResultPlayIcon();
        }
        catch (Exception ex)
        {
            ClearOutputPreview();
            EmptyTitle.Text = Loc.T("预览加载失败", "Preview failed");
            EmptySub.Text = ex.Message;
        }
    }

    private void OnResultGifAnimTick(object? sender, EventArgs e)
    {
        if (!_isResultGifPlaying || _isDraggingResultScrub || _gifBitmap == null || _gifFrameCount <= 1)
        {
            _gifAnimTimer.Stop();
            return;
        }

        int next = _gifCurrentFrame + 1;
        if (next >= _gifFrameCount)
        {
            if (_gifCurrentLoops)
            {
                next = 0;
            }
            else
            {
                _gifAnimTimer.Stop();
                _isResultGifPlaying = false;
                _resultCurrentSec = _resultTotalDuration;
                UpdateResultScrubVisuals(_resultTotalDuration, _resultTotalDuration);
                GifReplayOverlay.Visibility = Visibility.Visible;
                UpdateResultPlayIcon();
                return;
            }
        }

        _gifCurrentFrame = next;
        RenderGifFrameToTarget(_gifBitmap, _gifCanvasBitmap!, _gifCanvasGraphics!, _gifWriteable!, next);
        _resultCurrentSec = _gifFrameStartsSec[next];
        UpdateResultScrubVisuals(_resultCurrentSec, _resultTotalDuration);
        _gifAnimTimer.Interval = TimeSpan.FromMilliseconds(_gifFrameDelaysMs[next]);
    }

    private void GifPreview_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ToggleResultPlayback();
    }

    private static void RenderGifFrameToTarget(
        Bitmap gif, Bitmap canvas, Graphics gfx, WriteableBitmap target, int frameIndex)
    {
        gif.SelectActiveFrame(FrameDimension.Time, frameIndex);
        gfx.Clear(System.Drawing.Color.Transparent);
        gfx.DrawImageUnscaled(gif, 0, 0);

        int w = canvas.Width;
        int h = canvas.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = canvas.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            target.WritePixels(new Int32Rect(0, 0, w, h), data.Scan0, data.Stride * h, data.Stride);
        }
        finally
        {
            canvas.UnlockBits(data);
        }
    }

    private static int[] ExtractGifFrameDelays(Bitmap gif, int count, int fallbackFps)
    {
        var delays = new int[Math.Max(1, count)];
        int fallbackMs = Math.Clamp((int)Math.Round(1000.0 / Math.Max(1, fallbackFps)), 30, 500);
        Array.Fill(delays, fallbackMs);

        try
        {
            const int PropertyTagFrameDelay = 0x5100;
            if (gif.PropertyIdList.Contains(PropertyTagFrameDelay))
            {
                var prop = gif.GetPropertyItem(PropertyTagFrameDelay);
                if (prop?.Value != null)
                {
                    int n = Math.Min(count, prop.Value.Length / 4);
                    for (int i = 0; i < n; i++)
                    {
                        int cs = BitConverter.ToInt32(prop.Value, i * 4);
                        delays[i] = cs >= 2 ? cs * 10 : fallbackMs;
                    }
                }
            }
        }
        catch { }

        return delays;
    }

    private void ClearOutputPreview()
    {
        StopAndDisposeResultGifAnimator();
        ReleaseResultVideoPlayer();
        _activePreviewVariant = null;
        GifPreviewImage.Source = null;
        GifPreviewImage.Visibility = Visibility.Collapsed;
        GifReplayOverlay.Visibility = Visibility.Collapsed;
        ResultVideoContainer.Visibility = Visibility.Collapsed;
        ResultTransportBar.Visibility = Visibility.Collapsed;
        EmptyPlaceholder.Visibility = Visibility.Visible;
        SelectedMetaTop.Text = string.Empty;
    }

    private void StopAndDisposeResultGifAnimator()
    {
        _gifAnimTimer.Stop();
        _isResultGifPlaying = false;
        try { _gifCanvasGraphics?.Dispose(); } catch { }
        try { _gifCanvasBitmap?.Dispose(); } catch { }
        try { _gifBitmap?.Dispose(); } catch { }
        try { _gifMemStream?.Dispose(); } catch { }
        _gifCanvasGraphics = null;
        _gifCanvasBitmap = null;
        _gifBitmap = null;
        _gifMemStream = null;
        _gifWriteable = null;
        _gifFrameCount = 0;
        _gifFrameStartsSec = [];
    }

    private void StopAndDisposeSourceGifAnimator()
    {
        _srcGifAnimTimer.Stop();
        try { _srcGifCanvasGraphics?.Dispose(); } catch { }
        try { _srcGifCanvasBitmap?.Dispose(); } catch { }
        try { _srcGifBitmap?.Dispose(); } catch { }
        try { _srcGifMemStream?.Dispose(); } catch { }
        _srcGifCanvasGraphics = null;
        _srcGifCanvasBitmap = null;
        _srcGifBitmap = null;
        _srcGifMemStream = null;
        _srcGifWriteable = null;
        _srcGifFrameCount = 0;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_isGenerating)
        {
            _generateCts?.Cancel();
            return;
        }
        Close();
    }

    private void ReleaseSourcePreviewHandle()
    {
        PauseSourcePlayback();
        StopAndDisposeSourceGifAnimator();
        try
        {
            PreviewPlayer.Stop();
            PreviewPlayer.Close();
            PreviewPlayer.Source = null;
        }
        catch { }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _generateCts?.Cancel();
        _sourceSeekTimer.Stop();
        _resultSeekTimer.Stop();
        StopAndDisposeResultGifAnimator();
        ReleaseResultVideoPlayer();
        ReleaseSourcePreviewHandle();
        // Original source file is NEVER touched; only remove temp preview staging directory
        CleanupTempDirAsync(_previewTempDir);
    }

    private static void CleanupTempDirAsync(string previewDir)
    {
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    if (!Directory.Exists(previewDir)) return;
                    Directory.Delete(previewDir, recursive: true);
                    return;
                }
                catch
                {
                    await Task.Delay(140);
                }
            }
        });
    }

    private static string FormatSec(double seconds)
    {
        int mins = (int)(seconds / 60);
        double rem = seconds - mins * 60;
        return $"{mins:D2}:{rem:00.0}";
    }

    private static string FormatSecPrecise(double seconds)
    {
        int mins = (int)(seconds / 60);
        double rem = seconds - mins * 60;
        return $"{mins:D2}:{rem:00.00}";
    }

    private static string FormatMbNumber(double mb) =>
        Math.Abs(mb - Math.Round(mb)) < 0.01
            ? ((int)Math.Round(mb)).ToString(CultureInfo.InvariantCulture)
            : mb.ToString("0.#", CultureInfo.InvariantCulture);

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "—";
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 1.0 ? $"{mb:F2} MB" : $"{Math.Max(1, bytes / 1024.0):F0} KB";
    }

    public sealed class GeneratedMediaVariant : INotifyPropertyChanged
    {
        private bool _isActivePreview;
        private bool _isSaved;

        public int Index { get; }
        public OutputFormat Format { get; }
        public string TempOutputPath { get; }
        public long SizeBytes { get; }
        public int Width { get; }
        public int Height { get; }
        public double DurationSeconds { get; }
        public bool HasAudio { get; }
        public int GifFps { get; }
        public bool GifLoop { get; }
        public string RightMetric { get; }
        public string DetailLine { get; }
        public string TopMetaSummary { get; }
        public System.Windows.Media.Brush SizeBrush { get; }

        public string TagLabel => $"#{Index}";

        public string SizeDisplay
        {
            get
            {
                double mb = SizeBytes / (1024.0 * 1024.0);
                return mb >= 1.0 ? $"{mb:F2} MB" : $"{Math.Max(1, SizeBytes / 1024.0):F0} KB";
            }
        }

        public string FormatBadgeText => FormatBadgeHelper.GetStyleForFilePath(TempOutputPath).Text;
        public System.Windows.Media.Brush FormatBadgeBackground => FormatBadgeHelper.GetStyleForFilePath(TempOutputPath).Background;
        public System.Windows.Media.Brush FormatBadgeBorder => FormatBadgeHelper.GetStyleForFilePath(TempOutputPath).Border;
        public System.Windows.Media.Brush FormatBadgeForeground => FormatBadgeHelper.GetStyleForFilePath(TempOutputPath).Foreground;

        public bool IsSaved
        {
            get => _isSaved;
            set
            {
                if (_isSaved == value) return;
                _isSaved = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SaveButtonLabel));
                OnPropertyChanged(nameof(SaveButtonForeground));
                OnPropertyChanged(nameof(SaveButtonBorderBrush));
                OnPropertyChanged(nameof(SaveButtonBackground));
            }
        }

        public string SaveButtonLabel => _isSaved ? Loc.T("已保存 ✓", "Saved ✓") : Loc.T("保存", "Save");
        public string DeleteButtonLabel => Loc.T("删除", "Delete");

        public System.Windows.Media.Brush SaveButtonForeground => _isSaved
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF6));

        public System.Windows.Media.Brush SaveButtonBorderBrush => _isSaved
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x77, 0x22, 0xC5, 0x5E))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2B, 0xFF, 0xFF, 0xFF));

        public System.Windows.Media.Brush SaveButtonBackground => _isSaved
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x26, 0x22, 0xC5, 0x5E))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

        public bool IsActivePreview
        {
            get => _isActivePreview;
            set
            {
                if (_isActivePreview == value) return;
                _isActivePreview = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RowBackground));
                OnPropertyChanged(nameof(RowBorderBrush));
            }
        }

        public System.Windows.Media.Brush RowBackground => _isActivePreview
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x26, 0x38, 0xBD, 0xF8))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));

        public System.Windows.Media.Brush RowBorderBrush => _isActivePreview
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x90, 0x38, 0xBD, 0xF8))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));

        private GeneratedMediaVariant(
            int index, OutputFormat format, string tempOutputPath, long sizeBytes,
            int width, int height, double durationSeconds, bool hasAudio, int gifFps, bool gifLoop,
            string rightMetric, string detailLine, string topMetaSummary, System.Windows.Media.Brush sizeBrush)
        {
            Index = index;
            Format = format;
            TempOutputPath = tempOutputPath;
            SizeBytes = sizeBytes;
            Width = width;
            Height = height;
            DurationSeconds = durationSeconds;
            HasAudio = hasAudio;
            GifFps = gifFps;
            GifLoop = gifLoop;
            RightMetric = rightMetric;
            DetailLine = detailLine;
            TopMetaSummary = topMetaSummary;
            SizeBrush = sizeBrush;
        }

        public static GeneratedMediaVariant FromGif(int index, GifExportResult res, GifCompressionStrategy strategy)
        {
            string strat = strategy == GifCompressionStrategy.SmoothnessFirst
                ? Loc.T("流畅", "Smooth")
                : Loc.T("清晰", "Clarity");
            string loop = res.Loop ? Loc.T("循环", "Loop") : Loc.T("单次", "Once");
            var brush = res.MetTargetSize
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24));
            double mb = res.SizeBytes / (1024.0 * 1024.0);
            string sizeStr = mb >= 1.0 ? $"{mb:F2} MB" : $"{Math.Max(1, res.SizeBytes / 1024.0):F0} KB";

            return new GeneratedMediaVariant(
                index: index,
                format: OutputFormat.Gif,
                tempOutputPath: res.OutputPath,
                sizeBytes: res.SizeBytes,
                width: res.Width,
                height: res.Height,
                durationSeconds: 0,
                hasAudio: false,
                gifFps: res.Fps,
                gifLoop: res.Loop,
                rightMetric: $"{res.Fps}fps",
                detailLine: $"{res.Width}×{res.Height} · {strat} · {loop}",
                topMetaSummary: $"#{index} · GIF · {sizeStr} · {res.Width}×{res.Height} · {res.Fps}fps · {loop}",
                sizeBrush: brush);
        }

        public static GeneratedMediaVariant FromVideo(int index, VideoEditResult res, VideoCompressionTier tier, long trimmedSourceBytes)
        {
            string tierStr = tier switch
            {
                VideoCompressionTier.Original => Loc.T("原画裁剪", "Original"),
                VideoCompressionTier.Light => Loc.T("轻度压缩", "Light"),
                VideoCompressionTier.Extreme => Loc.T("极限压缩", "Extreme"),
                _ => Loc.T("中度压缩", "Medium")
            };
            string muteTag = !res.HasAudio ? Loc.T(" · 无声", " · Muted") : "";
            string fmt = FormatBadgeHelper.GetFormatDisplayName(res.Format);
            double mb = res.SizeBytes / (1024.0 * 1024.0);
            string sizeStr = mb >= 1.0 ? $"{mb:F2} MB" : $"{Math.Max(1, res.SizeBytes / 1024.0):F0} KB";

            string deltaStr = "";
            if (trimmedSourceBytes > 0)
            {
                int pct = (int)Math.Round((res.SizeBytes - trimmedSourceBytes) * 100.0 / trimmedSourceBytes);
                if (pct <= -5) deltaStr = $" ({pct}%)";
                else if (pct >= 10) deltaStr = $" (+{pct}%)";
            }

            string durStr = $"{res.DurationSeconds:F1}s";
            var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80));

            return new GeneratedMediaVariant(
                index: index,
                format: res.Format,
                tempOutputPath: res.OutputPath,
                sizeBytes: res.SizeBytes,
                width: res.Width,
                height: res.Height,
                durationSeconds: res.DurationSeconds,
                hasAudio: res.HasAudio,
                gifFps: 0,
                gifLoop: false,
                rightMetric: durStr,
                detailLine: $"{res.Width}×{res.Height} · {tierStr}{muteTag}",
                topMetaSummary: $"#{index} · {fmt} · {sizeStr}{deltaStr} · {res.Width}×{res.Height} · {durStr}{muteTag}",
                sizeBrush: brush);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
