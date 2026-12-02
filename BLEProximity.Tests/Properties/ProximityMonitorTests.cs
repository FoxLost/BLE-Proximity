using BLEProximity.Models;
using BLEProximity.Services;

namespace BLEProximity.Tests.Properties;

public class ProximityMonitorTests
{
    private readonly ManualTimeProvider _clock = new();
    private readonly ProximityMonitor _monitor;
    private static readonly ProximityConfig Settings = new(OutOfRangeTimeoutSec: 5, GracePeriodSec: 0, CountdownSec: 4);

    public ProximityMonitorTests()
    {
        _monitor = new ProximityMonitor(_clock);
        _monitor.Configure(Settings, [1, 2]);
        _monitor.SetScannerAvailable(true);
    }

    [Fact]
    public void MultiDevice_CountdownRequiresBothAway_AndAnyReturnCancels()
    {
        Sample(1, -60);
        Sample(2, -60);
        _clock.Advance(3);
        Sample(2, -68);
        Assert.Equal(BeaconPresence.Missing, _monitor.GetBeaconStatus(1).Presence);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);

        _clock.Advance(3);
        Assert.Equal(ProximityState.OutOfRangePending, _monitor.Evaluate().State);
        _clock.Advance(5);
        var warning = _monitor.Evaluate();
        Assert.Equal(ProximityState.Countdown, warning.State);
        Assert.Equal(4, warning.SecondsRemaining);
        _clock.Advance(3);
        Sample(2, -70);
        Assert.Equal(2UL, _monitor.Evaluate().RecoveredAddress);
        _clock.Advance(1);
        Assert.False(_monitor.Evaluate().Execute);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
    }

    [Fact]
    public void MultiDevice_ExecutesOnceUntilOneDeviceReturns()
    {
        Sample(1, -80);
        Sample(2, -82);
        BeginCountdown();
        _clock.Advance(3);
        Assert.Equal(1, _monitor.Evaluate().SecondsRemaining);
        _clock.Advance(1);
        Assert.True(_monitor.Evaluate().Execute);
        Assert.False(_monitor.Evaluate().Execute);
        _monitor.ActionCompleted();
        _clock.Advance(50);
        Assert.Equal(ProximityState.OutOfRangeLatched, _monitor.Evaluate().State);

        Sample(2, -69);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        Sample(2, -78);
        BeginCountdown();
        _clock.Advance(4);
        Assert.True(_monitor.Evaluate().Execute);
    }

    [Fact]
    public void Or_OneMissingDeviceTriggersWhileOtherStaysNear()
    {
        ConfigureOr();
        Sample(1, -60);
        Sample(2, -60);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        _clock.Advance(3);
        Sample(2, -60);
        Assert.Equal(BeaconPresence.Missing, _monitor.GetBeaconStatus(1).Presence);
        Assert.Equal(ProximityState.OutOfRangePending, _monitor.Evaluate().State);

        _clock.Advance(5);
        Sample(2, -60);
        Assert.Equal(ProximityState.Countdown, _monitor.Evaluate().State);
        _clock.Advance(4);
        Sample(2, -60);
        Assert.True(_monitor.Evaluate().Execute);
        Assert.False(_monitor.Evaluate().Execute);
    }

    [Fact]
    public void Or_CountdownOnlyCancelsWhenTheLastAwayDeviceReturns()
    {
        ConfigureOr();
        Sample(1, -80);
        Sample(2, -82);
        BeginCountdown();
        _clock.Advance(2);
        Sample(1, -65);
        var stillAway = _monitor.Evaluate();
        Assert.Equal(ProximityState.Countdown, stillAway.State);
        Assert.Equal(2, stillAway.SecondsRemaining);
        Assert.Null(stillAway.RecoveredAddress);

        _clock.Advance(1);
        Sample(2, -65);
        var recovered = _monitor.Evaluate();
        Assert.Equal(ProximityState.InRange, recovered.State);
        Assert.Equal(2UL, recovered.RecoveredAddress);
        _clock.Advance(1);
        Assert.False(_monitor.Evaluate().Execute);
    }

    [Fact]
    public void Or_ConditionClearingBetweenPollsRestartsTheTimeout()
    {
        ConfigureOr();
        Sample(1, -80);
        BeginCountdown();
        _clock.Advance(3);
        Sample(1, -65);
        Sample(2, -80);
        _clock.Advance(1);

        var next = _monitor.Evaluate();
        Assert.Equal(ProximityState.OutOfRangePending, next.State);
        Assert.Equal(1UL, next.RecoveredAddress);
        Assert.False(next.Execute);
    }

    [Fact]
    public void Or_LatchSurvivesPartialRecoveryAndRearmsAfterAllAwayDevicesReturn()
    {
        ConfigureOr();
        Sample(1, -80);
        Sample(2, -82);
        BeginCountdown();
        _clock.Advance(4);
        Assert.True(_monitor.Evaluate().Execute);

        Sample(1, -65);
        _monitor.ActionCompleted();
        Assert.Equal(ProximityState.OutOfRangeLatched, _monitor.Evaluate().State);
        Sample(2, -65);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        Sample(2, -80);
        BeginCountdown();
        _clock.Advance(4);
        Assert.True(_monitor.Evaluate().Execute);
    }

    [Fact]
    public void Or_UnseenDeviceIsNotAwayAndDoesNotBlockASeenDevice()
    {
        ConfigureOr();
        Sample(1, -65);
        Assert.Equal(BeaconPresence.NotSeen, _monitor.GetBeaconStatus(2).Presence);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        Sample(1, -80);
        BeginCountdown();
        _clock.Advance(4);
        Assert.True(_monitor.Evaluate().Execute);
    }

    [Fact]
    public void RecoveryBetweenPolls_InvalidatesOriginalDeadline()
    {
        Sample(1, -80);
        Sample(2, -80);
        BeginCountdown();
        _clock.Advance(3);
        Sample(2, -65);
        Sample(2, -80);
        _clock.Advance(1);
        var next = _monitor.Evaluate();
        Assert.Equal(ProximityState.OutOfRangePending, next.State);
        Assert.Equal(2UL, next.RecoveredAddress);
        Assert.False(next.Execute);
    }

    [Fact]
    public void AdapterStopsDuringCountdown_ResumeRequiresFreshSamples()
    {
        Sample(1, -80);
        Sample(2, -80);
        BeginCountdown();
        _monitor.SetScannerAvailable(false);
        _clock.Advance(20);
        Sample(1, -80);
        Assert.Equal(ProximityState.ScannerUnavailable, _monitor.Evaluate().State);
        _monitor.SetScannerAvailable(true);
        Assert.Equal(BeaconPresence.NotSeen, _monitor.GetBeaconStatus(1).Presence);
        Assert.Equal(ProximityState.WaitingForSignal, _monitor.Evaluate().State);
        Sample(1, -80);
        _clock.Advance(20);
        Assert.Equal(ProximityState.WaitingForSignal, _monitor.Evaluate().State);
    }

    [Fact]
    public void RemovingLastTargetDuringCountdown_LeavesNoActionToRun()
    {
        Sample(1, -80);
        Sample(2, -80);
        BeginCountdown();
        _monitor.Configure(Settings, []);
        _clock.Advance(10);
        Assert.Equal(ProximityState.Idle, _monitor.Evaluate().State);
        Assert.False(_monitor.Evaluate().Execute);
    }

    [Fact]
    public void SingleDevice_IgnoresNonTargetAndAppliesHysteresis()
    {
        _monitor.Configure(Settings, [2]);
        Sample(1, -88);
        Sample(2, -70);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        Sample(2, -72);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        Sample(2, -75);
        Assert.Equal(ProximityState.OutOfRangePending, _monitor.Evaluate().State);
        Sample(1, -55);
        Sample(2, -72);
        Assert.Equal(ProximityState.OutOfRangePending, _monitor.Evaluate().State);
    }

    [Fact]
    public void StartupGraceAndMissingBeaconUseIndependentDurations()
    {
        _monitor.Configure(Settings with { GracePeriodSec = 6 }, [1]);
        Assert.Equal(ProximityState.GracePeriod, _monitor.Evaluate().State);
        _clock.Advance(6);
        Assert.Equal(ProximityState.WaitingForSignal, _monitor.Evaluate().State);
        Sample(1, -59);
        _clock.Advance(2);
        Assert.Equal(ProximityState.InRange, _monitor.Evaluate().State);
        _clock.Advance(1);
        Assert.Equal(ProximityState.OutOfRangePending, _monitor.Evaluate().State);
    }

    [Fact]
    public void StaleAndInvalidSamplesDoNotPostponeMissingBeacon()
    {
        _monitor.Configure(Settings, [1]);
        _clock.Advance(1);
        Sample(1, -65);
        _clock.Advance(2);
        _monitor.Observe(1, -60, DateTime.UnixEpoch);
        Sample(1, double.NaN);
        Sample(1, 0);
        _clock.Advance(1);
        var beacon = _monitor.GetBeaconStatus(1);
        Assert.Equal(BeaconPresence.Missing, beacon.Presence);
        Assert.Equal(-65d, beacon.Rssi);
    }

    private void ConfigureOr() => _monitor.Configure(Settings with { DeviceRule = MultiDeviceRule.Or }, [1, 2]);

    private void BeginCountdown()
    {
        Assert.Equal(ProximityState.OutOfRangePending, _monitor.Evaluate().State);
        _clock.Advance(5);
        Assert.Equal(ProximityState.Countdown, _monitor.Evaluate().State);
    }

    private void Sample(ulong address, double rssi) => _monitor.Observe(address, rssi, _clock.GetUtcNow().UtcDateTime);
}
