namespace ReTweak.Core;

/// <summary>
/// One minute of Auto's learned curve for the Info-level log, to fine-tune it from (asked for 2026-11-09): what the curve
/// was, what the fans did, and every reason a tuning window couldn't fill. <c>ReTweak.Cli --curve-report</c> reads these.
/// </summary>
public sealed record CurveMinuteSummary(
    string Activity, double TargetC, double[] Curve, double InputAvgC, double InputMaxC, double? FanAvg, int FanChanges, double FanTravel,
    int HeldTicks, int LimitTicks, string? Limit, int WindowSeconds, IReadOnlyDictionary<string, int> Blocked);

public sealed class CurveMinute
{
    private TimeSpan? _start;
    private int _ticks, _fanTicks, _changes, _held, _limitTicks;
    private double _inputSum, _inputMax = double.MinValue, _fanSum, _travel;
    private int? _lastFan;
    private readonly Dictionary<string, int> _limits = [], _blocked = [];

    /// <summary>Adds one Curve-style tick; returns the summary on the tick a minute after the first one of this minute.</summary>
    public CurveMinuteSummary? Add(TimeSpan now, CurveTick tick, int? appliedPercent, IReadOnlyList<double> curve)
    {
        _start ??= now;
        _ticks++;
        _inputSum += tick.InputC;
        _inputMax = Math.Max(_inputMax, tick.InputC);
        if (appliedPercent is int fan)
        {
            (_fanTicks, _fanSum) = (_fanTicks + 1, _fanSum + fan);
            if (_lastFan is int last && last != fan) (_changes, _travel) = (_changes + 1, _travel + Math.Abs(fan - last));
        }
        _lastFan = appliedPercent ?? _lastFan;
        if (tick.Held) _held++;
        if (tick.Limit is { } l) { _limitTicks++; _limits[l] = _limits.GetValueOrDefault(l) + 1; }
        if (tick.Blocked is { } b) _blocked[b] = _blocked.GetValueOrDefault(b) + 1;
        if (now - _start < FanMinute.Length) return null;

        var summary = new CurveMinuteSummary(tick.Activity.ToString(), tick.TargetC, curve.Select(p => Math.Round(p, 1)).ToArray(),
            Math.Round(_inputSum / _ticks, 1), Math.Round(_inputMax, 1), _fanTicks > 0 ? Math.Round(_fanSum / _fanTicks, 1) : null,
            _changes, _travel, _held, _limitTicks, _limits.Count > 0 ? _limits.MaxBy(x => x.Value).Key : null, tick.WindowSeconds,
            new Dictionary<string, int>(_blocked));
        // The next minute carries the last fan on, so a change right at the boundary still counts once.
        (_start, _ticks, _fanTicks, _changes, _held, _limitTicks, _inputSum, _inputMax, _fanSum, _travel) =
            (null, 0, 0, 0, 0, 0, 0, double.MinValue, 0, 0);
        _limits.Clear();
        _blocked.Clear();
        return summary;
    }
}
