using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MiniCam.Models;
using MiniCam.Native;
using MiniCam.Services;

namespace MiniCam.Views;

public partial class HistoryPopoverWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly bool _isRecording;
    private readonly Action<string>? _onEditFile;
    private readonly ObservableCollection<RecordingItem> _items = new();
    private readonly HashSet<string> _deletingPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _isClosing;

    public HistoryPopoverWindow(SettingsService settingsService, bool isRecording = false, Action<string>? onEditFile = null)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _isRecording = isRecording;
        _onEditFile = onEditFile;
        HistoryList.ItemsSource = _items;

        SourceInitialized += OnSourceInitialized;
        Closing += (_, _) => _isClosing = true;
        Deactivated += (_, _) =>
        {
            if (!_isClosing)
                Dispatcher.BeginInvoke(SafeClose);
        };

        var s = _settingsService.Settings;
        string hk = Win32.FormatHotkey(s.StartStopModifiers, s.StartStopKey);
        TitleText.Text = Loc.T("最近录像", "Recent Recordings");
        OpenFolderBtn.Content = Loc.T("打开文件夹", "Open Folder");
        EmptyHintText.Text = Loc.T($"还没有录屏文件，按下 {hk} 开始第一段录制", $"No recordings yet. Press {hk} to start recording.");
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
        _items.Clear();

        if (Directory.Exists(dir))
        {
            try
            {
                var found = Directory.EnumerateFiles(dir)
                    .Where(p =>
                    {
                        var ext = Path.GetExtension(p);
                        return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTime)
                    .Take(15)
                    .Select(f => new RecordingItem
                    {
                        FilePath = f.FullName,
                        FileName = f.Name,
                        CreatedAt = f.LastWriteTime,
                        SizeBytes = f.Length,
                        CanEdit = !_isRecording
                    });

                foreach (var item in found)
                    _items.Add(item);
            }
            catch
            {
                // Ignore directory scan errors
            }
        }

        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (_items.Count == 0)
        {
            EmptyHintText.Visibility = Visibility.Visible;
            EmptyHintText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
        else
        {
            EmptyHintText.Visibility = Visibility.Collapsed;
        }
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

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecording) return;
        if (sender is FrameworkElement fe && fe.Tag is string path && File.Exists(path))
        {
            SafeClose();
            _onEditFile?.Invoke(path);
        }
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
        if (sender is not FrameworkElement fe || fe.Tag is not string path) return;
        if (!_deletingPaths.Add(path)) return;

        var rowContainer = FindAncestorByName<Grid>(fe, "RowContainer");
        var itemCard = FindAncestorByName<Border>(fe, "ItemCard");

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // File may be open in another player; show subtle horizontal shake feedback
            _deletingPaths.Remove(path);
            if (itemCard?.RenderTransform is TranslateTransform shakeTx)
            {
                PlayErrorShake(shakeTx);
            }
            return;
        }

        var itemToRemove = _items.FirstOrDefault(x => string.Equals(x.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (itemToRemove == null)
        {
            _deletingPaths.Remove(path);
            return;
        }

        if (rowContainer == null || itemCard == null ||
            itemCard.RenderTransform is not TranslateTransform slideTx ||
            rowContainer.LayoutTransform is not ScaleTransform collapseScale)
        {
            _items.Remove(itemToRemove);
            _deletingPaths.Remove(path);
            UpdateEmptyState();
            return;
        }

        // Prevent duplicate clicks while sliding out
        rowContainer.IsHitTestVisible = false;

        // Subtle crimson highlight so the user's eye clearly tracks the deleted item
        itemCard.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x36, 0xEF, 0x44, 0x44));

        // Phase 1 (0..210ms): Slide item cleanly out to the right while fading out
        var slideAnim = new DoubleAnimation(0, 110, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var fadeAnim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(185))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };

        // Phase 2 (120..300ms): Smoothly collapse row height so items below glide upward into place
        var collapseAnim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(180))
        {
            BeginTime = TimeSpan.FromMilliseconds(120),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        collapseAnim.Completed += (_, _) =>
        {
            _deletingPaths.Remove(path);
            if (_isClosing) return;

            _items.Remove(itemToRemove);
            TryAppendNextOlderRecording();
            UpdateEmptyState();
        };

        slideTx.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        itemCard.BeginAnimation(OpacityProperty, fadeAnim);
        collapseScale.BeginAnimation(ScaleTransform.ScaleYProperty, collapseAnim);
    }

    private void TryAppendNextOlderRecording()
    {
        if (_items.Count >= 15) return;
        var dir = _settingsService.Settings.OutputDirectory;
        if (!Directory.Exists(dir)) return;

        try
        {
            var existing = new HashSet<string>(_items.Select(i => i.FilePath), StringComparer.OrdinalIgnoreCase);
            var next = Directory.EnumerateFiles(dir)
                .Where(p =>
                {
                    var ext = Path.GetExtension(p);
                    return (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)) &&
                           !existing.Contains(p) &&
                           !_deletingPaths.Contains(p);
                })
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();

            if (next != null)
            {
                _items.Add(new RecordingItem
                {
                    FilePath = next.FullName,
                    FileName = next.Name,
                    CreatedAt = next.LastWriteTime,
                    SizeBytes = next.Length,
                    CanEdit = !_isRecording
                });
            }
        }
        catch { }
    }

    private static void PlayErrorShake(TranslateTransform tx)
    {
        var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(50))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(-3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(170))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))));
        tx.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private static T? FindAncestorByName<T>(DependencyObject current, string name) where T : FrameworkElement
    {
        while (current != null)
        {
            if (current is T fe && fe.Name == name)
                return fe;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OpenFile(string path)
    {
        if (!File.Exists(path)) return;
        SafeClose();
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }
}
