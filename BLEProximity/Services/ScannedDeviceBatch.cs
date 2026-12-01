using System.Collections.ObjectModel;
using BLEProximity.Models;

namespace BLEProximity.Services;

/// <summary>
/// Coalesces advertisements before applying them to the UI-owned collection.
/// All members are called on the UI thread except QueueSample and QueueName,
/// which are synchronized and may be called by watcher/lookup callbacks.
/// </summary>
internal sealed class ScannedDeviceBatch
{
    private const int MaximumPendingDevices = 2048;
    private readonly object _gate = new();
    private readonly ObservableCollection<ScannedDevice> _devices;
    private readonly Dictionary<ulong, ScannedDevice> _devicesByAddress = new();
    private Dictionary<ulong, Sample> _pendingSamples = new();
    private Dictionary<ulong, string> _pendingNames = new();

    public ScannedDeviceBatch(ObservableCollection<ScannedDevice> devices)
    {
        _devices = devices;
        foreach (var device in devices)
            _devicesByAddress[device.BluetoothAddress] = device;
    }

    internal int PendingCount
    {
        get
        {
            lock (_gate)
                return _pendingSamples.Count + _pendingNames.Count;
        }
    }

    public void QueueSample(
        string name,
        ulong bluetoothAddress,
        string macAddress,
        double rawRssi,
        double smoothedRssi,
        DateTime timestamp)
    {
        lock (_gate)
        {
            if (_pendingSamples.TryGetValue(bluetoothAddress, out var pending))
            {
                if (timestamp < pending.Timestamp)
                    return;
            }
            else if (_pendingSamples.Count >= MaximumPendingDevices)
            {
                return;
            }

            _pendingSamples[bluetoothAddress] = new Sample(
                name, bluetoothAddress, macAddress, rawRssi, smoothedRssi, timestamp);
        }
    }

    public void QueueName(ulong bluetoothAddress, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            return;

        lock (_gate)
        {
            if (_pendingNames.Count < MaximumPendingDevices || _pendingNames.ContainsKey(bluetoothAddress))
                _pendingNames[bluetoothAddress] = name;
        }
    }

    public bool Apply()
    {
        Dictionary<ulong, Sample> samples;
        Dictionary<ulong, string> names;
        lock (_gate)
        {
            if (_pendingSamples.Count == 0 && _pendingNames.Count == 0)
                return false;

            samples = _pendingSamples;
            names = _pendingNames;
            _pendingSamples = new Dictionary<ulong, Sample>();
            _pendingNames = new Dictionary<ulong, string>();
        }

        var changed = false;
        foreach (var sample in samples.Values)
        {
            if (_devicesByAddress.TryGetValue(sample.BluetoothAddress, out var existing))
            {
                if (sample.Timestamp < existing.LastSeen)
                    continue;

                if (IsUsefulName(sample.Name) && existing.Name != sample.Name)
                {
                    existing.Name = sample.Name;
                    changed = true;
                }

                if (existing.RawRssi != sample.RawRssi)
                {
                    existing.RawRssi = sample.RawRssi;
                    changed = true;
                }
                if (existing.SmoothedRssi != sample.SmoothedRssi)
                {
                    existing.SmoothedRssi = sample.SmoothedRssi;
                    changed = true;
                }
                if (existing.LastSeen != sample.Timestamp)
                {
                    existing.LastSeen = sample.Timestamp;
                    changed = true;
                }
            }
            else
            {
                var device = new ScannedDevice
                {
                    Name = IsUsefulName(sample.Name) ? sample.Name : "Unknown",
                    BluetoothAddress = sample.BluetoothAddress,
                    MacAddress = sample.MacAddress,
                    RawRssi = sample.RawRssi,
                    SmoothedRssi = sample.SmoothedRssi,
                    LastSeen = sample.Timestamp
                };
                _devicesByAddress.Add(sample.BluetoothAddress, device);
                _devices.Add(device);
                changed = true;
            }
        }

        foreach (var (address, name) in names)
        {
            if (_devicesByAddress.TryGetValue(address, out var device) && device.Name != name)
            {
                device.Name = name;
                changed = true;
            }
        }

        return changed;
    }

    public bool RemoveStale(DateTime now, TimeSpan threshold) =>
        RemoveWhere(device => now - device.LastSeen > threshold);

    public bool RemoveWhere(Func<ScannedDevice, bool> predicate)
    {
        var changed = false;
        for (var index = _devices.Count - 1; index >= 0; index--)
        {
            var device = _devices[index];
            if (!predicate(device))
                continue;

            _devices.RemoveAt(index);
            _devicesByAddress.Remove(device.BluetoothAddress);
            changed = true;
        }
        return changed;
    }

    public void DiscardPending()
    {
        lock (_gate)
        {
            _pendingSamples.Clear();
            _pendingNames.Clear();
        }
    }

    public bool Clear()
    {
        lock (_gate)
        {
            _pendingSamples.Clear();
            _pendingNames.Clear();
        }

        if (_devices.Count == 0)
            return false;

        _devices.Clear();
        _devicesByAddress.Clear();
        return true;
    }

    private static bool IsUsefulName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Equals("Unknown", StringComparison.OrdinalIgnoreCase);

    private readonly record struct Sample(
        string Name,
        ulong BluetoothAddress,
        string MacAddress,
        double RawRssi,
        double SmoothedRssi,
        DateTime Timestamp);
}
