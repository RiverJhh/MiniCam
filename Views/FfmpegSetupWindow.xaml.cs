using System.Windows;
using System.Windows.Input;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class FfmpegSetupWindow : Window
{
    private CancellationTokenSource? _cts;
    private bool _isDownloading;

    public bool InstalledSuccessfully { get; private set; }

    public FfmpegSetupWindow()
    {
        InitializeComponent();
        Title = Loc.T("MiniCam · 安装录屏组件", "MiniCam · Setup FFmpeg");
        HeaderTitleText.Text = Loc.T("首次使用 · 缺少 FFmpeg 录屏组件", "First Launch · FFmpeg Required");
        DescText.Text = Loc.T(
            "检测到当前电脑尚未安装 FFmpeg。点击下方按钮即可一键下载官方组件到 MiniCam 专属目录（绿色免安装、无需管理员权限、仅首次需要）。",
            "FFmpeg is required for hardware-accelerated recording. Click below to download it automatically into MiniCam's app folder (portable, no admin needed, one-time setup).");
        BrowseBtn.Content = Loc.T("手动选择 ffmpeg.exe", "Browse ffmpeg.exe");
        CancelBtn.Content = Loc.T("暂不安装", "Not Now");
        InstallBtn.Content = Loc.T("一键下载安装", "Download & Install");
        Closing += (_, _) => _cts?.Cancel();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;

        _isDownloading = true;
        _cts = new CancellationTokenSource();
        ErrorBanner.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressFill.Width = 0;
        InstallBtn.IsEnabled = false;
        BrowseBtn.IsEnabled = false;
        CancelBtn.Content = Loc.T("取消下载", "Cancel");

        const double maxBarWidth = 362.0;
        var progress = new Progress<FfmpegInstallProgress>(p =>
        {
            StatusText.Text = p.StatusText;
            ProgressFill.Width = Math.Clamp(p.Percent / 100.0, 0.0, 1.0) * maxBarWidth;
        });

        try
        {
            await FfmpegInstallerService.DownloadAndInstallAsync(progress, _cts.Token);
            InstalledSuccessfully = true;
            await Task.Delay(350);
            try { DialogResult = true; } catch { }
            Close();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.T("已取消下载", "Download cancelled");
            ProgressPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ErrorText.Text = Loc.T(
                $"{ex.Message}\n若公司内网无法联网，也可点击左下角「手动选择 ffmpeg.exe」。",
                $"{ex.Message}\nIf offline, click \"Browse ffmpeg.exe\" to select a local copy.");
            ErrorBanner.Visibility = Visibility.Visible;
        }
        finally
        {
            _isDownloading = false;
            InstallBtn.IsEnabled = true;
            BrowseBtn.IsEnabled = true;
            CancelBtn.Content = Loc.T("暂不安装", "Not Now");
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void BrowseLocal_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择本机已有的 ffmpeg.exe", "Select local ffmpeg.exe"),
            Filter = Loc.T("FFmpeg 可执行文件 (ffmpeg.exe)|ffmpeg.exe|所有程序 (*.exe)|*.exe", "FFmpeg Executable (ffmpeg.exe)|ffmpeg.exe|All Executables (*.exe)|*.exe")
        };

        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                FfmpegInstallerService.InstallFromLocalFile(dlg.FileName);
                InstalledSuccessfully = true;
                try { DialogResult = true; } catch { }
                Close();
            }
            catch (Exception ex)
            {
                ErrorText.Text = Loc.T($"导入失败：{ex.Message}", $"Import failed: {ex.Message}");
                ErrorBanner.Visibility = Visibility.Visible;
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _cts?.Cancel();
            return;
        }
        try { DialogResult = false; } catch { }
        Close();
    }
}
