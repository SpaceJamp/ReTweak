namespace ReTweak.Core;

/// <summary>
/// One minute of fan control, summed up for the Info-level log (see <see cref="FanMinute"/>). FanChanges and FanTravel
/// (the % moved, all changes added up) show hunting: 84 changes against 18 in Hellraiser at the same temperature
/// (2026-10-27), which average and maximum alone don't.
/// </summary>
public sealed record FanMinuteSummary(
    string Activity, double? TargetC, int Ticks,
    double? FanAvg, int? FanMax, int? FanMin, int FanChanges, int FanTravel, int DriverTicks, int FailsafeTicks,
    double? CoreAvgC, double? CoreMaxC, double? HotspotAvgC, double? HotspotMaxC, double? AverageAvgC, double? AverageMaxC,
    double? PowerAvgW, double? PowerMaxW);

/// <summary>
/// Collects the once-a-second fan ticks and hands back a summary once a minute, so a tuning can be checked from the
/// Info log. The Debug log has every tick, but at about 4 MB an hour. Maxima, not samples, so a short surge to 100 %
/// still shows. "Average" is (core + hotspot) / 2, what Auto steers on by default.
/// </summary>
public sealed class FanMinute
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(1);

    private TimeSpan? _start;
    private readonly Dictionary<ActivityKind, int> _activities = [];
    private readonly List<int> _fans = [];
    private readonly List<double> _core = [], _hotspot = [], _average = [], _power = [];
    private int _ticks, _driver, _failsafe;
    private double? _target;

    /// <summary>Adds one tick; returns the summary when a minute has passed since the first tick of this one.</summary>
    public FanMinuteSummary? Add(TimeSpan now, GpuSnapshot s, FanStatus st, bool failsafe, double? targetC)
    {
        _start ??= now;
        _ticks++;
        _activities[st.Activity] = _activities.GetValueOrDefault(st.Activity) + 1;
        if (st.Percent is int p) _fans.Add(p); else _driver++; // null: the driver has the fans (Driver mode, 0 RPM)
        if (failsafe) _failsafe++;
        if (s.CoreTempC is double c) _core.Add(c);
        if (s.HotspotC is double h) _hotspot.Add(h);
        if (s.CoreTempC is double c2 && s.HotspotC is double h2) _average.Add((c2 + h2) / 2);
        if (s.PowerWatts is double w) _power.Add(w);
        _target = targetC ?? _target;
        if (now - _start < Length) return null;

        static double? Avg(List<double> v) => v.Count > 0 ? Math.Round(v.Average(), 1) : null;
        static double? Max(List<double> v) => v.Count > 0 ? Math.Round(v.Max(), 1) : null;
        var steps = _fans.Zip(_fans.Skip(1), (a, b) => Math.Abs(b - a)).Where(d => d > 0).ToList(); // between written speeds
        var summary = new FanMinuteSummary(
            _activities.MaxBy(a => a.Value).Key.ToString(), _target, _ticks,
            _fans.Count > 0 ? Math.Round(_fans.Average(), 1) : null, _fans.Count > 0 ? _fans.Max() : null, _fans.Count > 0 ? _fans.Min() : null,
            steps.Count, steps.Sum(), _driver, _failsafe,
            Avg(_core), Max(_core), Avg(_hotspot), Max(_hotspot), Avg(_average), Max(_average), Avg(_power), Max(_power));
        _start = null;
        _activities.Clear(); _fans.Clear(); _core.Clear(); _hotspot.Clear(); _average.Clear(); _power.Clear();
        _ticks = _driver = _failsafe = 0;
        _target = null;
        return summary;
    }
}
