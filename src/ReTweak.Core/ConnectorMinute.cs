namespace ReTweak.Core;

/// <summary>
/// One minute of the 12V-2x6 connector, summed up for the Info-level log: the worst of each thing the alerts watch. Kept
/// for weeks, a cable or contact getting worse shows as these creeping up long before an alert; the 10-a-second frames
/// in the Detailed log rotate away within days. Imbalance and spread only count under load (MinLoadAmpsForBalance), as for the alerts.
/// </summary>
public sealed record ConnectorMinuteSummary(
    int Frames, double MaxPinAmps, int MaxAmpsPin, double MinPinVolts, int MinVoltsPin,
    double? MaxImbalance, double? MaxSpreadMv, double AvgWatts, double MaxWatts);

public sealed class ConnectorMinute
{
    private TimeSpan? _start;
    private int _frames, _maxAmpsPin, _minVoltsPin;
    private double _maxAmps, _minVolts = double.MaxValue, _wattSum, _maxWatts;
    private double? _maxImbalance, _maxSpread;

    /// <summary>Adds one frame (raw readings); returns the summary when a minute has passed since the first frame of this one.</summary>
    public ConnectorMinuteSummary? Add(ConnectorFrame f, double minLoadAmps)
    {
        var valid = f.Raw.Pins.Where(p => p.Valid).ToList();
        if (valid.Count == 0) return null;
        _start ??= f.Uptime;
        _frames++;
        var hot = valid.MaxBy(p => p.Amps)!;
        if (hot.Amps > _maxAmps || _maxAmpsPin == 0) (_maxAmps, _maxAmpsPin) = (hot.Amps, hot.Pin); // all 0 A: still a real pin
        var low = valid.MinBy(p => p.Volts)!;
        if (low.Volts < _minVolts) (_minVolts, _minVoltsPin) = (low.Volts, low.Pin);
        if (f.Raw.TotalAmps >= minLoadAmps && valid.Count >= 2)
        {
            _maxImbalance = Math.Max(_maxImbalance ?? 0, f.Raw.Imbalance);
            _maxSpread = Math.Max(_maxSpread ?? 0, valid.Max(p => p.Volts) - low.Volts);
        }
        _wattSum += f.Raw.TotalWatts;
        _maxWatts = Math.Max(_maxWatts, f.Raw.TotalWatts);
        if (f.Uptime - _start < FanMinute.Length) return null;

        var summary = new ConnectorMinuteSummary(_frames, Math.Round(_maxAmps, 2), _maxAmpsPin, Math.Round(_minVolts, 3), _minVoltsPin,
            _maxImbalance is double i ? Math.Round(i, 3) : null, _maxSpread is double s ? Math.Round(s * 1000) : null,
            Math.Round(_wattSum / _frames, 1), Math.Round(_maxWatts, 1));
        (_start, _frames, _maxAmps, _maxAmpsPin, _minVolts, _wattSum, _maxWatts, _maxImbalance, _maxSpread) = (null, 0, 0, 0, double.MaxValue, 0, 0, null, null);
        return summary;
    }
}
