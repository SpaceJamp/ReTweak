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
/// <param name="FanRpm">The fastest fan's RPM, or null without a reading: what the 0 RPM status says the driver is doing.</param>
public readonly record struct FanTemps(double? CoreC, double? HotspotC = null, double? MemoryC = null, double? HotspotMaxC = null,
                                       double? PowerFraction = null, double? MemoryChipMaxC = null, double? VrmMaxC = null,
                                       ActivitySample? Activity = null, bool FansStopped = false, int? FanRpm = null)
{
    /// <summary>
    /// What the fans are doing while 0 RPM has handed them to the driver, which decides when they stop: it kept them at
    /// ~500 RPM for minutes after a handover, and once spun them up to ~790 RPM at idle, under "driver can stop the fans"
    /// (logs, 2026-11-23 and 11-26).
    /// </summary>
    public string DriverFans => FanRpm switch
    {
        > 0 and var rpm => $"the driver is still running the fans at {rpm} RPM",
        0 => "fans stopped by the driver",
        _ => "driver can stop the fans",
    };

    /// <summary>The hotspot to make safety decisions on: the peak when known, else the average.</summary>
    public double? HotspotPeakC => HotspotMaxC ?? HotspotC;

    /// <summary>Everything fan control reads from one snapshot (the app and the CLI both use this).</summary>
    public static FanTemps From(GpuSnapshot s, Interop.ForegroundApp fg, IReadOnlyList<RunningProcess>? running = null)
    {
        var programs = s.ProgramLoads?.Where(kv => kv.Value > 0)
            .Select(kv => (Name: Interop.Foreground.NameOf(kv.Key), Load: (double)kv.Value)).Where(x => x.Name is not null)
            .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Load), StringComparer.OrdinalIgnoreCase);
        return new(s.CoreTempC, s.HotspotC, s.MemoryTempC, s.HotspotMaxC, s.LoadFraction, s.MemoryChipMaxC, s.VrmMaxC,
            new ActivitySample(s.GpuUtilization, s.MemoryUtilization, s.DecoderUtilization, s.EncoderUtilization,
                               s.LoadFraction, fg.Fullscreen, fg.ProcessName, fg.ProcessPath,
                               ForegroundShare(fg, s.ProgramLoads, programs), programs, fg.Pid, running),
            // Both readings must agree: a fan whose tach wire is loose reads 0 RPM while it spins (audit, 2026-10-29).
            FansStopped: Stopped(s), FanRpm: s.FanRpms is { Count: > 0 } rpms ? (int)rpms.Max() : null);
    }

    /// <summary>
    /// The program in front's own GPU share (%), or null when unknown. By name, every process of it: a browser draws its window
    /// in one process and the GPU work in another of the same name. A Store app's window belongs to ApplicationFrameHost,
    /// which renders nothing: unknown. ReTweak's own window has no name: by its process id. A program missing from the loads
    /// used no GPU since the last snapshot.
    /// </summary>
    public static double? ForegroundShare(Interop.ForegroundApp fg, IReadOnlyDictionary<int, uint>? byPid, IReadOnlyDictionary<string, double>? byName)
    {
        if (byPid is null || byName is null) return null;
        if (fg.ProcessName is { } name)
            return name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ? null
                 : byName.TryGetValue(name, out double share) ? share
                 : fg.Pid is int byItsPid ? byPid.GetValueOrDefault(byItsPid) : 0; // Linux: a Steam game is named by its folder
        return fg.Pid is int pid ? byPid.GetValueOrDefault(pid) : null;
    }

    /// <summary>Every fan reads 0 RPM and 0 %: stopped (0 RPM). The driver's target still says its minimum (30 %) then.</summary>
    public static bool Stopped(GpuSnapshot s) =>
        s.FanRpms is { Count: > 0 } rpm && rpm.All(r => r == 0) && s.FanPercents.Count > 0 && s.FanPercents.All(p => p == 0);
}

public sealed record FanOptions : ISettingsSection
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
    [Setting(SettingPolicy.ThisPc)] // paths of this PC: a Linux one fails a Windows check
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

    /// <summary>A fan curve point's temperature range (GPU Tweak III's import names its points against it too).</summary>
    public const double CurvePointMinC = 20, CurvePointMaxC = 110;

    /// <summary>The Fans section's numeric rules, in the order Validate reports them (<see cref="SettingRule{T}"/>).</summary>
    public static IReadOnlyList<SettingRule<FanOptions>> Rules { get; } =
    [
        new($"Fans.{nameof(FixedPercent)}", "Fixed fan speed", 0, 100, "%", f => f.FixedPercent, (f, v) => f with { FixedPercent = (int)v! }, Whole: true),
        new($"Fans.{nameof(HysteresisC)}", "Hysteresis", 0, 10, "°C", f => f.HysteresisC, (f, v) => f with { HysteresisC = (double)v! }),
        new($"Fans.{nameof(FailsafeTempC)}", "Core failsafe", 40, 110, "°C", f => f.FailsafeTempC, (f, v) => f with { FailsafeTempC = (double)v! }),
        new($"Fans.{nameof(FailsafeHotspotC)}", "Hotspot failsafe", 40, 125, "°C", f => f.FailsafeHotspotC, (f, v) => f with { FailsafeHotspotC = (double)v! }),
        new($"Fans.{nameof(FailsafeMemoryC)}", "Memory failsafe", 40, 125, "°C", f => f.FailsafeMemoryC, (f, v) => f with { FailsafeMemoryC = (double)v! }),
        new($"Fans.{nameof(ZeroRpmBelowC)}", "Zero RPM threshold", 25, 80, "°C", f => f.ZeroRpmBelowC, (f, v) => f with { ZeroRpmBelowC = (double)v! }),
        // Brought into range on load, not reset: one value out of 25-70 lost the mode, the curve and every target (review, 2026-11-10).
        new($"Fans.{nameof(SmartIdleStopBelowC)}", "Auto's 0 RPM threshold", 25, 70, "°C", f => f.SmartIdleStopBelowC,
            (f, v) => f with { SmartIdleStopBelowC = (double)v! }, OnLoad: OutOfRange.Clamp, Repair: "Auto's 0 RPM temperature"),
        // Brought into range on load: out of it, Validate reset the whole fan section (curve, failsafes) over a value that does
        // nothing with 0 RPM off (review, 2026-11-09).
        new($"Fans.{nameof(SmartIdleStopGapC)}", "Auto's 0 RPM gap", 1, 15, "°C", f => f.SmartIdleStopGapC, (f, v) => f with { SmartIdleStopGapC = (double)v! },
            OnLoad: OutOfRange.Clamp, Message: "Auto's 0 RPM: the fans must come back {range} above the stop temperature.", Repair: "Auto's 0 RPM gap"),
        // Not tied to the failsafe: one at 72 °C or below was valid before, and a top above it only means the failsafe comes first.
        // The curve's top point is brought into range on load too, for the same reason as the gap (2026-11-12).
        new($"Fans.{nameof(SmartCurveTopC)}", "Auto's curve: the top temperature", 60, 90, "°C", f => f.SmartCurveTopC,
            (f, v) => f with { SmartCurveTopC = (double)v! }, OnLoad: OutOfRange.Clamp, Repair: "Auto's curve top"),
        new($"Fans.{nameof(SmartCurveTopPercent)}", "Auto's curve: the fan speed at the top", 20, 100, "%", f => f.SmartCurveTopPercent,
            (f, v) => f with { SmartCurveTopPercent = (int)v! }, Whole: true, OnLoad: OutOfRange.Clamp, Repair: "Auto's curve top"),
        new($"Fans.{nameof(RampUpPerSecond)}", "Ramp rates", 0, 100, "%/s", f => f.RampUpPerSecond, (f, v) => f with { RampUpPerSecond = (double)v! }),
        new($"Fans.{nameof(RampDownPerSecond)}", "Ramp rates", 0, 100, "%/s", f => f.RampDownPerSecond, (f, v) => f with { RampDownPerSecond = (double)v! }),
        new($"Fans.{nameof(SmoothingSeconds)}", "Temperature smoothing", 0, 30, "s", f => f.SmoothingSeconds, (f, v) => f with { SmoothingSeconds = (double)v! }),
        // A failsafe at or below a safety-net threshold is fine: full speed simply arrives first.
        // And at most 125 °C: 300 switched the safety net's step-in off (only the failsafe was left).
        new($"Fans.{nameof(AssistHotspotC)}", "Safety-net thresholds", 50, 125, "°C", f => f.AssistHotspotC, (f, v) => f with { AssistHotspotC = (double)v! }),
        new($"Fans.{nameof(AssistMemoryC)}", "Safety-net thresholds", 50, 125, "°C", f => f.AssistMemoryC, (f, v) => f with { AssistMemoryC = (double)v! }),
        new($"Fans.{nameof(AssistGapC)}", "Hotspot-to-core gap", 5, 60, "°C", f => f.AssistGapC, (f, v) => f with { AssistGapC = (double)v! }),
        new($"Fans.{nameof(AssistReleaseMarginC)}", "Safety-net release margin", 1, 20, "°C", f => f.AssistReleaseMarginC,
            (f, v) => f with { AssistReleaseMarginC = (double)v! }),
        new($"Fans.{nameof(AssistHoldSeconds)}", "Safety-net hold time", 0, 600, "s", f => f.AssistHoldSeconds, (f, v) => f with { AssistHoldSeconds = (double)v! }),
        new($"Fans.{nameof(AssistBoostPercent)}", "Safety-net boost", 0, 100, "%", f => f.AssistBoostPercent, (f, v) => f with { AssistBoostPercent = (int)v! },
            Whole: true),
        // From 30: held on the average of core and hotspot, an idle card sits in the mid 30s.
        new($"Fans.{nameof(SmartTargetHotspotC)}", "Auto hotspot target", 30, 105, "°C", f => f.SmartTargetHotspotC,
            (f, v) => f with { SmartTargetHotspotC = (double)v! }),
        new($"Fans.{nameof(CeilingC)}", "Auto ceiling", 45, 110, "°C", f => f.CeilingC, (f, v) => f with { CeilingC = (double)v! }, Off: 0),
        new($"Fans.{nameof(SmartTargetCoreC)}", "Auto core target", 35, 95, "°C", f => f.SmartTargetCoreC, (f, v) => f with { SmartTargetCoreC = (double)v! }),
    ];

    /// <summary>
    /// Each activity's numeric rules (Fans.Activities.&lt;kind&gt;.…): the target takes Auto's hotspot target's range, the power
    /// limit and cap the top-level ones. An activity power limit or cap out of range drops just that value on load (yours
    /// applies), not the whole fan section.
    /// </summary>
    public static IReadOnlyList<SettingRule<ActivityProfile>> ActivityRules { get; } =
    [
        new($"Fans.{nameof(Activities)}.{{kind}}.{nameof(ActivityProfile.TargetHotspotC)}", "Auto {kind} target",
            Rules.Single(r => r.Name == nameof(SmartTargetHotspotC)).Min, Rules.Single(r => r.Name == nameof(SmartTargetHotspotC)).Max, "°C",
            p => p.TargetHotspotC, (p, v) => p with { TargetHotspotC = (double)v! }),
        new($"Fans.{nameof(Activities)}.{{kind}}.{nameof(ActivityProfile.LeadSeconds)}", "Auto {kind} look-ahead", 0, 15, "s",
            p => p.LeadSeconds, (p, v) => p with { LeadSeconds = (double)v! }),
        new($"Fans.{nameof(Activities)}.{{kind}}.{nameof(ActivityProfile.PowerLimitPercent)}", "{kind} power limit",
            AppSettings.PowerLimitMinPercent, AppSettings.PowerLimitMaxPercent, "%", p => p.PowerLimitPercent,
            (p, v) => p with { PowerLimitPercent = (int?)v }, Whole: true, OnLoad: OutOfRange.Drop,
            Message: "{kind} power limit must be {range} (or empty for yours).", Repair: "power limit"),
        new($"Fans.{nameof(Activities)}.{{kind}}.{nameof(ActivityProfile.CoreClockCapMhz)}", "{kind} undervolt cap",
            AppSettings.CoreClockCapMinMhz, AppSettings.CoreClockCapMaxMhz, "MHz", p => p.CoreClockCapMhz,
            (p, v) => p with { CoreClockCapMhz = (int?)v }, Whole: true, OnLoad: OutOfRange.Drop,
            Message: "{kind} undervolt cap must be {range} (or empty for yours).", Repair: "undervolt cap"),
    ];

    /// <summary>Null when valid, else what's wrong: the table's ranges first (<see cref="Rules"/>), then the curve and the rules between fields.</summary>
    public string? Validate()
    {
        if (SettingRule<FanOptions>.FirstProblem(Rules, this) is { } range) return range;
        if (Curve.Count < 2) return "The fan curve needs at least two points.";
        for (int i = 0; i < Curve.Count; i++)
        {
            var p = Curve[i];
            if (p.TempC is < CurvePointMinC or > CurvePointMaxC) return $"Curve point {i + 1}: temperature must be {CurvePointMinC:0}-{CurvePointMaxC:0} °C.";
            if (p.Percent is < 0 or > 100) return $"Curve point {i + 1}: fan speed must be 0-100 %.";
            if (i > 0 && p.TempC <= Curve[i - 1].TempC)
                return $"Curve point {i + 1} is {p.TempC:0} °C; it must be above point {i} ({Curve[i - 1].TempC:0} °C).";
            if (i > 0 && p.Percent < Curve[i - 1].Percent)
                return $"Curve point {i + 1} is {p.Percent} %; it can't be below point {i} ({Curve[i - 1].Percent} %): fan speed can't drop as temperature rises.";
        }
        double sourceFailsafe = Source switch
        {
            FanSource.Hotspot => FailsafeHotspotC,
            FanSource.Memory => FailsafeMemoryC,
            FanSource.Hottest => Math.Min(FailsafeTempC, Math.Min(FailsafeHotspotC, FailsafeMemoryC)),
            _ => FailsafeTempC,
        };
        if (ZeroRpm && ZeroRpmBelowC >= sourceFailsafe) return "Zero RPM threshold must be below the failsafe for the curve's input.";
        if (SmartTargetHotspotC >= FailsafeHotspotC) return "Auto hotspot target must be below the hotspot failsafe.";
        if (SmartTargetCoreC >= FailsafeTempC) return "Auto core target must be below the core failsafe.";
        foreach (var (kind, prof) in Activities)
        {
            if (SettingRule<ActivityProfile>.FirstProblem(ActivityRules, prof, kind.ToString()) is { } activity) return activity;
            if (prof.TargetHotspotC >= FailsafeHotspotC) return $"Auto {kind} target must be below the hotspot failsafe.";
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

    /// <summary>Auto's profile when it can't tell the activity (or doesn't look): the hotspot target and priority, 3 s look-ahead.</summary>
    // Not a setting: written into settings.json it looked like one (found comparing --settings, 2026-11-17).
    [System.Text.Json.Serialization.JsonIgnore]
    public ActivityProfile UnknownProfile => new(SmartTargetHotspotC, SmartPriority, 3);

    /// <summary>The temperature <paramref name="s"/> reads, as a <see cref="FanInput"/>.</summary>
    public static FanInput InputOf(FanSource s) => s switch
    {
        FanSource.Hotspot => FanInput.Hotspot,
        FanSource.Memory => FanInput.Memory,
        FanSource.Hottest => FanInput.Hottest,
        _ => FanInput.Core,
    };

    public static string SourceName(FanSource s) => s switch
    {
        FanSource.Hotspot => "hotspot",
        FanSource.Memory => "memory",
        FanSource.Hottest => "hottest",
        _ => "core",
    };
}

/// <summary>Why the fans are where they are: what the status text says, for the dashboard and the tests to read.</summary>
public enum FanWhy
{
    /// <summary>The driver's curve, ReTweak not writing: Driver mode (the safety net watching or off), or before the first tick.</summary>
    Driver,
    /// <summary>Driver mode's safety net is driving the fans (<see cref="FanStatus.Sensor"/>: what's too hot; none while cooling down).</summary>
    SafetyNet,
    /// <summary>A sensor at its failsafe or limit: full speed (<see cref="FanStatus.Sensor"/> says which).</summary>
    Failsafe,
    /// <summary>Fixed mode at its speed.</summary>
    Fixed,
    /// <summary>Curve mode on your curve.</summary>
    Curve,
    /// <summary>Auto, Target style, holding the most urgent vote on its target (<see cref="FanStatus.Steering"/> names it).</summary>
    Target,
    /// <summary>Auto, Curve style, on its learned curve.</summary>
    LearnedCurve,
    /// <summary>Auto, Curve style: a limit over its own target pushes the fans above the curve (<see cref="FanStatus.Steering"/> names it).</summary>
    Limit,
    /// <summary>Auto: the fans are at maximum and the ceiling is still exceeded.</summary>
    Ceiling,
    /// <summary>0 RPM: the driver has the fans and may stop them.</summary>
    ZeroRpm,
    /// <summary>Another program keeps changing the fans.</summary>
    ForeignWriter,
    /// <summary>A fan write failed; the driver has the fans (<see cref="FanStatus.NeedsAdmin"/> when it was permissions).</summary>
    Blocked,
    /// <summary>The driver hasn't taken the fans back since ReTweak let go: they may still be at ReTweak's last speed.</summary>
    RestoreRefused,
    /// <summary>No temperature reading: the driver has the fans until one is back.</summary>
    NoReading,
    /// <summary>This ReTweak doesn't control the fans: another one does, or it's closing.</summary>
    NotControlling,
}

/// <summary>The sensor behind a <see cref="FanWhy.Failsafe"/> or <see cref="FanWhy.SafetyNet"/> status.</summary>
public enum FanSensor { Core, Hotspot, Memory, MemoryChips, Vrm, CoolerContact }

/// <summary>A temperature the fans follow, or the scale a chart's x axis is on.</summary>
public enum FanInput { Core, Hotspot, Average, Memory, Hottest }

/// <summary>A learned curve's points with their own temperatures, copied (it learns on another thread than the reader's).</summary>
public sealed record CurvePoints(IReadOnlyList<double> TempsC, IReadOnlyList<double> Percents)
{
    /// <summary>The fan % at <paramref name="tempC"/>: the controller's lookup.</summary>
    public double PercentAt(double tempC) => LearnedCurve.PercentAt(Percents, tempC, TempsC);

    // By value: a copy taken on each tick equals the last one until a point moves.
    public bool Equals(CurvePoints? other) =>
        other is not null && TempsC.SequenceEqual(other.TempsC) && Percents.SequenceEqual(other.Percents);
    public override int GetHashCode() => HashCode.Combine(TempsC.Count, Percents.Count > 0 ? Percents[^1] : 0);
}

/// <summary>
/// One tick's fan state, the one snapshot a frame reads: everything the dashboard and the tests read is in it, set together,
/// so a repaint can't mix two ticks (read live, a controller property could be torn, or mid-tick).
/// </summary>
/// <param name="Percent">Speed ReTweak is holding, or null while the driver has the fans.</param>
/// <param name="SourceTempC">Smoothed temperature the curve used (for the chart), on <paramref name="Axis"/>.</param>
/// <param name="Assisting">Auto mode's safety net has taken over.</param>
/// <param name="Activity">What Auto thinks you're doing (Smart mode).</param>
/// <param name="Steering">The sensor closest to its limit, which is setting the fan speed (Smart mode).</param>
/// <param name="Curve">Auto's learned curve for <paramref name="CurveActivity"/> in Curve style, else null.</param>
/// <param name="ZeroRpmZone">0 RPM as the controller decided it this tick, on <paramref name="Axis"/>; null when it doesn't apply.</param>
/// <param name="Why">Why the fans are where they are (the text says it in words).</param>
/// <param name="Sensor">The sensor behind a failsafe or the safety net.</param>
/// <param name="Input">The reading the fans followed this tick (after a missing hotspot fell back to the core); null if none.</param>
/// <param name="Axis">The scale <paramref name="SourceTempC"/>, the zone and the chart lines are on: the input, or in Auto's Curve
/// style without a hotspot the core moved onto the scale the curve was set on.</param>
/// <param name="SmartTargetC">The target Auto steers towards, on its input's scale (before easing); null outside Auto.</param>
/// <param name="ChartTargetC">Auto's target on <paramref name="Axis"/>, where the chart draws it; null on a tick that didn't steer.</param>
/// <param name="ChartCeilingC">Auto's hotspot ceiling on <paramref name="Axis"/>; null without one or without the readings.</param>
/// <param name="CurveActivity">The activity whose curve and profile Auto used (Desktop for a light listed game).</param>
/// <param name="Profile">The activity profile Auto used (after the light-game rule); null outside Auto.</param>
/// <param name="FailsafeActive">A sensor was at its failsafe on this tick.</param>
/// <param name="CurveGame">The recognised game whose own curve Auto used; null: <paramref name="CurveActivity"/>'s.</param>
public sealed record FanStatus(FanMode Mode, int? Percent, string Text, AlertSeverity Severity = AlertSeverity.None,
                               bool NeedsAdmin = false, double? SourceTempC = null, bool Assisting = false,
                               ActivityKind Activity = ActivityKind.Unknown, string? Steering = null,
                               CurvePoints? Curve = null,
                               (double StopC, double BackOnC)? ZeroRpmZone = null, bool ZeroRpmStopped = false,
                               FanWhy Why = FanWhy.Driver, FanSensor? Sensor = null, FanInput? Input = null, FanInput? Axis = null,
                               double? SmartTargetC = null, double? ChartTargetC = null, double? ChartCeilingC = null,
                               ActivityKind CurveActivity = ActivityKind.Unknown, ActivityProfile? Profile = null, bool FailsafeActive = false,
                               string? CurveGame = null, string? ActivityReason = null, string? Game = null, bool GameClosing = false, bool GameRunning = false);
