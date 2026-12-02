using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using BLEProximity.Helpers;
using BLEProximity.Models;
using BLEProximity.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BLEProximity.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IBleScanner _bleScanner;
    private readonly IRssiSmoother _rssiSmoother;
    private readonly ProximityMonitor _monitor;
    private readonly IToastNotifier _toastNotifier;
    private readonly ICommandExecutor _commandExecutor;
    private readonly IConfigManager _configManager;
    private readonly IStartupManager _startupManager;
    private readonly ITrayManager _trayManager;
    private readonly INotificationService _notificationService;
    private readonly DispatcherTimer _runtimeTick;
    private bool _disposed;

    [ObservableProperty] private string? _validationError;
    [ObservableProperty] private string _statusText = "Idle — No trusted devices selected.";
    [ObservableProperty] private bool _isDarkMode;
    [ObservableProperty] private bool _isDeviceScanActive;
    [ObservableProperty] private bool _isExecutionPaused;
    [ObservableProperty] private bool _simulationMode;
    [ObservableProperty] private string _deviceScanStatusText = "Monitoring trusted devices only.";

    public ObservableCollection<TrustedDevice> TrustedDevices { get; } = new();
    public ObservableCollection<string> LogEntries { get; } = new();
    public ICollectionView ScannedDevicesView { get; }
    public IReadOnlyList<string> AvailablePresets { get; } = CommandPresets.Presets.Keys.ToArray();
    public string ExecutionPauseButtonText => IsExecutionPaused ? "Resume Execution" : "Pause Execution";
    public string DeviceScanButtonText => IsDeviceScanActive ? "Scanning…" : "Scan Devices";

    public MainViewModel(
        IBleScanner bleScanner,
        IRssiSmoother rssiSmoother,
        ProximityMonitor monitor,
        IToastNotifier toastNotifier,
        ICommandExecutor commandExecutor,
        IConfigManager configManager,
        IStartupManager startupManager,
        ITrayManager trayManager,
        INotificationService notificationService)
    {
        _bleScanner = bleScanner;
        _rssiSmoother = rssiSmoother;
        _monitor = monitor;
        _toastNotifier = toastNotifier;
        _commandExecutor = commandExecutor;
        _configManager = configManager;
        _startupManager = startupManager;
        _trayManager = trayManager;
        _notificationService = notificationService;

        ScannedDevicesView = CollectionViewSource.GetDefaultView(bleScanner.ScannedDevices);
        ScannedDevicesView.SortDescriptions.Add(
            new SortDescription(nameof(ScannedDevice.SmoothedRssi), ListSortDirection.Descending));

        LoadConfiguration();
        _bleScanner.AdvertisementReceived += OnAdvertisementReceived;
        _bleScanner.ScanningStateChanged += OnScannerStateChanged;
        _bleScanner.DevicesChanged += OnDevicesChanged;
        _trayManager.ExecutionPauseChanged += OnTrayExecutionPauseChanged;
        _trayManager.ExitRequested += OnTrayExitRequested;

        _runtimeTick = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _runtimeTick.Tick += OnRuntimeTick;
    }

    public void Start()
    {
        _bleScanner.Start();
        UpdateMonitoring();
        _runtimeTick.Start();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _runtimeTick.Stop();
        _runtimeTick.Tick -= OnRuntimeTick;
        _bleScanner.AdvertisementReceived -= OnAdvertisementReceived;
        _bleScanner.ScanningStateChanged -= OnScannerStateChanged;
        _bleScanner.DevicesChanged -= OnDevicesChanged;
        _trayManager.ExecutionPauseChanged -= OnTrayExecutionPauseChanged;
        _trayManager.ExitRequested -= OnTrayExitRequested;
        CancelCurrentDecision("Application is exiting.");
        _bleScanner.Stop();
    }

    partial void OnIsDeviceScanActiveChanged(bool value) => OnPropertyChanged(nameof(DeviceScanButtonText));

    partial void OnIsExecutionPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExecutionPauseButtonText));
        _trayManager.SetExecutionPaused(value);
        var message = value ? "Execution paused." : "Execution resumed; waiting for fresh beacons.";
        CancelCurrentDecision(message);
        AddLog(message);
    }

    partial void OnSimulationModeChanged(bool value)
    {
        if (!value)
            EndCalibration();
        var message = value ? "Simulation enabled: no commands will run." : "Simulation disabled; waiting for fresh beacons.";
        CancelCurrentDecision(message);
        AddLog(message);
    }

    [RelayCommand]
    private void ToggleExecutionPause() => IsExecutionPaused = !IsExecutionPaused;

    [RelayCommand]
    private void MinimizeApplication()
    {
        if (Application.Current?.MainWindow is { } window)
            window.WindowState = WindowState.Minimized;
    }

    [RelayCommand]
    private void ExitApplication()
    {
        if (Application.Current is { } app)
        {
            app.Properties["ExplicitExitRequested"] = true;
            Dispose();
            app.Shutdown();
        }
    }

    private void OnTrayExecutionPauseChanged(object? sender, bool isPaused) => IsExecutionPaused = isPaused;
    private void OnTrayExitRequested(object? sender, EventArgs e) => ExitApplication();

    private void AddLog(string message)
    {
        if (_disposed)
            return;
        LogEntries.Add($"{DateTime.Now:HH:mm:ss} {message}");
        if (LogEntries.Count > 200)
            LogEntries.RemoveAt(0);
    }

    partial void OnIsDarkModeChanged(bool value)
    {
        ApplyTheme(value);
    }

    public void ApplyCurrentTheme()
    {
        ApplyTheme(IsDarkMode);
    }

    private static void ApplyTheme(bool dark)
    {
        var app = Application.Current;
        if (app?.MainWindow == null) return;

        var window = app.MainWindow;

        if (dark)
        {
            SetThemeBrush(window, "AppBackgroundBrush", 17, 24, 39);
            SetThemeBrush(window, "PanelBrush", 24, 33, 49);
            SetThemeBrush(window, "PanelBorderBrush", 55, 65, 81);
            SetThemeBrush(window, "PrimaryTextBrush", 241, 245, 249);
            SetThemeBrush(window, "TextMutedBrush", 148, 163, 184);
            SetThemeBrush(window, "SubtleBackgroundBrush", 31, 41, 55);
            SetThemeBrush(window, "InputBackgroundBrush", 15, 23, 42);
            SetThemeBrush(window, "ButtonBackgroundBrush", 30, 41, 59);
            SetThemeBrush(window, "ButtonBorderBrush", 71, 85, 105);
            SetThemeBrush(window, "GridLineBrush", 51, 65, 85);
            SetThemeBrush(window, "AccentBrush", 59, 130, 246);
            SetThemeBrush(window, "AccentDarkBrush", 37, 99, 235);
            SetThemeBrush(window, "DangerTextBrush", 248, 113, 113);
            SetThemeBrush(window, "SelectionBrush", 30, 64, 115);
            SetThemeBrush(window, "RowHoverBrush", 38, 54, 75);
            SetThemeBrush(window, "RowSelectionForegroundBrush", 241, 245, 249);
        }
        else
        {
            SetThemeBrush(window, "AppBackgroundBrush", 244, 246, 248);
            SetThemeBrush(window, "PanelBrush", 255, 255, 255);
            SetThemeBrush(window, "PanelBorderBrush", 220, 226, 234);
            SetThemeBrush(window, "PrimaryTextBrush", 24, 34, 49);
            SetThemeBrush(window, "TextMutedBrush", 101, 116, 135);
            SetThemeBrush(window, "SubtleBackgroundBrush", 248, 250, 252);
            SetThemeBrush(window, "InputBackgroundBrush", 255, 255, 255);
            SetThemeBrush(window, "ButtonBackgroundBrush", 255, 255, 255);
            SetThemeBrush(window, "ButtonBorderBrush", 200, 210, 222);
            SetThemeBrush(window, "GridLineBrush", 238, 242, 246);
            SetThemeBrush(window, "AccentBrush", 37, 99, 235);
            SetThemeBrush(window, "AccentDarkBrush", 29, 78, 216);
            SetThemeBrush(window, "DangerTextBrush", 185, 28, 28);
            SetThemeBrush(window, "SelectionBrush", 219, 234, 254);
            SetThemeBrush(window, "RowHoverBrush", 237, 244, 252);
            SetThemeBrush(window, "RowSelectionForegroundBrush", 16, 43, 78);
        }

        window.Background = (System.Windows.Media.Brush)window.Resources["AppBackgroundBrush"];
        window.Foreground = (System.Windows.Media.Brush)window.Resources["PrimaryTextBrush"];
        window.Resources[SystemColors.WindowBrushKey] = window.Resources["AppBackgroundBrush"];
        window.Resources[SystemColors.WindowTextBrushKey] = window.Resources["PrimaryTextBrush"];
        window.Resources[SystemColors.ControlBrushKey] = window.Resources["ButtonBackgroundBrush"];
        window.Resources[SystemColors.ControlTextBrushKey] = window.Resources["PrimaryTextBrush"];
        window.Resources[SystemColors.HighlightBrushKey] = window.Resources["AccentBrush"];
        window.Resources[SystemColors.HighlightTextBrushKey] = System.Windows.Media.Brushes.White;
    }

    private static void SetThemeBrush(Window window, string key, byte red, byte green, byte blue)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(red, green, blue));
        brush.Freeze();
        window.Resources[key] = brush;
    }

}
