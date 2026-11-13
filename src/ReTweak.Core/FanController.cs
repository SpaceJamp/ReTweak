using System.Diagnostics;

namespace ReTweak.Core;

/// <summary>
/// Drives the fans from <see cref="FanOptions"/>. Call <see cref="Tick"/> about once a second,
/// always from the same thread.
///
/// Safety: anything unexpected hands the fans back to the driver's automatic curve, which
/// is what the card does with no software running. That covers switching to Auto, a lost
/// temperature reading, a failed write and <see cref="Dispose"/>. Every mode that writes goes
/// to full speed at a failsafe temperature, without ramping. A manual speed survives the process
/// being killed, so callers should also dispose on process exit.
/// </summary>
public sealed partial class FanController : IDisposable
{
    // Split by job, same code: Auto's controller in FanController.Smart.cs, the Driver mode's safety net in
    // FanController.Driver.cs, the settings and data types in FanOptions.cs.
    /// <summary>Seconds without a temperature before giving the fans back to the driver.</summary>
    public const int MissedTempsBeforeRelease = 3;
    private const int OverridesBeforeWarning = 3, OverrideWindowTicks = 10;
    private readonly Queue<bool> _recentOverrides = new(); // last few ticks: did another program change the fans?
    /// <summary>The safety net creeps the speed up by this much per second while it's still too hot.</summary>
    private const double AssistCreepPerSecond = 2;

    private readonly Func<int, string?> _set;
    private readonly Func<string?> _restore;
    private bool _restorePending; // the driver refused to take the fans back: they may still be at ReTweak's speed
    private TimeSpan _restoreRefusedAt;
    private const string NotBackYet = "The driver hasn't taken the fans back: they may still be at ReTweak's last speed.";
    private readonly Func<int?> _readTarget;
    private readonly Func<TimeSpan> _clock;
    private readonly (int Min, int Max) _range;

    private FanOptions _options = new();
    private int? _applied;           // speed ReTweak last wrote; null while the driver is in charge
    private double? _commanded;      // ramped speed, unrounded
    private int? _lastTarget;        // curve target, for hysteresis
    private double? _smoothed;       // averaged source temperature
    private TimeSpan? _lastTick;
    private int _missedTemps, _overrides;
    private bool _inZeroRpm, _assisting;
    private double _assistTarget;
    private TimeSpan? _coolSince;
    private double _integral;        // Smart: accumulated correction, % fan
    private bool _smartRunning, _smartIdle;
    private double? _envelope;
    private TimeSpan _envelopeHeldUntil, _powerHeldUntil;
    private bool _loadWasLow;
    private double? _easedTarget;
    private double _easeTo; // the target being eased towards; a new one may start the ease from the temperature
    private bool _wasGaming, _wasLightGame; // last tick's Gaming state, to log light <-> busy switches
    /// <summary>How long a change of target (another activity, or a new setting) takes to arrive in full.</summary>
    public const double TargetEaseSeconds = 20;
    /// <summary>
    /// While gaming or rendering, a high is held this long before a drop starts to count, then eases in over
    /// HeavyEaseDownSeconds (see SmartTick). Without the hold, a 5 s loading screen (~50 W) still eased the fans
    /// 86% → 68% in a real game (log, 2026-10-20); a longer ease alone didn't fix it.
    /// </summary>
    public const double HeavyEaseDownSeconds = 8, HeavyHoldSeconds = 6, HoldBandC = 1.5;
    /// <summary>
    /// Auto keeps the fans where they are until its target moves at least this far. At a steady 310 W the temperature
    /// wanders ~2 °C every 30 s, and following it moved the fans 84 times (88-100%) in 11 minutes (log, 2026-10-27).
    /// The integral still builds on a lasting error, so a real change crosses the band within seconds.
    /// </summary>
    public const int OutputHoldPercent = 5;

    /// <summary>
    /// Auto's output hold: a demand within <see cref="OutputHoldPercent"/> of the held one stays put, except when it reaches
    /// the end of the range the held one isn't at. Held at 97 with the ceiling asking 101.5, the fans never got to 100 % and
    /// "can't hold the ceiling" never showed (review, 2026-11-09); the same at the bottom.
    /// </summary>
    public static bool Holds(double demand, double? held, (int Min, int Max) range) =>
        held is double h && Math.Abs(demand - h) < OutputHoldPercent
        && !(demand >= range.Max && h < range.Max) && !(demand <= range.Min && h > range.Min);
    /// <summary>How much more urgent each °C over the ceiling's start (3 °C below it) is than a °C over the target.</summary>
    public const double CeilingGain = 2;
    private double? _ceilingEnv;
    private TimeSpan _ceilingHeldUntil;
    private double? _heldDemand;
    private TimeSpan? _idleExitAt;
    private string? _smartInput;     // "hotspot" or "core": switching resets the controller
    private object? _lastSmart;      // this tick's controller terms, for the diagnostic log
    private readonly ActivityClassifier _activity = new();
    private readonly Queue<double> _powerTrend = new(); // last few power readings, for look-ahead
    private int _stableTicks;        // consecutive ticks on target, for learning
    private double _leadHold;        // projected power, fading out after a ramp
    private double? _slowPower;      // power averaged over LightPowerSeconds, for the light profiles' load estimate
    /// <summary>How long the light profiles (idle, desktop, video, a light game) average power over for the load estimate.</summary>
    public const double LightPowerSeconds = 20;
    private int _ceilingTicks;       // + seconds over the ceiling at full fans, - seconds under it
    private bool _ceilingWarning;

    /// <summary>Airflow the card needs per power level, learned in Auto; persist it with <see cref="AirflowModel.Corrections"/>.</summary>
    public AirflowModel Airflow { get; } = new();
    /// <summary>
    /// What the thermal model gets wrong per power level, learned on top of it while it steers (persist it with
    /// <see cref="AirflowModel.Corrections"/>). The model fits one linear heat path; a bursty game's real card ran ~31 %
    /// fan at a temperature the model wanted 50-73 % for, and nothing corrected it: the table doesn't learn while the model
    /// steers, and the integral stops while the fans are pinned at their floor (log, 2026-10-31 to 11-03).
    /// </summary>
    public AirflowModel Residual { get; } = new(maxCorrection: 50);
    /// <summary>Forgets everything Auto learned about this card: the airflow table, the thermal model and its correction.</summary>
    /// <summary>The learned table, model and correction, copied under the lock (for saving while ticks run).</summary>
    public (double[] Airflow, ThermalModelState Thermal, double[] Residual, Dictionary<ActivityKind, double[]> Curves) LearnedCopy()
    {
        lock (_gate) return ([.. Airflow.Corrections], Thermal.State, [.. Residual.Corrections],
                             _curves.ToDictionary(c => c.Key, c => c.Value.Percents.ToArray()));
    }

    private readonly Dictionary<ActivityKind, LearnedCurve> _curves = [];
    private int CurveTopPercent(FanOptions o) => Math.Clamp(o.SmartCurveTopPercent, _range.Min, _range.Max);
    /// <summary>The Auto input the curves were learned on (saved with them); null until known (an older file: then the first
    /// settings' input). A different one starts them over.</summary>
    public SmartInput? CurvesInput { get; private set; }

    /// <summary>Curve style: Auto's input smoothed over this long, so steady load gives steady fans (spec, 2026-11-09).</summary>
    public const double CurveSmoothSeconds = 15;
    /// <summary>Without a hotspot the core stands in this much higher: the core-to-average gap in Frostpunk (2026-11-09), and
    /// the core-to-hotspot one Target style uses for hotspot input.</summary>
    public const double CoreToAverageC = 4, CoreToHotspotC = 8;
    public const double CurveWindowSeconds = 180, CurveRampUpPerSecond = 5, CurveRampDownPerSecond = 1.5;
    private double? _curveInputC;
    private ActivityKind? _winActivity;
    private int _winTicks;
    private double _winSeconds, _winTempSum, _winPowerSum;
    private double? _winPowerSmooth; // power over 15 s: per second, a game's swings reset nearly every window (1 in 5 h, log 2026-11-09)
    private bool _curveLimitWas;
    private void ResetWindow(ActivityKind? activity) =>
        (_winActivity, _winTicks, _winSeconds, _winTempSum, _winPowerSum) = (activity, 0, 0, 0, 0);
    /// <summary>The curve's input and window start again: after a gap, a reset, a new scale or another mode.</summary>
    private void RestartCurve() { (_curveInputC, _winPowerSmooth) = (null, null); ResetWindow(null); }

    /// <summary>The last Curve-style tick (null in any other mode or style).</summary>
    public CurveTick? CurveTick { get; private set; }
    /// <summary>Raised at the end of every full tuning window, learned or kept.</summary>
    public event Action<CurveDecision>? CurveDecided;

    /// <summary>Auto's learned curve for <paramref name="activity"/> (Curve style), starting from the default on first use.</summary>
    public LearnedCurve CurveFor(ActivityKind activity)
    {
        lock (_gate)
        {
            if (!_curves.TryGetValue(activity, out var c)) _curves[activity] = c = new LearnedCurve(_range.Min, CurveTopPercent(_options), _options.SmartCurveTopC);
            return c;
        }
    }

    /// <summary>A copy of <paramref name="activity"/>'s points, taken under the lock: for logging and the dashboard, which run
    /// on other threads than the tick that learns into them.</summary>
    public double[] CurveCopy(ActivityKind activity)
    {
        lock (_gate) return [.. CurveFor(activity).Percents];
    }

    /// <summary>The curves saved last time (fan-curves.json). One that breaks the rules stays at the start, and says so.</summary>
    public void LoadCurves(IReadOnlyDictionary<ActivityKind, double[]>? saved, SmartInput? learnedOn = null)
    {
        lock (_gate) CurvesInput = learnedOn ?? CurvesInput;
        if (saved is null) return;
        foreach (var (activity, points) in saved)
            if (!CurveFor(activity).Load(points))
                Diag.Warn(DiagCategory.Fan, "a saved fan curve was refused; starting it fresh", new { activity = activity.ToString(), points });
    }

    /// <summary>After sleep: the next reading isn't one tick after the last, so the model doesn't learn from the gap.</summary>
    public void ForgetLastReading()
    {
        lock (_gate)
        {
            _modelLastC = null;
            // The gap isn't a steady stretch: the curve's input and window start again (spec, 2026-11-09).
            RestartCurve();
        }
    }

    public void ResetLearning()
    {
        // Under the gate: an exit on another thread saves the model, and must not save it half cleared.
        lock (_gate)
        {
            Airflow.Clear();
            Residual.Clear();
            Thermal.Reset();
            foreach (var c in _curves.Values) c.Reset();
            RestartCurve(); // a window filled before the reset would teach the fresh curve
            _modelOffset = 0;
            _modelLastC = null;
            // Start over as at a takeover: the bumpless start puts the integral where the fans are, so clearing the estimate
            // doesn't step them down while the card is hot; nothing learned before is learned into the cleared table.
            (_smartRunning, _stableTicks, _heldDemand) = (false, 0, null);
            _tempTrend = 0;
        }
    }

    /// <summary>Off for the simulation's comparison.</summary>
    public bool LearnResidual { get; set; } = true;
    /// <summary>How fast the correction lowers the estimate while under target (fan % per second); it raises it twice as fast.</summary>
    public const double ResidualDownPerSecond = 0.05;
    private const double TempTrendSeconds = 20, ClimbingCPerSecond = 0.3; // a cold warm-up climbs ~1.5 °C/s until near steady; a game's bursts average under this
    private double _tempTrend;       // the steering temperature's rate of change, averaged over TempTrendSeconds (°C/s)
    /// <summary>Learned whenever Auto writes the fans, used only with <see cref="FanOptions.SmartLearnedModel"/>.</summary>
    public ThermalModel Thermal { get; } = new();
    private double? _modelLastC;     // the steering temperature at the last Auto tick, for the model's rate of change
    private long _ticks, _modelLastTick; // ticks so far (any mode), and the one _modelLastC is from
    /// <summary>The target Auto steers towards right now, on its steering input's scale (before easing); null outside Auto.</summary>
    public double? SmartTargetC { get; private set; }
    /// <summary>Auto's target and hotspot ceiling on the chart's x axis (its input; Curve style's offset without a
    /// hotspot), from its last tick; null outside Auto or without the readings.</summary>
    public double? ChartTargetC { get; private set; }
    public double? ChartCeilingC { get; private set; }
    /// <summary>The activity whose learned curve Auto used on its last tick (Desktop for a light listed game).</summary>
    public ActivityKind CurveActivity { get; private set; }
    private bool _usedModel;         // the model is correcting the table this tick
    private double _modelOffset;     // the model's correction to the table, eased in (fan %)
    private const double ModelEaseSeconds = 120;
    /// <summary>The activity profile Auto used on its last tick (after the light-game rule), or null outside Auto.</summary>
    public ActivityProfile? SmartProfile { get; private set; }
    private string? _blocked;        // write failed; retried after BlockedRetry unless it was a permission error
    private bool _blockedByPermission;
    private TimeSpan _blockedAt;
    private bool _disposed;
    // The UI timer ticks; ProcessExit / UnhandledException dispose from other threads. Without this, a tick
    // in the middle of a write could set the fans again just after Dispose handed them back.
    private readonly Lock _gate = new();
    /// <summary>
    /// A failed write that wasn't about permissions (a driver reset after a TDR or an update) is tried again
    /// after this long, instead of leaving ReTweak off for the rest of the session.
    /// </summary>
    public static readonly TimeSpan BlockedRetry = TimeSpan.FromSeconds(30);

    public FanStatus Status { get; private set; } = new(FanMode.Driver, null, "Automatic (driver)");

    public FanController(GpuMonitor monitor, int gpuIndex)
        : this(p => monitor.SetFanSpeed(gpuIndex, p), () => monitor.RestoreAutoFans(gpuIndex),
               () => monitor.FanTarget(gpuIndex, 0), monitor.FanSpeedRange(gpuIndex) ?? (0, 100)) { }

    /// <summary>For simulations: plug in your own fan writes and, optionally, a clock.</summary>
    public FanController(Func<int, string?> set, Func<string?> restore, Func<int?> readTarget, (int Min, int Max) range,
                         Func<TimeSpan>? clock = null)
    {
        _set = set;
        _restore = restore;
        _readTarget = readTarget;
        _range = range;
        var sw = Stopwatch.StartNew();
        _clock = clock ?? (() => sw.Elapsed);
    }

    public (int Min, int Max) Range => _range;

    /// <summary>A sensor was at its failsafe on the last tick (for <see cref="PowerEmergency"/>).</summary>
    public bool FailsafeActive { get; private set; }
    /// <summary>
    /// 0 RPM as the controller decided it this tick, on its own input's scale: where the fans stop and come back, and whether
    /// they're stopped. Null and false on any tick it doesn't apply (another mode, a game, a failsafe, no reading), so the
    /// dashboard draws the real zone, not one worked out again from the settings (review, 2026-11-09).
    /// </summary>
    public (double StopC, double BackOnC)? ZeroRpmZone { get; private set; }
    public bool ZeroRpmStopped { get; private set; }

    public FanOptions Options
    {
        get => _options;
        set
        {
            lock (_gate) SetOptions(value);
        }
    }

    private void SetOptions(FanOptions value)
    {
        var previous = _options;
        _options = value;
        _blocked = null; // new settings: allow another attempt
        _blockedByPermission = false;
        _overrides = 0;
        _recentOverrides.Clear();
        if (value.Source != previous.Source) _smoothed = null; // a different input: don't average across it
        if (value.Mode != FanMode.Driver) { _assisting = false; _coolSince = null; }
        // 0 RPM's hysteresis state belongs to the mode that set it: back in Curve at 52 °C it kept the fans off until 53 °C.
        if (value.Mode != previous.Mode || value.ZeroRpm != previous.ZeroRpm) _inZeroRpm = false;
        if (value.Mode != FanMode.Smart || value.SmartPriority != previous.SmartPriority) _smartRunning = false;
        if (value.SmartStyle != previous.SmartStyle)
        {
            (_smartRunning, _heldDemand, _curveLimitWas) = (false, null, false);
            RestartCurve();
        }
        // Another mode, or new targets: a window from before would be judged against the wrong target (review, 2026-11-09).
        // By content: every settings save reads the file again, a new dictionary with the same targets (review, 2026-11-09).
        if (value.Mode != previous.Mode || !value.Activities.OrderBy(a => a.Key).SequenceEqual(previous.Activities.OrderBy(a => a.Key))) RestartCurve();
        // The curves map Auto's input to fan %: learned on the hotspot they ran 2-5 °C low against the cooler average
        // until relearned, and the other way too warm. A new input starts them over (review, 2026-11-10).
        // Against the input the curves were learned on, not the previous settings: a change made while nothing ran (--set, the
        // Linux service starting after the window) or lost to a crash before the save still counts (review, 2026-11-10).
        // Only in Auto: the curves aren't in use in another mode, and a test run (--fan 50) is built on the defaults' input.
        if (value.Mode == FanMode.Smart && CurvesInput is SmartInput learnedOn && value.SmartInput != learnedOn)
        {
            foreach (var c in _curves.Values) c.Reset();
            RestartCurve();
            Diag.Info(DiagCategory.Fan, "learned curves reset: Auto's input changed", new { from = learnedOn.ToString(), to = value.SmartInput.ToString() });
        }
        if (value.Mode == FanMode.Smart) CurvesInput = value.SmartInput;
        // A new top point reshapes the curves (asked for 2026-11-12): the learning stays, on the new spacing.
        if (value.SmartCurveTopC != previous.SmartCurveTopC || value.SmartCurveTopPercent != previous.SmartCurveTopPercent)
        {
            foreach (var c in _curves.Values) c.Reshape(CurveTopPercent(value), value.SmartCurveTopC);
            RestartCurve(); // a window so far was judged on the old curve
        }
        if (value.Mode != FanMode.Smart) _smartIdle = false; // back in Auto, 0 RPM is entered by its own rule (60 s guard)
        if (value.Mode != previous.Mode) // entering Auto starts afresh, not from old values: a game's envelope and look-ahead ran the fans high for 20-40 s
        {
            (_easedTarget, _slowPower, _envelope, _leadHold) = (null, null, null, 0);
            (_ceilingEnv, _heldDemand) = (null, null); // Curve style keeps them through a limit trip, not across a mode change
            (_ceilingTicks, _ceilingWarning) = (0, false); // "still over the ceiling" said at 50 °C after a game (review)
            _powerTrend.Clear();
        }
        if (value.Mode != FanMode.Smart) SmartProfile = null; // its power limit applied for a tick on coming back (review, 2026-11-01)
    }

    /// <summary>Runs one control step; with diagnostics on, logs the inputs, internals and the decision.</summary>
    public FanStatus Tick(FanTemps temps)
    {
        lock (_gate) return TickLocked(temps);
    }

    /// <summary>
    /// Hands the fans back to the driver now (its own curve keeps the card safe). For when a tick failed:
    /// a manual speed must not stay stuck while nothing is controlling it.
    /// </summary>
    public void ReleaseToDriver()
    {
        lock (_gate)
        {
            if (_disposed) return;
            (ZeroRpmZone, ZeroRpmStopped) = (null, false);
            Status = Status with { ZeroRpmZone = null, ZeroRpmStopped = false }; // the UI reads the status (review)
            _smartRunning = false;
            _assisting = false;
            Release();
        }
    }

    private FanStatus TickLocked(FanTemps temps)
    {
        var before = Status;
        _lastSmart = null;
        (ZeroRpmZone, ZeroRpmStopped) = (null, false); // set only by a tick that decides 0 RPM
        CurveTick = null; // set only by a Curve-style SmartTick: a stale one kept logging curve minutes in Driver (review)
        // The 0 RPM zone rides in the status the UI reads as one snapshot: read live it could be torn, or mid-tick (review).
        var st = Status = TickCore(temps) with { ZeroRpmZone = ZeroRpmZone, ZeroRpmStopped = ZeroRpmStopped };
        if (Diag.IsOn(DiagLevel.Debug))
            Diag.Debug(DiagCategory.Fan, "tick", new
            {
                mode = _options.Mode.ToString(),
                temps.CoreC, temps.HotspotC, temps.HotspotMaxC, temps.MemoryC, temps.PowerFraction,
                smoothedC = _smoothed,
                written = _applied,
                commanded = _commanded,
                smart = _lastSmart,
                assisting = _assisting,
                zeroRpm = _inZeroRpm,
                overrides = _overrides,
                blocked = _blocked,
                status = st.Text,
            });
        if (st.Mode != before.Mode || st.Assisting != before.Assisting || st.NeedsAdmin != before.NeedsAdmin
            || st.Severity != before.Severity || (st.Percent is null) != (before.Percent is null))
            Diag.Info(DiagCategory.Fan, "fan state changed", new { from = before.Text, to = st.Text, severity = st.Severity.ToString() });
        if (st.Activity != before.Activity)
            Diag.Info(DiagCategory.Fan, "activity changed", new { from = before.Activity.ToString(), to = st.Activity.ToString(), reason = _activity.Reason });
        return st;
    }

    private FanStatus TickCore(FanTemps temps)
    {
        temps = Finite(temps);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var o = _options;
        var now = _clock();
        double dt = _lastTick is TimeSpan last ? Math.Clamp((now - last).TotalSeconds, 0, 5) : 1;
        _lastTick = now;
        _ticks++;
        if (o.Mode != FanMode.Smart) SmartTargetC = null;
        (ChartTargetC, ChartCeilingC) = (null, null); // only a tick that reaches Auto's steering draws them (blocked, no reading: none)
        // Before any early return: PowerEmergency ends a cut only when this goes false, and a stale "true" left
        // there by an early return kept a cut on for good after a switch to Driver mode (audit, 2026-10-22).
        string? failsafe = Failsafe(o, temps);
        FailsafeActive = failsafe is not null;

        // Before anything that returns early: a fan left at ReTweak's speed is put right whatever else is going on.
        if (_restorePending && _applied is null) Release();
        if (o.Mode == FanMode.Driver && !o.AutoAssist)
        {
            // An assist cut short here isn't resumed when the safety net is turned back on (review, 2026-11-09).
            (_assisting, _coolSince) = (false, null);
            Release();
            return Status = _restorePending ? new(FanMode.Driver, null, NotBackYet, AlertSeverity.Warning) : new(FanMode.Driver, null, "Automatic (driver)");
        }
        // A failsafe retries at once: waiting out the 30 s after a failed write kept the fans off full speed (audit, 2026-11-01).
        if (_blocked is not null && !_blockedByPermission && (now - _blockedAt >= BlockedRetry || failsafe is not null))
        {
            Diag.Info(DiagCategory.Fan, "retrying fan control after a failed write", new { error = _blocked });
            _blocked = null;
        }
        if (_blocked is not null)
        {
            return Status = o.Mode == FanMode.Driver
                ? new(FanMode.Driver, null, $"Automatic (driver). Safety net off: {_blocked}.", AlertSeverity.None, _blockedByPermission)
                : new(o.Mode, null, $"Can't set fan speed: {_blocked}. {(_restorePending ? NotBackYet : "Fans are on automatic.")}", AlertSeverity.Warning, _blockedByPermission);
        }

        var (source, sourceName) = o.Mode == FanMode.Smart ? SmartSource(o, temps) : SourceTemp(o, temps);
        if (o.Mode == FanMode.Smart && sourceName != _smartInput)
        {
            _smartInput = sourceName; // hotspot appeared or vanished: different scale, start over
            _smoothed = null;
            _envelope = null;
            _easedTarget = null;
            _smartRunning = false;
            _modelLastC = null;
            RestartCurve();
        }
        if (source is not double raw)
        {
            _smoothed = null;
            RestartCurve();
            // Whatever reading is left can still demand full speed.
            if (failsafe is not null)
                return Drive(100, jump: true, o, dt) ?? (Status = new(o.Mode, _applied, $"Full speed: {failsafe}", AlertSeverity.Warning));
            // Driver mode's safety net needs no core reading: it works from the hotspot and memory too.
            if (o.Mode == FanMode.Driver && (temps.HotspotC ?? temps.MemoryC) is not null) return AutoTick(o, temps, failsafe, now, dt);
            if (++_missedTemps < MissedTempsBeforeRelease || _applied is null) return Status;
            _assisting = false; // don't resume an old assist when readings return
            _coolSince = null;
            Release();
            return Status = new(o.Mode, null, "No temperature reading, so the driver has the fans until it's back.", AlertSeverity.Warning);
        }
        _missedTemps = 0;
        // Auto smooths as its active profile is tuned (Idle's Quiet: 4 s), not as the global priority; that profile is
        // chosen in SmartTick, so this tick uses the last one.
        double smoothing = o.Mode == FanMode.Smart ? FanOptions.SmartTuning.For(SmartProfile?.Priority ?? o.SmartPriority).SmoothingSeconds : o.SmoothingSeconds;
        double smooth = _smoothed is double s && smoothing > 0 ? s + (raw - s) * dt / (smoothing + dt) : raw;
        _smoothed = smooth;

        if (o.Mode == FanMode.Driver) return AutoTick(o, temps, failsafe, now, dt);
        if (o.Mode == FanMode.Smart) return SmartTick(o, temps, failsafe, smooth, sourceName, dt);

        int target;
        if (failsafe is not null) target = 100;
        else if (o.Mode == FanMode.Fixed) target = o.FixedPercent;
        else
        {
            if (o.ZeroRpm)
            {
                _inZeroRpm = _inZeroRpm ? smooth < o.ZeroRpmBelowC + o.HysteresisC : smooth < o.ZeroRpmBelowC;
                (ZeroRpmZone, ZeroRpmStopped) = ((o.ZeroRpmBelowC, o.ZeroRpmBelowC + o.HysteresisC), _inZeroRpm);
                if (_inZeroRpm)
                {
                    Release();
                    return Status = new(o.Mode, null, $"Zero RPM · driver has the fans ({sourceName} {smooth:F0} °C; stops below {o.ZeroRpmBelowC:F0} °C, back on at {o.ZeroRpmBelowC + o.HysteresisC:F0} °C)",
                                        SourceTempC: smooth);
                }
            }
            target = CurveTarget(o, smooth);
        }

        target = Math.Clamp(target, _range.Min, _range.Max);
        if (Drive(target, jump: failsafe is not null, o, dt) is { } blocked) return blocked;

        string mode = o.Mode == FanMode.Fixed ? "Fixed" : "Curve";
        if (failsafe is not null)
            return Status = new(o.Mode, _applied, $"Full speed: {failsafe}", AlertSeverity.Warning, SourceTempC: smooth);
        if (_overrides >= OverridesBeforeWarning)
            return Status = new(o.Mode, _applied, $"{mode} {_applied}%, but another program keeps changing the fans. Close other fan tools.",
                                AlertSeverity.Warning, SourceTempC: smooth);
        string ramp = _applied != target ? $" → {target}%" : "";
        return Status = new(o.Mode, _applied, $"{mode} · {_applied}%{ramp} at {sourceName} {smooth:F0} °C", SourceTempC: smooth);
    }

    /// <summary>Ramps toward <paramref name="target"/> and writes it. Returns a status only if the write failed.</summary>
    private FanStatus? Drive(int target, bool jump, FanOptions o, double dt)
    {
        // Taking over from the driver: start from where it had the fans, not from zero.
        double from = _commanded ?? _readTarget() ?? target;
        double next = target;
        if (!jump)
        {
            if (target > from && o.RampUpPerSecond > 0) next = Math.Min(target, from + o.RampUpPerSecond * dt);
            else if (target < from && o.RampDownPerSecond > 0) next = Math.Max(target, from - o.RampDownPerSecond * dt);
        }
        _commanded = next;
        int write = Math.Clamp((int)Math.Round(next), _range.Min, _range.Max);

        // Re-write if the driver is aiming elsewhere: another program (GPU Tweak III's fan service,
        // Afterburner...) may be fighting over the fans.
        int? driverTarget = _applied is null ? null : _readTarget();
        bool overridden = driverTarget is int d && Math.Abs(d - _applied!.Value) > 2;
        // Count overrides over the last few ticks, not in a row: a tool that fights every other tick
        // (seen in a log: ASUS's fan service setting 0% every ~3 s) never makes three in a row.
        _recentOverrides.Enqueue(overridden);
        while (_recentOverrides.Count > OverrideWindowTicks) _recentOverrides.Dequeue();
        _overrides = _recentOverrides.Count(o => o);
        if (write == _applied && !overridden) return null;

        if (_set(write) is { } error)
        {
            _blocked = error;
            _blockedByPermission = error.Contains("administrator");
            _blockedAt = _clock();
            ResetHeld();
            // Refused: Auto takes over again bumpless when it can write, not on a stale integral (review, 2026-11-03). Not on
            // a short gap in readings: there the integral is still right, and restarting dropped hot fans (review of that).
            _smartRunning = false;
            _assisting = false;
            _restorePending = _restore() is not null; // a multi-fan write can fail halfway; undo the fans that did change
            if (_restorePending) _restoreRefusedAt = _clock();
            return Status = o.Mode == FanMode.Driver
                ? new(FanMode.Driver, null, $"Automatic (driver). Safety net off: {error}.", AlertSeverity.None, _blockedByPermission)
                : new(o.Mode, null, $"Can't set fan speed: {error}. {(_restorePending ? NotBackYet : "Fans are on automatic.")}", AlertSeverity.Warning, _blockedByPermission);
        }
        _applied = write;
        _restorePending = false; // the write landed: the fans are ours again
        return null;
    }

    private static (double? Temp, string Name) SourceTemp(FanOptions o, FanTemps t)
    {
        double? wanted = o.Source switch
        {
            FanSource.Hotspot => t.HotspotC,
            FanSource.Memory => t.MemoryC,
            FanSource.Hottest => new[] { t.CoreC, t.HotspotC, t.MemoryC }.Max(),
            _ => t.CoreC,
        };
        // A missing hotspot (no PawnIO, not elevated) or memory sensor falls back to the core.
        return wanted is not null ? (wanted, FanOptions.SourceName(o.Source)) : (t.CoreC, "core");
    }

    private static string? Failsafe(FanOptions o, FanTemps t) =>
        t.CoreC >= o.FailsafeTempC ? $"core {t.CoreC:F0} °C is at the {o.FailsafeTempC:F0} °C failsafe"
        : t.HotspotPeakC >= o.FailsafeHotspotC ? $"hotspot {t.HotspotPeakC:F0} °C is at the {o.FailsafeHotspotC:F0} °C failsafe"
        : t.MemoryC >= o.FailsafeMemoryC ? $"memory {t.MemoryC:F0} °C is at the {o.FailsafeMemoryC:F0} °C failsafe"
        // At their limits too: they only voted, so the fans climbed at the ramp rate from wherever they were (review, 2026-11-11).
        : t.VrmMaxC >= o.VrmLimitC ? $"VRM {t.VrmMaxC:F0} °C is at its {o.VrmLimitC:F0} °C limit"
        : t.MemoryChipMaxC >= o.MemoryChipLimitC ? $"memory chips {t.MemoryChipMaxC:F0} °C are at their {o.MemoryChipLimitC:F0} °C limit"
        : null;

    /// <summary>A reading that isn't a number counts as none: NaN slipped past the null checks, stuck in the smoothing for good
    /// and never tripped a failsafe (every comparison with NaN is false) (review, 2026-11-11).</summary>
    private static FanTemps Finite(FanTemps t)
    {
        static double? F(double? v) => v is double d && double.IsFinite(d) ? d : null;
        return t with { CoreC = F(t.CoreC), HotspotC = F(t.HotspotC), MemoryC = F(t.MemoryC), HotspotMaxC = F(t.HotspotMaxC),
                        PowerFraction = F(t.PowerFraction), MemoryChipMaxC = F(t.MemoryChipMaxC), VrmMaxC = F(t.VrmMaxC) };
    }

    /// <summary>Speeds up right away; slows down only once the curve still allows it <see cref="FanOptions.HysteresisC"/> warmer.</summary>
    private int CurveTarget(FanOptions o, double temp)
    {
        int up = o.CurvePercent(temp);
        int target = _lastTarget is not int current || up >= current ? up
                   : Math.Max(up, Math.Min(current, o.CurvePercent(temp + o.HysteresisC)));
        _lastTarget = target;
        return target;
    }

    private void ResetHeld()
    {
        _applied = null;
        _commanded = null;
        _lastTarget = null;
        _overrides = 0;
        _recentOverrides.Clear();
    }

    /// <summary>Gives the fans back to the driver if ReTweak holds them.</summary>
    private void Release(bool now = false)
    {
        // Refused (a driver reset, say): tried again every BlockedRetry, or a 60 % fan just stayed there. A refused one is
        // not asked again each tick, except at exit (now) when it's the last chance.
        bool held = _applied is not null || (_restorePending && (now || _clock() - _restoreRefusedAt >= BlockedRetry));
        ResetHeld();
        if (!held) return;
        _restorePending = _restore() is not null;
        if (_restorePending) _restoreRefusedAt = _clock();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Release(now: true);
        }
    }
}
