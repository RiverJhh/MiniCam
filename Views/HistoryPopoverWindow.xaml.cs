using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class HistoryPopoverWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly bool _isRecording;
    private bool _isClosing;

    public HistoryPopoverWindow(SettingsService settingsService, bool isRecording = false)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _isRecording = isRecording;
        SourceInitialized += OnSourceInitialized;
        Closing += (_, _) => _isClosing = true;
        Deactivated += (_, _) =>
        {
            if (!_isClosing)
                Dispatcher.BeginInvoke(SafeClose);
        };
        TitleText.Text = Loc.T("最近录像", "Recent Recordings");
        OpenFolderBtn.Content = Loc.T("打开文件夹", "Open Folder");
        EmptyHintText.Text = Loc.T("还没有录屏文件，按下 F12 开始第一段录制", "No recordings yet. Press F12 to start recording.");
        RefreshList();
    }

    public void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Close(); } catch { }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetToolWindowNoActivate(hwnd, noActivate: false);
        Win32.SetExcludeFromCapture(hwnd, _isRecording && _settingsService.Settings.ExcludeToolbarFromCapture);
    }

    private void RefreshList()
    {
        var dir = _settingsService.Settings.OutputDirectory;
        var items = new List<RecordingItem>();

        if (Directory.Exists(dir))
        {
            try
            {
                items = Directory.EnumerateFiles(dir)
                    .Where(p =>
                    {
                        var ext = Path.GetExtension(p);
                        return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTime)
                    .Take(15)
                    .Select(f => new RecordingItem
                    {
                        FilePath = f.FullName,
                        FileName = f.Name,
                        CreatedAt = f.LastWriteTime,
                        SizeBytes = f.Length
                    })
                    .ToList();
            }
            catch
            {
                // Ignore directory scan errors
            }
        }

        HistoryList.ItemsSource = items;
        EmptyHintText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _settingsService.Settings.OutputDirectory;
        Directory.CreateDirectory(dir);
        SafeClose();
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
    }

    private void PlayItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string path)
            OpenFile(path);
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string path)
            OpenFile(path);
    }

    private void RevealButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string path && File.Exists(path))
        {
            SafeClose();
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch { }
        }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string path && File.Exists(path))
        {
            try
            {
                File.Delete(path);
                RefreshList();
            }
            catch
            {
                // File may be open in another player
            }
        }
    }

    private void OpenFile(string path)
    {
        if (!File.Exists(path)) return;
        SafeClose();
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }
}
