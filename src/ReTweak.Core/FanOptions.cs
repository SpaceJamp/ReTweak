namespace ReTweak.Core;

/// <summary>
/// Stored as numbers in settings.json, so values never change: Driver (0, the card's own curve; formerly "Auto"),
/// Fixed, Curve, and Smart (3), the closed-loop controller the dashboard calls "Auto".
/// </summary>
public enum FanMode { Driver = 0, Fixed = 1, Curve = 2, Smart = 3 }

/// <summary>How the Smart (Auto) controller trades temperature accuracy against fan noise.</summary>
public enum SmartPriority { Quiet, Balanced, Tight }

/// <summary>What Auto holds at its target.</summary>
/// <summary>How Auto turns its input into a fan speed.</summary>
public enum SmartStyle
{
    /// <summary>A fan curve per activity that learns from steady stretches (docs/superpowers/specs/2026-11-09-learned-fan-curve-design.md).</summary>
    Curve,
    /// <summary>Holds a temperature: learned load estimate plus a PI controller (Auto until 2026-11).</summary>
    Target,
}

public enum SmartInput
{
    /// <summary>The hotspot (the core without PawnIO): the hottest point, and the fastest to react.</summary>
    Hotspot,
    /// <summary>
    /// The average of core and hotspot: steadier, because the hotspot jumps with every load change while the core
    /// moves less. Memory isn't in it (it lags minutes behind); its own limit still votes, as do the failsafes and
    /// the ceiling, each on its own sensor.
    /// </summary>
    Average,
}

/// <summary>Which temperature the curve follows.</summary>
public enum FanSource { Core, Hotspot, Memory, Hottest }

/// <summary>One point of a fan curve: at <paramref name="TempC"/> run the fans at <paramref name="Percent"/>.</summary>
public sealed record FanPoint(double TempC, int Percent);

/// <summary>The temperatures fan control works from; any may be missing.</summary>
/// <param name="HotspotC">Hotspot averaged over the last second: what the curve follows.</param>
/// <param name="HotspotMaxC">Highest hotspot reading in the last second: what failsafes and the safety net use.</param>
/// <param name="PowerFraction">Board power / power limit (0-1): lets Smart mode react to load before temperature does.</param>
/// <param name="MemoryChipMaxC">Hottest memory chip, read through PawnIO (null without it).</param>
/// <param name="VrmMaxC">Hottest VRM board sensor (ASUS cards).</param>
/// <param name="Activity">Load and foreground-app readings for activity detection (null: don't adapt).</param>
/// <param name="FansStopped">Every fan reads 0 RPM and 0 %: at Auto's 0 RPM the fan speed is known (0 %) though the driver has them.</param>
public readonly record struct FanTemps(double? CoreC, double? HotspotC = null, double? MemoryC = null, double? HotspotMaxC = null,
                                       double? PowerFraction = null, double? MemoryChipMaxC = null, double? VrmMaxC = null,
                                       ActivitySample? Activity = null, bool FansStopped = false)
{
    /// <summary>The hotspot to make safety decisions on: the peak when known, else the average.</summary>
    public double? HotspotPeakC => HotspotMaxC ?? HotspotC;

    /// <summary>Everything fan control reads from one snapshot (the app and the CLI both use this).</summary>
    public static FanTemps From(GpuSnapshot s, Interop.ForegroundApp fg) =>
        new(s.CoreTempC, s.HotspotC, s.MemoryTempC, s.HotspotMaxC, s.LoadFraction, s.MemoryChipMaxC, s.VrmMaxC,
            new ActivitySample(s.GpuUtilization, s.MemoryUtilization, s.DecoderUtilization, s.EncoderUtilization,
                               s.LoadFraction, fg.Fullscreen, fg.ProcessName, fg.ProcessPath),
            // Both readings must agree: a fan whose tach wire is loose reads 0 RPM while it spins (audit, 2026-10-29).
            FansStopped: Stopped(s));

    /// <summary>Every fan reads 0 RPM and 0 %: stopped (0 RPM). The driver's target still says its minimum (30 %) then.</summary>
    public static bool Stopped(GpuSnapshot s) =>
        s.FanRpms is { Count: > 0 } rpm && rpm.All(r => r == 0) && s.FanPercents.Count > 0 && s.FanPercents.All(p => p == 0);
}

public sealed record FanOptions
{
    /// <summary>Fields this build doesn't know, kept and written back unchanged (see <see cref="AppSettings.Unknown"/>).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Unknown { get; init; }

    /// <summary>Smart (shown as "Auto") is ReTweak's own controller; Driver leaves the fans to the card's curve.</summary>
    public FanMode Mode { get; init; } = FanMode.Smart;
    public int FixedPercent { get; init; } = 60;
    /// <summary>Linear between points; flat below the first and above the last.</summary>
    public IReadOnlyList<FanPoint> Curve { get; init; } = Presets["Balanced"];
    public FanSource Source { get; init; } = FanSource.Core;
    /// <summary>The curve only steps down once the source is this much cooler, so fans don't hunt.</summary>
    public double HysteresisC { get; init; } = 3;

    /// <summary>Full speed at or above any of these, in every mode that writes to the fans.</summary>
    public double FailsafeTempC { get; init; } = 88;
    public double FailsafeHotspotC { get; init; } = 105;
    public double FailsafeMemoryC { get; init; } = 100;

    /// <summary>Curve mode: below this temperature the driver gets the fans, so they can stop (0 RPM).</summary>
    public bool ZeroRpm { get; init; }
    public double ZeroRpmBelowC { get; init; } = 50;

    /// <summary>Fastest speed change in %/s; 0 = instant. The failsafe always jumps straight to 100%.</summary>
    public double RampUpPerSecond { get; init; } = 10;
    public double RampDownPerSecond { get; init; } = 3;
    /// <summary>Time constant for averaging the source temperature; 0 = off. Failsafes use raw readings.</summary>
    public double SmoothingSeconds { get; init; } = 2;

    /// <summary>
    /// Auto mode safety net: the driver keeps the fans (its curve sees only the core) until the hotspot or
    /// memory gets too hot, or the hotspot runs far ahead of the core, a sign of poor cooler contact.
    /// ReTweak then speeds the fans up and hands back once things stay cool for <see cref="AssistHoldSeconds"/>.
    /// Placeholder thresholds until load-tested.
    /// </summary>
    public bool AutoAssist { get; init; } = true;
    public double AssistHotspotC { get; init; } = 95;
    public double AssistMemoryC { get; init; } = 94;
    // 30, not 25: a healthy RTX 5080 reached a 25.9 °C gap for a second at 300+ W (logs, 2026-10-21).
    public double AssistGapC { get; init; } = 30;
    public double AssistReleaseMarginC { get; init; } = 5;
    public double AssistHoldSeconds { get; init; } = 30;
    /// <summary>Added to the driver's speed when the safety net steps in.</summary>
    public int AssistBoostPercent { get; init; } = 20;

    /// <summary>
    /// Smart mode: hold the hotspot (or, without one, the core) at a target. The fan speed is a
    /// load estimate from board power plus a proportional-integral correction on the temperature
    /// error; see <see cref="SmartTuning"/>. Failsafes, ramping and the driver's minimum still apply.
    /// </summary>
    public double SmartTargetHotspotC { get; init; } = 70;
    /// <summary>Used when there's no hotspot (no PawnIO): the core runs a few degrees below the hotspot.</summary>
    public double SmartTargetCoreC { get; init; } = 62;
    /// <summary>
    /// Auto pushes hard to keep the hotspot's 1 s average (the value the dashboard shows) under this (core: 8 °C
    /// lower without a hotspot),
    /// whatever the activity. 0 turns it off. At full load this can need fans near 100%.
    /// </summary>
    public double CeilingC { get; init; } = 80;
    public SmartPriority SmartPriority { get; init; } = SmartPriority.Balanced;
    /// <summary>
    /// Auto's 0 RPM: at light load (idle, desktop, video; under 25% power) and below
    /// <see cref="SmartIdleStopBelowC"/>, hand the fans to the driver so they can stop.
    /// </summary>
    public bool SmartIdleStop { get; init; }
    /// <summary>
    /// Auto starts from a thermal model of this card it learns as it runs (<see cref="ThermalModel"/>), instead of the
    /// airflow table, once the model is trustworthy. Off by default until real logs show it's better.
    /// </summary>
    public bool SmartLearnedModel { get; init; }
    /// <summary>What Auto holds at the activity targets: the hotspot, or the average of core and hotspot.</summary>
    public SmartInput SmartInput { get; init; } = SmartInput.Hotspot;
    /// <summary>Curve (learned fan curve) or Target (today's controller, kept to switch back to).</summary>
    public SmartStyle SmartStyle { get; init; } = SmartStyle.Curve;
    /// <summary>Auto's 0 RPM threshold on Auto's input (8 °C lower on the core without a hotspot).</summary>
    public double SmartIdleStopBelowC { get; init; } = 50;
    /// <summary>Stopped fans come back this far above <see cref="SmartIdleStopBelowC"/> (was a fixed 5 °C until 2026-11-09).</summary>
    public double SmartIdleStopGapC { get; init; } = 5;
    /// <summary>Curve style's last point, never learned: this temperature on Auto's input (the 10 points spread evenly from
    /// 45 °C to it) at <see cref="SmartCurveTopPercent"/>, which also caps the curve below it (asked for 2026-11-12).</summary>
    public double SmartCurveTopC { get; init; } = 72;
    public int SmartCurveTopPercent { get; init; } = 100;

    /// <summary>Auto picks a target and style for what you're doing (<see cref="Activities"/>).</summary>
    public bool AdaptToActivity { get; init; } = true;
    /// <summary>Let activity detection look at the foreground window (fullscreen, process name). Stays on this PC.</summary>
    public bool UseForegroundApp { get; init; } = true;
    public IReadOnlyDictionary<ActivityKind, ActivityProfile> Activities { get; init; } = DefaultActivities;
    /// <summary>
    /// Programs that count as Gaming whenever they're in front, even in a lobby at desktop load (program names, ".exe"
    /// optional, any case). Needs <see cref="UseForegroundApp"/>. While such a game is light, Auto keeps the cooler of
    /// the Gaming and Desktop targets.
    /// </summary>
    public IReadOnlyList<string> Games { get; init; } = DefaultGames;
    public static IReadOnlyList<string> DefaultGames { get; } = ["RobloxPlayerBeta"];
    /// <summary>Anything running from these folders counts as a game, like <see cref="Games"/>. Steam libraries always do.</summary>
    public IReadOnlyList<string> GameFolders { get; init; } = DefaultGameFolders;
    public static IReadOnlyList<string> DefaultGameFolders { get; } = [@"C:\Games"];

    public static IReadOnlyDictionary<ActivityKind, ActivityProfile> DefaultActivities { get; } = new Dictionary<ActivityKind, ActivityProfile>
    {
        // All under the default 80 °C ceiling, with room for load spikes.
        [ActivityKind.Idle] = new(60, SmartPriority.Quiet, 0),
        [ActivityKind.Desktop] = new(62, SmartPriority.Quiet, 0),
        [ActivityKind.Video] = new(62, SmartPriority.Quiet, 0),
        // Balanced, not Tight: games dip for seconds at a time and Tight's gain swung the fans 60-100% through them.
        [ActivityKind.Gaming] = new(70, SmartPriority.Balanced, 5),
        [ActivityKind.Compute] = new(69, SmartPriority.Balanced, 3),
    };

    /// <summary>
    /// Auto also listens to these sensors, each against its own target and limit: whichever is closest to
    /// its limit steers the fans. Placeholders until load-tested.
    /// </summary>
    public double MemoryTargetC { get; init; } = 84;
    public double MemoryChipTargetC { get; init; } = 90;
    public double MemoryChipLimitC { get; init; } = 105;
    public double VrmTargetC { get; init; } = 90;
    public double VrmLimitC { get; init; } = 105;

    /// <summary>Ready-made curves, written for the core temperature.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<FanPoint>> Presets { get; } = new Dictionary<string, IReadOnlyList<FanPoint>>
    {
        ["Quiet"] = [new(40, 30), new(60, 38), new(70, 50), new(80, 75), new(87, 100)],
        ["Balanced"] = [new(40, 30), new(55, 40), new(65, 55), new(75, 75), new(83, 100)],
        // Cooling first: fans are already well up at light load and hit full speed in the low 70s.
        ["Performance"] = [new(30, 50), new(45, 65), new(55, 80), new(63, 92), new(70, 100)],
    };

    /// <summary>Null when valid, else what's wrong.</summary>
    public string? Validate()
    {
        if (FixedPercent is < 0 or > 100) return "Fixed fan speed must be 0-100 %.";
        if (Curve.Count < 2) return "The fan curve needs at least two points.";
        for (int i = 0; i < Curve.Count; i++)
        {
            var p = Curve[i];
            if (p.TempC is < 20 or > 110) return $"Curve point {i + 1}: temperature must be 20-110 °C.";
            if (p.Percent is < 0 or > 100) return $"Curve point {i + 1}: fan speed must be 0-100 %.";
            if (i > 0 && p.TempC <= Curve[i - 1].TempC)
                return $"Curve point {i + 1} is {p.TempC:0} °C; it must be above point {i} ({Curve[i - 1].TempC:0} °C).";
            if (i > 0 && p.Percent < Curve[i - 1].Percent)
                return $"Curve point {i + 1} is {p.Percent} %; it can't be below point {i} ({Curve[i - 1].Percent} %): fan speed can't drop as temperature rises.";
        }
        if (HysteresisC is < 0 or > 10) return "Hysteresis must be 0-10 °C.";
        if (FailsafeTempC is < 40 or > 110) return "Core failsafe must be 40-110 °C.";
        if (FailsafeHotspotC is < 40 or > 125) return "Hotspot failsafe must be 40-125 °C.";
        if (FailsafeMemoryC is < 40 or > 125) return "Memory failsafe must be 40-125 °C.";
        if (ZeroRpmBelowC is < 25 or > 80) return "Zero RPM threshold must be 25-80 °C.";
        double sourceFailsafe = Source switch
        {
            FanSource.Hotspot => FailsafeHotspotC,
            FanSource.Memory => FailsafeMemoryC,
            FanSource.Hottest => Math.Min(FailsafeTempC, Math.Min(FailsafeHotspotC, FailsafeMemoryC)),
            _ => FailsafeTempC,
        };
        if (ZeroRpm && ZeroRpmBelowC >= sourceFailsafe) return "Zero RPM threshold must be below the failsafe for the curve's input.";
        if (SmartIdleStopBelowC is < 25 or > 70) return "Auto's 0 RPM threshold must be 25-70 °C.";
        if (SmartIdleStopGapC is < 1 or > 15) return "Auto's 0 RPM: the fans must come back 1-15 °C above the stop temperature.";
        // Not tied to the failsafe: one at 72 °C or below was valid before, and a top above it only means the failsafe comes first.
        if (SmartCurveTopC is < 60 or > 90) return "Auto's curve: the top temperature must be 60-90 °C.";
        if (SmartCurveTopPercent is < 20 or > 100) return "Auto's curve: the fan speed at the top must be 20-100 %.";
        if (RampUpPerSecond is < 0 or > 100 || RampDownPerSecond is < 0 or > 100) return "Ramp rates must be 0-100 %/s.";
        if (SmoothingSeconds is < 0 or > 30) return "Temperature smoothing must be 0-30 s.";
        // A failsafe at or below a safety-net threshold is fine: full speed simply arrives first.
        // And at most 125 °C: 300 switched the safety net's step-in off (only the failsafe was left).
        if (AssistHotspotC is < 50 or > 125 || AssistMemoryC is < 50 or > 125) return "Safety-net thresholds must be 50-125 °C.";
        if (AssistGapC is < 5 or > 60) return "Hotspot-to-core gap must be 5-60 °C.";
        if (AssistReleaseMarginC is < 1 or > 20) return "Safety-net release margin must be 1-20 °C.";
        if (AssistHoldSeconds is < 0 or > 600) return "Safety-net hold time must be 0-600 s.";
        if (AssistBoostPercent is < 0 or > 100) return "Safety-net boost must be 0-100 %.";
        // From 30: held on the average of core and hotspot, an idle card sits in the mid 30s.
        if (SmartTargetHotspotC is < 30 or > 105) return "Auto hotspot target must be 30-105 °C.";
        if (CeilingC != 0 && CeilingC is < 45 or > 110) return "Auto ceiling must be 45-110 °C (0 = off).";
        if (SmartTargetCoreC is < 35 or > 95) return "Auto core target must be 35-95 °C.";
        if (SmartTargetHotspotC >= FailsafeHotspotC) return "Auto hotspot target must be below the hotspot failsafe.";
        if (SmartTargetCoreC >= FailsafeTempC) return "Auto core target must be below the core failsafe.";
        foreach (var (kind, prof) in Activities)
        {
            if (prof.TargetHotspotC is < 30 or > 105) return $"Auto {kind} target must be 30-105 °C.";
            if (prof.TargetHotspotC >= FailsafeHotspotC) return $"Auto {kind} target must be below the hotspot failsafe.";
            if (prof.LeadSeconds is < 0 or > 15) return $"Auto {kind} look-ahead must be 0-15 s.";
            if (prof.PowerLimitPercent is int p && p is < AppSettings.PowerLimitMinPercent or > AppSettings.PowerLimitMaxPercent)
                return $"{kind} power limit must be {AppSettings.PowerLimitMinPercent}-{AppSettings.PowerLimitMaxPercent} % (or empty for yours).";
            if (prof.CoreClockCapMhz is int c && c is < AppSettings.CoreClockCapMinMhz or > AppSettings.CoreClockCapMaxMhz)
                return $"{kind} undervolt cap must be {AppSettings.CoreClockCapMinMhz}-{AppSettings.CoreClockCapMaxMhz} MHz (or empty for yours).";
        }
        // A memory target at or above a lowered memory failsafe just drops that vote (see SmartTick): not an error.
        if (MemoryChipTargetC >= MemoryChipLimitC || VrmTargetC >= VrmLimitC) return "Memory-chip and VRM targets must be below their limits.";
        if (Games is null || Games.Count > 200 || Games.Any(g => string.IsNullOrWhiteSpace(g) || g.Trim().Length > 100))
            return "Games: up to 200 program names, each 1-100 characters.";
        // Full paths are checked on Windows only: "C:\Games" isn't one on Linux, where a Windows settings.json must still load
        // (game folders do nothing there; the foreground program's path is Windows-only).
        if (GameFolders is null || GameFolders.Count > 50
            || GameFolders.Any(f => string.IsNullOrWhiteSpace(f) || f.Trim().Length > 260 || (OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(f.Trim()))))
            return "Game folders: up to 50 full paths (like C:\\Games).";
        return null;
    }

    /// <summary>Fan speed the curve asks for at <paramref name="tempC"/>.</summary>
    public int CurvePercent(double tempC)
    {
        if (tempC <= Curve[0].TempC) return Curve[0].Percent;
        for (int i = 1; i < Curve.Count; i++)
        {
            var (a, b) = (Curve[i - 1], Curve[i]);
            if (tempC <= b.TempC)
                return (int)Math.Round(a.Percent + (b.Percent - a.Percent) * (tempC - a.TempC) / (b.TempC - a.TempC));
        }
        return Curve[^1].Percent;
    }

    /// <summary>Controller constants for each <see cref="SmartPriority"/>.</summary>
    /// <param name="Kp">% fan per °C of error.</param>
    /// <param name="Ki">% fan per °C·s of accumulated error.</param>
    /// <param name="DeadbandC">Errors smaller than this are ignored, so the fans don't chase noise.</param>
    public readonly record struct SmartTuning(double Kp, double Ki, double DeadbandC, double RampUp, double RampDown, double SmoothingSeconds)
    {
        public static SmartTuning For(SmartPriority p) => p switch
        {
            SmartPriority.Quiet => new(2.5, 0.05, 2.0, 5, 1.5, 4),
            SmartPriority.Tight => new(7.0, 0.30, 0.25, 25, 6, 1),
            _ => new(4.0, 0.12, 0.75, 10, 3, 2),
        };
    }

    public static string SourceName(FanSource s) => s switch
    {
        FanSource.Hotspot => "hotspot",
        FanSource.Memory => "memory",
        FanSource.Hottest => "hottest",
        _ => "core",
    };
}

public enum FanWriteResult { Ok, NoPermission, Failed }

/// <summary>What a fan write did. <see cref="Text"/> is for display; <see cref="Result"/> decides whether it's retried.</summary>
public readonly record struct FanWrite(FanWriteResult Result, string? Text)
{
    public static readonly FanWrite Ok = new(FanWriteResult.Ok, null);
    public static FanWrite Denied(string text) => new(FanWriteResult.NoPermission, text);
    public static FanWrite Failed(string text) => new(FanWriteResult.Failed, text);
}

/// <param name="Percent">Speed ReTweak is holding, or null while the driver has the fans.</param>
/// <param name="SourceTempC">Smoothed temperature the curve used (for the chart).</param>
/// <param name="Assisting">Auto mode's safety net has taken over.</param>
/// <param name="Activity">What Auto thinks you're doing (Smart mode).</param>
/// <param name="Steering">The sensor closest to its limit, which is setting the fan speed (Smart mode).</param>
public sealed record FanStatus(FanMode Mode, int? Percent, string Text, AlertSeverity Severity = AlertSeverity.None,
                               bool NeedsAdmin = false, double? SourceTempC = null, bool Assisting = false,
                               ActivityKind Activity = ActivityKind.Unknown, string? Steering = null,
                               IReadOnlyList<double>? Curve = null,
                               (double StopC, double BackOnC)? ZeroRpmZone = null, bool ZeroRpmStopped = false);
