using System.Globalization;
using System.IO;
using BLEProximity.Models;

namespace BLEProximity.Helpers;

public static class AppConfigValidation
{
    private const int DefaultInRangeThreshold = -70;
    private const int DefaultOutOfRangeThreshold = -75;
    private const int DefaultOutOfRangeTimeoutSec = 10;
    private const double DefaultRssiAlpha = 0.3;
    private const int DefaultGracePeriodSec = 5;
    private const int DefaultMissingBeaconGraceSec = 3;
    private const int DefaultCountdownSec = 3;

    public static AppConfig Normalize(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var trustedDevices = (config.TrustedDevices ?? new List<TrustedDeviceConfig>())
            .Where(device => device is not null)
            .Select(device => new TrustedDeviceConfig
            {
                Name = device.Name?.Trim() ?? string.Empty,
                MacAddress = NormalizeMacAddress(device.MacAddress)
            })
            .Where(device => device.MacAddress.Length > 0)
            .GroupBy(device => device.MacAddress, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(10)
            .ToList();

        string? singleTargetMac = NormalizeMacAddress(config.SingleTargetMac);
        if (singleTargetMac.Length == 0)
        {
            singleTargetMac = null;
        }

        var commandPreset = config.CommandPreset?.Trim() switch
        {
            string preset when preset.Equals("CustomScript", StringComparison.OrdinalIgnoreCase) => "CustomScript",
            string preset when preset.Equals("MuteVolume", StringComparison.OrdinalIgnoreCase) => "MuteVolume",
            string preset when preset.Equals("LockWorkstation", StringComparison.OrdinalIgnoreCase) => "LockWorkstation",
            _ => "LockWorkstation"
        };
        var customCommand = config.CustomCommand is null
            ? null
            : new CommandConfig(config.CustomCommand.ExecutablePath?.Trim() ?? string.Empty,
                config.CustomCommand.Arguments ?? string.Empty);
        var thresholdsAreSane = IsInRangeThreshold(config.InRangeThreshold)
            && IsOutOfRangeThreshold(config.OutOfRangeThreshold)
            && config.InRangeThreshold - config.OutOfRangeThreshold >= 5;

        return config with
        {
            DeviceRule = Enum.IsDefined(config.DeviceRule) ? config.DeviceRule : MultiDeviceRule.And,
            SingleTargetMac = singleTargetMac,
            TrustedDevices = trustedDevices,
            InRangeThreshold = thresholdsAreSane ? config.InRangeThreshold : DefaultInRangeThreshold,
            OutOfRangeThreshold = thresholdsAreSane ? config.OutOfRangeThreshold : DefaultOutOfRangeThreshold,
            OutOfRangeTimeoutSec = IsDuration(config.OutOfRangeTimeoutSec) ? config.OutOfRangeTimeoutSec : DefaultOutOfRangeTimeoutSec,
            RssiAlpha = double.IsFinite(config.RssiAlpha) && config.RssiAlpha is >= 0.1 and <= 0.5
                ? config.RssiAlpha
                : DefaultRssiAlpha,
            CommandPreset = commandPreset,
            CustomCommand = customCommand,
            GracePeriodSec = IsStartupGrace(config.GracePeriodSec) ? config.GracePeriodSec : DefaultGracePeriodSec,
            MissingBeaconGraceSec = IsMissingGrace(config.MissingBeaconGraceSec)
                ? config.MissingBeaconGraceSec
                : DefaultMissingBeaconGraceSec,
            CountdownSec = config.CountdownSec is >= 1 and <= 30 ? config.CountdownSec : DefaultCountdownSec
        };
    }

    public static string? Validate(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!IsInRangeThreshold(config.InRangeThreshold))
            return "The in-range threshold must be between -90 and -50 dBm.";
        if (!IsOutOfRangeThreshold(config.OutOfRangeThreshold))
            return "The out-of-range threshold must be between -95 and -55 dBm.";
        if (config.InRangeThreshold - config.OutOfRangeThreshold < 5)
            return "The RSSI thresholds must be separated by at least 5 dBm.";
        if (!double.IsFinite(config.RssiAlpha) || config.RssiAlpha is < 0.1 or > 0.5)
            return "RSSI smoothing alpha must be between 0.1 and 0.5.";
        if (!IsDuration(config.OutOfRangeTimeoutSec))
            return "Out-of-range timeout must be between 5 and 60 seconds.";
        if (!IsStartupGrace(config.GracePeriodSec))
            return "Startup grace period must be between 0 and 30 seconds.";
        if (!IsMissingGrace(config.MissingBeaconGraceSec))
            return "Missing-beacon grace period must be between 1 and 30 seconds.";
        if (config.CountdownSec is < 1 or > 30)
            return "Countdown must be between 1 and 30 seconds.";
        if (!Enum.IsDefined(config.DeviceRule))
            return "Choose AND or OR for the multi-device rule.";
        if (config.TrustedDevices is null || config.TrustedDevices.Count > 10)
            return "At most 10 trusted devices may be configured.";
        if (string.IsNullOrWhiteSpace(config.CommandPreset))
            return "A command preset must be selected.";
        if (string.Equals(config.CommandPreset, "CustomScript", StringComparison.OrdinalIgnoreCase))
        {
            var executablePath = config.CustomCommand?.ExecutablePath;
            if (string.IsNullOrWhiteSpace(executablePath))
                return "Choose an executable for the custom command.";
            if (!File.Exists(executablePath))
                return "The custom command executable does not exist.";
        }

        return null;
    }

    private static bool IsInRangeThreshold(int value) => value is >= -90 and <= -50;

    private static bool IsOutOfRangeThreshold(int value) => value is >= -95 and <= -55;

    private static bool IsDuration(int value) => value is >= 5 and <= 60;

    private static bool IsStartupGrace(int value) => value is >= 0 and <= 30;

    private static bool IsMissingGrace(int value) => value is >= 1 and <= 30;

    private static string NormalizeMacAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        var compact = new string(trimmed.Where(Uri.IsHexDigit).ToArray());
        if (compact.Length == 12 && trimmed.All(character =>
                Uri.IsHexDigit(character) || character is ':' or '-' or '.' or ' '))
        {
            return compact.ToUpperInvariant();
        }

        if (ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericAddress)
            && numericAddress <= 0xFFFFFFFFFFFF)
        {
            return numericAddress.ToString("X12", CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }
}
