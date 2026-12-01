namespace BLEProximity.Services;

/// <summary>
/// Collects raw RSSI measurements at known near and far positions and derives
/// conservative thresholds from their central distributions.
/// </summary>
public sealed class RssiCalibration
{
    private const int MinimumSamples = 15;
    private const int MaximumSamples = 120;
    private const double MinimumRobustSeparation = 8;
    private const double MaximumInterquartileRange = 15;

    private readonly List<double> _nearSamples = new(MaximumSamples);
    private readonly List<double> _farSamples = new(MaximumSamples);
    private Phase _phase;
    private string _status = "Start the near measurement with the beacon close by.";

    public string Status => _status;

    public void StartNear()
    {
        _nearSamples.Clear();
        _farSamples.Clear();
        _phase = Phase.Near;
        UpdateRecordingStatus();
    }

    public void StartFar()
    {
        _farSamples.Clear();
        _phase = Phase.Far;
        UpdateRecordingStatus();
    }

    public void AddSample(double rssi)
    {
        if (_phase == Phase.None)
        {
            _status = "Start the near measurement before collecting samples.";
            return;
        }

        if (!double.IsFinite(rssi) || rssi is >= 0 or < -127)
        {
            _status = "That RSSI reading is invalid; keep measuring for a valid negative dBm signal.";
            return;
        }

        var samples = _phase == Phase.Near ? _nearSamples : _farSamples;
        if (samples.Count == MaximumSamples)
            samples.RemoveAt(0);
        samples.Add(rssi);
        UpdateRecordingStatus();
    }

    public bool TryRecommend(out int inRange, out int outOfRange)
    {
        inRange = default;
        outOfRange = default;

        if (_nearSamples.Count < MinimumSamples || _farSamples.Count < MinimumSamples)
        {
            _status = $"More samples are needed: near {_nearSamples.Count}/{MinimumSamples}, far {_farSamples.Count}/{MinimumSamples}.";
            return false;
        }

        var near = SortedCopy(_nearSamples);
        var far = SortedCopy(_farSamples);
        var nearMedian = Percentile(near, 0.5);
        var farMedian = Percentile(far, 0.5);
        var nearLowerQuartile = Percentile(near, 0.25);
        var farUpperQuartile = Percentile(far, 0.75);
        var nearSpread = Percentile(near, 0.75) - nearLowerQuartile;
        var farSpread = farUpperQuartile - Percentile(far, 0.25);

        if (nearSpread > MaximumInterquartileRange || farSpread > MaximumInterquartileRange)
        {
            _status = "Readings are too noisy. Keep the beacon still, reduce interference, and measure both positions again.";
            return false;
        }

        if (nearMedian < -90)
        {
            _status = "The nearby signal is too weak. Move the beacon closer or improve adapter placement, then retry.";
            return false;
        }

        var robustGap = nearLowerQuartile - farUpperQuartile;
        if (nearMedian <= farMedian || robustGap < MinimumRobustSeparation)
        {
            _status = "Near and far readings overlap. Increase the distance between positions and measure again.";
            return false;
        }

        // Keep a middle third as hysteresis. Quartiles make isolated RSSI spikes
        // unable to dictate either threshold.
        var suggestedOut = (int)Math.Round(farUpperQuartile + robustGap / 3, MidpointRounding.AwayFromZero);
        var suggestedIn = (int)Math.Round(nearLowerQuartile - robustGap / 3, MidpointRounding.AwayFromZero);

        inRange = Math.Clamp(suggestedIn, -90, -50);
        outOfRange = Math.Clamp(suggestedOut, -95, -55);

        if (inRange - outOfRange < 5)
        {
            inRange = default;
            outOfRange = default;
            _status = "The measurements do not leave a safe threshold margin. Separate the near and far positions and retry.";
            return false;
        }

        _status = $"Ready: recommended in-range {inRange} dBm and out-of-range {outOfRange} dBm.";
        return true;
    }

    public void Reset()
    {
        _nearSamples.Clear();
        _farSamples.Clear();
        _phase = Phase.None;
        _status = "Start the near measurement with the beacon close by.";
    }

    private void UpdateRecordingStatus()
    {
        var samples = _phase == Phase.Near ? _nearSamples : _farSamples;
        var quality = GetSignalQuality(samples);
        _status = _phase == Phase.Near
            ? $"Near {_nearSamples.Count}/{MinimumSamples} ({quality}). Keep the beacon close and still, then start far."
            : $"Near {_nearSamples.Count}/{MinimumSamples}, far {_farSamples.Count}/{MinimumSamples} ({quality}). Keep the beacon at the far position.";
    }

    private static string GetSignalQuality(List<double> samples)
    {
        if (samples.Count < 2)
            return "signal quality pending";

        var mean = samples.Average();
        var variance = 0.0;
        foreach (var sample in samples)
            variance += (sample - mean) * (sample - mean);

        var deviation = Math.Sqrt(variance / samples.Count);
        return deviation switch
        {
            <= 3 => "stable signal",
            <= 7 => "variable signal",
            _ => "noisy signal"
        };
    }

    private static double[] SortedCopy(List<double> samples)
    {
        var result = samples.ToArray();
        Array.Sort(result);
        return result;
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        var position = (sorted.Length - 1) * percentile;
        var lower = (int)position;
        var fraction = position - lower;
        return lower == sorted.Length - 1
            ? sorted[lower]
            : sorted[lower] + (sorted[lower + 1] - sorted[lower]) * fraction;
    }

    private enum Phase
    {
        None,
        Near,
        Far
    }
}
