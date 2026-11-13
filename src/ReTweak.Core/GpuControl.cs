using ReTweak.Core.Interop;

namespace ReTweak.Core;

/// <summary>
/// The once-a-second control loop for one GPU, shared by the app and the CLI (also on Linux): fan control, the
/// power limit, clock offsets and the emergency power cut. Writing fans, power and clocks needs administrator (Windows) or
/// root (Linux); without it, everything reads and the fans stay with the driver.
/// </summary>
public sealed class GpuControl : IDisposable
{
    private readonly GpuMonitor _monitor;
    private readonly int _gpu;
    private readonly string _gpuName;
    private readonly PowerCuts _cuts = new();
    public static readonly TimeSpan LearnedSaveEvery = TimeSpan.FromMinutes(10);
    private long _nextLearnedSave = Environment.TickCount64 + (long)LearnedSaveEvery.TotalMilliseconds;
    private ulong? _sessionEnergyFirst; // the card's energy counter at this session's first reading (mJ)
    private ulong _sessionEnergyLast;
    private ulong _sessionEnergyBefore; // used before the driver last restarted its counter (mJ)
    /// <summary>Energy the card used since ReTweak started (Wh), from its own counter; null when it has none.</summary>
    public double? SessionEnergyWh => _sessionEnergyFirst is ulong first ? (_sessionEnergyBefore + _sessionEnergyLast - first) / 3.6e6 : null;
    private long _sessionStartedAt;
    private readonly FanMinute _minute = new();
    private readonly CurveMinute _curveMinute = new();
    /// <summary>The learned model against the real temperature, from the model minutes (shown on the dashboard).</summary>
    public ModelAccuracy ModelAccuracy { get; } = new();
    private int? _powerLimitApplied, _coreOffsetApplied, _memoryOffsetApplied;
    private int? _capApplied; // the undervolt's core clock cap as asked for (MHz); 0 removed, null untouched since start
    private int? _capSet;     // the cap the driver got, after clamping to the card's range (MHz)
    private bool _appliedOnce; // the first Apply is the start: values at their defaults leave the card alone then
    /// <summary>A gap this long between ticks (one a second) means the PC slept: the wall clock runs on through sleep, the ticks don't.</summary>
    public static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(30);
    private DateTime? _lastTickUtc;
    private AppSettings _settings = new();
    private int _disposed; // 1 once disposing: the exit hooks run on other threads, a close on the UI thread
    private readonly IDisposable? _claim;

    /// <summary>
    /// Held by the one ReTweak that controls the fans and power (the app, or the CLI's --run / --fan), so two never
    /// fight over them. Per session on Windows, like the app's single-instance lock. System-wide on Linux, where the service
    /// has no session: a lock on a root-only file. A .NET named mutex there is per user and per XDG_RUNTIME_DIR, so a root
    /// shell could claim beside the service (probed, 2026-11-05). In /run itself, because systemd deletes /run/retweak when
    /// the service stops, and the next claim would make a new file beside a holder's. Root-only, or anyone could block the
    /// service by holding a shared lock on it.
    /// </summary>
    public static readonly string ClaimName = OperatingSystem.IsWindows() ? @"Local\ReTweak.Control" : "/run/retweak-control.lock";

    /// <summary>Null if the card reports no fans.</summary>
    public FanController? Fan { get; }
    public static bool CanWrite => Environment.IsPrivilegedProcess;
    /// <summary>False when another ReTweak already controls the fans and power: this one only reads.</summary>
    public bool InControl => _claim is not null;
    public bool EmergencyActive => _cuts.HailMary.Active;
    /// <summary>The connector's alerts, for <see cref="AppSettings.ConnectorPowerCut"/>; null on cards without the pin sensor.</summary>
    public AlertEngine? Connector { get; set; }
    public bool ConnectorCutActive => _cuts.Connector.Active;
    /// <summary>The undervolt's core clock cap this ReTweak has set (MHz), or null: NVML can't read the cap back.</summary>
    public int? CoreClockCap => _capApplied is > 0 ? _capSet : null;
    public double EmergencyWatts { get; private set; }
    public bool EmergencyFailed { get; private set; }

    /// <summary>Something the user should hear about (title, text): the emergency cut and its end.</summary>
    public event Action<string, string>? Notice;
    /// <summary>The emergency cut started or ended.</summary>
    public event Action? EmergencyChanged;

    public GpuControl(GpuMonitor monitor, int gpu)
    {
        _monitor = monitor;
        _gpu = gpu;
        _gpuName = monitor.Gpus[gpu].Name;
        // Unelevated, writes fail anyway: don't take the claim from an elevated copy that can use it.
        if (CanWrite) _claim = TryClaim(ClaimName);
        if (monitor.FanCount(gpu) == 0) return;
        Fan = new FanController(monitor, gpu);
        Fan.Airflow.Load(AirflowStore.Load(_gpuName)); // what Auto learned about this card last time
        Fan.Thermal.Load(AirflowStore.LoadThermal(_gpuName));
        // The correction belongs to the model it corrected: a model that wasn't loaded (a new fan curve) relearns without it.
        if (Fan.Thermal.Samples > 0) Fan.Residual.Load(AirflowStore.LoadResidual(_gpuName));
        var savedCurves = AirflowStore.LoadCurves(_gpuName);
        // Once at Info: none for this GPU (a first start, a new card, a file that couldn't be read) starts every activity
        // from the default curve (review, 2026-11-09).
        if (savedCurves is null) Diag.Info(DiagCategory.Fan, "no learned fan curves loaded; every activity starts from the default curve", new { gpu = _gpuName });
        Fan.LoadCurves(savedCurves, AirflowStore.LoadCurvesInput(_gpuName));
        // Every full tuning window, learned or kept, for fine-tuning from the Info log (asked for 2026-11-09).
        Fan.CurveDecided += d =>
        {
            if (d.Step is double step)
                Diag.Info(DiagCategory.Fan, "curve learned", new
                {
                    activity = d.Activity.ToString(), step, avgC = Math.Round(d.AvgC, 2), targetC = d.TargetC,
                    before = d.Before.Select(p => Math.Round(p, 2)).ToArray(), after = d.After.Select(p => Math.Round(p, 2)).ToArray(),
                });
            else Diag.Info(DiagCategory.Fan, "curve kept", new { activity = d.Activity.ToString(), avgC = Math.Round(d.AvgC, 2), targetC = d.TargetC });
        };
    }

    /// <summary>An offset found on the card at start, to count as applied: null for none (0, or no reading). Public for the simulation.</summary>
    public static int? LeftOnCard(int? onCard, bool ours) => ours && onCard is int o && o != 0 ? o : null;

    /// <summary>Whether to write the power cut this tick: when it starts, and again while it's on but the driver refused it
    /// (it was tried once, and a refusal left full power for the whole emergency, review 2026-11-11). Public for the simulation.</summary>
    public static bool WriteCut(bool cutStarts, bool cutActive, bool lastFailed, bool retryDue) => cutStarts || cutActive && lastFailed && retryDue;
    private long _nextCutRetry; // every 5 s, not every tick: a refusal that lasts was retried and logged each second (review)

    /// <summary>Applies settings live: fan options and the power limit.</summary>
    public void Apply(AppSettings settings)
    {
        // A value you change is written even when it goes back to the default: after a restart, setting an offset to 0
        // used to do nothing (0 at start leaves the card alone), so offsets left by an earlier run couldn't be removed.
        var before = _appliedOnce ? _settings : null;
        // A limit an earlier run held that isn't yours (an activity's, a cut), left by a crash or End task: treat it as
        // ours, so yours goes back even at 100 %, which the start otherwise leaves alone (review, 2026-11-01).
        if (!_appliedOnce && InControl && ReadHeld() is int held) _powerLimitApplied = held;
        // A core offset our undervolt left on the card (its cap's marker says so) is ours: with 0 set, the start left +200
        // there and then took the cap off over it, an overclock (review, 2026-11-11). Known, the 0 is written before the cap
        // comes off. Without our marker it's another tool's, left alone as before.
        if (!_appliedOnce && InControl)
            _coreOffsetApplied = LeftOnCard(_monitor.ClockOffset(_gpu, memory: false)?.Offset, ours: File.Exists(CapHeldFile)) ?? _coreOffsetApplied;
        // A cap an earlier run set stays on the card after exit (until a reboot): with none wanted now (the setting turned off
        // by --set, or in Settings without ReTweak running), remove it at start instead of leaving the card capped.
        bool capMaybeLeft = !_appliedOnce && File.Exists(CapHeldFile);
        _appliedOnce = true;
        _settings = settings;
        ApplyPowerLimit(EffectivePowerLimit(settings, Fan?.SmartProfile));
        // No overclocking, not even for a moment: the cap goes on before a positive core offset and comes off after it,
        // and a positive offset is only written under a cap that's really set (otherwise it'd raise the top clock).
        bool capChanged = before is not null && (before.UndervoltEnabled != settings.UndervoltEnabled || before.CoreClockCapMhz != settings.CoreClockCapMhz
                                                 || (before.CapAtRatedBoost != settings.CapAtRatedBoost && RatedBoost is not null));
        int? wantCap = WantedCap(settings, Fan?.SmartProfile, RatedBoost);
        if (wantCap is int capMhz) ApplyCoreClockCap(capMhz, capChanged);
        // The undervolt's own cap, not just any: the rated-boost cap alone doesn't make a positive offset an undervolt.
        int core = settings.CoreClockOffsetMhz > 0 && !(settings.UndervoltEnabled && _capApplied is > 0) ? 0 : settings.CoreClockOffsetMhz;
        if (core != settings.CoreClockOffsetMhz && InControl)
            Diag.Warn(DiagCategory.Settings, "positive core offset not set: the undervolt's clock cap isn't on", new { mhz = settings.CoreClockOffsetMhz });
        // A positive offset held back for a missing cap is written as 0 even at start: one an earlier run left would run uncapped.
        ApplyClockOffset(memory: false, core, ref _coreOffsetApplied,
                         core != settings.CoreClockOffsetMhz || before is not null && before.CoreClockOffsetMhz != settings.CoreClockOffsetMhz);
        ApplyClockOffset(memory: true, Math.Min(0, settings.MemoryClockOffsetMhz), ref _memoryOffsetApplied,
                         before is not null && before.MemoryClockOffsetMhz != settings.MemoryClockOffsetMhz);
        if (wantCap is null) ApplyCoreClockCap(0, capChanged || capMaybeLeft || (_capApplied is null && File.Exists(CapHeldFile)));
        if (Fan is not null) Fan.Options = settings.Fans;
    }

    /// <summary>One control step. Null when the card has no fans.</summary>
    public FanStatus? Tick(GpuSnapshot s)
    {
        // The exit hooks dispose from other threads: no writes after that. A status, not null: callers read null as no fans.
        if (Volatile.Read(ref _disposed) == 1) return Fan is null ? null : new(Fan.Options.Mode, null, "ReTweak is closing.");
        // No fans (or the driver wouldn't say how many): no fan control, but the connector cut still guards the card.
        if (Fan is null) { if (InControl) PowerGuard(null); return null; }
        var nowUtc = DateTime.UtcNow;
        if (_lastTickUtc is DateTime lastUtc && nowUtc - lastUtc > SleepGap) ReapplyAfterSleep(nowUtc - lastUtc);
        _lastTickUtc = nowUtc;
        if (CanWrite && !InControl)
            return new(Fan.Options.Mode, null, "Another ReTweak is controlling the fans and power; this one only reads. Restart it after that one stops to take over.", AlertSeverity.Warning);
        var fg = Fan.Options.UseForegroundApp ? Foreground.Read() : ForegroundApp.None;
        FanStatus st;
        try { st = Fan.Tick(FanTemps.From(s, fg)); }
        catch (Exception ex)
        {
            // Nothing is controlling the fans now: give them to the driver rather than leave a manual speed.
            Diag.Error(DiagCategory.Fan, "fan control tick failed", ex);
            Fan.ReleaseToDriver();
            st = new(Fan.Options.Mode, null, $"Fan control error: {ex.Message}. The driver has the fans.", AlertSeverity.Warning);
        }
        // The ReTweak driving the card cuts. One without admin rights still runs it when nothing else drives the card, so you
        // hear that a cut was needed and couldn't be made; not beside another ReTweak, whose cut that is (review, 2026-11-03).
        if (InControl || (!CanWrite && !OtherControls())) PowerGuard(st);
        // What you're doing can set its own power limit (Auto, per activity): written when it changes, never during a cut.
        if (!_cuts.Active) ApplyPowerLimit(WantedPowerLimit);
        // And its own undervolt cap: written when it changes (the cap stays set, so a positive offset stays capped).
        // At most every 10 s: a cap the card keeps refusing was written and logged every second (review, 2026-11-02).
        if (Environment.TickCount64 >= _nextCapWrite)
        {
            int? want = WantedCap(_settings, Fan.SmartProfile, RatedBoost);
            // The offset Apply wants on the card: 0 for a positive one without the undervolt (compared with the setting, a
            // refused write of that 0 was never retried, review 2026-11-03).
            int wantOffset = _settings.CoreClockOffsetMhz > 0 && !_settings.UndervoltEnabled ? 0 : _settings.CoreClockOffsetMhz;
            bool offsetHeldBack = wantOffset > 0 && _coreOffsetApplied != wantOffset;
            // A positive offset still on the card after it was lowered (the driver refused the write): retried, never left.
            bool offsetLeft = _coreOffsetApplied > 0 && _coreOffsetApplied != wantOffset;
            // A cap to remove that the driver refused to: retried too (it stays set after exit, until a reboot).
            bool capLeft = want is null && _capApplied > 0;
            if ((want is int w && w != _capApplied) || offsetHeldBack || offsetLeft || capLeft)
            {
                _nextCapWrite = Environment.TickCount64 + 10_000;
                if (want is int capNow) ApplyCoreClockCap(capNow);
                else if (capLeft) ApplyCoreClockCap(0, changed: true);
                // A positive offset held back while the cap was missing (after sleep, a driver reset) goes back on with it.
                if ((offsetHeldBack && _capApplied > 0) || offsetLeft) Apply(_settings);
                // Refused (no clock range, or the driver says no): every 5 minutes, not 10 s, now that it's on by default.
                if ((want is int asked && _capApplied != asked) || (want is null && _capApplied > 0)) _nextCapWrite = Environment.TickCount64 + 300_000;
            }
        }
        // Saved every 10 minutes as well as at exit: a reboot or shutdown ends ReTweak without that, and the thermal model
        // lost two sessions' learning so (6,159 readings back to 507, 2026-10-29).
        if (Environment.TickCount64 >= _nextLearnedSave)
        {
            _nextLearnedSave = Environment.TickCount64 + (long)LearnedSaveEvery.TotalMilliseconds;
            SaveLearned(DiagLevel.Debug);
        }
        if (s.EnergyMillijoules is ulong mj)
        {
            if (_sessionEnergyFirst is null) (_sessionEnergyFirst, _sessionStartedAt) = (mj, Environment.TickCount64);
            else if (mj < _sessionEnergyLast)
            {
                // The driver restarted its counter: keep what was used before it (a reset 2 h into 3 h showed 1 h, review 2026-11-02).
                _sessionEnergyBefore += _sessionEnergyLast - _sessionEnergyFirst.Value;
                _sessionEnergyFirst = mj;
            }
            _sessionEnergyLast = mj;
        }
        CheckDriverErrors(s);
        // Info and up: one summary line a minute, enough to check a tuning without the per-tick Debug log.
        if (Diag.IsOn(DiagLevel.Info))
        {
            var o = Fan.Options;
            double? target = o.Mode != FanMode.Smart ? null : Fan.SmartProfile?.TargetHotspotC; // the one actually used (light-game rule included)
            if (Fan.CurveTick is { } ct
                && _curveMinute.Add(TimeSpan.FromMilliseconds(Environment.TickCount64), ct, st.Percent, Fan.CurveCopy(ct.Activity), _settings.Fans.SmartCurveTopC) is { } curveSummary)
                Diag.Info(DiagCategory.Fan, "curve minute", curveSummary);
            if (_minute.Add(TimeSpan.FromMilliseconds(Environment.TickCount64), s, st, Fan.FailsafeActive, target) is { } summary)
            {
                Diag.Info(DiagCategory.Fan, "minute", summary);
                // The learned model against what happened, so it can be judged from the Info log (the Debug ticks rotate away).
                if (o.Mode == FanMode.Smart && Fan.Thermal.Samples > 0 && summary.PowerAvgW is double w
                    && (s.PowerDefaultLimitWatts ?? s.PowerLimitWatts) is double limitW && limitW > 0)
                {
                    double load = w / limitW;
                    double? steeringC = o.SmartInput == SmartInput.Average ? summary.AverageAvgC : summary.HotspotAvgC ?? summary.CoreAvgC;
                    double? steeringMaxC = o.SmartInput == SmartInput.Average ? summary.AverageMaxC : summary.HotspotMaxC ?? summary.CoreMaxC;
                    // The fan over the whole minute, 0 RPM seconds (driver ticks) counted as 0 %: FanAvg covers only the seconds
                    // ReTweak wrote, and a minute mostly at 0 RPM read 61 % against a temperature set by stopped fans (log, 2026-10-29).
                    double? fanMinute = summary.Ticks == 0 ? null
                        : summary.FanAvg is double fa ? Math.Round(fa * (summary.Ticks - summary.DriverTicks) / summary.Ticks, 1)
                        : summary.DriverTicks == summary.Ticks ? 0 : null;
                    double? steadyC = fanMinute is double fm && Fan.Thermal.SteadyC(load, fm) is double ss ? Math.Round(ss, 1) : null;
                    ModelAccuracy.Add(steadyC, steeringC, steeringMaxC);
                    Diag.Info(DiagCategory.Fan, "model minute", new
                    {
                        on = o.SmartLearnedModel, trusted = Fan.Thermal.Trusted, samples = Fan.Thermal.Samples, roomC = Math.Round(Fan.Thermal.RoomC, 1),
                        targetC = Fan.SmartTargetC, steeringAvgC = steeringC, fanAvg = fanMinute, stoppedSeconds = summary.DriverTicks,
                        fanForTarget = Fan.SmartTargetC is double t && Fan.Thermal.FanFor(load, t) is double f ? Math.Round(f, 1) : (double?)null,
                        steadyAtFanAvgC = steadyC,
                        offByC = ModelAccuracy.MeanAbsC is double e ? Math.Round(e, 1) : (double?)null, steadyMinutes = ModelAccuracy.Count,
                    });
                }
                if (summary.PcieReplaysAdded > 0)
                    Diag.Warn(DiagCategory.Driver, "PCIe link errors", new { added = summary.PcieReplaysAdded, total = summary.PcieReplays,
                        hint = "retried PCIe transfers: check the card's seating, the slot and any riser" });
            }
        }
        return st;
    }

    /// <summary>
    /// After sleep the driver may have put the power limit and clock offsets back to its defaults, and they're only
    /// written when they change, so write them again (harmless if it kept them). A power cut must hold: back to the minimum.
    /// </summary>
    private void ReapplyAfterSleep(TimeSpan asleep)
    {
        Diag.Info(DiagCategory.Settings, "woke from sleep: writing the power limit and clock offsets again", new { asleepSeconds = (int)asleep.TotalSeconds, cut = _cuts.Active });
        _coreOffsetApplied = _memoryOffsetApplied = _capApplied = null;
        // The hour asleep isn't one tick of cooling: the model's next lesson starts from the next reading.
        Fan?.ForgetLastReading();
        if (!_cuts.Active) _powerLimitApplied = null;
        else if (InControl) _monitor.SetPowerLimitPercent(_gpu, 0, out _); // 0 % clamps to the driver's minimum
        Apply(_settings);
    }

    /// <summary>
    /// The power limit to hold now (%): the activity's own, when Auto adapts to what you're doing and that activity's
    /// profile sets one (<see cref="ActivityProfile.PowerLimitPercent"/>); otherwise yours. Activities are only known in Auto.
    /// </summary>
    public static int EffectivePowerLimit(AppSettings s, ActivityProfile? profile) =>
        s.Fans.Mode == FanMode.Smart && s.Fans.AdaptToActivity && profile?.PowerLimitPercent is int p ? p : s.PowerLimitPercent;

    private int WantedPowerLimit => EffectivePowerLimit(_settings, Fan?.SmartProfile);

    /// <summary>
    /// The clock cap to hold now (MHz), or null for none: the undervolt's (or the activity's), and never above the rated
    /// boost while <see cref="AppSettings.CapAtRatedBoost"/> is on and the driver reports it.
    /// </summary>
    public static int? WantedCap(AppSettings s, ActivityProfile? profile, int? ratedBoost)
    {
        int? cap = s.UndervoltEnabled ? EffectiveCap(s, profile) : null;
        if (s.CapAtRatedBoost && ratedBoost is int boost && boost > 0) cap = cap is int c ? Math.Min(c, boost) : boost;
        return cap;
    }

    /// <summary>
    /// Which cap holds the clock, for the dashboard: "undervolt" when the undervolt's (or an activity's) is the lower one,
    /// "rated boost" when the rated-boost cap is; null with no cap set.
    /// </summary>
    public static string? CapSource(AppSettings s, ActivityProfile? profile, int? ratedBoost) =>
        WantedCap(s, profile, ratedBoost) is not int cap ? null
        : s.UndervoltEnabled && EffectiveCap(s, profile) == cap ? "undervolt" : "rated boost";

    /// <summary>The source of the cap the driver last accepted (recorded at that write, not from the settings now, which may
    /// ask for one it refused).</summary>
    public string? CapSourceNow => CoreClockCap is null ? null : _capSource;
    private string? _capSource;

    /// <summary>The card's rated boost clock (MHz), or null where the driver won't say (Linux).</summary>
    public int? RatedBoost => _monitor.RatedCoreClocks(_gpu)?.Boost;

    /// <summary>
    /// The undervolt's clock cap to hold now (MHz): the activity's own, like <see cref="EffectivePowerLimit"/>; otherwise yours.
    /// </summary>
    public static int EffectiveCap(AppSettings s, ActivityProfile? profile) =>
        s.Fans.Mode == FanMode.Smart && s.Fans.AdaptToActivity && profile?.CoreClockCapMhz is int c ? c : s.CoreClockCapMhz;

    private long _nextCapWrite;

    /// <summary>Where a limit this ReTweak holds that isn't yours is recorded (per GPU), for the next start.</summary>
    private string HeldFile => Path.Combine(AppSettings.Folder, $"power-held-{_gpu}.txt");
    /// <summary>There while a clock cap ReTweak set may still be on the card (it outlives the process, not a reboot).</summary>
    private string CapHeldFile => Path.Combine(AppSettings.Folder, $"clock-cap-held-{_gpu}.txt");

    private void RememberCap(bool set)
    {
        try
        {
            if (set) TrustedPaths.WriteFileSafely(CapHeldFile, "1");
            else if (File.Exists(CapHeldFile)) File.Delete(CapHeldFile);
        }
        catch (Exception ex) { Diag.Debug(DiagCategory.Settings, "couldn't record the clock cap", new { ex.Message }); }
    }

    private void RememberHeld(int? percent)
    {
        if (!InControl) return; // the marker belongs to the ReTweak that set the limit
        try
        {
            if (percent is int p) TrustedPaths.WriteFileSafely(HeldFile, p.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else if (File.Exists(HeldFile)) File.Delete(HeldFile);
        }
        // Warn: without it, a cut left by a crash isn't undone at the next start (review, 2026-11-03).
        catch (Exception ex) { Diag.Warn(DiagCategory.Settings, "couldn't record the held power limit", new { ex.Message }); }
    }

    private int? ReadHeld()
    {
        try { return File.Exists(HeldFile) && int.TryParse(File.ReadAllText(HeldFile).Trim(), out int p) && p is >= 0 and <= 200 ? p : null; }
        catch (Exception) { return null; }
    }

    /// <summary>Sets the power limit when it changes. 100 % at startup leaves the card alone (another tool may own it).</summary>
    /// <returns>True when the limit is now as asked (or left alone at the start), false when it couldn't be set.</returns>
    private bool ApplyPowerLimit(int percent)
    {
        percent = Math.Min(percent, AppSettings.PowerLimitMaxPercent); // what the driver write caps it to, so state agrees
        // During a hail-mary or connector cut, a Settings save must not put the power back early: the cut ends by itself.
        if (_cuts.Active || !InControl) return false;
        if (percent == (_powerLimitApplied ?? 100)) return true;
        if (_monitor.PowerLimits(_gpu) is null) return false;
        string? error = _monitor.SetPowerLimitPercent(_gpu, percent, out double watts);
        if (error is null) { _powerLimitApplied = percent; RememberHeld(percent == _settings.PowerLimitPercent ? null : percent); }
        // watts is what the driver got: a % outside its range is clamped (50 % became 250 W, 62.5 %, on an RTX 5080).
        Diag.Write(error is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   error is null ? "power limit set" : "power limit not set", new { percent, watts = Math.Round(watts), error });
        return error is null;
    }

    /// <summary>
    /// Sets the undervolt's core clock cap (the card's lowest clock up to <paramref name="mhz"/>, never above its own top
    /// clock), or removes it with 0. Off at startup leaves the card alone, like the offsets. The cap stays on while a
    /// positive core offset is still set: without it, the offset would overclock.
    /// </summary>
    private void ApplyCoreClockCap(int mhz, bool changed = false)
    {
        if (!InControl || mhz == _capApplied || (_capApplied is null && mhz == 0 && !changed)) return;
        if (mhz == 0)
        {
            if (_coreOffsetApplied > 0)
            {
                Diag.Warn(DiagCategory.Settings, "clock cap kept: a positive core offset is still set", new { offset = _coreOffsetApplied });
                return;
            }
            string? why = _monitor.SetCoreClockCap(_gpu, 0, null);
            if (why is null) { _capApplied = 0; RememberCap(false); }
            Diag.Write(why is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings, why is null ? "clock cap removed" : "clock cap not removed", new { error = why });
            return;
        }
        // An inverted range (top clock under the lowest) made Math.Clamp throw out of Tick: treated as no range.
        if (_monitor.CoreClockRange(_gpu) is not var (min, max) || min > max)
        {
            Diag.Warn(DiagCategory.Settings, "clock cap not set", new { mhz, boostCap = _settings.CapAtRatedBoost, error = "the card doesn't report its clock range" });
            return;
        }
        int cap = Math.Clamp(mhz, min, max);
        string? error = _monitor.SetCoreClockCap(_gpu, min, cap);
        if (error is null) { (_capApplied, _capSet, _capSource) = (mhz, cap, CapSource(_settings, Fan?.SmartProfile, RatedBoost)); RememberCap(true); }
        Diag.Write(error is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   error is null ? "clock cap set" : "clock cap not set",
                   new { mhz, cap, range = $"{min}-{max}", undervolt = _settings.UndervoltEnabled, boostCap = _settings.CapAtRatedBoost, error });
    }

    /// <summary>Sets a clock offset when it changes, clamped to the driver's range. 0 at startup leaves the card alone, like the power limit.</summary>
    private void ApplyClockOffset(bool memory, int mhz, ref int? applied, bool changed = false)
    {
        if (!InControl || mhz == applied || (applied is null && mhz == 0 && !changed)) return;
        string clock = memory ? "memory" : "core";
        if (_monitor.ClockOffset(_gpu, memory) is not var (_, min, max) || min > max) // inverted: Math.Clamp would throw
        {
            Diag.Warn(DiagCategory.Settings, "clock offset not set", new { clock, mhz, error = "not supported on this card" });
            return;
        }
        int set = Math.Clamp(mhz, min, max);
        string? error = _monitor.SetClockOffset(_gpu, memory, set);
        if (error is null) applied = mhz;
        Diag.Write(error is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   error is null ? "clock offset set" : "clock offset not set", new { clock, mhz, set, error });
    }

    /// <summary>
    /// Whether a driver error gets a notification: not one from before this start, only with clock offsets set (the
    /// thing you can change), and at most one per 10 minutes, since a crashing game can repeat the same Xid every second
    /// (all are logged). Public for the simulation.
    /// </summary>
    public static bool NotifyDriverError(bool earlier, int coreOffset, int memoryOffset, TimeSpan now, TimeSpan? lastNotice) =>
        !earlier && (coreOffset != 0 || memoryOffset != 0) && (lastNotice is null || now - lastNotice >= TimeSpan.FromMinutes(10));

    private DateTime _driverErrorsSince = DateTime.UtcNow.AddDays(-1); // the first check also reports the last day's
    private TimeSpan _nextDriverCheck;
    private bool _driverChecked;
    private TimeSpan? _lastDriverNotice;

    /// <summary>
    /// NVIDIA driver errors and resets, logged with the clock offsets and readings at the time: an offset set too high
    /// shows up here first. Linux: NVML's Xid events, every tick. Windows: the System event log, once a minute.
    /// </summary>
    private void CheckDriverErrors(GpuSnapshot s)
    {
        var errors = new List<DriverError>();
        if (OperatingSystem.IsLinux())
            while (_monitor.NextXid(_gpu) is ulong xid) errors.Add(new(DateTime.UtcNow, "Xid", $"Xid {xid}"));
        else if (OperatingSystem.IsWindows() && TimeSpan.FromMilliseconds(Environment.TickCount64) is var now && now >= _nextDriverCheck)
        {
            _nextDriverCheck = now + FanMinute.Length;
            errors = WindowsEventLog.DriverErrorsSince(_driverErrorsSince);
            if (errors.Count > 0) _driverErrorsSince = errors.Max(e => e.Time);
        }
        // Windows' first check looks back a day: those are from before this start, logged but not notified.
        bool earlier = OperatingSystem.IsWindows() && !_driverChecked;
        _driverChecked = true;
        if (errors.Count == 0) return;
        // What ReTweak set when NVML won't say (it often fails around a driver error): read as 0 hid the offset hint.
        int core = _monitor.ClockOffset(_gpu, false)?.Offset ?? _coreOffsetApplied ?? 0,
            memory = _monitor.ClockOffset(_gpu, true)?.Offset ?? _memoryOffsetApplied ?? 0;
        foreach (var e in errors)
            Diag.Write(earlier ? DiagLevel.Info : DiagLevel.Error, DiagCategory.Driver, earlier ? "earlier driver error" : "driver error", new
            {
                time = e.Time.ToLocalTime(), e.Source, e.Detail, coreOffsetMhz = core, memoryOffsetMhz = memory,
                powerLimitPercent = _settings.PowerLimitPercent, coreMhz = s.CoreClockMhz, s.PowerWatts, coreC = s.CoreTempC, s.HotspotC,
            });
        var tick = TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (NotifyDriverError(earlier, core, memory, tick, _lastDriverNotice))
        {
            _lastDriverNotice = tick;
            Notice?.Invoke("ReTweak: NVIDIA driver error",
                // The event log doesn't say which card: with several, it may be another one's.
                $"The driver reported an error ({errors[^1].Source}{(_monitor.Gpus.Count > 1 ? ", on one of your NVIDIA cards" : "")}) " +
                $"with clock offsets set here (core {core:+0;-0}, memory {memory:+0;-0} MHz). " +
                "If games crash or the screen flickers, lower them in Settings → Clocks.");
        }
    }

    /// <summary>Connector alerts that mean too much current, or current going where it shouldn't: a cut helps.</summary>
    public static bool IsConnectorDanger(string key) => key is "imbalance" or "spread" || key.StartsWith("amps:") || key.StartsWith("vlow:");

    /// <summary>
    /// The power cuts (PowerCuts). The hail mary: full fans can't hold a failsafe, so cut the power to the driver's minimum
    /// until it cools. The connector cut (<see cref="AppSettings.ConnectorPowerCut"/>): a critical connector alert, same
    /// cut until the pins have been normal for 60 s; less current is the only thing that helps a pin that's overloaded or
    /// making poor contact. Either cuts; the user's limit comes back only when no cut is left.
    /// </summary>
    private void PowerGuard(FanStatus? st)
    {
        var alert = _settings.ConnectorPowerCut
            ? Connector?.Active.FirstOrDefault(a => a.Severity == AlertSeverity.Critical && IsConnectorDanger(a.Key)) : null;
        var step = _cuts.Update(Fan?.FailsafeActive == true, Fan is not null && st?.Percent >= Fan.Range.Max, alert is not null,
                                TimeSpan.FromMilliseconds(Environment.TickCount64));
        // A restore that failed (the driver refused, or no limits for a tick) is tried again each tick, not just once.
        if (!_cuts.Active && !step.Restore && _powerLimitApplied == 0) ApplyPowerLimit(WantedPowerLimit);
        if (InControl && WriteCut(step.Cut, _cuts.Active, EmergencyFailed, Environment.TickCount64 >= _nextCutRetry))
        {
            bool retry = !step.Cut;
            string? error = _monitor.SetPowerLimitPercent(_gpu, 0, out double watts); // 0 % clamps to the driver's minimum
            EmergencyWatts = watts;
            EmergencyFailed = error is not null;
            if (error is not null) _nextCutRetry = Environment.TickCount64 + 5000;
            // Only once it's really cut: a refused cut counted as one, and the restore said the limit "couldn't be put
            // back yet" when it had never moved (review, 2026-11-11). So the restore puts yours back, even 100 %.
            if (error is null) { _powerLimitApplied = 0; RememberHeld(0); }
            if (retry && error is null)
            {
                Diag.Warn(DiagCategory.Fan, "power cut set on a retry", new { watts = Math.Round(watts) });
                Notice?.Invoke("ReTweak: power cut now in place", $"The power limit is down to {watts:F0} W after the driver refused it at first.");
                EmergencyChanged?.Invoke();
            }
            if (step.HailMary == PowerEmergency.Action.Cut)
            {
                Diag.Warn(DiagCategory.Fan, "emergency power cut", new { watts = Math.Round(watts), error, status = st?.Text });
                Notice?.Invoke("ReTweak: emergency power cut",
                    error is null ? $"Fans are at full speed and still at a failsafe. Power is limited to {watts:F0} W until it cools."
                                  : $"Fans are at full speed and still at a failsafe, and the power limit couldn't be lowered: {error}.");
            }
            if (step.Connector == PowerEmergency.Action.Cut)
            {
                Diag.Warn(DiagCategory.Alert, "connector power cut", new { watts = Math.Round(watts), error, alert = alert?.Title, alert?.Detail });
                Notice?.Invoke("ReTweak: power cut to protect the connector",
                    error is null ? $"{alert?.Title}: {alert?.Detail} Power is limited to {watts:F0} W until the pins are normal again. Check the cable is fully seated."
                                  : $"{alert?.Title}, and the power limit couldn't be lowered: {error}. Stop the load and check the cable.");
            }
        }
        bool restored = step.Restore && ApplyPowerLimit(WantedPowerLimit);
        // Each ending says whether the limit is back: with the other cut still on, it isn't (audit, 2026-10-29); nor when
        // the driver refused it (audit, 2026-11-01), which is tried again each tick.
        string after = restored ? "your power limit is back."
                     : step.Restore ? "your power limit couldn't be put back yet; ReTweak keeps trying."
                     : _cuts.HailMary.Active ? "the power stays cut until the card cools."
                     : "the power stays cut until the connector is normal.";
        if (step.HailMary == PowerEmergency.Action.Restore)
        {
            Diag.Info(DiagCategory.Fan, "emergency power cut over", new { percent = WantedPowerLimit, restored });
            Notice?.Invoke("ReTweak: card cool again", $"Cool again for {PowerEmergency.ReleaseAfter.TotalSeconds:F0} s; {after}");
        }
        if (step.Connector == PowerEmergency.Action.Restore)
        {
            Diag.Info(DiagCategory.Alert, "connector power cut over", new { percent = WantedPowerLimit, restored });
            Notice?.Invoke("ReTweak: connector back to normal", $"The pins were normal for {PowerEmergency.ReleaseAfter.TotalSeconds:F0} s; {after}");
        }
        if (step.HailMary != PowerEmergency.Action.None || step.Connector != PowerEmergency.Action.None) EmergencyChanged?.Invoke();
    }

    /// <summary>
    /// Forgets what Auto learned about this card, here and in the saved files (Settings → Auto), say after a new cooler, a
    /// repaste or a new case: the model and table follow slowly otherwise. The error, or null.
    /// </summary>
    public string? ResetLearned()
    {
        if (Fan is null) return "this card reports no fans";
        // Only the ReTweak driving the fans: another one (an elevated --run, the Linux service with its own root files) keeps
        // its learning in memory and saves it back over a reset made here (review, 2026-11-03).
        if (!InControl) return CanWrite ? "another ReTweak controls the fans (on Linux, the service: its learning is root's own)"
                                        : "this ReTweak isn't controlling the fans (run it as administrator, or root on Linux)";
        Fan.ResetLearning();
        ModelAccuracy.Clear();
        var (airflow, thermal, residual, curves) = Fan.LearnedCopy();
        string? error = AirflowStore.Save(_gpuName, airflow) ?? AirflowStore.SaveThermal(_gpuName, thermal)
                        ?? AirflowStore.SaveResidual(_gpuName, residual) ?? AirflowStore.SaveCurves(_gpuName, curves, input: Fan.CurvesInput);
        Diag.Info(DiagCategory.Fan, "learning reset", new { gpu = _gpuName, error });
        // Forgotten here either way; the files keep the old learning until the next save (every 10 minutes and at exit).
        return error is null ? null : $"it was reset here but not saved ({error}); the next save retries";
    }

    /// <summary>What Auto learned about this card (airflow table, thermal model, its correction), to airflow.json, thermal.json and airflow-residual.json.</summary>
    private void SaveLearned(DiagLevel level = DiagLevel.Info)
    {
        // Only the ReTweak driving the fans: an unelevated window put its stale copy back over the other's learning, and
        // over a reset (review, 2026-11-05).
        if (Fan is null || !InControl) return;
        // Copies under the controller's lock: the exit save can run on another thread while a tick is mid-lesson.
        var (airflow, thermal, residual, curves) = Fan.LearnedCopy();
        AirflowStore.Save(_gpuName, airflow, level);
        AirflowStore.SaveCurves(_gpuName, curves, level, input: Fan.CurvesInput);
        // All of it, empty too: skipping an empty one left the old file to come back at the next start, after a reset whose
        // save failed, or a correction learned against a model that was dropped (review, 2026-11-05).
        AirflowStore.SaveThermal(_gpuName, thermal, level);
        AirflowStore.SaveResidual(_gpuName, residual, level);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // Exiting during a cut, or with an activity's own limit in force: give the user's limit back, or it stays until a
        // reboot (a 100 % setting is left alone at the next start).
        if (InControl && (_cuts.Active || _powerLimitApplied is int held && held != _settings.PowerLimitPercent)
            && _monitor.SetPowerLimitPercent(_gpu, _settings.PowerLimitPercent, out _) is null)
            RememberHeld(null);
        if (_sessionEnergyFirst is ulong first)
            Diag.Info(DiagCategory.App, "session energy", new
            {
                wh = Math.Round((_sessionEnergyBefore + _sessionEnergyLast - first) / 3.6e6, 1),
                minutes = Math.Round((Environment.TickCount64 - _sessionStartedAt) / 60000.0, 1),
            });
        if (CanWrite && !InControl) return; // the fans are the other ReTweak's: don't hand them back under it
        SaveLearned();
        Fan?.Dispose(); // back to the driver's curve before NVML shuts down
        _claim?.Dispose();
    }

    /// <summary>Another process holds the control claim (checked without taking it).</summary>
    internal static bool OtherControls()
    {
        try
        {
            // The Linux lock is root's: the window can't test it, but whoever holds it writes the status every second.
            if (!OperatingSystem.IsWindows()) return ServiceLink.ReadStatus(DateTime.UtcNow) is not null;
            if (!Mutex.TryOpenExisting(ClaimName, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (Exception) { return true; } // exists but not ours to open: someone controls
    }

    /// <param name="name">A mutex name on Windows, the lock file's path elsewhere.</param>
    /// <summary>The control claim, or null if another process holds it. Public for the simulation.</summary>
    public static IDisposable? TryClaim(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            // FileShare.None is flock(LOCK_EX | LOCK_NB) on this handle: the kernel lets go when the process ends, however it ends.
            const UnixFileMode rootOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                if (File.Exists(name)) File.SetUnixFileMode(name, rootOnly); // UnixCreateMode only applies to a new file
                return new FileStream(name, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None, UnixCreateMode = rootOnly,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        Mutex m;
        try { m = new Mutex(false, name); }
        catch (UnauthorizedAccessException) { return null; } // held by a process with rights we lack
        try
        {
            if (m.WaitOne(0)) return new MutexClaim(m);
        }
        catch (AbandonedMutexException) { return new MutexClaim(m); } // its holder died without letting go: ours now
        m.Dispose();
        return null;
    }

    private sealed class MutexClaim(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { } // disposed from another thread (ProcessExit): the exit releases it
            mutex.Dispose();
        }
    }
}
