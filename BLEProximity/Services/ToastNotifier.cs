using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Toolkit.Uwp.Notifications;
using Windows.UI.Notifications;

namespace BLEProximity.Services;

public class ToastNotifier : IToastNotifier
{
    private const string CountdownTag = "ble_countdown";
    private const string TestTag = "ble_test";

    public string? ShowCountdownToast(string deviceName, string command, int countdownSeconds, bool simulation)
    {
        var title = simulation ? "BLE Proximity — Simulation" : "BLE Proximity — Out of range";
        var action = simulation
            ? $"Would run {command} in {countdownSeconds}s. No command will run."
            : $"{command} in {countdownSeconds}s.";
        return Show(title, $"{deviceName} out of range", action, CountdownTag, TimeSpan.FromSeconds(countdownSeconds));
    }

    public string? ShowTestToast() =>
        Show("BLE Proximity — Test notification", "No command will run.", null, TestTag, TimeSpan.FromMinutes(2));

    public void DismissCountdownToast()
    {
        try
        {
            ToastNotificationManagerCompat.History.Remove(CountdownTag);
        }
        catch (Exception ex) when (IsNotificationError(ex))
        {
            Debug.WriteLine($"[ToastNotifier] Cannot dismiss countdown: {ex.Message}");
        }
    }

    private static string? Show(string title, string message, string? action, string tag, TimeSpan expiration)
    {
        try
        {
            var sender = ToastNotificationManagerCompat.CreateToastNotifier();
            var setting = sender.Setting;
            if (setting != NotificationSetting.Enabled)
                return $"Windows notifications are disabled ({setting}). Check Settings > System > Notifications.";

            var builder = new ToastContentBuilder().AddText(title).AddText(message);
            if (action is not null)
                builder.AddText(action);

            sender.Show(new ToastNotification(builder.GetXml())
            {
                Tag = tag,
                ExpirationTime = DateTimeOffset.UtcNow + expiration
            });
            return null;
        }
        catch (Exception ex) when (IsNotificationError(ex))
        {
            return $"Windows notification failed (0x{ex.HResult:X8}): {ex.Message}";
        }
    }

    private static bool IsNotificationError(Exception ex) => ex is ExternalException or InvalidOperationException
        or UnauthorizedAccessException or PlatformNotSupportedException or TypeInitializationException;
}
