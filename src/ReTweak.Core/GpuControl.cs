using ReTweak.Core.Interop;

namespace ReTweak.Core;

/// <summary>
/// The once-a-second control loop for one GPU, shared by the app and the CLI (also on Linux): fan control, the
/// power limit, clock offsets and the emergency power cut. Writing fans, power and clocks needs administrator (Windows) or
/// root (Linux); without it, everything reads and the fans stay with the driver.
/// </summary>
public sealed class GpuControl : IDisposable
{
    private readonly ICard _card;
    private readonly PowerCuts _cuts = new();
    private readonly PowerLimitKnob _power;
    private readonly ClockKnobs _clocks;
    private readonly LearnedKeeper? _learned;
    private readonly FanMinuteLog? _minuteLog;
    private readonly FanWear? _fanWear;
    private bool _fanWearShown;
    private readonly GameSessions? _sessions;
    /// <summary>The games played on this card, newest first (empty without fans: Auto finds the games).</summary>
    public IReadOnlyList<GameSession> GameSessions => _sessions?.All ?? [];
    /// <summary>The game being played now, once it's a minute in; else null.</summary>
    public GameSession? Playing => _sessions?.Playing;
    private readonly SessionEnergy _energy = new();
    private readonly DriverErrorWatch _driverErrors;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _ticks;
    private readonly Func<bool> _shutdown; // the last resort's Windows shutdown; the simulation's own
    /// <summary>Energy the card used since ReTweak started (Wh), from its own counter; null when it has none.</summary>
    public double? SessionEnergyWh => _energy.Wh;
    /// <summary>The learned model against the real temperature, from the model minutes (shown on the dashboard).</summary>
    public ModelAccuracy ModelAccuracy { get; } = new();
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
    public static bool CanWrite => TrustedPaths.IsElevated;
    /// <summary>False when another ReTweak already controls the fans and power: this one only reads.</summary>
    public bool InControl => _claim is not null;
    public bool EmergencyActive => _cuts.HailMary.Active;
    /// <summary>The card's alerts: the connector's, for <see cref="AppSettings.ConnectorPowerCut"/>, and the fans', for the fan cut.</summary>
    public AlertEngine? Connector { get; set; }
    public bool ConnectorCutActive => _cuts.Connector.Active;
    /// <summary>The undervolt's core clock cap this ReTweak has set (MHz), or null: NVML can't read the cap back.</summary>
    public int? CoreClockCap => _clocks.Cap.OnCard;
    public double EmergencyWatts => _power.CutWatts;
    public bool EmergencyFailed => _power.CutFailed;

    /// <summary>Something the user should hear about (title, text): the emergency cut and its end.</summary>
    public event Action<string, string>? Notice;
    /// <summary>The emergency cut started or ended.</summary>
    public event Action? EmergencyChanged;

    public GpuControl(GpuMonitor monitor, int gpu)
        : this(new MonitorCard(monitor, gpu),
               // Unelevated, writes fail anyway: don't take the claim from an elevated copy that can use it.
               CanWrite ? TryClaim(ClaimName) : null,
               monitor.FanCount(gpu) == 0 ? null : new FanController(monitor, gpu, LearnedKeeper.Load(monitor.Gpus[gpu].Name))) { }

    /// <summary>
    /// For the simulation: a card and fans of its own (null for none), the claim (null: another ReTweak has it), the folder
    /// for the marker files and the learned data (null: <see cref="AppSettings.Folder"/>), and clocks of its own.
    /// </summary>
    public GpuControl(ICard card, IDisposable? claim, FanController? fan, string? folder = null,
                      Func<DateTime>? utcNow = null, Func<long>? ticks = null, Func<DateTime, List<DriverError>>? eventLog = null,
                      Func<bool>? shutdown = null)
    {
        _card = card;
        _shutdown = shutdown ?? ShutDownWindows;
        _claim = claim;
        Fan = fan;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _ticks = ticks ?? (() => Environment.TickCount64);
        // Per GPU: where a limit this ReTweak holds that isn't yours is recorded, for the next start; and the marker that is
        // there while a clock cap ReTweak set may still be on the card (it outlives the process, not a reboot).
        _power = new(card, Path.Combine(folder ?? AppSettings.Folder, $"power-held-{card.Index}.txt"), InControl, _ticks);
        _clocks = new(card, Path.Combine(folder ?? AppSettings.Folder, $"clock-cap-held-{card.Index}.txt"), InControl, _ticks);
        _driverErrors = new(card, _ticks, eventLog);
        if (fan is null) return;
        _learned = new(card.Name, fan, _ticks, folder);
        _minuteLog = new(fan, ModelAccuracy);
        _fanWear = new(card.Name, folder);
        _sessions = new(card.Name, folder);
    }

    /// <summary>Applies settings live: fan options and the power limit.</summary>
    public void Apply(AppSettings settings)
    {
        // A value you change is written even when it goes back to the default: after a restart, setting an offset to 0
        // used to do nothing (0 at start leaves the card alone), so offsets left by an earlier run couldn't be removed.
        var before = _appliedOnce ? _settings : null;
        if (!_appliedOnce)
        {
            _power.AdoptHeld();
            _clocks.Adopt();
        }
        _appliedOnce = true;
        _settings = settings;
        HoldPower(WantedPowerLimit);
        _clocks.Apply(settings, before, WantedCapNow, CapSourceNowFor, RatedBoost is not null);
        if (Fan is not null) Fan.Options = settings.Fans;
    }

    /// <summary>One control step. Null when the card has no fans.</summary>
    public FanStatus? Tick(GpuSnapshot s)
    {
        // The exit hooks dispose from other threads: no writes after that. A status, not null: callers read null as no fans.
        if (Volatile.Read(ref _disposed) == 1) return Fan is null ? null : new(Fan.Options.Mode, null, "ReTweak is closing.", Why: FanWhy.NotControlling);
        // Fanless too: the sleep re-apply, the cap retries and the driver-error checks are the card's, not the fans'.
        var nowUtc = _utcNow();
        if (_lastTickUtc is DateTime lastUtc && nowUtc - lastUtc > SleepGap) ReapplyAfterSleep(nowUtc - lastUtc);
        _lastTickUtc = nowUtc;
        if (CanWrite && !InControl)
            return Fan is null ? null
                : new(Fan.Options.Mode, null, "Another ReTweak is controlling the fans and power; this one only reads. Restart it after that one stops to take over.", AlertSeverity.Warning,
                      Why: FanWhy.NotControlling);
        FanStatus? st = Fan is null ? null : FanTick(s, Fan);
        // Only the ReTweak driving the fans keeps them, as with the learning: two would write over each other's file.
        if (InControl && st is not null && _sessions?.Add(nowUtc.ToLocalTime(), st.Activity == ActivityKind.Gaming || st.GameRunning, st.Game, s, st.Percent, st.GameClosing) is { } played)
            Notice?.Invoke($"ReTweak: {played.Game} closed", Core.GameSessions.Describe(played));
        // The ReTweak driving the card cuts. One without admin rights still runs it when nothing else drives the card, so you
        // hear that a cut was needed and couldn't be made; not beside another ReTweak, whose cut that is (review, 2026-11-03).
        // No fans (or the driver wouldn't say how many): no fan control, but the connector cut still guards the card.
        if (InControl || (Fan is not null && !CanWrite && !OtherControls())) PowerGuard(st);
        // What you're doing can set its own power limit (Auto, per activity): written when it changes, never during a cut.
        HoldPower(WantedPowerLimit);
        // And its own undervolt cap: written when it changes (the cap stays set, so a positive offset stays capped).
        _clocks.Retry(_settings, WantedCapNow, CapSourceNowFor);
        // Only the ReTweak driving the fans saves: another one put its stale copy over the other's learning (review, 2026-11-05).
        if (InControl) _learned?.Tick();
        _energy.Add(s.EnergyMillijoules, _ticks());
        if (_driverErrors.Check(s, _clocks.Core.Applied, _clocks.Memory.Applied, _settings.PowerLimitPercent) is var (title, text))
            Notice?.Invoke(title, text);
        var minute = st is null ? null : _minuteLog!.Add(TimeSpan.FromMilliseconds(_ticks()), s, st);
        // Only the ReTweak driving the fans keeps their trend, as with the learning; a warning from earlier days at the first tick.
        if (InControl && _fanWear is not null && Connector is not null)
        {
            var today = DateOnly.FromDateTime(nowUtc.ToLocalTime());
            if (minute is not null && _fanWear.Add(minute, today) || !_fanWearShown) Connector.Gpu.FanWear(_fanWear.Check(today));
            _fanWearShown = true;
        }
        return st;
    }

    private static FanStatus FanTick(GpuSnapshot s, FanController fan)
    {
        var fg = fan.Options.UseForegroundApp ? Foreground.Read() : ForegroundApp.None;
        var running = fan.Options.UseForegroundApp ? Foreground.Running() : null; // the same switch: which programs run is as private
        try { return fan.Tick(FanTemps.From(s, fg, running)); }
        catch (Exception ex)
        {
            // Nothing is controlling the fans now: give them to the driver rather than leave a manual speed.
            Diag.Error(DiagCategory.Fan, "fan control tick failed", ex);
            fan.ReleaseToDriver();
            return new(fan.Options.Mode, null, $"Fan control error: {ex.Message}. The driver has the fans.", AlertSeverity.Warning);
        }
    }

    /// <summary>
    /// After sleep the driver may have put the power limit and clock offsets back to its defaults, and they're only
    /// written when they change, so write them again (harmless if it kept them). A power cut must hold: back to the minimum.
    /// </summary>
    private void ReapplyAfterSleep(TimeSpan asleep)
    {
        Diag.Info(DiagCategory.Settings, "woke from sleep: writing the power limit and clock offsets again", new { asleepSeconds = (int)asleep.TotalSeconds, cut = _cuts.Active });
        _clocks.AfterSleep();
        // The hour asleep isn't one tick of cooling: the model's next lesson starts from the next reading.
        Fan?.ForgetLastReading();
        _power.AfterSleep(_cuts.Active);
        Apply(_settings);
    }

    /// <summary>The power limit, unless a cut holds it: during a hail-mary or connector cut, a Settings save must not put the
    /// power back early (the cut ends by itself). True when it's now as asked.</summary>
    private bool HoldPower(int percent) => !_cuts.Active && _power.Hold(percent, _settings.PowerLimitPercent);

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

    // During the fan cut, capped at PowerCuts.FanCutCapMhz too; Retry writes a changed cap within 10 s, and the usual one back after.
    private int? WantedCapNow => WantedCap(_settings, Fan?.SmartProfile, RatedBoost) is var cap && _cuts.Fan.Active
        ? Math.Min(cap ?? PowerCuts.FanCutCapMhz, PowerCuts.FanCutCapMhz) : cap;

    /// <summary>
    /// Which cap holds the clock, for the dashboard: "undervolt" when the undervolt's (or an activity's) is the lower one,
    /// "rated boost" when the rated-boost cap is; null with no cap set.
    /// </summary>
    public static string? CapSource(AppSettings s, ActivityProfile? profile, int? ratedBoost) =>
        WantedCap(s, profile, ratedBoost) is not int cap ? null
        : s.UndervoltEnabled && EffectiveCap(s, profile) == cap ? "undervolt" : "rated boost";

    private string? CapSourceNowFor => CapSource(_settings, Fan?.SmartProfile, RatedBoost);

    /// <summary>The source of the cap the driver last accepted (recorded at that write, not from the settings now, which may
    /// ask for one it refused).</summary>
    public string? CapSourceNow => CoreClockCap is null ? null : _clocks.Cap.Source;

    /// <summary>The card's rated boost clock (MHz), or null where the driver won't say (Linux).</summary>
    public int? RatedBoost => _card.RatedBoost;

    /// <summary>
    /// The undervolt's clock cap to hold now (MHz): the activity's own, like <see cref="EffectivePowerLimit"/>; otherwise yours.
    /// </summary>
    public static int EffectiveCap(AppSettings s, ActivityProfile? profile) =>
        s.Fans.Mode == FanMode.Smart && s.Fans.AdaptToActivity && profile?.CoreClockCapMhz is int c ? c : s.CoreClockCapMhz;

    /// <summary>
    /// The power cuts (PowerCuts). The hail mary: full fans can't hold a failsafe, so cut the power to the driver's minimum
    /// until it cools. The connector cut (<see cref="AppSettings.ConnectorPowerCut"/>): a critical connector alert, same
    /// cut until the pins have been normal for 60 s; less current is the only thing that helps a pin that's overloaded or
    /// making poor contact. Either cuts; the user's limit comes back only when no cut is left.
    /// </summary>
    private void PowerGuard(FanStatus? st)
    {
        var alert = _settings.ConnectorPowerCut
            ? Connector?.Active.FirstOrDefault(a => a.Severity == AlertSeverity.Critical && a.CutsPower) : null;
        // A fan stopped or far behind the other: worn bearings went on two of an RTX 5080 Astral's fans (2026-12-03).
        var fanAlert = Connector?.Active.FirstOrDefault(a => a.Source == AlertSource.Fan);
        var now = TimeSpan.FromMilliseconds(_ticks());
        var step = _cuts.Update(Fan?.FailsafeActive == true, Fan is not null && st?.Percent >= Fan.Range.Max, alert is not null,
                                now, fanFailing: fanAlert is not null);
        LastResort(now);
        // A restore that failed (the driver refused, or no limits for a tick) is tried again each tick, not just once.
        if (!_cuts.Active && !step.Restore && _power.CutOnCard) HoldPower(WantedPowerLimit);
        if (_power.Cut(step.Cut, _cuts.Active) is { } cut)
        {
            bool retry = !step.Cut;
            string? error = cut.Text;
            double watts = _power.CutWatts;
            if (retry && cut.IsOk)
            {
                Diag.Warn(DiagCategory.Fan, "power cut set on a retry", new { watts = Math.Round(watts) });
                Notice?.Invoke("ReTweak: power cut now in place", $"The power limit is down to {watts:F0} W after the driver refused it at first.");
                EmergencyChanged?.Invoke();
            }
            if (step.HailMary == PowerEmergency.Action.Cut)
            {
                Diag.Warn(DiagCategory.Fan, "emergency power cut", new { watts = Math.Round(watts), error, status = st?.Text });
                Notice?.Invoke("ReTweak: emergency power cut",
                    cut.IsOk ? $"Fans are at full speed and still at a failsafe. Power is limited to {watts:F0} W until it cools."
                             : $"Fans are at full speed and still at a failsafe, and the power limit couldn't be lowered: {error}.");
            }
            if (step.Connector == PowerEmergency.Action.Cut)
            {
                Diag.Warn(DiagCategory.Alert, "connector power cut", new { watts = Math.Round(watts), error, alert = alert?.Title, alert?.Detail });
                Notice?.Invoke("ReTweak: power cut to protect the connector",
                    cut.IsOk ? $"{alert?.Title}: {alert?.Detail} Power is limited to {watts:F0} W until the pins are normal again. Check the cable is fully seated."
                             : $"{alert?.Title}, and the power limit couldn't be lowered: {error}. Stop the load and check the cable.");
            }
            if (step.Fan == PowerEmergency.Action.Cut)
            {
                Diag.Warn(DiagCategory.Fan, "fan failure power cut", new { watts = Math.Round(watts), error, alert = fanAlert?.Title, capMhz = PowerCuts.FanCutCapMhz });
                Notice?.Invoke("ReTweak: power cut, a fan is failing",
                    $"{fanAlert?.Title}. " + (cut.IsOk ? $"Power is limited to {watts:F0} W and the core clock to {PowerCuts.FanCutCapMhz} MHz until it reads normally."
                                                      : $"The power limit couldn't be lowered ({error}); the core clock is capped at {PowerCuts.FanCutCapMhz} MHz.") +
                    " Check the fans.");
            }
        }
        // A cut that never landed (refused, or no rights) left your limit where it was: it's back, not "couldn't be put back".
        bool restored = step.Restore && (!_power.CutOnCard || HoldPower(WantedPowerLimit));
        // Each ending says whether the limit is back: with the other cut still on, it isn't (audit, 2026-10-29); nor when
        // the driver refused it (audit, 2026-11-01), which is tried again each tick.
        string after = restored ? "your power limit is back."
                     : step.Restore ? "your power limit couldn't be put back yet; ReTweak keeps trying."
                     : _cuts.HailMary.Active ? "the power stays cut until the card cools."
                     : _cuts.Fan.Active ? "the power stays cut until the fans read normally."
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
        if (step.Fan == PowerEmergency.Action.Restore)
        {
            Diag.Info(DiagCategory.Fan, "fan failure power cut over", new { percent = WantedPowerLimit, restored });
            Notice?.Invoke("ReTweak: fans reading normally", $"The fans read normally for {PowerEmergency.ReleaseAfter.TotalSeconds:F0} s; {after} The clock cap goes back too.");
        }
        if (step.HailMary != PowerEmergency.Action.None || step.Connector != PowerEmergency.Action.None || step.Fan != PowerEmergency.Action.None)
            EmergencyChanged?.Invoke();
    }

    /// <summary>How long a sensor may stay at its failsafe during the fan cut (power and clocks already down) before Windows is
    /// shut down, with <see cref="ShutdownWarning"/> to cancel it (shutdown /a).</summary>
    public static readonly TimeSpan LastResortAfter = TimeSpan.FromSeconds(30), ShutdownWarning = TimeSpan.FromSeconds(60);
    private TimeSpan? _hotDuringFanCut;
    private bool _shutdownStarted;

    /// <summary>
    /// The last resort, asked for (2026-12-03): a fan is failing, the power and clocks are cut, and a sensor still holds its
    /// failsafe for <see cref="LastResortAfter"/>: shut Windows down rather than keep cooking the card. Started once; the
    /// fan readings alone never shut down (a loose RPM wire reads 0 too).
    /// </summary>
    private void LastResort(TimeSpan now)
    {
        _hotDuringFanCut = _cuts.Fan.Active && Fan?.FailsafeActive == true ? _hotDuringFanCut ?? now : null;
        if (_shutdownStarted || _hotDuringFanCut is not TimeSpan since || now - since < LastResortAfter) return;
        _shutdownStarted = true;
        bool started = _shutdown();
        Diag.Error(DiagCategory.Fan, "last resort: shutting down", null, new { started, failsafe = Fan?.Status.Text });
        Notice?.Invoke("ReTweak: shutting down to protect the GPU",
            started ? $"A fan is failing and the card is still at a failsafe with the power cut. Windows shuts down in {ShutdownWarning.TotalSeconds:F0} s: save your work. To cancel, run: shutdown /a"
                    : "A fan is failing and the card is still at a failsafe with the power cut, but Windows couldn't be shut down. Shut the PC down now.");
    }

    private static bool ShutDownWindows()
    {
        if (!OperatingSystem.IsWindows()) return false; // shortcut: Windows only; the Linux service would need systemctl poweroff
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(TrustedPaths.SystemExe("shutdown.exe")) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "/s", "/t", ((int)ShutdownWarning.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
                                      "/c", "ReTweak: a GPU fan is failing and the card is overheating with its power cut. Save your work. To cancel: shutdown /a" })
                psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            return p is not null;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Forgets what Auto learned about this card, here and in the saved files (Settings → Auto), say after a new cooler, a
    /// repaste or a new case: the model and table follow slowly otherwise. The error, or null.
    /// </summary>
    public string? ResetLearned()
    {
        if (_learned is null) return "this card reports no fans";
        // Only the ReTweak driving the fans: another one (an elevated --run, the Linux service with its own root files) keeps
        // its learning in memory and saves it back over a reset made here (review, 2026-11-03).
        if (!InControl) return CanWrite ? "another ReTweak controls the fans (on Linux, the service: its learning is root's own)"
                                        : "this ReTweak isn't controlling the fans (run it as administrator, or root on Linux)";
        ModelAccuracy.Clear();
        string? error = _learned.Reset();
        // Forgotten here either way; the files keep the old learning until the next save (every 10 minutes and at exit).
        return error is null ? null : $"it was reset here but not saved ({error}); the next save retries";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // Exiting during a cut, or with an activity's own limit in force: give the user's limit back, or it stays until a
        // reboot (a 100 % setting is left alone at the next start).
        _power.GiveBack(_settings.PowerLimitPercent, _cuts.Active);
        // The fan cut's 1,500 MHz cap too: your own cap (or none) goes back, or it held the clock until a reboot (bug check, 2026-12-07).
        if (_cuts.Fan.Active) _clocks.Apply(_settings, _settings, WantedCap(_settings, null, RatedBoost), CapSource(_settings, null, RatedBoost), RatedBoost is not null);
        if (_energy.Wh is double wh)
            Diag.Info(DiagCategory.App, "session energy", new { wh = Math.Round(wh, 1), minutes = Math.Round(_energy.Minutes(_ticks()), 1) });
        if (CanWrite && !InControl) return; // the fans are the other ReTweak's: don't hand them back under it
        // Only the ReTweak driving the fans saves: an unelevated window put its stale copy back over the other's learning,
        // and over a reset (review, 2026-11-05).
        if (InControl) { _learned?.Save(); _fanWear?.Save(); _sessions?.End(); }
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
