using System.Text.Json.Serialization;

namespace ReTweak.Core;

/// <summary>
/// One minute of Auto's learned curve for the Info-level log, to fine-tune it from (asked for 2026-11-09): what the curve
/// was, what the fans did, and every reason a tuning window couldn't fill. <c>ReTweak.Cli --curve-report</c> reads these.
/// </summary>
public sealed record CurveMinuteSummary(
    string Activity, double TargetC, double[] Curve, double? InputAvgC, double? InputMaxC, double? FanAvg, int FanChanges, double FanTravel,
    int HeldTicks, int LimitTicks, string? Limit, int WindowSeconds, IReadOnlyDictionary<string, int> Blocked, int Ticks = 60,
    double TopC = 72); // the curve's top point: its 10 points spread from 45 °C to it (older logs: 72)

/// <summary>
/// The Info log's "curve learned" line: a full tuning window that moved the curve. Written by <see cref="FanMinuteLog"/>,
/// read by <c>ReTweak.Cli --curve-report</c>; the field names are the log's (lower case), so older logs still read.
/// </summary>
public sealed record CurveLearned(
    [property: JsonPropertyName("activity")] string Activity, [property: JsonPropertyName("step")] double Step,
    [property: JsonPropertyName("avgC")] double AvgC, [property: JsonPropertyName("targetC")] double TargetC,
    [property: JsonPropertyName("before")] double[]? Before, [property: JsonPropertyName("after")] double[]? After)
{
    public const string Message = "curve learned";
}

/// <summary>The Info log's "curve kept" line: a full tuning window that left the curve as it was (see <see cref="CurveLearned"/>).</summary>
public sealed record CurveKept(
    [property: JsonPropertyName("activity")] string Activity, [property: JsonPropertyName("avgC")] double AvgC,
    [property: JsonPropertyName("targetC")] double TargetC)
{
    public const string Message = "curve kept";
}

public sealed class CurveMinute
{
    private TimeSpan? _start;
    private int _ticks, _fanTicks, _changes, _held, _limitTicks;
    private double _inputSum, _inputMax = double.MinValue, _fanSum, _travel;
    private int _inputTicks; // ticks with a readable input: an unreadable one pulled the average toward 0, and NaN won't serialize (review)
    private int? _lastFan;
    private TimeSpan _lastNow;
    private CurveTick _lastTick;
    private double[] _lastCurve = [];
    private double _lastTopC = 72;
    /// <summary>More than this between ticks (sleep, another mode, the log off) closes the minute.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, int> _limits = [], _blocked = [];

    /// <summary>Adds one Curve-style tick; returns the summary on the tick a minute after the first one of this minute.</summary>
    public CurveMinuteSummary? Add(TimeSpan now, CurveTick tick, int? appliedPercent, IReadOnlyList<double> curve, double topC = 72)
    {
        // A gap or another activity closes the minute so far: one minute's ticks filed under the next activity mixed a
        // game's input and blocks into Desktop's (review, 2026-11-09).
        CurveMinuteSummary? closed = _start is not null && (now - _lastNow > Gap || tick.Activity != _lastTick.Activity
                                                                                     || !string.Equals(tick.Game, _lastTick.Game, StringComparison.OrdinalIgnoreCase)) ? Summarize() : null;
        if (closed is not null) _lastFan = null;
        _start ??= now;
        (_lastNow, _lastTick, _lastCurve, _lastTopC) = (now, tick, curve.ToArray(), topC);
        _ticks++;
        if (double.IsFinite(tick.InputC)) (_inputTicks, _inputSum, _inputMax) = (_inputTicks + 1, _inputSum + tick.InputC, Math.Max(_inputMax, tick.InputC));
        if (appliedPercent is int fan)
        {
            (_fanTicks, _fanSum) = (_fanTicks + 1, _fanSum + fan);
            if (_lastFan is int last && last != fan) (_changes, _travel) = (_changes + 1, _travel + Math.Abs(fan - last));
        }
        _lastFan = appliedPercent ?? _lastFan;
        if (tick.Held) _held++;
        if (tick.Limit is { } l) { _limitTicks++; _limits[l] = _limits.GetValueOrDefault(l) + 1; }
        if (tick.Blocked is { } b) _blocked[b] = _blocked.GetValueOrDefault(b) + 1;
        if (closed is not null) return closed;
        return now - _start < FanMinute.Length ? null : Summarize();
    }

    private CurveMinuteSummary Summarize()
    {
        var summary = new CurveMinuteSummary(CurveName.Of(_lastTick.Activity, _lastTick.Game), _lastTick.TargetC, _lastCurve.Select(p => Math.Round(p, 1)).ToArray(),
            _inputTicks > 0 ? Math.Round(_inputSum / _inputTicks, 1) : null, _inputTicks > 0 ? Math.Round(_inputMax, 1) : null, _fanTicks > 0 ? Math.Round(_fanSum / _fanTicks, 1) : null,
            _changes, _travel, _held, _limitTicks, _limits.Count > 0 ? _limits.MaxBy(x => x.Value).Key : null, _lastTick.WindowSeconds,
            new Dictionary<string, int>(_blocked), _ticks, _lastTopC);
        // The next minute carries the last fan on, so a change right at the boundary still counts once.
        (_start, _ticks, _fanTicks, _changes, _held, _limitTicks, _inputSum, _inputMax, _fanSum, _travel, _inputTicks) =
            (null, 0, 0, 0, 0, 0, 0, double.MinValue, 0, 0, 0);
        _limits.Clear();
        _blocked.Clear();
        return summary;
    }
}
