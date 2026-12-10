namespace ReTweak.Core;

public enum AlertSeverity { None = 0, Info = 1, Warning = 2, Critical = 3 }

/// <summary>What an alert is about, set where it's raised: consumers test this, not the key's text.</summary>
public enum AlertSource
{
    /// <summary>The 12V-2x6 connector's pins: current, voltage, spread, imbalance, their trends.</summary>
    Connector,
    /// <summary>The connector sensor stopped answering.</summary>
    Sensor,
    /// <summary>The connector sensor answers but publishes nothing new (readings frozen).</summary>
    Stale,
    /// <summary>GPU temperatures and die spread.</summary>
    Temperature,
    /// <summary>A fan stopped, or much slower than its sibling. Cuts power and clocks (<see cref="GpuControl"/>).</summary>
    Fan,
    /// <summary>A fan slowly losing RPM over weeks (<see cref="FanWear"/>): a warning only, not <see cref="Fan"/>, which cuts.</summary>
    FanWear,
}

/// <param name="Key">Stable: logged, in the Linux service's status file, and the dashboard's card for the alert.</param>
/// <param name="CutsPower">Too much current, or current going where it shouldn't: a cut helps. A critical one is what the
/// connector power cut (<see cref="AppSettings.ConnectorPowerCut"/>) acts on.</param>
public sealed record Alert(string Key, AlertSeverity Severity, string Title, string Detail, DateTime Since,
                           AlertSource Source = AlertSource.Connector, bool CutsPower = false);

/// <summary>
/// Thresholds. Defaults follow the 12V-2x6 per-pin rating (9.5 A) and a ±5% window
/// around 12 V, with earlier "warning" bands so problems show up before limits are hit.
/// </summary>
public sealed record AlertOptions : ISettingsSection
{
    /// <summary>Fields this build doesn't know, kept and written back unchanged (see <see cref="AppSettings.Unknown"/>).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Unknown { get; init; }

    public double PinWarnAmps { get; init; } = 7.6;        // 80% of 9.5 A
    public double PinCriticalAmps { get; init; } = ConnectorReading.PinRatedAmps; // connector spec per pin
    public double WarnLowVolts { get; init; } = 11.64;     // -3%
    public double CriticalLowVolts { get; init; } = 11.40; // -5%
    public double WarnHighVolts { get; init; } = 12.60;    // +5%

    /// <summary>Voltage difference between best and worst pin. All pins share one PSU rail,
    /// so a spread at the card means one path (wire/contact) has more resistance.</summary>
    /// Load test (RTX 5080 Astral, 400 W): healthy cable held a constant 16 mV spread.
    public double WarnSpreadVolts { get; init; } = 0.040;
    public double CriticalSpreadVolts { get; init; } = 0.100;

    /// <summary>Highest pin current / average pin current. Load test: healthy cable x1.04.</summary>
    public double WarnImbalance { get; init; } = 1.25;
    public double CriticalImbalance { get; init; } = 1.70;

    /// <summary>Spread and imbalance only mean something under load.</summary>
    public double MinLoadAmpsForBalance { get; init; } = 10;

    /// <summary>Trend alert: warn if the worst pin is projected to hit a critical limit within this time.</summary>
    public TimeSpan TrendHorizon { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Must hold at least <see cref="TrendMinFrames"/> chip frames (~600 ms apart).</summary>
    public TimeSpan TrendWindow { get; init; } = TimeSpan.FromSeconds(5);
    public int TrendMinFrames { get; init; } = 6;

    /// <summary>
    /// Debounce of the connector alerts, in distinct sensor frames. The ASUS chip publishes new values every ~600 ms
    /// (measured under load and at idle), so 2 frames is ~1.2 s and 3 frames ~1.8 s.
    /// Implemented as a leaky counter: each frame at or above
    /// a level adds 2, each frame below it removes 1, and the alert fires at 2 x this value.
    /// So N consecutive frames always fire, isolated glitches never do, and a value hovering
    /// around a threshold (above it about half the time) still fires instead of resetting forever.
    /// The GPU's temperature and fan alerts count in seconds instead (<see cref="GpuAlerts"/>).
    /// </summary>
    public int CriticalFrames { get; init; } = 2;
    /// <summary>3 frames (~1.8 s): load-test noise was ±25 mA / ±2 mV, far below any warning band.</summary>
    public int WarningFrames { get; init; } = 3;
    /// <summary>
    /// Trend alerts fire when the window slope AND the slope over the last <see cref="TrendRecentFrames"/>
    /// frames both point at a limit, for this many frames in a row. Together these let a load step
    /// (jump, then flat) pass while a continuing ramp still warns before the limit.
    /// </summary>
    public int TrendFrames { get; init; } = 3;
    public int TrendRecentFrames { get; init; } = 3;
    /// <summary>Consecutive frames below the active level before it clears or steps down (hysteresis).</summary>
    public int ClearFrames { get; init; } = 15;
    public int ReadFailuresForAlert { get; init; } = 10;
    /// <summary>Warn if reads succeed but the chip publishes nothing new for this long (<see cref="ConnectorAlerts.Frozen"/>).</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// GPU temperatures (°C), checked once a second. Conservative defaults that sit below
    /// typical throttle points; adjust in Settings for your card.
    /// </summary>
    public double WarnCoreTempC { get; init; } = 83;
    public double CriticalCoreTempC { get; init; } = 88;
    public double WarnMemoryTempC { get; init; } = 90;
    public double CriticalMemoryTempC { get; init; } = 100;
    /// <summary>
    /// RTX 50 hotspot (<see cref="GpuSnapshot.HotspotC"/>, read through PawnIO). Placeholders until
    /// load-tested on this card: hotspot typically runs 10-20 °C above core, so these sit roughly
    /// that far above the core thresholds.
    /// </summary>
    public double WarnHotspotTempC { get; init; } = 95;
    public double CriticalHotspotTempC { get; init; } = 105;
    /// <summary>
    /// Die spread (<see cref="GpuSnapshot.HotspotSpreadC"/>): hotspot minus the coolest of the four die
    /// sensors. A healthy RTX 5080 Astral measured 4 °C at idle and up to 32 °C at 380 W, so these leave
    /// room above that. A spread far beyond normal means part of the die isn't being cooled.
    /// </summary>
    public double WarnDieSpreadC { get; init; } = 40;
    public double CriticalDieSpreadC { get; init; } = 50;

    private const int MaxFrames = 10_000;

    /// <summary>
    /// The Alerts section's numeric rules (<see cref="SettingRule{T}"/>). The rest are rules between fields, in
    /// <see cref="Validate"/>: each warning below its critical, the pin current, voltages, spread and imbalance above 0 (or
    /// x1.00), the times above 0. A temperature's warning has its floor here and its critical the ceiling; the other side is
    /// warning below critical.
    /// </summary>
    public static IReadOnlyList<SettingRule<AlertOptions>> Rules { get; } =
    [
        new($"Alerts.{nameof(WarnCoreTempC)}", "Core temperature warning", 30, double.PositiveInfinity, "°C", o => o.WarnCoreTempC, (o, v) => o with { WarnCoreTempC = (double)v! }),
        new($"Alerts.{nameof(CriticalCoreTempC)}", "Core temperature critical", double.NegativeInfinity, 125, "°C", o => o.CriticalCoreTempC,
            (o, v) => o with { CriticalCoreTempC = (double)v! }),
        new($"Alerts.{nameof(WarnMemoryTempC)}", "Memory temperature warning", 30, double.PositiveInfinity, "°C", o => o.WarnMemoryTempC,
            (o, v) => o with { WarnMemoryTempC = (double)v! }),
        new($"Alerts.{nameof(CriticalMemoryTempC)}", "Memory temperature critical", double.NegativeInfinity, 125, "°C", o => o.CriticalMemoryTempC,
            (o, v) => o with { CriticalMemoryTempC = (double)v! }),
        new($"Alerts.{nameof(WarnHotspotTempC)}", "Hotspot temperature warning", 30, double.PositiveInfinity, "°C", o => o.WarnHotspotTempC,
            (o, v) => o with { WarnHotspotTempC = (double)v! }),
        new($"Alerts.{nameof(CriticalHotspotTempC)}", "Hotspot temperature critical", double.NegativeInfinity, 125, "°C", o => o.CriticalHotspotTempC,
            (o, v) => o with { CriticalHotspotTempC = (double)v! }),
        // Debounce: a target of 0 counts as reached on every reading, so every alert would fire as Critical at once.
        // And at most MaxFrames: 2 x 1073741824 frames overflowed to a negative target, so every alert went Critical at once.
        new($"Alerts.{nameof(CriticalFrames)}", "Critical after", 1, MaxFrames, "frames", o => o.CriticalFrames, (o, v) => o with { CriticalFrames = (int)v! }, Whole: true),
        new($"Alerts.{nameof(WarningFrames)}", "Warning after", 1, MaxFrames, "frames", o => o.WarningFrames, (o, v) => o with { WarningFrames = (int)v! }, Whole: true),
        new($"Alerts.{nameof(ClearFrames)}", "Clear after", 1, MaxFrames, "frames", o => o.ClearFrames, (o, v) => o with { ClearFrames = (int)v! }, Whole: true),
        new($"Alerts.{nameof(ReadFailuresForAlert)}", "Sensor alert after", 1, MaxFrames, "failed reads", o => o.ReadFailuresForAlert,
            (o, v) => o with { ReadFailuresForAlert = (int)v! }, Whole: true),
        new($"Alerts.{nameof(TrendMinFrames)}", "Trend window at least", 2, MaxFrames, "frames", o => o.TrendMinFrames, (o, v) => o with { TrendMinFrames = (int)v! }, Whole: true),
        new($"Alerts.{nameof(TrendRecentFrames)}", "Trend recent slope over", 2, MaxFrames, "frames", o => o.TrendRecentFrames,
            (o, v) => o with { TrendRecentFrames = (int)v! }, Whole: true),
        new($"Alerts.{nameof(TrendFrames)}", "Trend alert after", 1, MaxFrames, "frames", o => o.TrendFrames, (o, v) => o with { TrendFrames = (int)v! }, Whole: true),
        new($"Alerts.{nameof(WarnDieSpreadC)}", "Die spread warning", 10, double.PositiveInfinity, "°C", o => o.WarnDieSpreadC, (o, v) => o with { WarnDieSpreadC = (double)v! }),
        new($"Alerts.{nameof(CriticalDieSpreadC)}", "Die spread critical", double.NegativeInfinity, 100, "°C", o => o.CriticalDieSpreadC,
            (o, v) => o with { CriticalDieSpreadC = (double)v! }),
    ];

    private static SettingRule<AlertOptions> Rule(string name) => Rules.Single(r => r.Name == name);

    /// <summary>Validation for user-entered thresholds; null when valid.</summary>
    public string? Validate()
    {
        if (PinWarnAmps <= 0 || PinCriticalAmps <= PinWarnAmps) return "Pin current: warning must be above 0 and below critical.";
        if (CriticalLowVolts <= 0 || WarnLowVolts <= CriticalLowVolts) return "Low voltage: warning must be above critical.";
        if (WarnHighVolts <= WarnLowVolts) return "High-voltage warning must be above the low-voltage warning.";
        if (WarnSpreadVolts <= 0 || CriticalSpreadVolts <= WarnSpreadVolts) return "Voltage spread: warning must be above 0 and below critical.";
        if (WarnImbalance <= 1 || CriticalImbalance <= WarnImbalance) return "Imbalance: warning must be above x1.00 and below critical.";
        foreach (var (name, warn, critical) in new[] { ("Core", nameof(WarnCoreTempC), nameof(CriticalCoreTempC)),
                                                     ("Memory", nameof(WarnMemoryTempC), nameof(CriticalMemoryTempC)),
                                                     ("Hotspot", nameof(WarnHotspotTempC), nameof(CriticalHotspotTempC)) })
        {
            var (w, c) = (Rule(warn), Rule(critical));
            if (w.Problem(this) is not null || c.Problem(this) is not null || c.Get(this) <= w.Get(this))
                return $"{name} temperature: warning must be at least {w.Min:0} °C and below critical (max {c.Max:0} °C).";
        }
        if (Rules.Any(r => r.Whole && r.Problem(this) is not null) // the frame counts: the whole-number rules
            || StaleAfter <= TimeSpan.Zero || TrendWindow <= TimeSpan.Zero || TrendHorizon < TimeSpan.Zero)
            return $"Alert timing: frame counts must be 1-{MaxFrames} (trend frames at least 2) and times above 0.";
        var (dw, dc) = (Rule(nameof(WarnDieSpreadC)), Rule(nameof(CriticalDieSpreadC)));
        if (dw.Problem(this) is not null || dc.Problem(this) is not null || CriticalDieSpreadC <= WarnDieSpreadC)
            return $"Die spread: warning must be at least {dw.Min:0} °C and below critical (max {dc.Max:0} °C).";
        return null;
    }
}

/// <summary>
/// One alert's debounce, in its engine's unit (connector frames, or GPU samples): calls at or above a level before it's
/// raised (warning, critical), and calls below it before it clears or steps down. See <see cref="AlertOptions.CriticalFrames"/>.
/// </summary>
public readonly record struct Debounce(int Warn, int Critical, int Clear)
{
    /// <summary>Raised on the first call, cleared on the first call without it.</summary>
    public static readonly Debounce Immediate = new(1, 1, 1);
}

/// <summary>
/// The alerts in force for one GPU: the connector's (<see cref="Connector"/>, per chip frame on the sampler thread) and the
/// GPU's (<see cref="Gpu"/>, per 1 s sample), in one list with one pair of events. Each engine debounces in its own unit.
/// Events are raised on the caller's thread while an internal lock is held: keep handlers short.
/// </summary>
public sealed class AlertEngine
{
    private sealed class State
    {
        public AlertSeverity Active;
        public int WarnScore, CritScore, ClearCount;
        public Alert? Current;
    }

    private readonly Dictionary<string, State> _states = [];
    internal readonly object Lock = new();

    private AlertOptions _options;

    /// <summary>Thresholds; can be replaced at runtime (takes effect from the next frame).</summary>
    public AlertOptions Options
    {
        get { lock (Lock) return _options; }
        set { lock (Lock) _options = value ?? throw new ArgumentNullException(nameof(value)); }
    }

    /// <summary>Raised when an alert appears or changes severity.</summary>
    public event Action<Alert>? Raised;
    /// <summary>Raised with the key of an alert that has cleared.</summary>
    public event Action<string>? Cleared;

    /// <summary>The connector's pins, sensor and frozen-chip check: one call per chip frame or read.</summary>
    public ConnectorAlerts Connector { get; }
    /// <summary>GPU temperatures and fans: one call per GPU sample (~1 s).</summary>
    public GpuAlerts Gpu { get; }

    public AlertEngine(AlertOptions? options = null)
    {
        _options = options ?? new AlertOptions();
        Connector = new ConnectorAlerts(this);
        Gpu = new GpuAlerts(this);
    }

    public IReadOnlyList<Alert> Active
    {
        get { lock (Lock) return _states.Values.Where(s => s.Current is not null).Select(s => s.Current!).OrderByDescending(a => a.Severity).ToList(); }
    }

    internal static AlertSeverity Level(double value, double warn, double critical) =>
        value >= critical ? AlertSeverity.Critical : value >= warn ? AlertSeverity.Warning : AlertSeverity.None;

    /// <summary>Debounced state machine per alert key (see <see cref="AlertOptions.CriticalFrames"/>). Call with <see cref="Lock"/> held.</summary>
    internal void Update(AlertSource source, string key, AlertSeverity sev, string title, string detail, Debounce d, bool cutsPower = false)
    {
        if (!_states.TryGetValue(key, out var s)) _states[key] = s = new State();

        int warnTarget = 2 * d.Warn;
        int critTarget = 2 * d.Critical;
        s.WarnScore = sev >= AlertSeverity.Warning ? Math.Min(s.WarnScore + 2, warnTarget) : Math.Max(s.WarnScore - 1, 0);
        s.CritScore = sev >= AlertSeverity.Critical ? Math.Min(s.CritScore + 2, critTarget) : Math.Max(s.CritScore - 1, 0);

        var reached = s.CritScore >= critTarget ? AlertSeverity.Critical
                    : s.WarnScore >= warnTarget ? AlertSeverity.Warning
                    : AlertSeverity.None;

        if (reached > s.Active)
        {
            s.ClearCount = 0;
            s.Active = reached;
            s.Current = new Alert(key, reached, title, detail, s.Current?.Since ?? DateTime.Now, source, cutsPower);
            Raised?.Invoke(s.Current);
            return;
        }

        if (s.Active == AlertSeverity.None) return;

        if (sev >= s.Active)
        {
            s.ClearCount = 0;
            s.Current = s.Current! with { Detail = detail }; // keep the live value fresh
            return;
        }

        if (++s.ClearCount >= d.Clear)
        {
            s.ClearCount = 0;
            s.Active = sev;
            if (sev == AlertSeverity.None)
            {
                s.Current = null;
                Cleared?.Invoke(key);
            }
            else
            {
                s.Current = s.Current! with { Severity = sev, Detail = detail };
                Raised?.Invoke(s.Current);
            }
        }
    }
}
