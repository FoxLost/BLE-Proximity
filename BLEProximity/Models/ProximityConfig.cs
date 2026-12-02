namespace BLEProximity.Models;

public sealed record ProximityConfig(
    int InRangeThreshold = -70,
    int OutOfRangeThreshold = -75,
    int OutOfRangeTimeoutSec = 10,
    int GracePeriodSec = 5,
    int MissingBeaconGraceSec = 3,
    int CountdownSec = 3,
    MultiDeviceRule DeviceRule = MultiDeviceRule.And);
