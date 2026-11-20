namespace ReTweak.Core;

/// <summary>
/// A line's temperature on the fan chart: drawn where it is, equal to another in the same whole degree. The ceiling follows
/// the live core-hotspot spread, which jitters tick to tick, and the chart is rebuilt only when its state changes.
/// </summary>
public readonly record struct ChartLineC(double Value)
{
    public bool Equals(ChartLineC other) => Math.Round(Value) == Math.Round(other.Value);
    public override int GetHashCode() => Math.Round(Value).GetHashCode();
}

/// <summary>
/// What the dashboard's fan chart draws, built from one <see cref="FanStatus"/> and the settings in force. It holds the
/// controller's own lines while this copy drives the fans (none means none: 0 RPM can't engage now, no steering this tick),
/// the settings' while another copy does. The chart only draws it, and is rebuilt only when it changes (record equality):
/// the once-a-second update just moves the "now" dot (<see cref="FanChartDot"/>).
/// </summary>
/// <param name="Options">The settings in force: Curve and Fixed mode's preview and dragging.</param>
/// <param name="AxisTitle">The x axis's title: the scale the controller's input is on.</param>
/// <param name="FailsafeC">Curve and Fixed: the failsafe of the input on the axis (a red line; the preview runs 100 % from it).</param>
/// <param name="ZeroRpmEdgeC">Where the 0 RPM zone ends: its stop temperature, or its back-on one while stopped; null for none.</param>
/// <param name="CeilingC">Auto: the hotspot ceiling on the axis.</param>
/// <param name="TargetC">Auto: the target on the axis.</param>
/// <param name="DeadbandC">Auto in Target style: the dead band either side of the target.</param>
/// <param name="LearnedCurve">Auto in Curve style: the activity's learned curve, with its own temperatures.</param>
public sealed record FanChartState(FanOptions Options, string AxisTitle, double? FailsafeC, double? ZeroRpmEdgeC, string ZeroRpmLabel,
                                   ChartLineC? CeilingC, ChartLineC? TargetC, double DeadbandC, CurvePoints? LearnedCurve, string Caption)
{
    /// <summary>
    /// The chart's state and dot from one status. <paramref name="inControl"/>: this copy drives the fans, so the controller's
    /// zone and lines are the truth; <paramref name="coreTempC"/> and <paramref name="fanPercent"/> (the measured average) place
    /// the dot where the status has no reading or speed of its own.
    /// </summary>
    public static (FanChartState Chart, FanChartDot Now) From(FanStatus st, FanOptions o, bool inControl, double? coreTempC, double? fanPercent)
    {
        // The axis the controller read this tick; without one (a refused write, no reading, another copy) the settings'.
        var axis = st.Axis ?? (o.Mode switch
        {
            FanMode.Driver => FanInput.Core,
            FanMode.Smart => o.SmartInput == SmartInput.Average ? FanInput.Average : FanInput.Hotspot,
            _ => FanOptions.InputOf(o.Source),
        });
        string axisName = axis switch
        {
            FanInput.Average => "Average (core, hotspot)", FanInput.Core => "GPU core", FanInput.Hottest => "Hottest sensor",
            FanInput.Memory => "Memory", _ => "Hotspot",
        };
        // The x axis is the curve's input; a failsafe line only where one sensor's failsafe sits on it (not the hottest of three).
        double? failsafeC = o.Mode is FanMode.Curve or FanMode.Fixed
            ? axis switch { FanInput.Core => o.FailsafeTempC, FanInput.Hotspot => o.FailsafeHotspotC, FanInput.Memory => o.FailsafeMemoryC, _ => null }
            : null;

        double? zeroBelow = o.Mode == FanMode.Curve && o.ZeroRpm ? o.ZeroRpmBelowC
                          : o.Mode == FanMode.Smart && o.SmartIdleStop ? o.SmartIdleStopBelowC : null;
        // The controller's own zone when it drives the fans (its scale: 8 °C lower on the core without a hotspot), else the setting.
        // While this copy drives the fans, only the controller's zone: none (a game, a failsafe) means 0 RPM can't engage now.
        var (zone, stopped) = inControl ? (st.ZeroRpmZone, st.ZeroRpmStopped) : (null, false);
        if (inControl && zeroBelow is not null) zeroBelow = zone?.StopC;
        double? zeroEdge = null;
        string zeroLabel = "";
        if (zeroBelow is double zb)
        {
            // Below this the driver has the fans and may stop them (Auto: at light load only). Once stopped they stay
            // stopped up to the back-on temperature: the zone ended at the stop one, and a stopped dot at 44 °C sat outside
            // it as if the fans should run (2026-11-09).
            double backOn = zone?.BackOnC ?? zb;
            zeroEdge = stopped ? backOn : zb;
            zeroLabel = stopped ? $"0 RPM · back on at {backOn:F0} °C" : "0 RPM";
        }

        ChartLineC? ceiling = null, target = null;
        double deadband = 0;
        CurvePoints? learned = null;
        string caption = "";
        if (o.Mode == FanMode.Smart)
        {
            // No curve: Auto finds the speed itself. Show the target for the current activity, its dead band
            // and the ceiling.
            var activity = st.CurveActivity; // a light lobby runs on Desktop's curve and target: say so
            // From the controller, not worked out again here: a light listed game runs on the Desktop profile.
            var profile = st.Profile ?? o.UnknownProfile;
            deadband = FanOptions.SmartTuning.For(profile.Priority).DeadbandC;
            double targetC = profile.TargetHotspotC;
            // The lines where they act on this axis (the controller's own), the captions in the settings' terms (review, 2026-11-10).
            // While driving the fans only the controller's (none: no line, the setting's scale may not be this axis);
            // another copy's chart shows the settings.
            if ((inControl ? st.ChartTargetC : targetC) is double lineAt) target = new(lineAt);
            if (o.CeilingC > 0 && (inControl ? st.ChartCeilingC : o.CeilingC) is double ceilAt) ceiling = new(ceilAt);
            // Auto's learned curve for the activity now (Curve style). Another copy's curve isn't in effect.
            learned = o.SmartStyle == SmartStyle.Curve && inControl && st.Curve is { Percents.Count: > 0 } curve ? curve : null;
            string input = o.SmartInput == SmartInput.Average ? "core/hotspot average" : "hotspot";
            string prefix = st.CurveGame is { } game ? $"{game}: " : activity == ActivityKind.Unknown ? "" : $"{activity}: ";
            caption = learned is not null
                ? prefix + $"Auto's learned curve, aiming the {input} at {targetC:F0} °C " +
                  "(dashed line). It lowers itself while the card stays cooler and rises while it runs warmer" +
                  (o.CeilingC > 0 ? $"; the hotspot is kept under {o.CeilingC:F0} °C (red line)." : ".")
                : prefix + $"Auto holds the {input} at {targetC:F0} °C ({profile.Priority}, blue line)" +
                  (o.CeilingC > 0 ? $" and keeps the hotspot under {o.CeilingC:F0} °C (red line)." : ".") +
                  " Every sensor votes; the one closest to its limit sets the speed.";
        }
        else if (o.Mode == FanMode.Driver)
            caption = o.AutoAssist
                ? $"Driver's curve. Safety net steps in at hotspot {o.AssistHotspotC:F0} °C, memory {o.AssistMemoryC:F0} °C, or hotspot {o.AssistGapC:F0} °C above core."
                : "Driver's curve. ReTweak doesn't touch the fans.";
        var chart = new FanChartState(o, $"{axisName} temperature (°C)", failsafeC, zeroEdge, zeroLabel, ceiling, target, deadband, learned, caption);

        // Auto's chart is on its input: a status without one (a refused write) put the raw core there (review, 2026-11-10).
        double? nowC = st.SourceTempC ?? (st.Mode == FanMode.Smart ? null : coreTempC);
        double pct = st.Percent ?? fanPercent ?? 0;
        // Curve style: the dot on the curve (it stuck off it by up to 8.5 % while the hold and ramps caught up, 2026-11-09),
        // the ring at the real speed, shown only when the two differ.
        // Only while the curve drives the fans: at 0 RPM or with the driver in charge, the dot shows the real speed alone.
        bool onCurve = learned is not null && st.Percent is not null && !stopped
                       && !st.FailsafeActive; // a failsafe runs them at 100 %, not on the curve
        double dotPct = onCurve && nowC is double c ? learned!.PercentAt(c) : pct;
        return (chart, new FanChartDot(nowC, pct, dotPct, o.Mode != FanMode.Driver || st.Percent is not null));
    }

    /// <summary>Curve and Fixed mode's preview of <paramref name="preview"/>'s curve (the saved one, or one being dragged) at <paramref name="tempC"/>.</summary>
    public static double PreviewPercent(FanOptions preview, double? failsafeC, double tempC) =>
        failsafeC is double f && tempC >= f ? 100 : preview.Mode == FanMode.Fixed ? preview.FixedPercent : preview.CurvePercent(tempC);
}

/// <summary>The chart's "now" dot: where the fans' input is (<paramref name="TempC"/>, null: hidden), the real speed (the ring in
/// Curve style), where on the curve the dot sits, and whether ReTweak drives them (else muted: the driver has them).</summary>
public readonly record struct FanChartDot(double? TempC, double Percent, double DotPercent, bool Active);
