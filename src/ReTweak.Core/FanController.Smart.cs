namespace ReTweak.Core;

/// <summary>Auto (Smart mode): the closed-loop controller and its input.</summary>
public sealed partial class FanController
{
    // Auto's state between ticks. Each event that starts some of it over has one reset below (SmartModeChanged ...), so a new
    // field goes into the resets that need it, in one place.
    private double _integral;        // Smart: accumulated correction, % fan
    private bool _smartRunning, _smartIdle;
    private readonly HeldHigh _tempHigh = new(), _ceilingHigh = new(); // the steering temperature's and the ceiling's held highs
    private TimeSpan _powerHeldUntil;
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
    /// <summary>Power this far under the held load (fraction of the limit) is a dip; within it, the load's hold restarts.</summary>
    private const double LoadDipBand = 0.05;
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
    /// <summary>The steering target stays this far under the failsafe it steers to: the reading's noise grazed a 1 °C margin.</summary>
    private const double FailsafeMarginC = 3;
    /// <summary>The core's own vote targets this far under the core failsafe.</summary>
    private const double CoreVoteBelowFailsafeC = 8;
    /// <summary>The integral's range, fan %.</summary>
    private const double IntegralLimit = 60;
    private double? _heldDemand;
    private TimeSpan? _idleExitAt;
    private FanInput? _smartInput;  // switching resets the controller
    private readonly ActivityClassifier _activity = new();
    private readonly Queue<double> _powerTrend = new(); // last few power readings, for look-ahead
    private int _stableTicks;        // consecutive ticks on target, for learning
    private double _leadHold;        // projected power, fading out after a ramp
    private double? _slowPower;      // power averaged over LightPowerSeconds, for the light profiles' load estimate
    /// <summary>How long the light profiles (idle, desktop, video, a light game) average power over for the load estimate.</summary>
    public const double LightPowerSeconds = 20;
    /// <summary>0 RPM reads power averaged over this long: a one-second spike doesn't end it, a lasting load does within
    /// seconds (the light profiles' 20 s average took ~30 s at 35 % of the limit, review 2026-11-19).</summary>
    public const double ZeroRpmPowerSeconds = 5;
    private double? _zeroRpmPower;
    /// <summary>
    /// 0 RPM hands the fans to the driver, but the card's own fan stop decides: an RTX 5080 Astral stopped them under ~50 W
    /// and kept them at ~530 RPM from ~60 W, under a "0 RPM" status (logs, 2026-11-23 to 11-27). Still turning this long
    /// after a handover, Auto takes them back, and hands over again only under <see cref="DriverStopMargin"/> of that power.
    /// </summary>
    public static readonly TimeSpan DriverStopWait = TimeSpan.FromSeconds(45);
    public const double DriverStopMargin = 0.85;
    /// <summary>
    /// 0 RPM brings the fans back once the input has been at the back-on temperature this long, not on the first second: a
    /// desktop burst (30 -> 100 W for a few seconds) took the hotspot from ~42 to 45-51 °C and restarted the fans after 1-9 s
    /// above it, 5.4 restarts an hour at idle (logs, 2026-11-23 to 11-28). A lasting load still ends 0 RPM by power.
    /// </summary>
    public const double BackOnAfterSeconds = 10;
    /// <summary>This far over the back-on temperature, the fans come back at once.</summary>
    public const double BackOnAtOnceC = 8;
    private double _overBackOnSeconds;
    private TimeSpan? _handedOverAt;                     // the last handover, until the driver stops the fans
    private double _driverRunsFrom = double.MaxValue;   // power (share of the limit) the driver kept the fans running at
    private int _ceilingTicks;       // + seconds over the ceiling at full fans, - seconds under it
    private bool _ceilingWarning;

    /// <summary>Without a hotspot the core stands in this much higher: the core-to-average gap in Frostpunk (2026-11-09), and
    /// the core-to-hotspot one Target style uses for hotspot input.</summary>
    public const double CoreToAverageC = 4, CoreToHotspotC = 8;
    public const double CurveRampUpPerSecond = 5, CurveRampDownPerSecond = 1.5;
    private readonly CurveTuner _tuner = new();
    private bool _curveLimitWas;

    /// <summary>The last Curve-style tick (null in any other mode or style).</summary>
    public CurveTick? CurveTick { get; private set; }
    /// <summary>Raised at the end of every full tuning window, learned or kept.</summary>
    public event Action<CurveDecision>? CurveDecided;

    /// <summary>Off for the simulation's comparison.</summary>
    public bool LearnResidual { get; set; } = true;
    /// <summary>How fast the correction lowers the estimate while under target (fan % per second); it raises it twice as fast.</summary>
    public const double ResidualDownPerSecond = 0.05;
    private const double TempTrendSeconds = 20, ClimbingCPerSecond = 0.3; // a cold warm-up climbs ~1.5 °C/s until near steady; a game's bursts average under this
    private double _tempTrend;       // the steering temperature's rate of change, averaged over TempTrendSeconds (°C/s)
    private double? _modelLastC;     // the steering temperature at the last Auto tick, for the model's rate of change
    private long _modelLastTick;     // the tick _modelLastC is from
    /// <summary>The target Auto steers towards right now, on its steering input's scale (before easing); null outside Auto.</summary>
    public double? SmartTargetC { get; private set; }
    /// <summary>Auto's input this tick (hotspot, average or core, as it picked it); null on a tick that didn't read one, or outside Auto.</summary>
    public double? SmartInputC { get; private set; }
    /// <summary>Auto's target and hotspot ceiling on the chart's x axis (its input; Curve style's offset without a
    /// hotspot), from its last tick; null outside Auto or without the readings.</summary>
    public double? ChartTargetC { get; private set; }
    public double? ChartCeilingC { get; private set; }
    /// <summary>The activity whose learned curve Auto used on its last tick (Desktop for a light listed game).</summary>
    public ActivityKind CurveActivity { get; private set; }
    /// <summary>The recognised game whose own curve Auto used (busy, not a light lobby); null: <see cref="CurveActivity"/>'s.</summary>
    public string? CurveGame { get; private set; }
    private bool _usedModel;         // the model is correcting the table this tick
    private double _modelOffset;     // the model's correction to the table, eased in (fan %)
    private const double ModelEaseSeconds = 120;
    /// <summary>The activity profile Auto used on its last tick (after the light-game rule), or null outside Auto.</summary>
    public ActivityProfile? SmartProfile { get; private set; }

    /// <summary>The PI starts again bumpless, from where the fans are.</summary>
    private void RestartLoop() => _smartRunning = false;

    /// <summary>New settings, as far as Auto is concerned.</summary>
    private void SmartOptionsChanged(FanOptions previous, FanOptions value)
    {
        if (value.Mode != FanMode.Smart)
        {
            RestartLoop();
            _smartIdle = false; // back in Auto, 0 RPM is entered by its own rule (60 s guard)
            SmartProfile = null; // its power limit applied for a tick on coming back (review, 2026-11-01)
        }
        else if (value.SmartPriority != previous.SmartPriority) RestartLoop();
        if (value.SmartStyle != previous.SmartStyle)
        {
            (_heldDemand, _curveLimitWas) = (null, false);
            RestartLoop();
            _tuner.Restart();
        }
        if (value.Mode != previous.Mode) SmartModeChanged();
        // Another mode, or new targets: a window from before would be judged against the wrong target (review, 2026-11-09).
        // By content: every settings save reads the file again, a new dictionary with the same targets (review, 2026-11-09).
        else if (!value.Activities.OrderBy(a => a.Key).SequenceEqual(previous.Activities.OrderBy(a => a.Key))) _tuner.Restart();
        // The curves map Auto's input to fan %: learned on the hotspot they ran 2-5 °C low against the cooler average
        // until relearned, and the other way too warm. A new input starts them over (review, 2026-11-10).
        // Against the input the curves were learned on, not the previous settings: a change made while nothing ran (--set, the
        // Linux service starting after the window) or lost to a crash before the save still counts (review, 2026-11-10).
        // Only in Auto: the curves aren't in use in another mode, and a test run (--fan 50) is built on the defaults' input.
        if (value.Mode == FanMode.Smart && CurvesInput is SmartInput learnedOn && value.SmartInput != learnedOn)
        {
            foreach (var c in AllCurves) c.Reset();
            _tuner.Restart();
            Diag.Info(DiagCategory.Fan, "learned curves reset: Auto's input changed", new { from = learnedOn.ToString(), to = value.SmartInput.ToString() });
        }
        if (value.Mode == FanMode.Smart) CurvesInput = value.SmartInput;
        // A new top point reshapes the curves (asked for 2026-11-12): the learning stays, on the new spacing.
        if (value.SmartCurveTopC != previous.SmartCurveTopC || value.SmartCurveTopPercent != previous.SmartCurveTopPercent)
        {
            foreach (var c in AllCurves) c.Reshape(CurveTopPercent(value), value.SmartCurveTopC);
            _tuner.Restart(); // a window so far was judged on the old curve
        }
    }

    /// <summary>Entering or leaving Auto starts afresh, not from old values: a game's envelope and look-ahead ran the fans high for 20-40 s.</summary>
    private void SmartModeChanged()
    {
        (_easedTarget, _slowPower, _zeroRpmPower, _leadHold) = (null, null, null, 0);
        _tempHigh.Clear();
        _ceilingHigh.Clear(); _heldDemand = null; // Curve style keeps them through a limit trip, not across a mode change
        (_ceilingTicks, _ceilingWarning) = (0, false); // "still over the ceiling" said at 50 °C after a game (review)
        _powerTrend.Clear();
        _tuner.Restart();
    }

    /// <summary>The input's scale changed (a hotspot appeared or vanished): start over.</summary>
    private void SmartInputChanged()
    {
        _tempHigh.Clear();
        _easedTarget = null;
        RestartLoop();
        _modelLastC = null;
        _tuner.Restart();
    }

    /// <summary>
    /// Refused: Auto takes over again bumpless when it can write, not on a stale integral (review, 2026-11-03). Not on
    /// a short gap in readings: there the integral is still right, and restarting dropped hot fans (review of that).
    /// </summary>
    private void SmartWriteFailed() => RestartLoop();

    /// <summary>The fans went back to the driver after a failed tick.</summary>
    private void SmartReleased() => RestartLoop();

    /// <summary>0 RPM stopped the fans.</summary>
    private void SmartFansStopped()
    {
        RestartLoop();
        _tuner.Restart(); // fans stopped: the stretch before isn't steady, and the input comes back from the real reading
    }

    /// <summary>No reading this tick: the curve's input and window start again.</summary>
    private void SmartNoReading() => _tuner.Restart();

    /// <summary>After sleep (<see cref="ForgetLastReading"/>).</summary>
    private void SmartAfterGap()
    {
        _modelLastC = null;
        _zeroRpmPower = null; // minutes old after sleep: the next reading starts it again
        // The gap isn't a steady stretch: the curve's input and window start again (spec, 2026-11-09).
        _tuner.Restart();
    }

    /// <summary>The learning was reset (<see cref="ResetLearning"/>).</summary>
    private void SmartForget()
    {
        _tuner.Restart(); // a window filled before the reset would teach the fresh curve
        _modelOffset = 0;
        _modelLastC = null;
        // Start over as at a takeover: the bumpless start puts the integral where the fans are, so clearing the estimate
        // doesn't step them down while the card is hot; nothing learned before is learned into the cleared table.
        RestartLoop();
        (_stableTicks, _heldDemand) = (0, null);
        _tempTrend = 0;
    }

    /// <summary>
    /// Auto's input on one tick, made once by <see cref="SmartSource"/>: its name, its reading, and its scale. The activity
    /// targets, the 0 RPM threshold and the ceiling are set on the hotspot's scale; on the core (no hotspot) they sit
    /// <see cref="CoreToHotspotC"/> lower, and Curve style reads the core <see cref="CurveShiftC"/> higher instead.
    /// </summary>
    /// <param name="CurveScale">The scale Curve style reads it on: its own, or the core moved by <paramref name="CurveShiftC"/>
    /// onto the one the curve was set on (hotspot or average).</param>
    private readonly record struct InputScale(FanInput Kind, double? Reading, double CurveShiftC, FanInput CurveScale)
    {
        /// <summary>How the status and the votes call it: "hotspot", "average" or "core".</summary>
        public string Name => Kind.ToString().ToLowerInvariant();
        /// <summary>No hotspot: the core stands in, on its own scale.</summary>
        public bool OnCore => Kind == FanInput.Core;
        /// <summary>The scale the status, the 0 RPM zone and the chart lines are on in <paramref name="style"/>.</summary>
        public FanInput Axis(SmartStyle style) => style == SmartStyle.Curve ? CurveScale : Kind;
        /// <summary>A temperature set on the hotspot's scale, on this input's.</summary>
        public double OnInput(double hotspotScaleC) => OnCore ? hotspotScaleC - CoreToHotspotC : hotspotScaleC;
    }

    /// <summary>Auto's input: the hotspot (core without one), or the average of core and hotspot.</summary>
    private static InputScale SmartSource(FanOptions o, FanTemps t)
    {
        if (o.SmartInput == SmartInput.Average && t.CoreC is double core && t.HotspotC is double hot)
            return new(FanInput.Average, (core + hot) / 2, CurveShiftC: 0, FanInput.Average);
        if (t.HotspotC is double hotspot) return new(FanInput.Hotspot, hotspot, CurveShiftC: 0, FanInput.Hotspot);
        return o.SmartInput == SmartInput.Average ? new(FanInput.Core, t.CoreC, CurveShiftC: CoreToAverageC, FanInput.Average)
                                                  : new(FanInput.Core, t.CoreC, CurveShiftC: CoreToHotspotC, FanInput.Hotspot);
    }

    private readonly record struct Vote(string Name, double Value, double Target, double Error);

    /// <summary>What every Auto tick works out before its style turns it into a fan speed.</summary>
    private sealed record SmartContext(
        FanOptions O, FanTemps T, string? Failsafe, InputScale Input, TimeSpan Now, double Dt,
        ActivityKind Activity, ActivityProfile Profile, FanOptions.SmartTuning Tune, bool LightActivity,
        double SmoothedC, double Temp, double PrimaryTarget, List<Vote> Votes, Vote Steer,
        double Power, bool PowerKnown, double Slope, double Predicted, bool SmoothLoad,
        string CeilingName, double? CeilingInput, double Ceiling, double StopBelowC, double BackOnC, double ChartShiftC);

    /// <summary>
    /// Smart: fan % = load estimate + Kp·error + integral, ramped, clamped to the driver's range.
    /// The load estimate (25% idle to 80% at the power limit) moves the fans as soon as power changes;
    /// the PI term then trims the temperature onto the target. Starting takes over from wherever the
    /// driver had the fans (bumpless), and the integral stops growing while the output is pinned
    /// (anti-windup) so it doesn't overshoot when the load drops.
    /// </summary>
    private FanStatus SmartTick(FanOptions o, FanTemps t, string? failsafe, double temp, InputScale input, TimeSpan now, double dt)
    {
        var c = SmartFront(o, t, failsafe, temp, input, now, dt);
        if (SmartZeroRpm(c) is { } stopped) return stopped;
        return o.SmartStyle == SmartStyle.Curve ? CurveStyleTick(c) : TargetStyleTick(c);
    }

    /// <summary>Both styles: the activity and its profile, the steering temperature and target, the votes, the ceiling and the load.</summary>
    private SmartContext SmartFront(FanOptions o, FanTemps t, string? failsafe, double temp, InputScale input, TimeSpan now, double dt)
    {
        double smoothedC = temp; // before the hold below replaces it: the thermal model learns from the real reading
        // 1. What is the user doing, and how should Auto behave for it?
        (_activity.Games, _activity.GameFolders) = (o.Games, o.GameFolders);
        var activity = o.AdaptToActivity && t.Activity is { } sample ? _activity.Update(sample) : ActivityKind.Unknown;
        var profile = activity != ActivityKind.Unknown && o.Activities.TryGetValue(activity, out var p)
            ? p : o.UnknownProfile;
        // A listed game in a lobby is Gaming, but runs like the desktop it's as light as: its target, tuning and no
        // gaming hold. With only the target borrowed, a 2 °C bump at 60 W held the fans up to 72% (log, 2026-10-27).
        bool lightGame = activity == ActivityKind.Gaming && _activity.LightListedGame
                         && o.Activities.TryGetValue(ActivityKind.Desktop, out var desktop) && desktop.TargetHotspotC < profile.TargetHotspotC;
        if (lightGame) profile = o.Activities[ActivityKind.Desktop];
        // Within Gaming, light <-> busy swaps the whole profile but isn't an activity change: log it as its own event
        // (the 55 -> 71 -> 30 % swing of 2026-10-27 was one, and only the Debug ticks showed it).
        if (activity == ActivityKind.Gaming && SmartProfile is not null && _wasGaming && lightGame != _wasLightGame)
            Diag.Info(DiagCategory.Fan, "game profile changed",
                      new { to = lightGame ? "light (Desktop's profile)" : "busy (Gaming's profile)", reason = _activity.Reason, profile });
        (_wasGaming, _wasLightGame) = (activity == ActivityKind.Gaming, lightGame);
        SmartProfile = profile;
        var tune = FanOptions.SmartTuning.For(profile.Priority);
        // Games and renders dip for a few seconds (a menu, a lighter scene) and the hotspot follows the power
        // within a second. Taken at face value each dip read as far below target and the fans swung 100% → 52%
        // → 100% (log, 2026-10-20). Rises count at once; drops ease in over a few seconds, so a short dip barely
        // registers while a real end of load still lets the fans down soon after. Not a hold: no added delay
        // on the way up, so no limit cycle at a steady load.
        // Attack/release: a new high counts at once and is held for HeavyHoldSeconds, then eases down. A loading
        // screen shorter than the hold doesn't register at all.
        bool heavy = activity is ActivityKind.Gaming or ActivityKind.Compute && !lightGame;
        // A dip just ended (load back at its held level): the die cooled a little during it and needs a few seconds
        // to warm back up. One more hold covers that, so the fans don't ease off just as the load returns.
        bool loadLow = t.PowerFraction is double pfNow && double.IsFinite(pfNow) && pfNow < _leadHold - LoadDipBand;
        if (heavy && _loadWasLow && !loadLow) _tempHigh.Hold(now);
        _loadWasLow = heavy && loadLow;
        // The hold restarts while the reading stays within its normal jitter of the high, so it counts from when a
        // real drop began, not from the last noisy peak.
        temp = _tempHigh.Update(temp, now, dt, heavy);
        // The activity targets are on the hotspot's scale.
        double primaryTarget = input.OnCore && activity == ActivityKind.Unknown ? o.SmartTargetCoreC : input.OnInput(profile.TargetHotspotC);
        // A new activity's target arrives over ~TargetEaseSeconds instead of at once: a jump from Desktop 43 °C to
        // Gaming 57 °C dipped the fans 97% -> 80% as a game started, and Gaming -> Idle spiked them 42% -> 87%
        // after quitting (logs, 2026-10-21). A rising one starts from the temperature when that's already above the old
        // target: from the old target, the new, tighter tuning met a big error at once and swung the fans
        // 55% -> 71% -> 30% in 12 s as Roblox got busy (log, 2026-10-27).
        if (_easedTarget is double from && primaryTarget > from && primaryTarget != _easeTo) _easedTarget = Math.Min(primaryTarget, Math.Max(from, temp));
        _easeTo = primaryTarget;
        SmartTargetC = primaryTarget;
        double eased = Ema.Next(_easedTarget, primaryTarget, dt, TargetEaseSeconds);
        _easedTarget = eased;
        primaryTarget = eased;
        double primaryLimit = input.OnCore ? o.FailsafeTempC : o.FailsafeHotspotC;
        // Under the failsafe it steers to: on the core's scale (no hotspot) a high activity target (100 - 8 = 92) sat above
        // the 88 °C core failsafe, and the votes flipped so the fans fell as it heated (review, 2026-11-03).
        primaryTarget = Math.Min(primaryTarget, primaryLimit - FailsafeMarginC);
        double span = primaryLimit - primaryTarget;

        // 2. Every sensor votes, scaled to its own headroom: 0 = at its target, span = at its limit.
        //    The most urgent one steers. Secondary sensors' targets sit near their limits, so they only
        //    take over when they're the real problem (hot VRAM or VRMs while the hotspot looks fine).
        var votes = new List<Vote> { new(input.Name, temp, primaryTarget, temp - primaryTarget) };
        void AddVote(string name, double? value, double target, double limit)
        {
            if (value is double v && limit > target) votes.Add(new(name, v, target, (v - target) / (limit - target) * span));
        }
        if (!input.OnCore) AddVote("core", t.CoreC, o.FailsafeTempC - CoreVoteBelowFailsafeC, o.FailsafeTempC);
        AddVote("memory", t.MemoryC, o.MemoryTargetC, o.FailsafeMemoryC);
        AddVote("memory chips", t.MemoryChipMaxC, o.MemoryChipTargetC, o.MemoryChipLimitC);
        AddVote("VRM", t.VrmMaxC, o.VrmTargetC, o.VrmLimitC);
        // The ceiling: starts pushing 3 °C below it.
        // Measured on the 1 s average, not the peak: the peak jumps ~±4 °C second to second, and steering on it
        // made the fans hunt between ~67% and 96% in a real game (diagnostic log, 2026-10-20). Failsafes still
        // use the peak.
        // Always on the hotspot itself when there is one, whatever Auto steers on.
        string ceilingName = input.OnCore ? "core" : "hotspot";
        double? ceilingInput = t.HotspotC ?? t.CoreC;
        double ceiling = input.OnInput(o.CeilingC);
        // The chart's x axis is Auto's input; in Curve style without a hotspot, the core plus the curve's offset.
        double chartShift = o.SmartStyle == SmartStyle.Curve ? input.CurveShiftC : 0;
        // The ceiling on that axis: checked on the hotspot, so with the average as input it sits half the core-hotspot
        // spread lower, and the red line drawn at CeilingC was ~4 °C right of where it trips (review, 2026-11-10).
        ChartCeilingC = o.CeilingC > 0 && input.Reading is double inNow && ceilingInput is double ceilNow ? ceiling + (inNow - ceilNow) + chartShift : null;
        // A light listed game runs on Desktop's profile: its curve and lessons are Desktop's too (review, 2026-11-09).
        CurveActivity = lightGame ? ActivityKind.Desktop : activity;
        // A busy recognised game learns its own curve from the default, on Gaming's target and limits (asked for 2026-11-20).
        CurveGame = activity == ActivityKind.Gaming && !lightGame ? _activity.ListedGame : null;
        // The dashed target on that axis: Target style steers the core to the target - 8 without a hotspot, and the line at
        // the hotspot target sat 8 °C right of the dot (review, 2026-11-10). Under the failsafe cap like the steering, but
        // not eased: the line shows the new target at once. Curve style's input carries its own offset.
        ChartTargetC = o.SmartStyle == SmartStyle.Curve ? profile.TargetHotspotC : Math.Min(SmartTargetC ?? primaryTarget, primaryLimit - FailsafeMarginC);
        // Held like the target's high: rises count at once, readings within the normal jitter keep the high, and only a
        // real drop eases in. The raw reading jumps ~0.75 °C a second, which flipped steering between the ceiling and
        // the target and swung the fans 44-100% (simulation).
        // Twice as urgent per °C as the primary target, not scaled like the other votes: squeezing the whole
        // target-to-failsafe span into this 3 °C band made ~47% fan per °C on Tight. The integral holds it at the
        // start point; full fans come once it's well over.
        if (ceilingInput is not double cv) _ceilingHigh.Clear();
        else _ceilingHigh.Update(cv, now, dt);
        if (o.CeilingC > 0 && _ceilingHigh.Value is double cenv)
            votes.Add(new($"{ceilingName} ceiling", cenv, ceiling - 3, (cenv - (ceiling - 3)) * CeilingGain));
        var steer = votes.MaxBy(v => v.Error);

        // 3. Load now, and where a rising trend will be in a few seconds.
        // Unknown power (no reading, or a 0 W limit giving NaN/∞) counts as moderate load. A NaN here would
        // stick in the look-ahead and integral for good, and be saved into the learned airflow table.
        bool powerKnown = t.PowerFraction is double pf && double.IsFinite(pf);
        double power = powerKnown ? Math.Clamp(t.PowerFraction!.Value, 0, 1.2) : 0.35;
        _powerTrend.Enqueue(power);
        while (_powerTrend.Count > 5) _powerTrend.Dequeue();
        double slope = _powerTrend.Count >= 2 ? (_powerTrend.Last() - _powerTrend.First()) / (_powerTrend.Count - 1) : 0;
        // The projection fades out (2% of the limit per second) instead of snapping back when the ramp ends:
        // the heat from the ramp is still arriving then, and dropping the fans at that moment raised the peak.
        double projected = Math.Min(1.2, power + Math.Max(0, slope) * profile.LeadSeconds);
        // Gaming/rendering: the remembered load is held through short dips too (a loading screen at ~50 W), the same
        // way as the temperature above. The learned airflow table can be steep around gaming power, so letting it
        // fall at the normal rate still dropped the fans ~4 %/s.
        if (heavy && power >= _leadHold - LoadDipBand) _powerHeldUntil = now + TimeSpan.FromSeconds(HeavyHoldSeconds);
        double decay = heavy && now < _powerHeldUntil ? 0 : 0.02 * dt;
        _leadHold = Math.Max(projected, Math.Max(power, _leadHold - decay));
        // Light profiles (idle, desktop, video, a light game): the load estimate follows power averaged over
        // LightPowerSeconds. Roblox at 10-20 % load drew 55 -> 100 W bursts of a few seconds; the estimate followed
        // each one and swung the fans 32-71 % while the temperature moved 38.5-44 °C (log, 2026-10-27). A few seconds
        // of power barely warm the card; the temperature correction covers a lasting change.
        double slowPower = Ema.Next(_slowPower, power, dt, LightPowerSeconds);
        _slowPower = slowPower;
        bool smoothLoad = !heavy && activity != ActivityKind.Unknown;
        double predicted = smoothLoad ? slowPower : _leadHold;

        // A light listed game too: Roblox flipping Gaming/Video with a video window started and stopped the fans 7 times in
        // 5 min at a 37 °C average, under the 40 °C stop (log, 2026-11-10).
        bool lightActivity = lightGame || activity is ActivityKind.Idle or ActivityKind.Desktop or ActivityKind.Video or ActivityKind.Unknown;
        double stopBelow = input.OnInput(o.SmartIdleStopBelowC);
        return new(o, t, failsafe, input, now, dt, activity, profile, tune, lightActivity, smoothedC, temp, primaryTarget, votes, steer,
                   power, powerKnown, slope, predicted, smoothLoad, ceilingName, ceilingInput, ceiling, stopBelow, stopBelow + o.SmartIdleStopGapC, chartShift);
    }

    /// <summary>
    /// The thermal model learns the temperature's rate of change at this power and fan speed, on the smoothed reading before
    /// the hold (the card's real trajectory). Only from back-to-back Auto ticks: after a stretch in another mode or
    /// without a reading, the last reading is minutes old while dt is one tick, and a game's warm-up read as a 15 °C/s
    /// jump (audit, 2026-10-29). Fan unknown (null): no lesson this tick, but the reading counts for the next one.
    /// </summary>
    private void LearnModel(SmartContext c, double? fanFraction)
    {
        if (_modelLastC is double lastC && _modelLastTick == _ticks - 1 && c.Dt > 0)
        {
            double tempRate = (c.SmoothedC - lastC) / c.Dt; // °C/s, back-to-back Auto ticks only
            _tempTrend = Ema.Next(_tempTrend, tempRate, c.Dt, TempTrendSeconds);
            if (fanFraction is double f && c.PowerKnown && c.Failsafe is null) Thermal.Update(c.Power, c.SmoothedC, f, tempRate);
        }
        (_modelLastC, _modelLastTick) = (c.SmoothedC, _ticks);
    }

    /// <summary>
    /// 0 RPM: an absolute threshold, like the curve's, rather than a distance below the target. The old rule
    /// (20 °C under target, under 15% power, idle only) never engaged on an RTX 5080 Astral: it idles at
    /// ~60 W (16% of its limit) with the hotspot ~40 °C, and the desktop counts as its own activity.
    /// Leaves SmartIdleStopGapC above the threshold (5 °C by default), at 30% power, when another sensor nears its target, or on a busy game.
    /// The status when the fans are stopped this tick, else null.
    /// </summary>
    private FanStatus? SmartZeroRpm(SmartContext c)
    {
        var o = c.O;
        // Unknown power counts as it is (moderate load, 35 %): averaged, it took ~30 s to end 0 RPM (review, 2026-11-19).
        _zeroRpmPower = c.PowerKnown ? Ema.Next(_zeroRpmPower, c.Power, c.Dt, ZeroRpmPowerSeconds) : null;
        if (o.SmartIdleStop && c.Failsafe is null && c.LightActivity)
        {
            // Curve style draws its chart on the curve's input (chartShift): the zone and the stopped dot go there
            // too, or they sat 8 °C left of the dot (review, 2026-11-09).
            ZeroRpmZone = (c.StopBelowC + c.ChartShiftC, c.BackOnC + c.ChartShiftC);
            double others = c.Votes.Skip(1).Select(v => v.Error).DefaultIfEmpty(double.MinValue).Max();
            // Once the fans come back they run at least a minute, so a card that idles near the threshold
            // cycles slowly instead of stopping and starting every few seconds.
            bool wasIdle = _smartIdle;
            // Power averaged over ZeroRpmPowerSeconds: a one-second 121 W spike from a video started the fans at a 39 °C
            // average three times in 10 minutes (log, 2026-11-19).
            double power = _zeroRpmPower ?? c.Power;
            _overBackOnSeconds = _smartIdle && c.Temp >= c.BackOnC ? _overBackOnSeconds + c.Dt : 0;
            bool backOn = c.Temp >= c.BackOnC + BackOnAtOnceC || _overBackOnSeconds >= BackOnAfterSeconds;
            _smartIdle = _smartIdle
                ? !backOn && power < 0.30 && others < -5
                : c.Temp < c.StopBelowC && power < 0.25 && power < _driverRunsFrom * DriverStopMargin && others < -10
                  && !(c.Now - _idleExitAt < TimeSpan.FromSeconds(60));
            if (_smartIdle && !wasIdle) _handedOverAt = c.Now;
            if (_smartIdle && _handedOverAt is TimeSpan handedAt)
            {
                if (c.T.FanRpm == 0) _handedOverAt = null; // stopped: the handover worked
                else if (c.T.FanRpm > 0 && c.Now - handedAt >= DriverStopWait)
                {
                    _driverRunsFrom = Math.Min(_driverRunsFrom, power);
                    (_smartIdle, _handedOverAt) = (false, null);
                    Diag.Info(DiagCategory.Fan, "0 RPM: the driver kept the fans running; Auto takes them back",
                              new { rpm = c.T.FanRpm, power = Math.Round(power, 3), handOverBelow = Math.Round(_driverRunsFrom * DriverStopMargin, 3) });
                }
            }
            if (wasIdle && !_smartIdle) _idleExitAt = c.Now;
            if (_smartIdle)
            {
                ZeroRpmStopped = true;
                SmartFansStopped();
                Release();
                // Stopped fans are a fan speed too (0 %): without these the model never saw its "no fan" end and read light
                // loads 3-5 °C too cool (log, 2026-10-29). While they spin down after the handover, no lesson.
                LearnModel(c, c.T.FansStopped ? 0 : null);
                return Status = new(FanMode.Smart, null, $"Auto · 0 RPM, {c.T.DriverFans} ({c.Input.Name} {c.Temp:F0} °C, back on at {c.BackOnC:F0} °C)", SourceTempC: c.Temp + c.ChartShiftC,
                                    Activity: c.Activity, Why: FanWhy.ZeroRpm);
            }
        }
        else
        {
            // Left by a game, a failsafe or 0 RPM turned off: the minute's guard still applies (review, 2026-11-11).
            if (_smartIdle) _idleExitAt = c.Now;
            _smartIdle = false;
        }
        return null;
    }

    /// <summary>Target style: the learned load estimate plus the PI on the most urgent vote.</summary>
    private FanStatus TargetStyleTick(SmartContext c)
    {
        LearnModel(c, _applied is int fanNow ? fanNow / 100.0 : null);
        var steer = c.Steer;
        var loop = RunLoop(c, steer, learn: true);
        // Not in Curve style, where the loop restarts each time a limit trips: the hold and the ceiling's held high outlast
        // it, or a limit flickering at its target dropped the high the envelope holds (review, 2026-11-09).
        if (loop.Restarted) { _heldDemand = null; _ceilingHigh.Clear(); }
        double demand = HoldOutput(loop.Demand, out bool hold);
        int target100 = SmartTarget(c, demand);
        LogSmart(c, steer, loop, target100, hold);
        if (DriveSmart(c, target100, c.Tune.RampUp, c.Tune.RampDown, c.Temp, steer) is { } early) return early;
        return Status = SmartStatus(c, FanWhy.Target, $"Auto · {What(c.Activity)}{_applied}% · {steer.Name} {steer.Value:F1} °C → {steer.Target:F0} °C",
                                    c.Temp, steering: steer.Name);
    }

    /// <summary>
    /// Curve style: the fans follow the activity's learned curve on the input smoothed over 15 s; the PI only runs for a limit
    /// (memory, chips, VRM, core, the ceiling) over its own target, and can only add fan (spec, 2026-11-09).
    /// </summary>
    private FanStatus CurveStyleTick(SmartContext c)
    {
        var o = c.O;
        double raw = c.SmoothedC + c.Input.CurveShiftC;
        // A non-number would stick in the average and read as the minimum: full speed instead until a reading.
        bool readable = double.IsFinite(raw);
        double curveIn = _tuner.Smooth(raw, c.Dt) ?? 0;
        var (curveActivity, curveGame) = (CurveActivity, CurveGame);
        var curve = CurveFor(curveActivity, curveGame);
        double curveTarget = c.Profile.TargetHotspotC;
        double curveDemand = readable ? curve.PercentAt(curveIn) : _range.Max;
        var steer = c.Steer;
        var limits = c.Votes.Skip(1).Where(v => v.Error > 0).ToList();
        bool limitActive = limits.Count > 0;
        if (limitActive) steer = limits.MaxBy(v => v.Error);
        if (limitActive && !_curveLimitWas) RestartLoop(); // the limit's PI starts from where the fans are
        _curveLimitWas = limitActive;
        // With 0 RPM on, the fans run only from the stop temperature to the gap above it at light load: an average there
        // always read as over a nearby target, and the curve only ever went up (review, 2026-11-09).
        string? why = c.Failsafe is not null ? "failsafe" : !readable ? "no reading" : limitActive ? "limit active" : c.Input.OnCore ? "no hotspot"
                    : !c.PowerKnown ? "unsteady power"
                    : o.SmartIdleStop && c.LightActivity && curveIn < c.BackOnC ? "0 RPM band"
                    : _applied is int atNow && atNow <= _range.Min && curveIn < curveTarget ? "at minimum" : null;
        (why, var decision) = _tuner.Step(curve, curveActivity, curveIn, curveTarget, why, c.Power, c.Dt, curveGame);
        if (decision is { } d)
        {
            CurveDecided?.Invoke(d);
            // A step is under the 5 % output hold: held, it never reached the fans, and the next window saw the same
            // temperature and stepped again, 6 % before they moved (review, 2026-11-11).
            if (d.Step is not null) (curveDemand, _heldDemand) = (readable ? curve.PercentAt(curveIn) : _range.Max, null); // this tick on the new curve
        }

        LearnModel(c, _applied is int fanNow ? fanNow / 100.0 : null);
        var loop = RunLoop(c, steer, learn: false);
        double? limitDemand = limitActive ? loop.Demand : null;
        double demand = HoldOutput(limitDemand is double ld ? Math.Max(curveDemand, ld) : curveDemand, out bool hold);
        CurveTick = new CurveTick(curveActivity, curveTarget, readable ? curveIn : double.NaN, curveDemand, hold, limitActive ? steer.Name : null,
                                  limitDemand, _tuner.Seconds, why, curveGame);
        int target100 = SmartTarget(c, demand);
        LogSmart(c, steer, loop, target100, hold);
        // A failsafe shows the reading, not the 15 s average; no readable input shows no temperature, not 0 °C (review).
        double? shown = c.Failsafe is not null ? c.Temp : readable ? curveIn : null;
        if (DriveSmart(c, target100, CurveRampUpPerSecond, CurveRampDownPerSecond, shown, steer) is { } early) return early;
        return Status = SmartStatus(c, limitActive ? FanWhy.Limit : FanWhy.LearnedCurve,
                                    $"Auto · {What(c.Activity)}{_applied}% · curve {c.Input.Name} {(readable ? $"{curveIn:F1} °C" : "no reading")} → {curveTarget:F0} °C" +
                                       (limitActive ? $" · {steer.Name} over its target" : ""),
                                    shown, steering: limitActive ? steer.Name : "curve");
    }

    /// <summary>The PI loop's result on one tick, for the demand and the debug log.</summary>
    private readonly record struct LoopTick(double Demand, double FeedForward, double Proportional, double Unclamped, bool PinnedHigh, bool PinnedLow,
                                            double Learned, double? ModelFan, double TableFeedForward, double Residual, bool Restarted);

    /// <summary>
    /// 4. Proportional-integral on <paramref name="steer"/>'s error, on top of the learned load estimate. Runs every tick in
    /// both styles; <paramref name="learn"/> (Target style) also moves what it learns into the airflow table or the correction.
    /// </summary>
    private LoopTick RunLoop(SmartContext c, Vote steer, bool learn)
    {
        var (o, tune, dt, power, predicted) = (c.O, c.Tune, c.Dt, c.Power, c.Predicted);
        double error = steer.Error;
        double tableFeedForward = Airflow.Estimate(predicted);
        // The model corrects the table's level, it doesn't replace it: the gap between them eases in over ModelEaseSeconds,
        // and the table keeps everything fast (look-ahead, holds through dips, averaged bursts). Used directly, the model's
        // steeper fan-per-watt and its refitting on noisy readings swung the fans on a light game's bursts (477 % of
        // movement vs 312 %), dropped them 33 % in a 5 s loading screen and made the look-ahead peak hotter (simulation).
        double? modelFan = o.SmartLearnedModel ? Thermal.FanFor(predicted, c.PrimaryTarget) : null;
        double gap = modelFan is double mf ? Math.Clamp(mf, _range.Min, _range.Max) - tableFeedForward : 0;
        // Slow even after a target change: easing in over 20 s for 90 s after one stacked on the temperature correction,
        // ran the fans to 99 % and undershot a new 62 °C target to 57.9 °C, average miss 1.48 -> 2.02 °C (simulation).
        _modelOffset = Ema.Next(_modelOffset, gap, dt, ModelEaseSeconds);
        _usedModel = modelFan is not null;
        // The correction belongs to the model: with the model off, the table learns again, and keeping it would count the
        // same error twice once the model is back on (review, 2026-11-03).
        if (!o.SmartLearnedModel) Residual.Clear();
        bool useResidual = _usedModel && LearnResidual;
        // Kept rising with power where it learns (KeepRising): a correction learned down at high power alone gave more power
        // less fan (review, 2026-11-03). A maximum over the buckets instead jumped between them on every burst (548 spikes).
        double residual = useResidual ? Residual.Correction(predicted) : 0;
        double feedForward = tableFeedForward + _modelOffset + residual;
        double effective = Math.Abs(error) <= tune.DeadbandC ? 0 : error - Math.Sign(error) * tune.DeadbandC;
        bool restarted = !_smartRunning;
        if (restarted)
        {
            // Bumpless: pick the integral so the first output is where the fans already are. If that needs an
            // integral pushing against the error (e.g. positive while far below target), the gap is the
            // proportional term saturating, not a lasting offset: start at zero and let the ramp limit move
            // the fans from where the driver had them. (Seen in a diagnostic log: +60 at 43 °C below target.)
            double now0 = _applied ?? _readTarget() ?? feedForward;
            double bumpless = now0 - feedForward - tune.Kp * effective;
            _integral = bumpless * effective < 0 ? 0 : Math.Clamp(bumpless, -IntegralLimit, IntegralLimit);
            _smartRunning = true;
            _stableTicks = 0; // that integral is the gap from whatever ran before, not a lesson about this load
        }

        double unclamped = feedForward + tune.Kp * effective + _integral;
        bool pinnedHigh = unclamped >= _range.Max && effective > 0, pinnedLow = unclamped <= _range.Min && effective < 0;
        // While the look-ahead is adding fan, being briefly below target is its doing, not a lasting surplus:
        // don't let the integral unwind, or it's missing when the projected heat actually arrives.
        // Not the smoothed light-profile estimate: it sits above power after a burst ends, with no heat on its way.
        bool leading = !c.SmoothLoad && predicted > power + 0.01;
        if (!pinnedHigh && !pinnedLow && !(leading && effective < 0)) _integral = Math.Clamp(_integral + tune.Ki * effective * dt, -IntegralLimit, IntegralLimit);
        else if (_integral * effective < 0) _integral *= Math.Exp(-dt / 10); // pinned, and the integral points the wrong way: drain it

        // 5. Learning: holding the target with a steady integral means the load estimate is off for this
        //    card at this power. After 20 s on target, move it into the airflow table a little at a time.
        // "On target" allows for the hotspot's normal jitter: a tight dead band alone would never stay put for 20 s.
        _stableTicks = Math.Abs(error) <= Math.Max(tune.DeadbandC, HoldBandC) && !pinnedHigh && !pinnedLow && c.Failsafe is null
                       && c.PowerKnown && Math.Abs(c.Slope) < 0.01 ? _stableTicks + 1 : 0;
        double learned = 0;
        // Not the table while the model corrects it: the correction would take back whatever the table learned, and the two
        // would chase each other into the table's limits. The residual on top of the model instead.
        var into = _usedModel ? (LearnResidual ? Residual : null) : Airflow;
        if (learn && _stableTicks >= 20 && Math.Abs(_integral) > 0.5 && into is not null)
        {
            // The residual at the power the feed-forward read it at, so the output doesn't move (review, 2026-11-03).
            learned = into.Learn(_usedModel ? predicted : power, _integral * 0.02 * dt);
            if (_usedModel && learned != 0) Residual.KeepRising(Airflow.Estimate, lowered: learned < 0);
            _integral -= learned; // the estimate rose by exactly this, so the output doesn't move
            // ...which needs this tick's feed-forward to have it too: it was read before the lesson, so the output stepped by
            // the lesson for one tick (review, 2026-11-03).
            feedForward += learned;
        }
        // Off target outside the dead band: the estimate is off at this power, and the integral may not be able to say so
        // (it stops while the fans are pinned, and below target while the look-ahead leads, which on a bursty game is nearly
        // always: it sat at 0 under a 95 % estimate, simulation 2026-11-03). A slow correction at the power the estimate
        // was made for, never frozen: down at most to the floor, up faster than down; heat on its way still meets the
        // proportional term, the ceiling and the failsafes.
        // Down only while the temperature isn't climbing: a warm-up under target is heat on its way, not too much fan, and
        // learning down through it carried into the next start (review, 2026-11-03). On the trend: the reading's ±1.5 °C
        // a second blocked half the lessons at random and swung the fans (589 spikes vs 79, simulation).
        else if (learn && useResidual && c.PowerKnown && c.Failsafe is null && effective != 0)
        {
            if (effective < 0 && _tempTrend <= ClimbingCPerSecond && feedForward > _range.Min)
                learned = Residual.Learn(predicted, -Math.Min(ResidualDownPerSecond * dt, feedForward - _range.Min));
            else if (effective > 0 && feedForward < _range.Max)
                learned = Residual.Learn(predicted, Math.Min(2 * ResidualDownPerSecond * dt, _range.Max - feedForward));
            if (learned != 0) Residual.KeepRising(Airflow.Estimate, lowered: learned < 0);
        }

        double demand = feedForward + tune.Kp * effective + _integral;
        return new(demand, feedForward, tune.Kp * effective, unclamped, pinnedHigh, pinnedLow, learned, modelFan, tableFeedForward, residual, restarted);
    }

    /// <summary>
    /// Small moves are the temperature's wobble: hold. On the uncapped demand, so full speed is left as easily as it's
    /// reached: holding the capped value kept the fans at 100% for 5 minutes under target (log, 2026-10-27).
    /// </summary>
    private double HoldOutput(double demand, out bool hold)
    {
        hold = Holds(demand, _heldDemand, _range);
        if (hold) return _heldDemand!.Value;
        _heldDemand = demand;
        return demand;
    }

    private int SmartTarget(SmartContext c, double demand) =>
        c.Failsafe is not null ? 100 : (int)Math.Round(Math.Clamp(demand, _range.Min, _range.Max));

    private static string What(ActivityKind activity) => activity == ActivityKind.Unknown ? "" : $"{activity} · ";

    private FanStatus SmartStatus(SmartContext c, FanWhy why, string text, double? shown, AlertSeverity severity = AlertSeverity.None,
                                  string? steering = null, FanSensor? sensor = null) =>
        new(FanMode.Smart, _applied, text, severity, SourceTempC: shown, Activity: c.Activity, Steering: steering, Why: why, Sensor: sensor);

    /// <summary>This tick's controller terms, for the diagnostic log.</summary>
    private void LogSmart(SmartContext c, Vote steer, LoopTick loop, int target100, bool hold)
    {
        _lastSmart = new
        {
            activity = c.Activity.ToString(), activityReason = _activity.Reason, profile = c.Profile,
            steering = steer.Name, votes = c.Votes.Select(v => new { v.Name, v.Value, v.Target, error = Math.Round(v.Error, 2) }),
            power = Math.Round(c.Power, 3), slope = Math.Round(c.Slope, 4), predicted = Math.Round(c.Predicted, 3),
            feedForward = Math.Round(loop.FeedForward, 2), proportional = Math.Round(loop.Proportional, 2),
            integral = Math.Round(_integral, 2), unclamped = Math.Round(loop.Unclamped, 2), pinnedHigh = loop.PinnedHigh, pinnedLow = loop.PinnedLow,
            learned = Math.Round(loop.Learned, 4), stableTicks = _stableTicks, target = target100, held = hold,
            curve = CurveTick is { } cvt ? new
            {
                demand = Math.Round(cvt.DemandPercent, 1), inputC = Math.Round(cvt.InputC, 2), cvt.Held, cvt.Limit,
                limitPercent = cvt.LimitPercent is double lp ? Math.Round(lp, 1) : (double?)null, window = cvt.WindowSeconds, cvt.Blocked,
            } : null,
            model = new
            {
                samples = Thermal.Samples, used = _usedModel, fanForTarget = loop.ModelFan is double f ? Math.Round(f, 1) : (double?)null,
                tableFan = Math.Round(loop.TableFeedForward, 1), offset = Math.Round(_modelOffset, 2), residual = Math.Round(loop.Residual, 2),
                roomC = Math.Round(Thermal.RoomC, 1),
                steadyAtFanC = _applied is int a && Thermal.SteadyC(c.Power, a) is double ss ? Math.Round(ss, 1) : (double?)null,
            },
        };
    }

    /// <summary>Writes <paramref name="target"/> at the style's ramp rates. The status for a refused write, a failsafe, another
    /// program fighting or a ceiling the fans can't hold; null when the style's own status applies.</summary>
    private FanStatus? DriveSmart(SmartContext c, int target, double rampUp, double rampDown, double? shown, Vote steer)
    {
        var o = c.O;
        var ramped = o with { RampUpPerSecond = rampUp, RampDownPerSecond = rampDown };
        if (Drive(target, jump: c.Failsafe is not null, ramped, c.Dt) is { } blocked) return blocked;

        if (c.Failsafe is not null)
            return Status = SmartStatus(c, FanWhy.Failsafe, $"Full speed: {c.Failsafe}", shown, AlertSeverity.Warning, sensor: _failsafeSensor);
        if (_overrides >= OverridesBeforeWarning)
            return Status = SmartStatus(c, FanWhy.ForeignWriter, $"Auto {_applied}%, but another program keeps changing the fans. Close other fan tools.",
                                        shown, AlertSeverity.Warning);
        // "Can't hold the ceiling" with hysteresis: 3 s over at full fans to say so, 3 s under to stop.
        bool overAtMax = o.CeilingC > 0 && _applied >= _range.Max && c.CeilingInput > c.Ceiling;
        bool underCeiling = !(c.CeilingInput > c.Ceiling - 0.5);
        _ceilingTicks = overAtMax ? Math.Max(1, _ceilingTicks + 1) : underCeiling ? Math.Min(-1, _ceilingTicks - 1) : _ceilingTicks;
        if (_ceilingTicks >= 3) _ceilingWarning = true;
        else if (_ceilingTicks <= -3) _ceilingWarning = false;
        if (_ceilingWarning)
            return Status = SmartStatus(c, FanWhy.Ceiling, $"Auto · {What(c.Activity)}fans at maximum and {c.CeilingName} {c.CeilingInput:F0} °C is still over the {c.Ceiling:F0} °C ceiling",
                                        shown, AlertSeverity.Warning, steer.Name);
        return null;
    }
}

/// <summary>An exponential average over <c>seconds</c>, stepped by <c>dt</c>: the one formula every smoothing in fan control uses.</summary>
internal static class Ema
{
    public static double Next(double x, double raw, double dt, double seconds) => x + (raw - x) * dt / (seconds + dt);
    /// <summary>No value yet: the reading itself.</summary>
    public static double Next(double? x, double raw, double dt, double seconds) => x is double v ? Next(v, raw, dt, seconds) : raw;
}

/// <summary>
/// Attack, hold and ease-down: a new high counts at once and is held for <see cref="FanController.HeavyHoldSeconds"/>
/// (restarted while readings stay within <see cref="FanController.HoldBandC"/> of it), then eases down over
/// <see cref="FanController.HeavyEaseDownSeconds"/>.
/// </summary>
internal sealed class HeldHigh
{
    private TimeSpan _heldUntil;
    public double? Value { get; private set; }

    /// <summary>Takes <paramref name="x"/>; without <paramref name="hold"/>, it just follows it.</summary>
    public double Update(double x, TimeSpan now, double dt, bool hold = true)
    {
        if (Value is not double v || !hold || x >= v - FanController.HoldBandC)
        {
            Value = Value is double v0 && hold ? Math.Max(v0, x) : x;
            Hold(now);
        }
        else if (now >= _heldUntil) Value = Ema.Next(v, x, dt, FanController.HeavyEaseDownSeconds);
        return Value.Value;
    }

    /// <summary>Holds the high a full hold time from now.</summary>
    public void Hold(TimeSpan now) => _heldUntil = now + TimeSpan.FromSeconds(FanController.HeavyHoldSeconds);

    public void Clear() => Value = null;
}
