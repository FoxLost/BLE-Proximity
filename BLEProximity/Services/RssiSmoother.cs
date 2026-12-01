using System.Diagnostics;

namespace BLEProximity.Services;

/// <summary>
/// Applies Exponential Moving Average (EMA) smoothing to raw RSSI values
/// to reduce signal noise. Maintains independent smoothing state per device.
/// </summary>
public class RssiSmoother : IRssiSmoother
{
    private readonly Dictionary<ulong, Reading> _readings = new();
    private readonly object _gate = new();
    private const int MaximumTrackedDevices = 512;

    private double _alpha = 0.3;
    private TimeSpan _outOfRangeTimeout = TimeSpan.FromSeconds(10);

    private readonly record struct Reading(double Value, long Timestamp);

    /// <summary>
    /// Gets or sets the EMA alpha parameter, clamped to [0.1, 0.5].
    /// </summary>
    public double Alpha
    {
        get
        {
            lock (_gate)
                return _alpha;
        }
        set
        {
            lock (_gate)
                _alpha = Math.Clamp(value, 0.1, 0.5);
        }
    }

    /// <summary>
    /// Gets or sets the out-of-range timeout duration.
    /// When a device is detected again after this timeout has expired,
    /// its smoothing state is reset.
    /// </summary>
    public TimeSpan OutOfRangeTimeout
    {
        get
        {
            lock (_gate)
                return _outOfRangeTimeout;
        }
        set
        {
            lock (_gate)
                _outOfRangeTimeout = value;
        }
    }

    /// <summary>
    /// Computes the smoothed RSSI value for a device using EMA.
    /// Invalid readings (0 or positive) are discarded.
    /// </summary>
    /// <param name="bluetoothAddress">The device's Bluetooth address.</param>
    /// <param name="rawRssi">The raw RSSI value in dBm.</param>
    /// <returns>The smoothed RSSI value.</returns>
    public double Smooth(ulong bluetoothAddress, double rawRssi)
    {
        lock (_gate)
        {
            // Preserve the established contract for callers that use the
            // smoother directly. The scanner rejects invalid samples before
            // calling this method, so they are never emitted as fresh data.
            if (rawRssi >= 0)
            {
                if (_readings.TryGetValue(bluetoothAddress, out var existing))
                    return existing.Value;
                throw new ArgumentException(
                    "Invalid RSSI value. Expected a negative dBm value.", nameof(rawRssi));
            }

            var now = Stopwatch.GetTimestamp();
            var exists = _readings.TryGetValue(bluetoothAddress, out var previous);
            if (!exists && _readings.Count >= MaximumTrackedDevices)
            {
                // Prefer an aged entry without allocating or sorting the table.
                var oldestAddress = 0UL;
                var oldest = long.MaxValue;
                foreach (var (address, reading) in _readings)
                {
                    if (reading.Timestamp >= oldest)
                        continue;
                    oldest = reading.Timestamp;
                    oldestAddress = address;
                }
                _readings.Remove(oldestAddress);
            }

            var result = exists && Stopwatch.GetElapsedTime(previous.Timestamp, now) <= _outOfRangeTimeout
                ? _alpha * rawRssi + (1 - _alpha) * previous.Value
                : rawRssi;
            _readings[bluetoothAddress] = new(result, now);
            return result;
        }
    }

    /// <summary>
    /// Clears the smoothing state for a specific device.
    /// </summary>
    /// <param name="bluetoothAddress">The device's Bluetooth address.</param>
    public void Reset(ulong bluetoothAddress)
    {
        lock (_gate)
        {
            _readings.Remove(bluetoothAddress);
        }
    }

    /// <summary>
    /// Clears all device smoothing states.
    /// </summary>
    public void ResetAll()
    {
        lock (_gate)
        {
            _readings.Clear();
        }
    }
}
