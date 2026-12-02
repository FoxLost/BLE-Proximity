using System.Collections.ObjectModel;
using BLEProximity.Models;
using BLEProximity.Services;
using BLEProximity.ViewModels;
using Moq;

namespace BLEProximity.Tests.Unit;

public sealed class MainViewModelTests : IDisposable
{
    private const string FirstMac = "AABBCCDDEE01";
    private const string SecondMac = "AABBCCDDEE02";
    private readonly ManualTimeProvider _clock = new();
    private readonly Mock<IBleScanner> _scanner = new();
    private readonly Mock<ICommandExecutor> _executor = new();
    private readonly Mock<IConfigManager> _config = new();
    private readonly Mock<IToastNotifier> _toast = new();
    private readonly MainViewModel _viewModel;

    public MainViewModelTests()
    {
        _scanner.SetupGet(s => s.IsScanning).Returns(true);
        _scanner.SetupGet(s => s.ScannedDevices).Returns(new ObservableCollection<ScannedDevice>());
        _config.Setup(c => c.Save(It.IsAny<AppConfig>())).Returns(true);
        _config.Setup(c => c.Load()).Returns(new AppConfig
        {
            SingleTargetMac = SecondMac,
            TrustedDevices =
            [
                new() { Name = "Ring", MacAddress = FirstMac },
                new() { Name = "Phone", MacAddress = SecondMac }
            ],
            GracePeriodSec = 0,
            OutOfRangeTimeoutSec = 5,
            CountdownSec = 2,
            CommandPreset = "CustomScript",
            CustomCommand = new CommandConfig(@"C:\Tools\custom.exe", "--away")
        });
        _executor.Setup(e => e.ExecuteAsync("CustomScript", It.IsAny<CommandConfig>(), It.IsAny<DeviceContext>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new CommandExecutionResult(
                CommandExecutionResultKind.NonZeroExit, "Process failed with exit code 5."));

        _viewModel = new MainViewModel(_scanner.Object, Mock.Of<IRssiSmoother>(), new ProximityMonitor(_clock),
            _toast.Object, _executor.Object, _config.Object, Mock.Of<IStartupManager>(),
            Mock.Of<ITrayManager>(), Mock.Of<INotificationService>());
        _viewModel.UpdateMonitoring();
    }

    [Fact]
    public void SavedCustomActionRunsWithConfiguredTargetAndReportsResult()
    {
        Assert.Equal(@"C:\Tools\custom.exe", _viewModel.ExecutablePath);
        Assert.Equal("--away", _viewModel.Arguments);
        Assert.Equal("Phone", _viewModel.SingleTargetName);
        BeginCountdown();
        _clock.Advance(2);
        _viewModel.UpdateMonitoring();

        _toast.Verify(t => t.ShowCountdownToast("Phone", "CustomScript", 2, false), Times.Once);
        _executor.Verify(e => e.ExecuteAsync("CustomScript",
            It.Is<CommandConfig>(c => c.ExecutablePath == @"C:\Tools\custom.exe" && c.Arguments == "--away"),
            It.Is<DeviceContext>(c => c.MacAddress == SecondMac), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains(_viewModel.LogEntries, entry => entry.Contains("exit code 5"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SimulationAndPauseNeverExecute(bool simulation)
    {
        if (simulation)
            _viewModel.SimulationMode = true;
        else
            _viewModel.ToggleExecutionPauseCommand.Execute(null);
        BeginCountdown();
        _clock.Advance(2);
        _viewModel.UpdateMonitoring();

        _executor.VerifyNoOtherCalls();
        if (simulation)
            _toast.Verify(t => t.ShowCountdownToast("Phone", "CustomScript", 2, true), Times.Once);
        else
            _toast.Verify(t => t.ShowCountdownToast(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
        Assert.Contains(_viewModel.LogEntries, entry => entry.Contains(simulation ? "Simulation: would run" : "skipped"));
    }

    [Theory]
    [InlineData(null, "Test notification submitted")]
    [InlineData("Windows notifications are disabled", "Windows notifications are disabled")]
    public void TestNotificationLogsResultWithoutExecutingAnAction(string? error, string expected)
    {
        _toast.Setup(t => t.ShowTestToast()).Returns(error);

        _viewModel.TestNotificationCommand.Execute(null);

        Assert.Contains(_viewModel.LogEntries, entry => entry.Contains(expected));
        _executor.VerifyNoOtherCalls();
    }

    [Fact]
    public void RejectedCountdownNotificationIsLoggedWithoutBlockingTheAction()
    {
        _toast.Setup(t => t.ShowCountdownToast("Phone", "CustomScript", 2, false))
            .Returns("Windows notifications are disabled");
        BeginCountdown();
        Assert.Contains(_viewModel.LogEntries, entry => entry.Contains("Windows notifications are disabled"));

        _clock.Advance(2);
        _viewModel.UpdateMonitoring();
        _executor.Verify(e => e.ExecuteAsync("CustomScript", It.IsAny<CommandConfig>(), It.IsAny<DeviceContext>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TogglingMultiDevicePreservesListAndSelectedTarget()
    {
        SetMultiDevice(true);
        SetMultiDevice(false);

        Assert.Equal(new[] { FirstMac, SecondMac }, _viewModel.TrustedDevices.Select(d => d.MacAddress));
        _config.Verify(c => c.Save(It.Is<AppConfig>(cfg => !cfg.UseMultiDevice && cfg.SingleTargetMac == SecondMac
            && cfg.TrustedDevices.Count == 2)), Times.Once);
        _scanner.Verify(s => s.SetTrustedDevices(It.Is<IEnumerable<TrustedDevice>>(
            devices => devices.Count() == 1 && devices.First().MacAddress == SecondMac)), Times.AtLeastOnce);
    }

    [Theory]
    [InlineData(" 22:22:73:49:80:b9 ")]
    [InlineData("22-22-73-49-80-B9")]
    [InlineData("2222734980b9")]
    public void ManualDeviceUsesCanonicalAddressAndWaitsForBeacons(string mac)
    {
        SetMultiDevice(true);
        _viewModel.ManualDeviceName = "  POCO  ";
        _viewModel.ManualDeviceMac = mac;
        _viewModel.AddManualDeviceCommand.Execute(null);

        Assert.Null(_viewModel.ValidationError);
        Assert.Empty(_viewModel.ManualDeviceName);
        Assert.Empty(_viewModel.ManualDeviceMac);
        Assert.Contains(_viewModel.TrustedDevices,
            device => device.MacAddress == "2222734980B9" && device.Name == "POCO");
        _config.Verify(c => c.Save(It.Is<AppConfig>(cfg => cfg.TrustedDevices.Any(
            device => device.MacAddress == "2222734980B9" && device.Name == "POCO"))), Times.Once);
        _scanner.Verify(s => s.SetTrustedDevices(It.Is<IEnumerable<TrustedDevice>>(devices =>
            devices.Any(device => device.BluetoothAddress == 0x2222734980B9))), Times.Once);

        Sample(0xAABBCCDDEE01, -85);
        Sample(0xAABBCCDDEE02, -85);
        _viewModel.UpdateMonitoring();
        _clock.Advance(12);
        _viewModel.UpdateMonitoring();
        Assert.Contains("POCO: not seen", _viewModel.StatusText);
        _toast.Verify(t => t.ShowCountdownToast(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    [Theory]
    [InlineData("", "2222734980B9", "name")]
    [InlineData("POCO", "22:22:73:49:80:BG", "MAC address")]
    [InlineData("POCO", "22:22-73:49:80:B9", "MAC address")]
    [InlineData("POCO", "2222734980B\0", "MAC address")]
    [InlineData("POCO", "00:00:00:00:00:00", "MAC address")]
    [InlineData("POCO", "FF:FF:FF:FF:FF:FF", "MAC address")]
    [InlineData("Duplicate", "aa:bb:cc:dd:ee:02", "already trusted")]
    public void InvalidManualEntryDoesNotChangeOrSaveTrustedDevices(string name, string mac, string error)
    {
        _viewModel.ManualDeviceName = name;
        _viewModel.ManualDeviceMac = mac;
        _viewModel.AddManualDeviceCommand.Execute(null);

        Assert.Contains(error, _viewModel.ValidationError);
        Assert.Equal(new[] { FirstMac, SecondMac }, _viewModel.TrustedDevices.Select(device => device.MacAddress));
        _config.Verify(c => c.Save(It.IsAny<AppConfig>()), Times.Never);
    }

    [Fact]
    public void ScannedAddressCannotDuplicateAManuallyAddedDevice()
    {
        _viewModel.ManualDeviceName = "POCO";
        _viewModel.ManualDeviceMac = "22-22-73-49-80-b9";
        _viewModel.AddManualDeviceCommand.Execute(null);
        _viewModel.AddTrustedDeviceCommand.Execute(new ScannedDevice
        {
            Name = "FoxLust POCO X3 Pro",
            MacAddress = "2222734980B9",
            BluetoothAddress = 0x2222734980B9
        });

        Assert.Equal("POCO", Assert.Single(_viewModel.TrustedDevices.Where(d => d.MacAddress == "2222734980B9")).Name);
        Assert.Contains("already trusted", _viewModel.ValidationError);
        _config.Verify(c => c.Save(It.IsAny<AppConfig>()), Times.Once);
    }

    [Fact]
    public void ManualEntryAtLimitDoesNotReplaceExistingDevices()
    {
        for (var i = 0; i < 8; i++)
        {
            _viewModel.ManualDeviceName = $"Beacon {i}";
            _viewModel.ManualDeviceMac = $"0102030405{i:X2}";
            _viewModel.AddManualDeviceCommand.Execute(null);
        }
        var existing = _viewModel.TrustedDevices.Select(device => device.MacAddress).ToArray();
        _viewModel.ManualDeviceName = "Extra";
        _viewModel.ManualDeviceMac = "2222734980B9";
        _viewModel.AddManualDeviceCommand.Execute(null);

        Assert.Contains("at most 10", _viewModel.ValidationError);
        Assert.Equal(existing, _viewModel.TrustedDevices.Select(device => device.MacAddress));
        _config.Verify(c => c.Save(It.IsAny<AppConfig>()), Times.Exactly(8));
    }

    [Fact]
    public void RejectedManualSaveKeepsTheDraftAndTheExistingDevices()
    {
        _config.Setup(c => c.Save(It.IsAny<AppConfig>())).Returns(false);
        _viewModel.ManualDeviceName = "POCO";
        _viewModel.ManualDeviceMac = "22:22:73:49:80:B9";
        _viewModel.AddManualDeviceCommand.Execute(null);

        Assert.DoesNotContain(_viewModel.TrustedDevices, device => device.Name == "POCO");
        Assert.Equal("22:22:73:49:80:B9", _viewModel.ManualDeviceMac);
        Assert.Contains("could not be saved", _viewModel.ValidationError);
    }

    [Fact]
    public void SavedOrRuleUsesTheAwayDeviceWhileTheOtherRemainsNear()
    {
        SetMultiDevice(true);
        _viewModel.CommandPreset = "MuteVolume";
        _viewModel.DeviceRule = MultiDeviceRule.Or;
        _viewModel.SaveSettingsCommand.Execute(null);
        Assert.Null(_viewModel.ValidationError);
        _config.Verify(c => c.Save(It.Is<AppConfig>(cfg => cfg.UseMultiDevice
            && cfg.DeviceRule == MultiDeviceRule.Or)), Times.Once);

        Sample(0xAABBCCDDEE01, -58);
        Sample(0xAABBCCDDEE02, -85);
        _viewModel.UpdateMonitoring();
        Assert.Contains("At least one monitored device away", _viewModel.StatusText);
        Assert.Contains("Phone: weak signal", _viewModel.StatusText);

        _clock.Advance(5);
        Sample(0xAABBCCDDEE01, -58);
        _viewModel.UpdateMonitoring();
        _toast.Verify(t => t.ShowCountdownToast("Phone", "MuteVolume", 2, false), Times.Once);

        _clock.Advance(2);
        _viewModel.UpdateMonitoring();
        _executor.Verify(e => e.ExecuteAsync("MuteVolume", It.IsAny<CommandConfig>(),
            It.Is<DeviceContext>(c => c.MacAddress == SecondMac), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void AdapterUnavailableDuringCountdownDismissesToastAndDoesNotExecute()
    {
        BeginCountdown();
        _scanner.SetupGet(s => s.IsScanning).Returns(false);
        _scanner.Raise(s => s.ScanningStateChanged += null, EventArgs.Empty);
        _clock.Advance(3);
        _viewModel.UpdateMonitoring();

        _toast.Verify(t => t.DismissCountdownToast(), Times.Once);
        _executor.VerifyNoOtherCalls();
        Assert.Contains(_viewModel.LogEntries, entry => entry.Contains("scanner became unavailable"));
    }

    [Fact]
    public void DiscoveryShowsWaitingAndWinRtFailureInsteadOfHidingTheStopButton()
    {
        _scanner.SetupGet(s => s.IsScanning).Returns(false);
        _scanner.SetupGet(s => s.DiscoveryTimeRemaining).Returns(TimeSpan.FromSeconds(18));
        _viewModel.StartDeviceScanCommand.Execute(null);

        Assert.True(_viewModel.IsDeviceScanActive);
        Assert.Contains("Waiting for the Bluetooth scanner", _viewModel.DeviceScanStatusText);

        _scanner.SetupGet(s => s.ScannerIssue).Returns("Bluetooth scan stopped: RadioNotAvailable");
        _scanner.Raise(s => s.ScanningStateChanged += null, EventArgs.Empty);

        Assert.True(_viewModel.IsDeviceScanActive);
        Assert.Contains("RadioNotAvailable", _viewModel.DeviceScanStatusText);
    }

    [Fact]
    public void SuspendDuringCountdownDoesNotRunActionOnResume()
    {
        BeginCountdown();
        _viewModel.SetSystemSuspended(true, "System suspended.");
        _clock.Advance(60);
        _viewModel.SetSystemSuspended(false, "System suspended.");
        _clock.Advance(60);
        _viewModel.UpdateMonitoring();

        _toast.Verify(t => t.DismissCountdownToast(), Times.Once);
        _executor.VerifyNoOtherCalls();
        Assert.Contains("not seen in this session", _viewModel.StatusText);
    }

    [Fact]
    public void RejectedSaveDoesNotApplyUnsavedAction()
    {
        _config.Setup(c => c.Save(It.IsAny<AppConfig>())).Returns(false);
        _viewModel.CommandPreset = "MuteVolume";
        _viewModel.SaveSettingsCommand.Execute(null);
        Assert.Contains("previous settings", _viewModel.ValidationError);
        BeginCountdown();
        _clock.Advance(2);
        _viewModel.UpdateMonitoring();
        _executor.Verify(e => e.ExecuteAsync("CustomScript", It.IsAny<CommandConfig>(), It.IsAny<DeviceContext>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    public void Dispose() => _viewModel.Dispose();

    private void SetMultiDevice(bool enabled)
    {
        _viewModel.UseMultiDevice = enabled;
        _viewModel.ToggleMultiDeviceCommand.Execute(null);
    }

    private void BeginCountdown()
    {
        Sample(0xAABBCCDDEE02, -85);
        _viewModel.UpdateMonitoring();
        _clock.Advance(5);
        _viewModel.UpdateMonitoring();
    }

    private void Sample(ulong address, double rssi) =>
        _scanner.Raise(s => s.AdvertisementReceived += null, new BleAdvertisementReceivedEventArgs
        {
            BluetoothAddress = address,
            SmoothedRssi = rssi,
            RawRssi = rssi,
            Timestamp = _clock.GetUtcNow().UtcDateTime
        });
}
