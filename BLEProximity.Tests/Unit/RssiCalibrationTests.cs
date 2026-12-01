using BLEProximity.Services;

namespace BLEProximity.Tests.Unit;

public class RssiCalibrationTests
{
    [Fact]
    public void TryRecommend_WellSeparatedMeasurements_ReturnsValidThresholds()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Range(0, 20).Select(i => -52.0 + i % 3));
        Record(calibration, near: false, Enumerable.Range(0, 20).Select(i => -82.0 + i % 3));

        var result = calibration.TryRecommend(out var inRange, out var outOfRange);

        Assert.True(result, calibration.Status);
        Assert.InRange(inRange, -90, -50);
        Assert.InRange(outOfRange, -95, -55);
        Assert.True(inRange - outOfRange >= 5);
        Assert.Contains("recommended", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRecommend_InsufficientMeasurements_GivesActionableCounts()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Repeat(-55.0, 6));
        Record(calibration, near: false, Enumerable.Repeat(-80.0, 7));

        Assert.False(calibration.TryRecommend(out _, out _));
        Assert.Contains("near 6/15", calibration.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("far 7/15", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRecommend_NoisyMeasurements_RejectsRecommendation()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Range(0, 20).Select(i => i % 2 == 0 ? -42.0 : -84.0));
        Record(calibration, near: false, Enumerable.Repeat(-90.0, 20));

        Assert.False(calibration.TryRecommend(out _, out _));
        Assert.Contains("noisy", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRecommend_OverlappingMeasurements_RequestsMoreSeparation()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Range(0, 20).Select(i => -68.0 + i % 4));
        Record(calibration, near: false, Enumerable.Range(0, 20).Select(i => -71.0 + i % 4));

        Assert.False(calibration.TryRecommend(out _, out _));
        Assert.Contains("overlap", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRecommend_WeakNearbySignal_ExplainsAdapterPlacement()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Repeat(-96.0, 20));
        Record(calibration, near: false, Enumerable.Repeat(-112.0, 20));

        Assert.False(calibration.TryRecommend(out _, out _));
        Assert.Contains("too weak", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRecommend_ExtremeSeparatedInputs_StillReturnsConfigurationBounds()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Repeat(-5.0, 20));
        Record(calibration, near: false, Enumerable.Repeat(-123.0, 20));

        Assert.True(calibration.TryRecommend(out var inRange, out var outOfRange), calibration.Status);
        Assert.InRange(inRange, -90, -50);
        Assert.InRange(outOfRange, -95, -55);
        Assert.True(inRange - outOfRange >= 5);
    }

    [Fact]
    public void StartNear_RestartsBothMeasurementPhases()
    {
        var calibration = new RssiCalibration();
        Record(calibration, near: true, Enumerable.Repeat(-50.0, 20));
        Record(calibration, near: false, Enumerable.Repeat(-85.0, 20));

        calibration.StartNear();
        calibration.StartFar();
        foreach (var sample in Enumerable.Repeat(-85.0, 20))
            calibration.AddSample(sample);

        Assert.False(calibration.TryRecommend(out _, out _));
        Assert.Contains("near 0/15", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BoundedRecording_DiscardsOldReadings()
    {
        var calibration = new RssiCalibration();
        calibration.StartNear();
        foreach (var sample in Enumerable.Repeat(-100.0, 120).Concat(Enumerable.Repeat(-50.0, 120)))
            calibration.AddSample(sample);
        calibration.StartFar();
        foreach (var sample in Enumerable.Repeat(-85.0, 120))
            calibration.AddSample(sample);

        Assert.True(calibration.TryRecommend(out _, out _), calibration.Status);
    }

    [Fact]
    public void Reset_RequiresNearMeasurementAgain()
    {
        var calibration = new RssiCalibration();
        calibration.StartNear();
        calibration.AddSample(-50);

        calibration.Reset();
        calibration.AddSample(-50);

        Assert.Contains("start the near", calibration.Status, StringComparison.OrdinalIgnoreCase);
    }

    private static void Record(RssiCalibration calibration, bool near, IEnumerable<double> samples)
    {
        if (near)
            calibration.StartNear();
        else
            calibration.StartFar();

        foreach (var sample in samples)
            calibration.AddSample(sample);
    }
}
