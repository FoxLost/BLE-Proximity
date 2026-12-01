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

        _toast.Verify(t => t.ShowCountdownToast("Phone", "CustomScript", 2), Times.Once);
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
        _toast.Verify(t => t.ShowCountdownToast(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        Assert.Contains(_viewModel.LogEntries, entry => entry.Contains(simulation ? "Simulation: would run" : "skipped"));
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
        _scanner.Raise(s => s.AdvertisementReceived += null, new BleAdvertisementReceivedEventArgs
        {
            BluetoothAddress = 0xAABBCCDDEE02,
            SmoothedRssi = -85,
            RawRssi = -85,
            Timestamp = _clock.GetUtcNow().UtcDateTime
        });
        _viewModel.UpdateMonitoring();
        _clock.Advance(5);
        _viewModel.UpdateMonitoring();
    }
}
