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
    private bool _disposed;
    private readonly Mutex? _claim;

    /// <summary>
    /// Held by the one ReTweak that controls the fans and power (the app, or the CLI's --run / --fan), so two never
    /// fight over them. Per session on Windows, like the app's single-instance lock; system-wide on Linux, where the
    /// service has no session.
    /// </summary>
    public static readonly string ClaimName = OperatingSystem.IsWindows() ? @"Local\ReTweak.Control" : @"Global\ReTweak.Control";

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
    /// <summary>The undervolt scan changed the core offset (the new settings, saved): the window applies them too.</summary>
    public event Action<AppSettings>? SettingsChanged;

    /// <summary>The guided undervolt scan (<see cref="UndervoltScan"/>), while one runs or until the next starts.</summary>
    public UndervoltScan? Scan { get; private set; }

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
    }

    /// <summary>Applies settings live: fan options and the power limit.</summary>
    public void Apply(AppSettings settings)
    {
        // A value you change is written even when it goes back to the default: after a restart, setting an offset to 0
        // used to do nothing (0 at start leaves the card alone), so offsets left by an earlier run couldn't be removed.
        var before = _appliedOnce ? _settings : null;
        // A limit an earlier run held that isn't yours (an activity's, a cut), left by a crash or End task: treat it as
        // ours, so yours goes back even at 100 %, which the start otherwise leaves alone (review, 2026-11-01).
        if (!_appliedOnce && InControl && ReadHeld() is int held) _powerLimitApplied = held;
        // A scan step the PC didn't survive is in the saved settings: never write it, not even until the back-off at start
        // (ResumeUnfinishedScan) saves the kept one (review, 2026-11-02).
        if (!_appliedOnce && UndervoltScan.Unfinished(remove: false) is { } unfinished && settings.CoreClockOffsetMhz > unfinished.Keep)
            settings = settings with { CoreClockOffsetMhz = unfinished.Keep };
        _appliedOnce = true;
        _settings = settings;
        ApplyPowerLimit(EffectivePowerLimit(settings, Fan?.SmartProfile));
        // No overclocking, not even for a moment: the cap goes on before a positive core offset and comes off after it,
        // and a positive offset is only written under a cap that's really set (otherwise it'd raise the top clock).
        bool capChanged = before is not null && (before.UndervoltEnabled != settings.UndervoltEnabled || before.CoreClockCapMhz != settings.CoreClockCapMhz);
        if (settings.UndervoltEnabled) ApplyCoreClockCap(EffectiveCap(settings, Fan?.SmartProfile, ScanRunning), capChanged);
        int core = settings.CoreClockOffsetMhz > 0 && _capApplied is not > 0 ? 0 : settings.CoreClockOffsetMhz;
        if (core != settings.CoreClockOffsetMhz && InControl)
            Diag.Warn(DiagCategory.Settings, "positive core offset not set: the undervolt's clock cap isn't on", new { mhz = settings.CoreClockOffsetMhz });
        // A positive offset held back for a missing cap is written as 0 even at start: one an earlier run left would run uncapped.
        ApplyClockOffset(memory: false, core, ref _coreOffsetApplied,
                         core != settings.CoreClockOffsetMhz || before is not null && before.CoreClockOffsetMhz != settings.CoreClockOffsetMhz);
        ApplyClockOffset(memory: true, Math.Min(0, settings.MemoryClockOffsetMhz), ref _memoryOffsetApplied,
                         before is not null && before.MemoryClockOffsetMhz != settings.MemoryClockOffsetMhz);
        if (!settings.UndervoltEnabled) ApplyCoreClockCap(0, capChanged);
        if (Fan is not null) Fan.Options = settings.Fans;
    }

    /// <summary>One control step. Null when the card has no fans.</summary>
    public FanStatus? Tick(GpuSnapshot s)
    {
        // No fans (or the driver wouldn't say how many): no fan control, but the connector cut still guards the card.
        if (Fan is null) { if (InControl) PowerGuard(null); return null; }
        var nowUtc = DateTime.UtcNow;
        if (_lastTickUtc is DateTime lastUtc && nowUtc - lastUtc > SleepGap) ReapplyAfterSleep(nowUtc - lastUtc);
        _lastTickUtc = nowUtc;
        if (CanWrite && !InControl)
            return new(Fan.Options.Mode, null, "Another ReTweak is controlling the fans and power; this one only reads.", AlertSeverity.Warning);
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
        PowerGuard(st);
        // What you're doing can set its own power limit (Auto, per activity): written when it changes, never during a cut.
        if (!_cuts.Active) ApplyPowerLimit(WantedPowerLimit);
        // And its own undervolt cap: written when it changes (the cap stays set, so a positive offset stays capped).
        // At most every 10 s: a cap the card keeps refusing was written and logged every second (review, 2026-11-02).
        if (_settings.UndervoltEnabled && Environment.TickCount64 >= _nextCapWrite)
        {
            int want = EffectiveCap(_settings, Fan.SmartProfile, ScanRunning);
            bool offsetHeldBack = _settings.CoreClockOffsetMhz > 0 && _coreOffsetApplied != _settings.CoreClockOffsetMhz;
            if (want != _capApplied || offsetHeldBack)
            {
                _nextCapWrite = Environment.TickCount64 + 10_000;
                ApplyCoreClockCap(want);
                // A positive offset held back while the cap was missing (after sleep, a driver reset) goes back on with it.
                if (offsetHeldBack && _capApplied > 0) Apply(_settings);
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
        var driverErrorAt = CheckDriverErrors(s);
        if (Scan is { Is: UndervoltScan.Phase.Running } scan && InControl)
        {
            // A driver reset may have dropped the cap (NVML can't read it back): send cap and offset again now, cap first,
            // so a positive offset never runs uncapped until the next step (review, 2026-11-01/02).
            if (driverErrorAt is not null)
            {
                (_capApplied, _coreOffsetApplied) = (null, null);
                Apply(_settings);
            }
            // Windows reads the event log once a minute, so one crash's events can land in two reads: the later ones of a
            // crash the scan already acted on mustn't count again (another step down); a new crash still does.
            bool driverError = driverErrorAt > _scanErrorsIgnoredUntil;
            // Changed elsewhere (Settings, the CLI): yours wins, and the scan stops rather than undo it at its next step. A
            // different cap would test the next steps under another clock than the ones before.
            // The card's cap too: if yours couldn't be set (an activity's stayed, or none after a reset), steps would be tested under another.
            if (_settings.CoreClockOffsetMhz != scan.Offset || !_settings.UndervoltEnabled || _settings.CoreClockCapMhz != _scanCap
                || _capApplied != _settings.CoreClockCapMhz)
            {
                scan.Stop(_settings.CoreClockOffsetMhz, _settings.CoreClockOffsetMhz != scan.Offset
                    ? "the core offset was changed elsewhere" : "the undervolt's cap was changed");
                ScanEnded(scan);
            }
            else
            {
            var dt = _lastScanTick is DateTime last ? TimeSpan.FromSeconds(Math.Clamp((nowUtc - last).TotalSeconds, 0, 2)) : TimeSpan.Zero;
            _lastScanTick = nowUtc;
            bool wasHot = scan.TooHot;
            scan.HotLimitC = _settings.ScanHotLimitC; // a limit changed in Settings mid-scan applies at once
            if (scan.Tick(dt, s.GpuUtilization, Fan.FailsafeActive, driverError, s.CoreClockMhz, s.PowerWatts, s.HotspotC ?? s.CoreTempC) is int offset)
                ScanSetOffset(offset);
            if (driverError) (_scanErrorsIgnoredUntil, _scanDriverCrashAt) = (driverErrorAt!.Value + SameCrash, DateTime.UtcNow);
            // Pausing doesn't cool the card (the heat is your load's): say so once each time it goes over.
            if (scan.TooHot && !wasHot)
            {
                Diag.Info(DiagCategory.Settings, "undervolt scan paused: over your limit", new { hotC = scan.HotC, limitC = scan.HotLimitC });
                Notice?.Invoke("ReTweak: undervolt scan paused", $"The card is at {scan.HotC:0} °C, over your scan limit of {scan.HotLimitC:0} °C. " +
                               "Pausing doesn't cool it: lighten or stop your load (a game instead of a stress test), and the scan goes on under the limit.");
            }
            }
        }
        // Info and up: one summary line a minute, enough to check a tuning without the per-tick Debug log.
        if (Diag.IsOn(DiagLevel.Info))
        {
            var o = Fan.Options;
            double? target = o.Mode != FanMode.Smart ? null : Fan.SmartProfile?.TargetHotspotC; // the one actually used (light-game rule included)
            if (_minute.Add(TimeSpan.FromMilliseconds(Environment.TickCount64), s, st, Fan.FailsafeActive, target, CoreClockCap, _coreOffsetApplied) is { } summary)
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
    /// The undervolt's clock cap to hold now (MHz): the activity's own, like <see cref="EffectivePowerLimit"/>; yours while
    /// the scan runs, so every step is tested under the same cap.
    /// </summary>
    public static int EffectiveCap(AppSettings s, ActivityProfile? profile, bool scanning) =>
        !scanning && s.Fans.Mode == FanMode.Smart && s.Fans.AdaptToActivity && profile?.CoreClockCapMhz is int c ? c : s.CoreClockCapMhz;

    private bool ScanRunning => Scan is { Is: UndervoltScan.Phase.Running };
    private long _nextCapWrite;

    /// <summary>Where a limit this ReTweak holds that isn't yours is recorded (per GPU), for the next start.</summary>
    private string HeldFile => Path.Combine(AppSettings.Folder, $"power-held-{_gpu}.txt");

    private void RememberHeld(int? percent)
    {
        try
        {
            if (percent is int p) TrustedPaths.WriteFileSafely(HeldFile, p.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else if (File.Exists(HeldFile)) File.Delete(HeldFile);
        }
        catch (Exception ex) { Diag.Debug(DiagCategory.Settings, "couldn't record the held power limit", new { ex.Message }); }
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

    /// <summary>Sets a clock offset when it changes, clamped to the driver's range. 0 at startup leaves the card alone, like the power limit.</summary>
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
                Diag.Warn(DiagCategory.Settings, "undervolt cap kept: a positive core offset is still set", new { offset = _coreOffsetApplied });
                return;
            }
            string? why = _monitor.SetCoreClockCap(_gpu, 0, null);
            if (why is null) _capApplied = 0;
            Diag.Write(why is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings, why is null ? "undervolt cap removed" : "undervolt cap not removed", new { error = why });
            return;
        }
        if (_monitor.CoreClockRange(_gpu) is not var (min, max))
        {
            Diag.Warn(DiagCategory.Settings, "undervolt cap not set", new { mhz, error = "the card doesn't report its clock range" });
            return;
        }
        int cap = Math.Clamp(mhz, min, max);
        string? error = _monitor.SetCoreClockCap(_gpu, min, cap);
        if (error is null) (_capApplied, _capSet) = (mhz, cap);
        Diag.Write(error is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   error is null ? "undervolt cap set" : "undervolt cap not set", new { mhz, cap, range = $"{min}-{max}", error });
    }

    private void ApplyClockOffset(bool memory, int mhz, ref int? applied, bool changed = false)
    {
        if (!InControl || mhz == applied || (applied is null && mhz == 0 && !changed)) return;
        string clock = memory ? "memory" : "core";
        if (_monitor.ClockOffset(_gpu, memory) is not var (_, min, max))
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
    /// <returns>The newest driver error's time (UTC) when new ones arrived (not ones from before this start), else null.</returns>
    private DateTime? CheckDriverErrors(GpuSnapshot s)
    {
        var errors = new List<DriverError>();
        if (OperatingSystem.IsLinux())
            while (_monitor.NextXid(_gpu) is ulong xid) errors.Add(new(DateTime.UtcNow, "Xid", $"Xid {xid}"));
        else if (OperatingSystem.IsWindows() && TimeSpan.FromMilliseconds(Environment.TickCount64) is var now && now >= _nextDriverCheck)
        {
            // Every 2 s during a scan: a crash read a minute late would be blamed on the coarse step after it (review, 2026-11-02).
            _nextDriverCheck = now + (Scan is { Is: UndervoltScan.Phase.Running } ? TimeSpan.FromSeconds(2) : FanMinute.Length);
            errors = WindowsEventLog.DriverErrorsSince(_driverErrorsSince);
            if (errors.Count > 0) _driverErrorsSince = errors.Max(e => e.Time);
        }
        // Windows' first check looks back a day: those are from before this start, logged but not notified.
        bool earlier = OperatingSystem.IsWindows() && !_driverChecked;
        _driverChecked = true;
        if (errors.Count == 0) return null;
        int core = _monitor.ClockOffset(_gpu, false)?.Offset ?? 0, memory = _monitor.ClockOffset(_gpu, true)?.Offset ?? 0;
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
                $"The driver reported an error ({errors[^1].Source}) with clock offsets set (core {core:+0;-0}, memory {memory:+0;-0} MHz). " +
                "If games crash or the screen flickers, lower them in Settings → Clocks.");
        }
        return earlier ? null : errors.Max(e => e.Time);
    }

    private DateTime? _lastScanTick;
    private DateTime _scanErrorsIgnoredUntil;
    private int _scanCap;
    private DateTime _scanDriverCrashAt;
    // One crash's events land within seconds, and they're read every 2 s during a scan: a longer window would drop a new
    // crash (a game relaunched and crashing again) (review, 2026-11-02).
    private static readonly TimeSpan SameCrash = TimeSpan.FromSeconds(10);
    // "It crashed" this soon after a driver error the scan acted on is most likely that crash, pressed after alt-tabbing back.
    private static readonly TimeSpan ClickSameCrash = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Starts the guided undervolt scan from the core offset now, or says why it can't: it needs control of the card and
    /// the undervolt's clock cap actually set (a positive offset is refused without it).
    /// </summary>
    public string? StartScan()
    {
        if (!InControl) return "ReTweak isn't controlling the card (run it as administrator, and close other ReTweaks)";
        if (!_settings.UndervoltEnabled || _capApplied is not > 0) return "turn on the undervolt (Settings → Clocks) first: the scan raises the offset under its clock cap";
        // The scan always runs under your cap, not an activity's: set it now, or the first tick would stop the scan.
        ApplyCoreClockCap(_settings.CoreClockCapMhz);
        if (_capApplied != _settings.CoreClockCapMhz) return "your undervolt cap couldn't be set (see the diagnostic log)";
        if (Scan is { Is: UndervoltScan.Phase.Running }) return "a scan is already running";
        if (Fan is null) return "this card reports no fans, so ReTweak can't run the scan's checks on it";
        // Only errors from now on count: one from before the start ended a scan at once (review, 2026-11-01).
        _driverErrorsSince = DateTime.UtcNow;
        (_scanErrorsIgnoredUntil, _scanDriverCrashAt) = (default, default); // a window from an earlier scan doesn't carry over
        if (OperatingSystem.IsLinux()) while (_monitor.NextXid(_gpu) is not null) { }
        Scan = new UndervoltScan(_settings.CoreClockOffsetMhz, hotLimitC: _settings.ScanHotLimitC);
        _scanCap = _settings.CoreClockCapMhz;
        _nextDriverCheck = TimeSpan.Zero; // read now, at the scan's cadence from here
        _lastScanTick = null;
        Diag.Info(DiagCategory.Settings, "undervolt scan started", new { offset = Scan.StartOffset, cap = _capSet });
        return null;
    }

    /// <summary>You saw a crash the driver didn't report: coarse, fine-tune from the last step that held; fine, back off and keep.</summary>
    public void ScanCrashed()
    {
        if (Scan is not { Is: UndervoltScan.Phase.Running } scan) return;
        // Counting one crash twice (the driver reported it, then you did) stepped down twice (review, 2026-11-02).
        if (DateTime.UtcNow - _scanDriverCrashAt < ClickSameCrash)
        {
            Notice?.Invoke("ReTweak: undervolt scan", "The NVIDIA driver already reported that crash and the scan stepped down for it. " +
                           "If it crashes again, press It crashed then.");
            _scanDriverCrashAt = default;
            return;
        }
        // The driver's events for the crash you saw may come after this: they mustn't count as another crash.
        _scanErrorsIgnoredUntil = DateTime.UtcNow + SameCrash;
        ScanSetOffset(scan.Crashed());
    }

    /// <summary>Stops the scan and puts the offset back to where it started.</summary>
    public void CancelScan() { if (Scan is { Is: UndervoltScan.Phase.Running } scan) ScanSetOffset(scan.Cancel()); }

    /// <summary>
    /// A scan an earlier run didn't finish (the PC crashed or ReTweak was ended at that step): sets the backed-off offset
    /// and returns the saved settings, or null when there was none. Call once at start, in control.
    /// </summary>
    public AppSettings? ResumeUnfinishedScan()
    {
        if (!InControl || UndervoltScan.Unfinished() is not var (reached, keep, stopped)) return null;
        var updated = AppSettings.Update(x => x with { CoreClockOffsetMhz = keep }, _settings, out string? error);
        Apply(updated);
        // Said from what's set: the change can be refused (the undervolt was turned off since; a positive offset needs it).
        string now = error is null ? $"the core offset is now {keep:+0;-0;0} MHz"
                   : $"it couldn't be set ({error}), so the core offset is {updated.CoreClockOffsetMhz:+0;-0;0} MHz";
        Diag.Warn(DiagCategory.Settings, "undervolt scan didn't finish", new { reached, keep, stopped, error });
        Notice?.Invoke("ReTweak: undervolt scan didn't finish", stopped
            ? $"ReTweak closed during the scan (at {reached:+0;-0;0} MHz): {now}."
            : $"The PC or ReTweak stopped during the scan at {reached:+0;-0;0} MHz, so that may not be stable: {now}.");
        return updated;
    }

    /// <summary>
    /// Sets a scan step (or its end): on the card first, saved only once the card took it. Refused (the undervolt was
    /// turned off: a positive offset needs its cap) or not taken (a driver reset): the scan stops where the card is, and
    /// nothing untested is saved (review, 2026-11-01).
    /// </summary>
    private void ScanSetOffset(int offset)
    {
        var scan = Scan!;
        var previous = _settings;
        var candidate = previous with { CoreClockOffsetMhz = offset };
        string? error = candidate.Problem();
        // Past the driver's range the write is clamped: the card wouldn't hold what's tested and saved.
        if (error is null && _monitor.ClockOffset(_gpu, false) is var (_, min, max) && (offset < min || offset > max))
            error = $"the driver allows {min:+0;-0;0} to {max:+0;-0;0} MHz";
        if (error is null)
        {
            Apply(candidate);
            if (!OffsetTaken(offset, _coreOffsetApplied)) error = "the card didn't take the offset";
        }
        if (error is not null)
        {
            // Never keep the higher one: after a driver error the step being left may be the one that crashed.
            int held = Math.Min(offset, previous.CoreClockOffsetMhz);
            scan.Stop(held, error);
            var kept = AppSettings.Update(x => x with { CoreClockOffsetMhz = held }, previous, out _);
            Apply(kept);
            SettingsChanged?.Invoke(kept);
            ScanEnded(scan);
            return;
        }
        // Changed in the file meanwhile (the CLI's --set): that one wins and the scan stops, rather than overwrite it.
        var saved = AppSettings.Update(x => x.CoreClockOffsetMhz == previous.CoreClockOffsetMhz ? x with { CoreClockOffsetMhz = offset } : x,
                                       candidate, out string? saveError);
        if (saved.CoreClockOffsetMhz != offset)
        {
            Apply(saved);
            scan.Stop(saved.CoreClockOffsetMhz, "the core offset was changed elsewhere");
            SettingsChanged?.Invoke(saved);
            ScanEnded(scan);
            return;
        }
        SettingsChanged?.Invoke(saved);
        Diag.Info(DiagCategory.Settings, "undervolt scan", new { phase = scan.Is.ToString(), offset, scan.Why, scan.Gain, saveError });
        if (scan.Is != UndervoltScan.Phase.Running) ScanEnded(scan);
    }

    /// <summary>
    /// The card holds <paramref name="offset"/>: it was written, or it's 0 and none was ever written (0 at start leaves the
    /// card alone, so nothing is sent). Cancel before the first step asks for +0 and used to read as refused (log,
    /// 2026-11-01). Public for the simulation.
    /// </summary>
    public static bool OffsetTaken(int offset, int? applied) => (applied ?? 0) == offset;

    private void ScanEnded(UndervoltScan scan)
    {
        Diag.Info(DiagCategory.Settings, "undervolt scan ended", new { phase = scan.Is.ToString(), scan.Offset, scan.Why, scan.Gain, Cap = _scanCap });
        Notice?.Invoke("ReTweak: undervolt scan " + (scan.Is == UndervoltScan.Phase.Done ? "done" : "stopped"), scan.Status);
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
        if (step.Cut)
        {
            string? error = _monitor.SetPowerLimitPercent(_gpu, 0, out double watts); // 0 % clamps to the driver's minimum
            EmergencyWatts = watts;
            EmergencyFailed = error is not null;
            _powerLimitApplied = 0; // so the restore always puts the user's limit back, even 100 %
            RememberHeld(0);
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

    /// <summary>What Auto learned about this card (airflow table, thermal model), to airflow.json and thermal.json.</summary>
    private void SaveLearned(DiagLevel level = DiagLevel.Info)
    {
        if (Fan is null) return;
        AirflowStore.Save(_gpuName, Fan.Airflow.Corrections, level);
        if (Fan.Thermal.Samples > 0) AirflowStore.SaveThermal(_gpuName, Fan.Thermal.State, level);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Closing mid-scan: the starting offset goes back now, so an untested step doesn't stay on the card while ReTweak is
        // closed. If the card won't take it, the next start puts it back.
        if (Scan is { Is: UndervoltScan.Phase.Running } running)
        {
            var back = AppSettings.Update(x => x with { CoreClockOffsetMhz = running.StartOffset },
                                          _settings with { CoreClockOffsetMhz = running.StartOffset }, out _);
            Apply(back);
            if (OffsetTaken(running.StartOffset, _coreOffsetApplied)) running.Cancel();
            else running.Suspend();
        }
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
        if (_claim is not null)
        {
            try { _claim.ReleaseMutex(); }
            catch (ApplicationException) { } // disposed from another thread (ProcessExit): the exit releases it
            _claim.Dispose();
        }
    }

    /// <summary>The control claim, or null if another process holds it. Public for the simulation.</summary>
    public static Mutex? TryClaim(string name)
    {
        Mutex m;
        try { m = new Mutex(false, name); }
        catch (UnauthorizedAccessException) { return null; } // held by a process with rights we lack
        try
        {
            if (m.WaitOne(0)) return m;
        }
        catch (AbandonedMutexException) { return m; } // its holder died without letting go: ours now
        m.Dispose();
        return null;
    }
}
