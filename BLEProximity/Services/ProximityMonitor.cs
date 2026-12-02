using BLEProximity.Models;

namespace BLEProximity.Services;

public enum BeaconPresence { NotSeen, Uncertain, InRange, Weak, Missing }

public readonly record struct BeaconStatus(BeaconPresence Presence, double? Rssi, DateTime? LastSeenUtc);

public readonly record struct ProximityDecision(
    ProximityState State,
    int SecondsRemaining = 0,
    bool Execute = false,
    ulong? RecoveredAddress = null);

/// <summary>Tracks trusted samples independently of UI batching. Only Evaluate can authorize an action.</summary>
public sealed class ProximityMonitor(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Signal> _signals = new();
    private ProximityConfig _config = new();
    private bool _scannerAvailable;
    private long _readySince;
    private long? _awaySince;
    private long? _countdownSince;
    private ulong? _recoveredAddress;
    private ProximityState _state = ProximityState.Idle;

    private sealed class Signal
    {
        public long ReceivedAt;
        public DateTime? LastSeenUtc;
        public double Rssi;
        public BeaconPresence Presence;

        public void Clear()
        {
            LastSeenUtc = null;
            Presence = BeaconPresence.NotSeen;
        }
    }

    public void Configure(ProximityConfig config, IEnumerable<ulong> targets)
    {
        lock (_gate)
        {
            _config = config;
            _signals.Clear();
            foreach (var target in targets)
                _signals.TryAdd(target, new Signal());
            Reset();
        }
    }

    public void SetScannerAvailable(bool available)
    {
        lock (_gate)
        {
            if (_scannerAvailable == available)
                return;
            _scannerAvailable = available;
            Reset();
        }
    }

    public void Rearm()
    {
        lock (_gate)
            Reset();
    }

    public void Observe(ulong address, double rssi, DateTime timestampUtc)
    {
        lock (_gate)
        {
            if (!_scannerAvailable || !double.IsFinite(rssi) || rssi >= 0
                || !_signals.TryGetValue(address, out var signal) || timestampUtc < signal.LastSeenUtc)
                return;

            var now = _clock.GetTimestamp();
            var previous = GetPresence(signal, now);
            signal.Presence = rssi >= _config.InRangeThreshold ? BeaconPresence.InRange
                : rssi <= _config.OutOfRangeThreshold ? BeaconPresence.Weak
                : previous switch
                {
                    BeaconPresence.InRange => BeaconPresence.InRange,
                    BeaconPresence.Weak or BeaconPresence.Missing => BeaconPresence.Weak,
                    _ => BeaconPresence.Uncertain
                };
            signal.ReceivedAt = now;
            signal.LastSeenUtc = timestampUtc;
            signal.Rssi = rssi;

            // Remember when the rule becomes false, even if another device leaves before the next poll.
            if (_recoveredAddress is null
                && signal.Presence == BeaconPresence.InRange && IsAway(previous)
                && (_state is ProximityState.OutOfRangePending or ProximityState.Countdown
                    or ProximityState.Executing or ProximityState.OutOfRangeLatched)
                && (_config.DeviceRule != MultiDeviceRule.Or || !IsTriggerConditionMet(now, out _)))
                _recoveredAddress = address;
        }
    }

    public BeaconStatus GetBeaconStatus(ulong address)
    {
        lock (_gate)
        {
            if (!_signals.TryGetValue(address, out var signal) || signal.LastSeenUtc is null)
                return new(BeaconPresence.NotSeen, null, null);
            return new(GetPresence(signal, _clock.GetTimestamp()), signal.Rssi, signal.LastSeenUtc);
        }
    }

    public ProximityDecision Evaluate(bool actionInProgress = false)
    {
        lock (_gate)
        {
            if (_signals.Count == 0)
                return Transition(ProximityState.Idle);
            if (!_scannerAvailable)
                return Transition(ProximityState.ScannerUnavailable);
            if (_state == ProximityState.Executing)
                return new(_state);

            var now = _clock.GetTimestamp();
            if (_clock.GetElapsedTime(_readySince, now).TotalSeconds < _config.GracePeriodSec)
                return Transition(ProximityState.GracePeriod);

            var recovered = _state == ProximityState.Countdown ? _recoveredAddress : null;
            if (_recoveredAddress is not null)
            {
                _recoveredAddress = null;
                _state = ProximityState.WaitingForSignal;
                ClearDeadlines();
            }

            if (!IsTriggerConditionMet(now, out var anyNear))
            {
                ClearDeadlines();
                return Transition(anyNear ? ProximityState.InRange : ProximityState.WaitingForSignal,
                    recovered: recovered);
            }

            if (_state == ProximityState.OutOfRangeLatched)
                return new(_state);

            _awaySince ??= now;
            if (_clock.GetElapsedTime(_awaySince.Value, now).TotalSeconds < _config.OutOfRangeTimeoutSec)
                return Transition(ProximityState.OutOfRangePending, recovered: recovered);

            // Present a full countdown even if the application was delayed before this poll.
            _countdownSince ??= now;
            var remaining = _config.CountdownSec - _clock.GetElapsedTime(_countdownSince.Value, now).TotalSeconds;
            if (remaining > 0 || actionInProgress)
                return Transition(ProximityState.Countdown, Math.Max(0, (int)Math.Ceiling(remaining)));

            _state = ProximityState.Executing;
            return new(_state, Execute: true);
        }
    }

    public void ActionCompleted()
    {
        lock (_gate)
        {
            if (_state != ProximityState.Executing)
                return;
            _state = _recoveredAddress is null ? ProximityState.OutOfRangeLatched : ProximityState.InRange;
            _recoveredAddress = null;
            ClearDeadlines();
        }
    }

    private bool IsTriggerConditionMet(long now, out bool anyNear)
    {
        var allAway = true;
        var anyAway = false;
        anyNear = false;
        foreach (var signal in _signals.Values)
        {
            var presence = GetPresence(signal, now);
            var away = IsAway(presence);
            allAway &= away;
            anyAway |= away;
            anyNear |= presence == BeaconPresence.InRange;
        }
        return _config.DeviceRule == MultiDeviceRule.Or ? anyAway : allAway;
    }

    private static bool IsAway(BeaconPresence presence) => presence is BeaconPresence.Weak or BeaconPresence.Missing;

    private BeaconPresence GetPresence(Signal signal, long now) =>
        signal.LastSeenUtc is not null
            && _clock.GetElapsedTime(signal.ReceivedAt, now).TotalSeconds >= _config.MissingBeaconGraceSec
                ? BeaconPresence.Missing : signal.Presence;

    private ProximityDecision Transition(ProximityState state, int seconds = 0, ulong? recovered = null)
    {
        _state = state;
        return new(state, seconds, RecoveredAddress: recovered);
    }

    private void Reset()
    {
        foreach (var signal in _signals.Values)
            signal.Clear();
        _readySince = _clock.GetTimestamp();
        _recoveredAddress = null;
        _state = ProximityState.WaitingForSignal;
        ClearDeadlines();
    }

    private void ClearDeadlines()
    {
        _awaySince = null;
        _countdownSince = null;
    }
}
