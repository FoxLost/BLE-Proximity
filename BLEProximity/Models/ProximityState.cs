namespace BLEProximity.Models;

public enum ProximityState
{
    Idle,
    ScannerUnavailable,
    WaitingForSignal,
    GracePeriod,
    InRange,
    OutOfRangePending,
    Countdown,
    Executing,
    OutOfRangeLatched
}
