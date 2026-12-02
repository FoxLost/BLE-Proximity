using System.Diagnostics;
using BLEProximity.Helpers;
using BLEProximity.Models;
using BLEProximity.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BLEProximity.ViewModels;

public partial class MainViewModel
{
    private static readonly TimeSpan DiscoveryDuration = TimeSpan.FromSeconds(20);
    private readonly object _calibrationGate = new();
    private readonly RssiCalibration _calibration = new();
    private volatile bool _recordingCalibration;
    private ulong? _calibrationAddress;
    private bool _scannerAvailable;
    private bool _systemSuspended;
    private long _lastTick;
    private long _lastDiagnosticTick;
    private ProximityDecision _decision = new(ProximityState.Idle);
    private string _lastCancellation = "None";
    private CancellationTokenSource? _actionCancellation;

    [ObservableProperty] private string _calibrationStatus = "Select a single-device target, then record near and far samples.";

    private void OnAdvertisementReceived(object? sender, BleAdvertisementReceivedEventArgs e)
    {
        if (!_bleScanner.IsScanning)
            return;
        _monitor.Observe(e.BluetoothAddress, e.SmoothedRssi, e.Timestamp);
        if (_recordingCalibration)
        {
            lock (_calibrationGate)
            {
                if (_calibrationAddress == e.BluetoothAddress)
                    _calibration.AddSample(e.RawRssi);
            }
        }
    }

    private void OnDevicesChanged(object? sender, EventArgs e) => ScannedDevicesView.Refresh();
    private void OnScannerStateChanged(object? sender, EventArgs e) => UpdateMonitoring();
    private void OnRuntimeTick(object? sender, EventArgs e) => UpdateMonitoring();

    public void SetSystemSuspended(bool suspended, string reason)
    {
        if (_disposed || _systemSuspended == suspended)
            return;
        _systemSuspended = suspended;
        if (suspended)
        {
            CancelCurrentDecision(reason);
            EndCalibration();
            _monitor.SetScannerAvailable(false);
            _scannerAvailable = false;
            _bleScanner.Stop();
        }
        else
        {
            _lastTick = 0;
            _bleScanner.Start();
        }
        UpdateMonitoring();
    }

    internal void UpdateMonitoring()
    {
        if (_disposed)
            return;

        var now = Stopwatch.GetTimestamp();
        if (_lastTick != 0 && Stopwatch.GetElapsedTime(_lastTick, now) > TimeSpan.FromSeconds(2))
            CancelCurrentDecision("Monitoring was interrupted; waiting for fresh beacons.");
        _lastTick = now;

        var scannerAvailable = !_systemSuspended && _bleScanner.IsScanning;
        var adapterChanged = _scannerAvailable != scannerAvailable;
        if (adapterChanged)
        {
            _scannerAvailable = scannerAvailable;
            if (!scannerAvailable)
            {
                CancelCurrentDecision("BLE scanner became unavailable.");
                EndCalibration();
            }
            _monitor.SetScannerAvailable(scannerAvailable);
        }

        UpdateDiscovery();
        var previous = _decision;
        var next = _monitor.Evaluate(_actionCancellation is not null);
        _decision = next;
        if (previous.State == ProximityState.Countdown && next.State != ProximityState.Countdown)
        {
            _toastNotifier.DismissCountdownToast();
            if (!next.Execute && next.RecoveredAddress is { } recovered)
            {
                var name = _targets.FirstOrDefault(device => device.BluetoothAddress == recovered)?.Name
                    ?? BluetoothAddressFormatter.Format(recovered);
                RecordCancellation($"{name} returned to range.");
            }
        }
        if (next.State == ProximityState.Countdown && previous.State != ProximityState.Countdown)
        {
            var label = _targets.Length == 1 ? _targets[0].Name
                : TriggersOnAnyAway ? GetDiagnosticBeacon().Device?.Name ?? "A monitored device"
                : $"All {_targets.Length} monitored devices";
            if (!IsExecutionPaused
                && _toastNotifier.ShowCountdownToast(label, _applied.CommandPreset, _applied.CountdownSec, SimulationMode) is { } error)
                AddLog(error);
            AddLog($"{label}: out of range. Countdown started ({_applied.CountdownSec}s).");
        }
        if (next.Execute)
            _ = RunActionAsync();

        var decisionChanged = previous.State != next.State || previous.SecondsRemaining != next.SecondsRemaining;
        if (adapterChanged || decisionChanged || _lastDiagnosticTick == 0
            || Stopwatch.GetElapsedTime(_lastDiagnosticTick, now) >= TimeSpan.FromMilliseconds(500))
        {
            _lastDiagnosticTick = now;
            PresentDiagnostics();
        }
    }

    [RelayCommand]
    private void TestNotification()
    {
        var error = _toastNotifier.ShowTestToast();
        AddLog(error ?? "Test notification submitted. If there is no banner, check Windows Notification Center and Do not disturb.");
    }

    private async Task RunActionAsync()
    {
        if (!_bleScanner.IsScanning || _systemSuspended)
        {
            _monitor.SetScannerAvailable(false);
            RecordCancellation("BLE scanner became unavailable before the action.");
            return;
        }
        if (SimulationMode || IsExecutionPaused)
        {
            AddLog(SimulationMode
                ? $"Simulation: would run {_applied.CommandPreset}."
                : $"Execution paused: skipped {_applied.CommandPreset}.");
            _monitor.ActionCompleted();
            return;
        }

        var config = _applied;
        var command = config.CommandPreset == "CustomScript"
            ? config.CustomCommand ?? new CommandConfig()
            : CommandPresets.Presets[config.CommandPreset];
        var (device, beacon) = GetDiagnosticBeacon();
        var context = new DeviceContext
        {
            Name = device?.Name ?? "Unknown",
            MacAddress = device?.MacAddress ?? string.Empty,
            SmoothedRssi = beacon.Rssi.GetValueOrDefault(),
            Timestamp = beacon.LastSeenUtc ?? DateTime.UtcNow
        };
        using var cancellation = new CancellationTokenSource();
        _actionCancellation = cancellation;
        try
        {
            var result = await _commandExecutor.ExecuteAsync(config.CommandPreset, command, context, cancellation.Token);
            AddLog(result.Message);
        }
        catch (Exception ex)
        {
            AddLog($"Action failed: {ex.Message}");
        }
        finally
        {
            _actionCancellation = null;
            _monitor.ActionCompleted();
        }
    }

    private void CancelCurrentDecision(string reason)
    {
        if (_decision.State == ProximityState.Countdown)
        {
            _toastNotifier.DismissCountdownToast();
            RecordCancellation(reason);
        }
        _actionCancellation?.Cancel();
        _monitor.Rearm();
        // Clear the UI's previous stage so the next countdown gets its own notification.
        _decision = new(ProximityState.WaitingForSignal);
        _lastDiagnosticTick = 0;
    }

    private void RecordCancellation(string reason)
    {
        _lastCancellation = reason;
        AddLog($"Countdown cancelled: {reason}");
    }

    private void PresentDiagnostics()
    {
        var adapter = _systemSuspended ? "Monitoring suspended"
            : _scannerAvailable ? "BLE scanner running"
            : _bleScanner.ScannerIssue is { } issue ? $"{issue} (retrying)" : "Starting BLE scanner";
        var stage = _decision.State switch
        {
            ProximityState.Idle => "No trusted devices selected",
            ProximityState.ScannerUnavailable => "Monitoring inactive",
            ProximityState.WaitingForSignal => TriggersOnAnyAway
                ? "Waiting for usable signals from monitored devices" : "Waiting for a usable signal from each target",
            ProximityState.GracePeriod => "Startup / resume grace period",
            ProximityState.InRange => "In range",
            ProximityState.OutOfRangePending => TriggersOnAnyAway
                ? "At least one monitored device away; waiting for timeout"
                : "All monitored devices away; waiting for timeout",
            ProximityState.Countdown => $"Countdown: {_decision.SecondsRemaining}s",
            ProximityState.Executing => "Handling out-of-range action",
            ProximityState.OutOfRangeLatched => TriggersOnAnyAway
                ? "Action handled; waiting for all away devices to return"
                : "Action handled; waiting for a device to return",
            _ => _decision.State.ToString()
        };
        if (SimulationMode)
            stage += " (simulation)";
        else if (IsExecutionPaused)
            stage += " (execution paused)";

        var (device, beacon) = GetDiagnosticBeacon();
        var detail = device is null ? "No monitored device"
            : beacon.LastSeenUtc is not { } seen ? $"{device.Name}: not seen in this session"
            : $"{device.Name}: {DescribeBeacon(beacon.Presence)}, {beacon.Rssi:F0} dBm, last beacon {seen.ToLocalTime():HH:mm:ss}";
        if (device is not null && (_decision.State is ProximityState.WaitingForSignal or ProximityState.OutOfRangePending)
            && _bleScanner.IsDiscoveryActive && beacon.Presence is BeaconPresence.NotSeen or BeaconPresence.Missing
            && !device.Name.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            && _bleScanner.ScannedDevices.Any(scanned => scanned.BluetoothAddress != device.BluetoothAddress
                && scanned.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase)))
            detail += " — matching name at a different BLE address; confirm before re-adding";

        StatusText = $"{adapter} • {stage} • {detail}";
        _trayManager.UpdateDiagnostics(adapter, stage, detail, _lastCancellation);
        if (_recordingCalibration)
        {
            lock (_calibrationGate)
                CalibrationStatus = _calibration.Status;
        }
    }

    private (TrustedDevice? Device, BeaconStatus Status) GetDiagnosticBeacon()
    {
        TrustedDevice? best = null;
        BeaconStatus status = default;
        var priority = -1;
        var preferAway = TriggersOnAnyAway && (_decision.State is ProximityState.OutOfRangePending
            or ProximityState.Countdown or ProximityState.Executing or ProximityState.OutOfRangeLatched);
        foreach (var device in _targets)
        {
            var beacon = _monitor.GetBeaconStatus(device.BluetoothAddress);
            var score = beacon.Presence switch
            {
                BeaconPresence.Weak or BeaconPresence.Missing when preferAway => 3,
                BeaconPresence.InRange => 2,
                BeaconPresence.NotSeen or BeaconPresence.Uncertain => 1,
                _ => 0
            };
            if (score > priority || (score == priority && beacon.LastSeenUtc > status.LastSeenUtc))
            {
                best = device;
                status = beacon;
                priority = score;
            }
        }
        return (best, status);
    }

    private static string DescribeBeacon(BeaconPresence presence) => presence switch
    {
        BeaconPresence.InRange => "in range",
        BeaconPresence.Uncertain => "between thresholds",
        BeaconPresence.Weak => "weak signal",
        BeaconPresence.Missing => "beacon missing",
        _ => "not seen"
    };

    [RelayCommand]
    private void StartDeviceScan()
    {
        if (_systemSuspended)
            return;
        _bleScanner.StartDiscovery(DiscoveryDuration);
        UpdateDiscovery();
    }

    [RelayCommand]
    private void StopDeviceScan()
    {
        _bleScanner.StopDiscovery();
        UpdateDiscovery();
    }

    private void UpdateDiscovery()
    {
        var remaining = _bleScanner.DiscoveryTimeRemaining;
        IsDeviceScanActive = remaining > TimeSpan.Zero;
        DeviceScanStatusText = _systemSuspended ? "Bluetooth scanning suspended."
            : _bleScanner.IsDiscoveryActive && IsDeviceScanActive
                ? $"Scanning nearby BLE devices: {Math.Ceiling(remaining.TotalSeconds)}s left."
            : IsDeviceScanActive ? _bleScanner.ScannerIssue ?? "Waiting for the Bluetooth scanner to start."
            : _bleScanner.IsScanning ? "Monitoring trusted devices only."
            : _bleScanner.ScannerIssue ?? "Starting the Bluetooth scanner.";
    }

    [RelayCommand]
    private void RecordNear() => StartCalibration(near: true);

    [RelayCommand]
    private void RecordFar() => StartCalibration(near: false);

    private void StartCalibration(bool near)
    {
        var target = GetSingleTarget();
        if (target is null || !_bleScanner.IsScanning || _systemSuspended)
        {
            CalibrationStatus = "Connect the Bluetooth adapter and select a single-device target first.";
            return;
        }

        SimulationMode = true;
        lock (_calibrationGate)
        {
            if (near)
                _calibration.StartNear();
            else
                _calibration.StartFar();
            _calibrationAddress = target.BluetoothAddress;
            _recordingCalibration = true;
            CalibrationStatus = _calibration.Status;
        }
    }

    [RelayCommand]
    private void UseRecommendedThresholds()
    {
        lock (_calibrationGate)
        {
            if (!_calibration.TryRecommend(out var near, out var far))
            {
                CalibrationStatus = _calibration.Status;
                return;
            }
            _recordingCalibration = false;
            InRangeThreshold = near;
            OutOfRangeThreshold = far;
            CalibrationStatus = $"Suggested thresholds: {near} / {far} dBm. Select Save Settings to apply and test in simulation.";
        }
    }

    private void EndCalibration()
    {
        lock (_calibrationGate)
        {
            _recordingCalibration = false;
            _calibrationAddress = null;
            _calibration.Reset();
            CalibrationStatus = _calibration.Status;
        }
    }
}
