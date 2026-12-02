namespace BLEProximity.Services;

public interface IToastNotifier
{
    string? ShowCountdownToast(string deviceName, string command, int countdownSeconds, bool simulation);
    string? ShowTestToast();
    void DismissCountdownToast();
}
