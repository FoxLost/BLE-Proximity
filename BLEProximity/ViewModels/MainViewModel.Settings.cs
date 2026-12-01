using System.Globalization;
using BLEProximity.Helpers;
using BLEProximity.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BLEProximity.ViewModels;

public partial class MainViewModel
{
    private AppConfig _applied = new();
    private TrustedDevice[] _targets = [];
    private CommandConfig? _customDraft;

    [ObservableProperty] private int _inRangeThreshold;
    [ObservableProperty] private int _outOfRangeThreshold;
    [ObservableProperty] private int _outOfRangeTimeoutSec;
    [ObservableProperty] private double _rssiAlpha;
    [ObservableProperty] private int _gracePeriodSec;
    [ObservableProperty] private int _missingBeaconGraceSec;
    [ObservableProperty] private int _countdownSec;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _useMultiDevice;
    [ObservableProperty] private string _commandPreset = "LockWorkstation";
    [ObservableProperty] private string _executablePath = string.Empty;
    [ObservableProperty] private string _arguments = string.Empty;
    [ObservableProperty] private string _singleTargetName = "No single-device target selected";

    public bool IsCustomCommand => CommandPreset == "CustomScript";

    private void LoadConfiguration()
    {
        _applied = AppConfigValidation.Normalize(_configManager.Load());
        if (!_applied.TrustedDevices.Any(device => device.MacAddress == _applied.SingleTargetMac))
            _applied = _applied with { SingleTargetMac = _applied.TrustedDevices.FirstOrDefault()?.MacAddress };
        InRangeThreshold = _applied.InRangeThreshold;
        OutOfRangeThreshold = _applied.OutOfRangeThreshold;
        OutOfRangeTimeoutSec = _applied.OutOfRangeTimeoutSec;
        RssiAlpha = _applied.RssiAlpha;
        GracePeriodSec = _applied.GracePeriodSec;
        MissingBeaconGraceSec = _applied.MissingBeaconGraceSec;
        CountdownSec = _applied.CountdownSec;
        StartWithWindows = _startupManager.IsStartupEnabled;
        UseMultiDevice = _applied.UseMultiDevice;
        IsDarkMode = _applied.DarkMode;
        _customDraft = _applied.CustomCommand;
        CommandPreset = _applied.CommandPreset;
        UpdateCommandFields();

        foreach (var device in _applied.TrustedDevices)
        {
            TrustedDevices.Add(new TrustedDevice
            {
                Name = device.Name,
                MacAddress = device.MacAddress,
                BluetoothAddress = ulong.Parse(device.MacAddress, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            });
        }

        ApplyMonitoringSettings("Waiting for fresh beacons.");
    }

    partial void OnCommandPresetChanging(string value)
    {
        if (IsCustomCommand)
            _customDraft = new CommandConfig(ExecutablePath, Arguments);
    }

    partial void OnCommandPresetChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomCommand));
        UpdateCommandFields();
    }

    private void UpdateCommandFields()
    {
        var command = IsCustomCommand ? _customDraft : CommandPresets.Presets[CommandPreset];
        ExecutablePath = command?.ExecutablePath ?? string.Empty;
        Arguments = command?.Arguments ?? string.Empty;
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var candidate = _applied with
        {
            InRangeThreshold = InRangeThreshold,
            OutOfRangeThreshold = OutOfRangeThreshold,
            OutOfRangeTimeoutSec = OutOfRangeTimeoutSec,
            RssiAlpha = RssiAlpha,
            GracePeriodSec = GracePeriodSec,
            MissingBeaconGraceSec = MissingBeaconGraceSec,
            CountdownSec = CountdownSec,
            DarkMode = IsDarkMode,
            StartWithWindows = StartWithWindows,
            CommandPreset = CommandPreset,
            CustomCommand = IsCustomCommand ? new CommandConfig(ExecutablePath, Arguments) : _customDraft
        };

        ValidationError = AppConfigValidation.Validate(candidate);
        if (ValidationError is not null || !TryCommit(candidate))
            return;

        ApplyMonitoringSettings("Settings applied; waiting for fresh beacons.");
        AddLog("Settings saved.");
    }

    [RelayCommand]
    private void AddTrustedDevice(ScannedDevice? device)
    {
        if (device is null)
            return;
        if (TrustedDevices.Any(item => item.BluetoothAddress == device.BluetoothAddress))
        {
            ValidationError = $"{device.Name} is already trusted.";
            return;
        }
        if (TrustedDevices.Count >= 10)
        {
            ValidationError = "You can trust at most 10 devices.";
            return;
        }

        var candidate = _applied with
        {
            TrustedDevices = [.. _applied.TrustedDevices, new TrustedDeviceConfig { Name = device.Name, MacAddress = device.MacAddress }],
            SingleTargetMac = _applied.SingleTargetMac ?? device.MacAddress
        };
        if (!TryCommit(candidate))
            return;

        TrustedDevices.Add(new TrustedDevice
        {
            Name = device.Name,
            MacAddress = device.MacAddress,
            BluetoothAddress = device.BluetoothAddress
        });
        ApplyMonitoringSettings("Trusted devices changed; waiting for fresh beacons.");
        AddLog($"Added {device.Name} to trusted devices.");
    }

    [RelayCommand]
    private void RemoveTrustedDevice(TrustedDevice? device)
    {
        if (device is null)
            return;
        var remaining = _applied.TrustedDevices.Where(item => item.MacAddress != device.MacAddress).ToList();
        var candidate = _applied with
        {
            TrustedDevices = remaining,
            SingleTargetMac = _applied.SingleTargetMac == device.MacAddress
                ? remaining.FirstOrDefault()?.MacAddress : _applied.SingleTargetMac
        };
        if (!TryCommit(candidate))
            return;
        TrustedDevices.Remove(device);
        ApplyMonitoringSettings("Trusted devices changed; waiting for fresh beacons.");
        AddLog($"Removed {device.Name} from trusted devices.");
    }

    [RelayCommand]
    private void RenameTrustedDevice(TrustedDevice? device)
    {
        if (device is null)
            return;
        var name = _notificationService.ShowInputDialog("Rename Device", "Enter a new name:", device.Name)?.Trim();
        if (string.IsNullOrEmpty(name) || name == device.Name)
            return;
        var candidate = _applied with
        {
            TrustedDevices = _applied.TrustedDevices.Select(item => item.MacAddress == device.MacAddress
                ? new TrustedDeviceConfig { Name = name, MacAddress = item.MacAddress } : item).ToList()
        };
        if (!TryCommit(candidate))
            return;
        device.Name = name;
        SingleTargetName = GetSingleTarget()?.Name ?? "No single-device target selected";
        _bleScanner.SetTrustedDevices(_targets);
        AddLog($"Renamed device to {name}.");
    }

    [RelayCommand]
    private void SelectSingleTarget(TrustedDevice? device)
    {
        if (device is null || device.MacAddress == _applied.SingleTargetMac)
            return;
        if (!TryCommit(_applied with { SingleTargetMac = device.MacAddress }))
            return;
        ApplyMonitoringSettings("Monitoring target changed; waiting for fresh beacons.");
        AddLog($"Selected {device.Name} as the single-device target.");
    }

    [RelayCommand]
    private void ToggleMultiDevice()
    {
        if (UseMultiDevice == _applied.UseMultiDevice)
            return;
        if (!TryCommit(_applied with { UseMultiDevice = UseMultiDevice }))
        {
            UseMultiDevice = _applied.UseMultiDevice;
            return;
        }
        ApplyMonitoringSettings("Monitoring mode changed; waiting for fresh beacons.");
    }

    [RelayCommand]
    private void ToggleStartup()
    {
        if (!_startupManager.SetStartupEnabled(StartWithWindows))
        {
            StartWithWindows = _startupManager.IsStartupEnabled;
            ValidationError = "Windows startup setting could not be changed.";
            return;
        }
        if (!TryCommit(_applied with { StartWithWindows = StartWithWindows }))
        {
            _startupManager.SetStartupEnabled(!StartWithWindows);
            StartWithWindows = _startupManager.IsStartupEnabled;
        }
    }

    private TrustedDevice? GetSingleTarget() => TrustedDevices.FirstOrDefault(device => device.MacAddress == _applied.SingleTargetMac);

    private bool TryCommit(AppConfig candidate)
    {
        if (!_configManager.Save(candidate))
        {
            ValidationError = "Settings could not be saved. The previous settings remain active.";
            return false;
        }
        _applied = candidate;
        ValidationError = null;
        return true;
    }

    private void ApplyMonitoringSettings(string reason)
    {
        CancelCurrentDecision(reason);
        EndCalibration();
        var single = GetSingleTarget();
        SingleTargetName = single?.Name ?? "No single-device target selected";
        _targets = _applied.UseMultiDevice ? TrustedDevices.ToArray() : single is not null ? [single] : [];
        _rssiSmoother.Alpha = _applied.RssiAlpha;
        _rssiSmoother.ResetAll();
        _monitor.Configure(new ProximityConfig(
            _applied.InRangeThreshold, _applied.OutOfRangeThreshold, _applied.OutOfRangeTimeoutSec,
            _applied.GracePeriodSec, _applied.MissingBeaconGraceSec, _applied.CountdownSec),
            _targets.Select(device => device.BluetoothAddress));
        _bleScanner.SetTrustedDevices(_targets);
    }
}
