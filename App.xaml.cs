using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using MiniCam.Services;
using MiniCam.Views;

namespace MiniCam;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private SettingsService? _settingsService;
    private MonitorService? _monitorService;
    private WindowEnumerationService? _windowService;
    private AudioCaptureService? _audioService;
    private RecordingCoordinator? _coordinator;
    private TrayIconService? _trayService;
    private ToolbarWindow? _toolbarWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        MiniCam.Native.Win32.SetProcessDpiAwarenessContext(MiniCam.Native.Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _singleInstanceMutex = new Mutex(true, "MiniCam_SingleInstance_Mutex_V1", out bool createdNew);
        if (!createdNew)
        {
            Loc.Apply(Models.AppLanguage.Auto);
            System.Windows.MessageBox.Show(
                Loc.T("MiniCam 已在运行中，请检查屏幕悬浮条或系统托盘图标。", "MiniCam is already running. Check the floating toolbar or system tray."),
                "MiniCam",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settingsService = new SettingsService();
        Loc.Apply(_settingsService.Settings.Language);
        LogService.CleanupStaleTempFilesAsync();
        _ = Task.Run(() =>
        {
            if (StartupService.IsAutoStartEnabled())
                StartupService.SetAutoStart(true); // Keep Task Scheduler / Run path synced if MiniCam.exe was moved
        });
        _monitorService = new MonitorService();
        _windowService = new WindowEnumerationService();
        _audioService = new AudioCaptureService();
        _coordinator = new RecordingCoordinator(_settingsService, _monitorService, _audioService);
        _trayService = new TrayIconService();

        _toolbarWindow = new ToolbarWindow(
            _settingsService,
            _monitorService,
            _windowService,
            _audioService,
            _coordinator,
            _trayService);

        MainWindow = _toolbarWindow;
        _toolbarWindow.Show();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogService.WriteCrash("UI", e.Exception);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogService.WriteCrash("Domain", ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogService.WriteCrash("Task", e.Exception);
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _coordinator?.Dispose();
        _audioService?.Dispose();
        _trayService?.Dispose();
        _settingsService?.Save();

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
