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

    private readonly Func<int, CardWrite> _set;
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
    private object? _lastSmart;      // this tick's controller terms, for the diagnostic log
    private long _ticks;             // ticks so far (any mode)

    /// <summary>Airflow the card needs per power level, learned in Auto; saved in <see cref="LearnedState"/>.</summary>
    public AirflowModel Airflow { get; } = new();
    /// <summary>
    /// What the thermal model gets wrong per power level, learned on top of it while it steers (saved in
    /// <see cref="LearnedState"/>). The model fits one linear heat path; a bursty game's real card ran ~31 %
    /// fan at a temperature the model wanted 50-73 % for, and nothing corrected it: the table doesn't learn while the model
    /// steers, and the integral stops while the fans are pinned at their floor (log, 2026-10-31 to 11-03).
    /// </summary>
    public AirflowModel Residual { get; } = new(maxCorrection: 50);
    /// <summary>Learned whenever Auto writes the fans, used only with <see cref="FanOptions.SmartLearnedModel"/>.</summary>
    public ThermalModel Thermal { get; } = new();
    /// <summary>The learned table, model, correction and curves, copied under the lock (for saving while ticks run).</summary>
    public LearnedState LearnedCopy()
    {
        lock (_gate) return new([.. Airflow.Corrections], Thermal.State, [.. Residual.Corrections],
                                _curves.ToDictionary(c => c.Key, c => c.Value.Percents.ToArray()), CurvesInput,
                                _gameCurves.ToDictionary(c => c.Key, c => c.Value.Percents.ToArray()));
    }

    /// <summary>
    /// What was learned last time, taken by the constructor only: before any <see cref="Options"/>, so the first settings'
    /// Auto input is judged against the input the curves were learned on (SmartOptionsChanged).
    /// </summary>
    private void Load(LearnedState learned)
    {
        Airflow.Load(learned.Airflow);
        Thermal.Load(learned.Thermal);
        // The correction belongs to the model it corrected: a model that wasn't loaded (a new fan curve) relearns without it.
        if (Thermal.Samples > 0) Residual.Load(learned.Residual);
        CurvesInput = learned.CurvesInput;
        // One that breaks the rules stays at the start, and says so.
        foreach (var (activity, points) in learned.Curves ?? new Dictionary<ActivityKind, double[]>())
            if (!CurveFor(activity).Load(points))
                Diag.Warn(DiagCategory.Fan, "a saved fan curve was refused; starting it fresh", new { activity = activity.ToString(), points });
        foreach (var (game, points) in learned.GameCurves ?? new Dictionary<string, double[]>())
            if (!CurveFor(ActivityKind.Gaming, game).Load(points))
                Diag.Warn(DiagCategory.Fan, "a saved fan curve was refused; starting it fresh", new { game, points });
    }

    private readonly Dictionary<ActivityKind, LearnedCurve> _curves = [];
    /// <summary>A recognised game's own curve, by program name (asked for 2026-11-20); other games share Gaming's.</summary>
    private readonly Dictionary<string, LearnedCurve> _gameCurves = new(StringComparer.OrdinalIgnoreCase);
    private IEnumerable<LearnedCurve> AllCurves => _curves.Values.Concat(_gameCurves.Values);
    private int CurveTopPercent(FanOptions o) => Math.Clamp(o.SmartCurveTopPercent, _range.Min, _range.Max);
    /// <summary>The Auto input the curves were learned on (saved with them); null until known (an older file: then the first
    /// settings' input). A different one starts them over.</summary>
    public SmartInput? CurvesInput { get; private set; }

    /// <summary>Auto's learned curve for <paramref name="activity"/>, or for <paramref name="game"/> when one is named (Curve
    /// style), starting from the default on first use.</summary>
    public LearnedCurve CurveFor(ActivityKind activity, string? game = null)
    {
        lock (_gate)
        {
            LearnedCurve New() => new(_range.Min, CurveTopPercent(_options), _options.SmartCurveTopC);
            if (game is not null) return _gameCurves.TryGetValue(game, out var g) ? g : _gameCurves[game] = New();
            if (!_curves.TryGetValue(activity, out var c)) _curves[activity] = c = New();
            return c;
        }
    }

    /// <summary><paramref name="activity"/>'s curve with its own temperatures, copied under the lock (for the status).</summary>
    private CurvePoints CurveNow(ActivityKind activity, string? game)
    {
        lock (_gate)
        {
            var c = CurveFor(activity, game);
            return new([.. c.Temps], [.. c.Percents]);
        }
    }

    /// <summary>After sleep: the next reading isn't one tick after the last, so the model doesn't learn from the gap.</summary>
    public void ForgetLastReading()
    {
        lock (_gate) SmartAfterGap();
    }

    /// <summary>Forgets everything Auto learned about this card: the airflow table, the thermal model, its correction and the curves.</summary>
    public void ResetLearning()
    {
        // Under the gate: an exit on another thread saves the model, and must not save it half cleared.
        lock (_gate)
        {
            Airflow.Clear();
            Residual.Clear();
            Thermal.Reset();
            foreach (var c in AllCurves) c.Reset();
            SmartForget();
        }
    }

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

    /// <param name="learned">What Auto learned about this card last time (<see cref="AirflowStore.Load"/>), or null for nothing.</param>
    public FanController(GpuMonitor monitor, int gpuIndex, LearnedState? learned = null)
        : this(p => monitor.SetFanSpeed(gpuIndex, p), () => monitor.RestoreAutoFans(gpuIndex).Text,
               () => monitor.FanTarget(gpuIndex, 0), monitor.FanSpeedRange(gpuIndex) ?? (0, 100), learned: learned) { }

    /// <summary>For simulations: plug in your own fan writes and, optionally, a clock.</summary>
    public FanController(Func<int, CardWrite> set, Func<string?> restore, Func<int?> readTarget, (int Min, int Max) range,
                         Func<TimeSpan>? clock = null, LearnedState? learned = null)
    {
        _set = set;
        _restore = restore;
        _readTarget = readTarget;
        _range = range;
        var sw = Stopwatch.StartNew();
        _clock = clock ?? (() => sw.Elapsed);
        if (learned is not null) Load(learned);
    }

    public (int Min, int Max) Range => _range;

    /// <summary>A sensor was at its failsafe on the last tick (for <see cref="PowerEmergency"/>).</summary>
    public bool FailsafeActive { get; private set; }
    private FanSensor? _failsafeSensor; // which one, for the status
    // The reading this tick's fans follow and the scale its status is on; null on a tick that returned before reading one.
    private FanInput? _tickInput, _tickAxis;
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
        // A different input: don't average across it. A mode change can be one too (Curve on the core, then Auto on the
        // hotspot): Auto started from the core's value, ~8 °C cool, and 0 RPM could stop the fans on it (review, 2026-11-19).
        if (value.Source != previous.Source || value.Mode != previous.Mode || value.SmartInput != previous.SmartInput)
            (_smoothed, _smartInput) = (null, null);
        if (value.Mode != FanMode.Driver) { _assisting = false; _coolSince = null; }
        // 0 RPM's hysteresis state belongs to the mode that set it: back in Curve at 52 °C it kept the fans off until 53 °C.
        if (value.Mode != previous.Mode || value.ZeroRpm != previous.ZeroRpm) _inZeroRpm = false;
        SmartOptionsChanged(previous, value);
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
            SmartReleased();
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
        // So does everything else the dashboard draws from: the chart's lines, the curve, the profile, the failsafe.
        var st = TickCore(temps);
        st = Status = st with
        {
            ZeroRpmZone = ZeroRpmZone, ZeroRpmStopped = ZeroRpmStopped, FailsafeActive = FailsafeActive,
            Input = _tickInput, Axis = _tickAxis, SmartTargetC = SmartTargetC, ChartTargetC = ChartTargetC, ChartCeilingC = ChartCeilingC,
            CurveActivity = CurveActivity, CurveGame = CurveGame, Profile = SmartProfile, ActivityReason = _activity.Explained,
            // The game by name, busy or light: CurveGame is null for a light one, and a quiet Roblox lobby went unrecorded (bug check).
            Game = _activity.RunningGame ?? _activity.ListedGame, GameClosing = _activity.GameClosing,
            // Only while Auto reads activity: out of Auto the classifier stands still, its last game with it.
            GameRunning = st.Activity != ActivityKind.Unknown && _activity.RunningGame is not null,
            // Also after a refused write or at 0 RPM: the curve Auto holds for the activity, not none (review, 2026-11-09).
            Curve = _options is { Mode: FanMode.Smart, SmartStyle: SmartStyle.Curve } ? CurveNow(CurveActivity, CurveGame) : null,
        };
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
        SmartInputC = null;
        (ChartTargetC, ChartCeilingC) = (null, null); // only a tick that reaches Auto's steering draws them (blocked, no reading: none)
        (_tickInput, _tickAxis) = (null, null);
        // Before any early return: PowerEmergency ends a cut only when this goes false, and a stale "true" left
        // there by an early return kept a cut on for good after a switch to Driver mode (audit, 2026-10-22).
        var tripped = Failsafe(o, temps);
        string? failsafe = tripped?.Text;
        (FailsafeActive, _failsafeSensor) = (tripped is not null, tripped?.Sensor);

        // Before anything that returns early: a fan left at ReTweak's speed is put right whatever else is going on.
        if (_restorePending && _applied is null) Release();
        if (o.Mode == FanMode.Driver && !o.AutoAssist)
        {
            // An assist cut short here isn't resumed when the safety net is turned back on (review, 2026-11-09).
            (_assisting, _coolSince) = (false, null);
            Release();
            return Status = _restorePending ? new(FanMode.Driver, null, NotBackYet, AlertSeverity.Warning, Why: FanWhy.RestoreRefused)
                                            : new(FanMode.Driver, null, "Automatic (driver)");
        }
        // A failsafe retries at once: waiting out the 30 s after a failed write kept the fans off full speed (audit, 2026-11-01).
        if (_blocked is not null && !_blockedByPermission && (now - _blockedAt >= BlockedRetry || failsafe is not null))
        {
            Diag.Info(DiagCategory.Fan, "retrying fan control after a failed write", new { error = _blocked });
            _blocked = null;
        }
        if (_blocked is not null) return Status = BlockedStatus(o, _blocked);

        InputScale? input = o.Mode == FanMode.Smart ? SmartSource(o, temps) : null;
        SmartInputC = input?.Reading;
        var (source, sourceName, sourceInput) = input is { } scale ? (scale.Reading, scale.Name, scale.Kind) : SourceTemp(o, temps);
        // Driver mode's chart is the core's (the driver's own curve reads it); Auto's is its input's, moved in Curve style.
        (_tickInput, _tickAxis) = o.Mode == FanMode.Driver ? ((FanInput?)null, FanInput.Core)
                                : input is { } on ? (on.Kind, on.Axis(o.SmartStyle)) : (sourceInput, sourceInput);
        if (input is { } changed && changed.Kind != _smartInput)
        {
            _smartInput = changed.Kind; // hotspot appeared or vanished: different scale, start over
            _smoothed = null;
            SmartInputChanged();
        }
        if (source is not double raw)
        {
            _smoothed = null;
            SmartNoReading();
            // Whatever reading is left can still demand full speed.
            if (failsafe is not null)
                return Drive(100, jump: true, o, dt) ?? (Status = new(o.Mode, _applied, $"Full speed: {failsafe}", AlertSeverity.Warning,
                                                                      Why: FanWhy.Failsafe, Sensor: _failsafeSensor));
            // Driver mode's safety net needs no core reading: it works from the hotspot and memory too.
            if (o.Mode == FanMode.Driver && (temps.HotspotC ?? temps.MemoryC) is not null) return AutoTick(o, temps, failsafe, now, dt);
            if (++_missedTemps < MissedTempsBeforeRelease || _applied is null) return Status;
            _assisting = false; // don't resume an old assist when readings return
            _coolSince = null;
            Release();
            return Status = new(o.Mode, null, "No temperature reading, so the driver has the fans until it's back.", AlertSeverity.Warning,
                                Why: FanWhy.NoReading);
        }
        _missedTemps = 0;
        // Auto smooths as its active profile is tuned (Idle's Quiet: 4 s), not as the global priority; that profile is
        // chosen in SmartTick, so this tick uses the last one.
        double smoothing = o.Mode == FanMode.Smart ? FanOptions.SmartTuning.For(SmartProfile?.Priority ?? o.SmartPriority).SmoothingSeconds : o.SmoothingSeconds;
        double smooth = _smoothed is double s && smoothing > 0 ? Ema.Next(s, raw, dt, smoothing) : raw;
        _smoothed = smooth;

        if (o.Mode == FanMode.Driver) return AutoTick(o, temps, failsafe, now, dt);
        if (input is { } smartInput) return SmartTick(o, temps, failsafe, smooth, smartInput, now, dt);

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
                    return Status = new(o.Mode, null, $"Zero RPM · {temps.DriverFans} ({sourceName} {smooth:F0} °C; stops below {o.ZeroRpmBelowC:F0} °C, back on at {o.ZeroRpmBelowC + o.HysteresisC:F0} °C)",
                                        SourceTempC: smooth, Why: FanWhy.ZeroRpm);
                }
            }
            target = CurveTarget(o, smooth);
        }

        target = Math.Clamp(target, _range.Min, _range.Max);
        if (Drive(target, jump: failsafe is not null, o, dt) is { } blocked) return blocked;

        string mode = o.Mode == FanMode.Fixed ? "Fixed" : "Curve";
        if (failsafe is not null)
            return Status = new(o.Mode, _applied, $"Full speed: {failsafe}", AlertSeverity.Warning, SourceTempC: smooth,
                                Why: FanWhy.Failsafe, Sensor: _failsafeSensor);
        if (_overrides >= OverridesBeforeWarning)
            return Status = new(o.Mode, _applied, $"{mode} {_applied}%, but another program keeps changing the fans. Close other fan tools.",
                                AlertSeverity.Warning, SourceTempC: smooth, Why: FanWhy.ForeignWriter);
        string ramp = _applied != target ? $" → {target}%" : "";
        return Status = new(o.Mode, _applied, $"{mode} · {_applied}%{ramp} at {sourceName} {smooth:F0} °C", SourceTempC: smooth,
                            Why: o.Mode == FanMode.Fixed ? FanWhy.Fixed : FanWhy.Curve);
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

        if (_set(write) is { Result: not CardWriteResult.Ok } failed)
        {
            string error = failed.Text ?? "fan write failed";
            bool held = _applied is not null || failed.Partial; // before ResetHeld clears it; a half-done write holds some fans
            _blocked = error;
            _blockedByPermission = failed.Result == CardWriteResult.NoPermission;
            _blockedAt = _clock();
            ResetHeld();
            SmartWriteFailed();
            _assisting = false;
            // A multi-fan write can fail halfway; undo the fans that did change. Here only (SetFanSpeed doesn't): an error with
            // fan 1 held at the new speed and fan 2 not left the caller thinking nothing was held (review, 2026-11-09).
            // Only fans ReTweak held "may still be at its speed": going to sleep, every write and restore fails with the fans
            // the driver's already (0 RPM), and that warning showed until the wake (log, 2026-11-28 18:58-19:14).
            _restorePending = _restore() is not null && held;
            if (_restorePending) _restoreRefusedAt = _clock();
            return Status = BlockedStatus(o, error);
        }
        _applied = write;
        _restorePending = false; // the write landed: the fans are ours again
        return null;
    }

    /// <summary>A failed write's status (it stays until the retry): the safety net off in Driver mode, else the driver has the fans.</summary>
    private FanStatus BlockedStatus(FanOptions o, string error) => o.Mode == FanMode.Driver
        ? new(FanMode.Driver, null, $"Automatic (driver). Safety net off: {error}.", AlertSeverity.None, _blockedByPermission, Why: FanWhy.Blocked)
        : new(o.Mode, null, $"Can't set fan speed: {error}. {(_restorePending ? NotBackYet : "Fans are on automatic.")}", AlertSeverity.Warning,
              _blockedByPermission, Why: FanWhy.Blocked);

    private static (double? Temp, string Name, FanInput Input) SourceTemp(FanOptions o, FanTemps t)
    {
        double? wanted = o.Source switch
        {
            FanSource.Hotspot => t.HotspotC,
            FanSource.Memory => t.MemoryC,
            FanSource.Hottest => new[] { t.CoreC, t.HotspotC, t.MemoryC }.Max(),
            _ => t.CoreC,
        };
        // A missing hotspot (no PawnIO, not elevated) or memory sensor falls back to the core.
        return wanted is not null ? (wanted, FanOptions.SourceName(o.Source), FanOptions.InputOf(o.Source)) : (t.CoreC, "core", FanInput.Core);
    }

    private static (string Text, FanSensor Sensor)? Failsafe(FanOptions o, FanTemps t) =>
        t.CoreC >= o.FailsafeTempC ? ($"core {t.CoreC:F0} °C is at the {o.FailsafeTempC:F0} °C failsafe", FanSensor.Core)
        : t.HotspotPeakC >= o.FailsafeHotspotC ? ($"hotspot {t.HotspotPeakC:F0} °C is at the {o.FailsafeHotspotC:F0} °C failsafe", FanSensor.Hotspot)
        : t.MemoryC >= o.FailsafeMemoryC ? ($"memory {t.MemoryC:F0} °C is at the {o.FailsafeMemoryC:F0} °C failsafe", FanSensor.Memory)
        // At their limits too: they only voted, so the fans climbed at the ramp rate from wherever they were (review, 2026-11-11).
        : t.VrmMaxC >= o.VrmLimitC ? ($"VRM {t.VrmMaxC:F0} °C is at its {o.VrmLimitC:F0} °C limit", FanSensor.Vrm)
        : t.MemoryChipMaxC >= o.MemoryChipLimitC ? ($"memory chips {t.MemoryChipMaxC:F0} °C are at their {o.MemoryChipLimitC:F0} °C limit", FanSensor.MemoryChips)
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
