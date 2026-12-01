using System.IO;
using BLEProximity.Helpers;
using BLEProximity.Models;

namespace BLEProximity.Tests.Unit;

public class AppConfigValidationTests : IDisposable
{
    private readonly string _executablePath = Path.GetTempFileName();

    public void Dispose() => File.Delete(_executablePath);

    [Fact]
    public void Normalize_RepairsRangesAndDeviceSelectionWithoutChangingCustomPreset()
    {
        var config = new AppConfig
        {
            InRangeThreshold = 20,
            OutOfRangeThreshold = -500,
            OutOfRangeTimeoutSec = 0,
            RssiAlpha = double.NaN,
            GracePeriodSec = -1,
            MissingBeaconGraceSec = 0,
            CountdownSec = 31,
            CommandPreset = "CustomScript",
            CustomCommand = new CommandConfig("", "--value"),
            SingleTargetMac = "aa:bb:cc:dd:ee:ff",
            TrustedDevices = new List<TrustedDeviceConfig>
            {
                new() { Name = " Phone ", MacAddress = "AA-BB-CC-DD-EE-FF" },
                new() { Name = "Duplicate", MacAddress = "aabbccddeeff" }
            }
        };

        var normalized = AppConfigValidation.Normalize(config);

        Assert.Equal(-70, normalized.InRangeThreshold);
        Assert.Equal(-75, normalized.OutOfRangeThreshold);
        Assert.Equal(10, normalized.OutOfRangeTimeoutSec);
        Assert.Equal(0.3, normalized.RssiAlpha);
        Assert.Equal(5, normalized.GracePeriodSec);
        Assert.Equal(3, normalized.MissingBeaconGraceSec);
        Assert.Equal(3, normalized.CountdownSec);
        Assert.Equal("CustomScript", normalized.CommandPreset);
        Assert.NotNull(normalized.CustomCommand);
        Assert.Equal(string.Empty, normalized.CustomCommand!.ExecutablePath);
        Assert.Single(normalized.TrustedDevices);
        Assert.Equal("Phone", normalized.TrustedDevices[0].Name);
        Assert.Equal("AABBCCDDEEFF", normalized.SingleTargetMac);
    }

    [Fact]
    public void Validate_CustomScriptRequiresAnExistingExecutable()
    {
        var blank = ValidConfig() with
        {
            CommandPreset = "CustomScript",
            CustomCommand = new CommandConfig("", "")
        };
        var missing = blank with { CustomCommand = new CommandConfig(_executablePath + ".missing", "") };
        var existing = blank with { CustomCommand = new CommandConfig(_executablePath, "") };

        Assert.Contains("executable", AppConfigValidation.Validate(blank)!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not exist", AppConfigValidation.Validate(missing)!, StringComparison.OrdinalIgnoreCase);
        Assert.Null(AppConfigValidation.Validate(existing));
    }

    [Fact]
    public void Validate_RejectsThresholdOrderingAndCountdownRange()
    {
        Assert.Contains("threshold", AppConfigValidation.Validate(ValidConfig() with
        {
            InRangeThreshold = -80,
            OutOfRangeThreshold = -70
        })!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("countdown", AppConfigValidation.Validate(ValidConfig() with
        {
            CountdownSec = 0
        })!, StringComparison.OrdinalIgnoreCase);
    }

    private static AppConfig ValidConfig() => new()
    {
        InRangeThreshold = -70,
        OutOfRangeThreshold = -75,
        OutOfRangeTimeoutSec = 10,
        RssiAlpha = 0.3,
        GracePeriodSec = 5,
        MissingBeaconGraceSec = 3,
        CountdownSec = 3,
        CommandPreset = "LockWorkstation"
    };
}
