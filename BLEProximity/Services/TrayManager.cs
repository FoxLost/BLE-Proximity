using System.Windows;
using System.Windows.Controls;
using Hardcodet.Wpf.TaskbarNotification;

namespace BLEProximity.Services;

public class TrayManager : ITrayManager
{
    private TaskbarIcon? _taskbarIcon;
    private WindowBehaviorManager? _windowBehaviorManager;
    private MenuItem? _adapterItem;
    private MenuItem? _decisionItem;
    private MenuItem? _deviceItem;
    private MenuItem? _cancellationItem;
    private MenuItem? _pauseItem;

    private string _adapter = "Unknown";
    private string _decision = "Starting";
    private string _device = "No beacon seen";
    private string _cancellation = "None";
    private bool _isExecutionPaused;

    public event EventHandler<bool>? ExecutionPauseChanged;
    public event EventHandler? ExitRequested;

    public void Initialize(TaskbarIcon taskbarIcon)
    {
        _taskbarIcon = taskbarIcon ?? throw new ArgumentNullException(nameof(taskbarIcon));

        // The window has not been presented yet, so hiding it here must not
        // capture or restore its uninitialized startup placement.
        var mainWindow = Application.Current.MainWindow;
        if (mainWindow != null)
        {
            mainWindow.ShowInTaskbar = false;
            mainWindow.Hide();
        }

        BuildContextMenu();
        UpdateDiagnosticsLabels();

        // Wire up left-click to restore window
        _taskbarIcon.TrayLeftMouseDown += OnTrayLeftMouseDown;
    }

    public void UpdateDiagnostics(string adapter, string decision, string device, string cancellation)
    {
        _adapter = Normalize(adapter, "Unknown");
        _decision = Normalize(decision, "Waiting");
        _device = Normalize(device, "No beacon seen");
        _cancellation = Normalize(cancellation, "None");

        UpdateDiagnosticsLabels();
    }

    public void SetExecutionPaused(bool isPaused)
    {
        if (_isExecutionPaused == isPaused)
            return;

        _isExecutionPaused = isPaused;
        UpdateDiagnosticsLabels();
        if (_pauseItem != null)
            _pauseItem.IsChecked = isPaused;
    }

    public void ShowBalloonTip(string title, string message)
    {
        _taskbarIcon?.ShowBalloonTip(title, message, BalloonIcon.Info);
    }

    /// <summary>
    /// Sets the WindowBehaviorManager used to restore the settings window.
    /// </summary>
    public void SetWindowBehaviorManager(WindowBehaviorManager windowBehaviorManager)
    {
        _windowBehaviorManager = windowBehaviorManager;
    }

    private void UpdateDiagnosticsLabels()
    {
        if (_taskbarIcon == null)
            return;

        if (_adapterItem != null)
            _adapterItem.Header = $"Adapter: {_adapter}";
        if (_decisionItem != null)
            _decisionItem.Header = $"Monitoring: {_decision}";
        if (_deviceItem != null)
            _deviceItem.Header = $"Beacon: {_device}";
        if (_cancellationItem != null)
            _cancellationItem.Header = $"Cancellation: {_cancellation}";

        var pauseText = _isExecutionPaused ? " | Paused" : string.Empty;
        _taskbarIcon.ToolTipText = TruncateTooltip($"BLE Proximity | {_decision}{pauseText}");
    }

    private static string Normalize(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string TruncateTooltip(string value) =>
        value.Length <= 63 ? value : value[..60] + "...";

    private void BuildContextMenu()
    {
        if (_taskbarIcon == null) return;

        var contextMenu = new ContextMenu();

        // App name header
        var headerItem = new MenuItem
        {
            Header = "BLE Proximity",
            FontWeight = FontWeights.Bold,
            IsEnabled = false
        };
        contextMenu.Items.Add(headerItem);

        _adapterItem = CreateDiagnosticItem($"Adapter: {_adapter}");
        contextMenu.Items.Add(_adapterItem);

        _decisionItem = CreateDiagnosticItem($"Monitoring: {_decision}");
        contextMenu.Items.Add(_decisionItem);

        _deviceItem = CreateDiagnosticItem($"Beacon: {_device}");
        contextMenu.Items.Add(_deviceItem);

        _cancellationItem = CreateDiagnosticItem($"Cancellation: {_cancellation}");
        contextMenu.Items.Add(_cancellationItem);

        // Separator
        contextMenu.Items.Add(new Separator());

        _pauseItem = new MenuItem
        {
            Header = "Pause Execution",
            IsCheckable = true,
            IsChecked = _isExecutionPaused
        };
        _pauseItem.Click += OnPauseExecutionClick;
        contextMenu.Items.Add(_pauseItem);

        // "Open Settings"
        var openSettingsItem = new MenuItem { Header = "Open Settings" };
        openSettingsItem.Click += OnOpenSettingsClick;
        contextMenu.Items.Add(openSettingsItem);

        // Separator
        contextMenu.Items.Add(new Separator());

        // "Exit"
        var exitItem = new MenuItem { Header = "Exit Application" };
        exitItem.Click += OnExitClick;
        contextMenu.Items.Add(exitItem);

        _taskbarIcon.ContextMenu = contextMenu;
    }

    private static MenuItem CreateDiagnosticItem(string header) => new()
    {
        Header = header,
        IsEnabled = false
    };

    private void OnTrayLeftMouseDown(object sender, RoutedEventArgs e)
    {
        if (_windowBehaviorManager != null)
        {
            _windowBehaviorManager.RestoreFromTray();
        }
        else
        {
            RestoreMainWindow();
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_windowBehaviorManager != null)
        {
            _windowBehaviorManager.RestoreFromTray();
        }
        else
        {
            RestoreMainWindow();
        }
    }

    private void OnPauseExecutionClick(object sender, RoutedEventArgs e)
    {
        var requestedState = !_isExecutionPaused;
        SetExecutionPaused(requestedState);
        ExecutionPauseChanged?.Invoke(this, requestedState);
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);

    }

    private void RestoreMainWindow()
    {
        var mainWindow = Application.Current.MainWindow;
        if (mainWindow == null) return;

        mainWindow.ShowInTaskbar = true;
        mainWindow.Show();
        if (mainWindow.WindowState == WindowState.Minimized)
            mainWindow.WindowState = WindowState.Normal;
        mainWindow.Activate();
    }

}
