using Hardcodet.Wpf.TaskbarNotification;

namespace BLEProximity.Services;

public interface ITrayManager
{
    event EventHandler<bool>? ExecutionPauseChanged;
    event EventHandler? ExitRequested;
    void Initialize(TaskbarIcon taskbarIcon);
    void UpdateDiagnostics(string adapter, string decision, string device, string cancellation);
    void SetExecutionPaused(bool isPaused);
    void ShowBalloonTip(string title, string message);
}
