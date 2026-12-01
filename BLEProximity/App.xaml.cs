using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using BLEProximity.Services;
using BLEProximity.ViewModels;
using Hardcodet.Wpf.TaskbarNotification;
using System.Runtime.InteropServices;
using System.IO;

namespace BLEProximity;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AllocConsole();

    private SingleInstanceManager? _singleInstanceManager;
    private IBleScanner? _bleScanner;
    private MainViewModel? _viewModel;
    private bool _systemEventsSubscribed;
    private bool _sleeping;
    private bool _sessionLocked;
    private TaskbarIcon? _taskbarIcon;
    private WindowBehaviorManager? _windowBehaviorManager;
    private bool _debugLoggingEnabled;

    protected override void OnStartup(StartupEventArgs e)
    {
        _debugLoggingEnabled = e.Args.Any(arg => arg.Equals("--debug-console", StringComparison.OrdinalIgnoreCase))
            || Environment.GetEnvironmentVariable("BLE_PROXIMITY_DEBUG") == "1";
        if (_debugLoggingEnabled)
            AllocConsole();

        base.OnStartup(e);
        try
        {
            _singleInstanceManager = new SingleInstanceManager();
            if (!_singleInstanceManager.TryAcquire())
            {
                _singleInstanceManager.SendRestoreMessage();
                Shutdown();
                return;
            }

            var notificationService = new MessageBoxNotificationService();
            var configManager = new ConfigManager();
            new ShortcutInstaller().EnsureShortcutExists();

            var smoother = new RssiSmoother();
            _bleScanner = new BleScanner(smoother, Dispatcher);
            var trayManager = new TrayManager();
            _viewModel = new MainViewModel(_bleScanner, smoother, new ProximityMonitor(), new ToastNotifier(),
                new CommandExecutor(), configManager, new StartupManager(), trayManager, notificationService);
            var mainWindow = new MainWindow { DataContext = _viewModel };
            MainWindow = mainWindow;
            _viewModel.ApplyCurrentTheme();

            _windowBehaviorManager = new WindowBehaviorManager(trayManager);
            mainWindow.AttachWindowBehavior(_windowBehaviorManager);
            trayManager.SetWindowBehaviorManager(_windowBehaviorManager);
            _taskbarIcon = new TaskbarIcon { ToolTipText = "BLE Proximity" };
            try
            {
                if (Environment.ProcessPath is { } path)
                    _taskbarIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            }
            catch (Exception ex)
            {
                WriteStartupDebugLog($"Cannot load tray icon: {ex.Message}");
            }
            trayManager.Initialize(_taskbarIcon);

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            _systemEventsSubscribed = true;
            _viewModel.Start();
            _singleInstanceManager.StartListening(() =>
                Dispatcher.InvokeAsync(() => _windowBehaviorManager?.RestoreFromTray()));
            WriteStartupDebugLog("Startup completed.");
        }
        catch (Exception ex)
        {
            WriteStartupDebugLog($"STARTUP ERROR: {ex}");
            MessageBox.Show($"Startup failed: {ex.Message}", "BLE Proximity - Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_systemEventsSubscribed)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }
        _viewModel?.Dispose();
        _bleScanner?.Dispose();
        _windowBehaviorManager?.Detach();
        _taskbarIcon?.Dispose();
        _singleInstanceManager?.Dispose();
        base.OnExit(e);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is not (PowerModes.Suspend or PowerModes.Resume))
            return;
        Dispatcher.InvokeAsync(() =>
        {
            _sleeping = e.Mode == PowerModes.Suspend;
            _viewModel?.SetSystemSuspended(_sleeping || _sessionLocked, "System suspended.");
        }, DispatcherPriority.Send);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is not (SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock))
            return;
        Dispatcher.InvokeAsync(() =>
        {
            _sessionLocked = e.Reason == SessionSwitchReason.SessionLock;
            _viewModel?.SetSystemSuspended(_sleeping || _sessionLocked, "Windows session locked.");
        }, DispatcherPriority.Send);
    }

    private void WriteStartupDebugLog(string message)
    {
        if (!_debugLoggingEnabled)
            return;

        Console.WriteLine(message);

        try
        {
            File.AppendAllText("startup_debug.log", message + Environment.NewLine);
        }
        catch
        {
            // Startup debug logging is best-effort only.
        }
    }
}
