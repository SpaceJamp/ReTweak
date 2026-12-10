namespace ReTweak.Core;

/// <summary>
/// The Info log's lines about one card's fans: each curve decision, and once a minute the fan summary, the curve minute and
/// the learned model against what happened (also kept in <see cref="ModelAccuracy"/> for the dashboard). The per-tick
/// Debug log has it all but rotates away; this is enough to check a tuning.
/// </summary>
public sealed class FanMinuteLog
{
    private readonly FanController _fan;
    private readonly FanMinute _minute = new();
    private readonly CurveMinute _curveMinute = new();
    private readonly List<double> _steering = []; // Auto's input each tick of this minute, as it read it
    public ModelAccuracy ModelAccuracy { get; }

    public FanMinuteLog(FanController fan, ModelAccuracy accuracy)
    {
        _fan = fan;
        ModelAccuracy = accuracy;
        // Every full tuning window, learned or kept, for fine-tuning from the Info log (asked for 2026-11-09).
        fan.CurveDecided += d =>
        {
            if (d.Step is double step)
                Diag.Info(DiagCategory.Fan, CurveLearned.Message, new CurveLearned(CurveName.Of(d.Activity, d.Game), step, Math.Round(d.AvgC, 2), d.TargetC,
                                                                                 d.Before.Select(p => Math.Round(p, 2)).ToArray(),
                                                                                 d.After.Select(p => Math.Round(p, 2)).ToArray()));
            else Diag.Info(DiagCategory.Fan, CurveKept.Message, new CurveKept(CurveName.Of(d.Activity, d.Game), Math.Round(d.AvgC, 2), d.TargetC));
        };
    }

    /// <summary>One fan tick (<paramref name="now"/> monotonic); logs when a minute is full, Info and up. The minute's summary
    /// at any log level (the fan wear trend's), else null.</summary>
    public FanMinuteSummary? Add(TimeSpan now, GpuSnapshot s, FanStatus st)
    {
        var o = _fan.Options;
        double? target = o.Mode != FanMode.Smart ? null : _fan.SmartTargetC; // the one actually used, on its input's scale (light-game rule included)
        // Info and up: one summary line a minute, enough to check a tuning without the per-tick Debug log.
        if (!Diag.IsOn(DiagLevel.Info)) return _minute.Add(now, s, st, _fan.FailsafeActive, target);
        // The status's curve: the points and temperatures the tick used, not rebuilt from the settings (review, 2026-11-17).
        if (_fan.CurveTick is { } ct && st.Curve is { } curve && _curveMinute.Add(now, ct, st.Percent, curve.Percents, curve.TempsC[^1]) is { } curveSummary)
            Diag.Info(DiagCategory.Fan, "curve minute", curveSummary);
        if (_fan.SmartInputC is double input) _steering.Add(input);
        if (_minute.Add(now, s, st, _fan.FailsafeActive, target) is not { } summary) return null;
        // Auto's own input, as it picked it each tick (the average needs both readings, else the hotspot, else the core).
        double? steeringC = _steering.Count > 0 ? Math.Round(_steering.Average(), 1) : null;
        double? steeringMaxC = _steering.Count > 0 ? Math.Round(_steering.Max(), 1) : null;
        _steering.Clear();
        Diag.Info(DiagCategory.Fan, "minute", summary);
        // The learned model against what happened, so it can be judged from the Info log (the Debug ticks rotate away).
        if (o.Mode == FanMode.Smart && _fan.Thermal.Samples > 0 && summary.PowerAvgW is double w
            && (s.PowerDefaultLimitWatts ?? s.PowerLimitWatts) is double limitW && limitW > 0)
        {
            double load = w / limitW;
            // The fan over the whole minute, 0 RPM seconds (driver ticks) counted as 0 %: FanAvg covers only the seconds
            // ReTweak wrote, and a minute mostly at 0 RPM read 61 % against a temperature set by stopped fans (log, 2026-10-29).
            double? fanMinute = summary.Ticks == 0 ? null
                : summary.FanAvg is double fa ? Math.Round(fa * (summary.Ticks - summary.DriverTicks) / summary.Ticks, 1)
                : summary.DriverTicks == summary.Ticks ? 0 : null;
            double? steadyC = fanMinute is double fm && _fan.Thermal.SteadyC(load, fm) is double ss ? Math.Round(ss, 1) : null;
            ModelAccuracy.Add(steadyC, steeringC, steeringMaxC);
            Diag.Info(DiagCategory.Fan, "model minute", new
            {
                on = o.SmartLearnedModel, trusted = _fan.Thermal.Trusted, samples = _fan.Thermal.Samples, roomC = Math.Round(_fan.Thermal.RoomC, 1),
                targetC = _fan.SmartTargetC, steeringAvgC = steeringC, fanAvg = fanMinute, stoppedSeconds = summary.DriverTicks,
                fanForTarget = _fan.SmartTargetC is double t && _fan.Thermal.FanFor(load, t) is double f ? Math.Round(f, 1) : (double?)null,
                steadyAtFanAvgC = steadyC,
                offByC = ModelAccuracy.MeanAbsC is double e ? Math.Round(e, 1) : (double?)null, steadyMinutes = ModelAccuracy.Count,
            });
        }
        if (summary.PcieReplaysAdded > 0)
            Diag.Warn(DiagCategory.Driver, "PCIe link errors", new { added = summary.PcieReplaysAdded, total = summary.PcieReplays,
                hint = "retried PCIe transfers: check the card's seating, the slot and any riser" });
        return summary;
    }
}
