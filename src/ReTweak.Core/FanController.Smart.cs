namespace ReTweak.Core;

/// <summary>Auto (Smart mode): the closed-loop controller and its input.</summary>
public sealed partial class FanController
{
    /// <summary>
    /// Smart: fan % = load estimate + Kp·error + integral, ramped, clamped to the driver's range.
    /// The load estimate (25% idle to 80% at the power limit) moves the fans as soon as power changes;
    /// the PI term then trims the temperature onto the target. Starting takes over from wherever the
    /// driver had the fans (bumpless), and the integral stops growing while the output is pinned
    /// (anti-windup) so it doesn't overshoot when the load drops.
    /// </summary>
    private FanStatus SmartTick(FanOptions o, FanTemps t, string? failsafe, double temp, string input, double dt)
    {
        double smoothedC = temp; // before the hold below replaces it: the thermal model learns from the real reading
        // 1. What is the user doing, and how should Auto behave for it?
        (_activity.Games, _activity.GameFolders) = (o.Games, o.GameFolders);
        var activity = o.AdaptToActivity && t.Activity is { } sample ? _activity.Update(sample) : ActivityKind.Unknown;
        var profile = activity != ActivityKind.Unknown && o.Activities.TryGetValue(activity, out var p)
            ? p : new ActivityProfile(o.SmartTargetHotspotC, o.SmartPriority, 3);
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
        var nowT = _clock();
        // A dip just ended (load back at its held level): the die cooled a little during it and needs a few seconds
        // to warm back up. One more hold covers that, so the fans don't ease off just as the load returns.
        bool loadLow = t.PowerFraction is double pfNow && double.IsFinite(pfNow) && pfNow < _leadHold - 0.05;
        if (heavy && _loadWasLow && !loadLow) _envelopeHeldUntil = nowT + TimeSpan.FromSeconds(HeavyHoldSeconds);
        _loadWasLow = heavy && loadLow;
        // The hold restarts while the reading stays within its normal jitter of the high, so it counts from when a
        // real drop began, not from the last noisy peak.
        if (_envelope is not double env || !heavy || temp >= env - HoldBandC)
        {
            _envelope = _envelope is double e0 && heavy ? Math.Max(e0, temp) : temp;
            _envelopeHeldUntil = nowT + TimeSpan.FromSeconds(HeavyHoldSeconds);
        }
        else if (nowT >= _envelopeHeldUntil)
            _envelope = env + (temp - env) * dt / (HeavyEaseDownSeconds + dt);
        temp = _envelope.Value;
        bool targetScale = input is "hotspot" or "average"; // the activity targets are on the hotspot's scale
        double primaryTarget = targetScale ? profile.TargetHotspotC
                             : activity == ActivityKind.Unknown ? o.SmartTargetCoreC : profile.TargetHotspotC - 8;
        // A new activity's target arrives over ~TargetEaseSeconds instead of at once: a jump from Desktop 43 °C to
        // Gaming 57 °C dipped the fans 97% -> 80% as a game started, and Gaming -> Idle spiked them 42% -> 87%
        // after quitting (logs, 2026-10-21). A rising one starts from the temperature when that's already above the old
        // target: from the old target, the new, tighter tuning met a big error at once and swung the fans
        // 55% -> 71% -> 30% in 12 s as Roblox got busy (log, 2026-10-27).
        if (_easedTarget is double from && primaryTarget > from && primaryTarget != _easeTo) _easedTarget = Math.Min(primaryTarget, Math.Max(from, temp));
        _easeTo = primaryTarget;
        SmartTargetC = primaryTarget;
        _easedTarget = _easedTarget is double et ? et + (primaryTarget - et) * dt / (TargetEaseSeconds + dt) : primaryTarget;
        primaryTarget = _easedTarget.Value;
        double primaryLimit = targetScale ? o.FailsafeHotspotC : o.FailsafeTempC;
        // Under the failsafe it steers to: on the core's scale (no hotspot) a high activity target (100 - 8 = 92) sat above
        // the 88 °C core failsafe, and the votes flipped so the fans fell as it heated (review, 2026-11-03).
        primaryTarget = Math.Min(primaryTarget, primaryLimit - 3); // 3 °C: the reading's noise grazed a 1 °C margin
        double span = primaryLimit - primaryTarget;

        // 2. Every sensor votes, scaled to its own headroom: 0 = at its target, span = at its limit.
        //    The most urgent one steers. Secondary sensors' targets sit near their limits, so they only
        //    take over when they're the real problem (hot VRAM or VRMs while the hotspot looks fine).
        var votes = new List<(string Name, double Value, double Target, double Error)> { (input, temp, primaryTarget, temp - primaryTarget) };
        void Vote(string name, double? value, double target, double limit)
        {
            if (value is double v && limit > target) votes.Add((name, v, target, (v - target) / (limit - target) * span));
        }
        if (input != "core") Vote("core", t.CoreC, o.FailsafeTempC - 8, o.FailsafeTempC);
        Vote("memory", t.MemoryC, o.MemoryTargetC, o.FailsafeMemoryC);
        Vote("memory chips", t.MemoryChipMaxC, o.MemoryChipTargetC, o.MemoryChipLimitC);
        Vote("VRM", t.VrmMaxC, o.VrmTargetC, o.VrmLimitC);
        // The ceiling: starts pushing 3 °C below it.
        // Measured on the 1 s average, not the peak: the peak jumps ~±4 °C second to second, and steering on it
        // made the fans hunt between ~67% and 96% in a real game (diagnostic log, 2026-10-20). Failsafes still
        // use the peak.
        // Always on the hotspot itself when there is one, whatever Auto steers on.
        string ceilingName = t.HotspotC is not null ? "hotspot" : "core";
        double? ceilingInput = t.HotspotC ?? t.CoreC;
        double ceiling = t.HotspotC is not null ? o.CeilingC : o.CeilingC - 8;
        // The chart's x axis is Auto's input; in Curve style without a hotspot, the core plus the curve's offset.
        double chartShift = o.SmartStyle == SmartStyle.Curve && input == "core"
            ? (o.SmartInput == SmartInput.Average ? CoreToAverageC : CoreToHotspotC) : 0;
        // The ceiling on that axis: checked on the hotspot, so with the average as input it sits half the core-hotspot
        // spread lower, and the red line drawn at CeilingC was ~4 °C right of where it trips (review, 2026-11-10).
        double? inputNow = input == "average" ? (t.CoreC + t.HotspotC) / 2 : input == "hotspot" ? t.HotspotC : t.CoreC;
        ChartCeilingC = o.CeilingC > 0 && inputNow is double inNow && ceilingInput is double ceilNow ? ceiling + (inNow - ceilNow) + chartShift : null;
        // A light listed game runs on Desktop's profile: its curve and lessons are Desktop's too (review, 2026-11-09).
        CurveActivity = lightGame ? ActivityKind.Desktop : activity;
        // The dashed target on that axis: Target style steers the core to the target - 8 without a hotspot, and the line at
        // the hotspot target sat 8 °C right of the dot (review, 2026-11-10). Under the failsafe cap like the steering, but
        // not eased: the line shows the new target at once. Curve style's input carries its own offset.
        ChartTargetC = o.SmartStyle == SmartStyle.Curve ? profile.TargetHotspotC : Math.Min(SmartTargetC ?? primaryTarget, primaryLimit - 3);
        // Held like the target's high: rises count at once, readings within the normal jitter keep the high, and only a
        // real drop eases in. The raw reading jumps ~0.75 °C a second, which flipped steering between the ceiling and
        // the target and swung the fans 44-100% (simulation).
        // Twice as urgent per °C as the primary target, not scaled like the other votes: squeezing the whole
        // target-to-failsafe span into this 3 °C band made ~47% fan per °C on Tight. The integral holds it at the
        // start point; full fans come once it's well over.
        if (ceilingInput is not double cv) _ceilingEnv = null;
        else if (_ceilingEnv is not double ce || cv >= ce - HoldBandC)
        {
            _ceilingEnv = Math.Max(_ceilingEnv ?? cv, cv);
            _ceilingHeldUntil = nowT + TimeSpan.FromSeconds(HeavyHoldSeconds);
        }
        else if (nowT >= _ceilingHeldUntil) _ceilingEnv = ce + (cv - ce) * dt / (HeavyEaseDownSeconds + dt);
        if (o.CeilingC > 0 && _ceilingEnv is double cenv)
            votes.Add(($"{ceilingName} ceiling", cenv, ceiling - 3, (cenv - (ceiling - 3)) * CeilingGain));
        var steer = votes.MaxBy(v => v.Error);
        double error = steer.Error;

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
        if (heavy && power >= _leadHold - 0.05) _powerHeldUntil = nowT + TimeSpan.FromSeconds(HeavyHoldSeconds);
        double decay = heavy && nowT < _powerHeldUntil ? 0 : 0.02 * dt;
        _leadHold = Math.Max(projected, Math.Max(power, _leadHold - decay));
        // Light profiles (idle, desktop, video, a light game): the load estimate follows power averaged over
        // LightPowerSeconds. Roblox at 10-20 % load drew 55 -> 100 W bursts of a few seconds; the estimate followed
        // each one and swung the fans 32-71 % while the temperature moved 38.5-44 °C (log, 2026-10-27). A few seconds
        // of power barely warm the card; the temperature correction covers a lasting change.
        _slowPower = _slowPower is double sp ? sp + (power - sp) * dt / (LightPowerSeconds + dt) : power;
        bool smoothLoad = !heavy && activity != ActivityKind.Unknown;
        double predicted = smoothLoad ? _slowPower.Value : _leadHold;

        // 0 RPM: an absolute threshold, like the curve's, rather than a distance below the target. The old rule
        // (20 °C under target, under 15% power, idle only) never engaged on an RTX 5080 Astral: it idles at
        // ~60 W (16% of its limit) with the hotspot ~40 °C, and the desktop counts as its own activity.
        // Leaves SmartIdleStopGapC above the threshold (5 °C by default), at 30% power, when another sensor nears its target, or on a busy game.
        // The thermal model learns the temperature's rate of change at this power and fan speed, on the smoothed reading before
        // the hold above (the card's real trajectory). Only from back-to-back Auto ticks: after a stretch in another mode or
        // without a reading, the last reading is minutes old while dt is one tick, and a game's warm-up read as a 15 °C/s
        // jump (audit, 2026-10-29). Fan unknown (null): no lesson this tick, but the reading counts for the next one.
        double? tempRate = null; // °C/s, back-to-back Auto ticks only
        void Learn(double? fanFraction)
        {
            if (_modelLastC is double lastC && _modelLastTick == _ticks - 1 && dt > 0)
            {
                tempRate = (smoothedC - lastC) / dt;
                _tempTrend += (tempRate.Value - _tempTrend) * dt / (TempTrendSeconds + dt);
                if (fanFraction is double f && powerKnown && failsafe is null) Thermal.Update(power, smoothedC, f, tempRate.Value);
            }
            (_modelLastC, _modelLastTick) = (smoothedC, _ticks);
        }

        // A light listed game too: Roblox flipping Gaming/Video with a video window started and stopped the fans 7 times in
        // 5 min at a 37 °C average, under the 40 °C stop (log, 2026-11-10).
        bool lightActivity = lightGame || activity is ActivityKind.Idle or ActivityKind.Desktop or ActivityKind.Video or ActivityKind.Unknown;
        if (o.SmartIdleStop && failsafe is null && lightActivity)
        {
            double stopBelow = targetScale ? o.SmartIdleStopBelowC : o.SmartIdleStopBelowC - 8;
            // Curve style draws its chart on the curve's input (chartShift above): the zone and the stopped dot go there
            // too, or they sat 8 °C left of the dot (review, 2026-11-09).
            ZeroRpmZone = (stopBelow + chartShift, stopBelow + o.SmartIdleStopGapC + chartShift);
            double others = votes.Skip(1).Select(v => v.Error).DefaultIfEmpty(double.MinValue).Max();
            // Once the fans come back they run at least a minute, so a card that idles near the threshold
            // cycles slowly instead of stopping and starting every few seconds.
            var now = _clock();
            bool wasIdle = _smartIdle;
            _smartIdle = _smartIdle
                ? temp < stopBelow + o.SmartIdleStopGapC && power < 0.30 && others < -5
                : temp < stopBelow && power < 0.25 && others < -10 && !(now - _idleExitAt < TimeSpan.FromSeconds(60));
            if (wasIdle && !_smartIdle) _idleExitAt = now;
            if (_smartIdle)
            {
                ZeroRpmStopped = true;
                _smartRunning = false;
                RestartCurve(); // fans stopped: the stretch before isn't steady, and the input comes back from the real reading
                Release();
                // Stopped fans are a fan speed too (0 %): without these the model never saw its "no fan" end and read light
                // loads 3-5 °C too cool (log, 2026-10-29). While they spin down after the handover, no lesson.
                Learn(t.FansStopped ? 0 : null);
                return Status = new(FanMode.Smart, null, $"Auto · 0 RPM, driver can stop the fans ({input} {temp:F0} °C, back on at {stopBelow + o.SmartIdleStopGapC:F0} °C)", SourceTempC: temp + chartShift,
                                    Curve: o.SmartStyle == SmartStyle.Curve ? CurveCopy(CurveActivity) : null,
                                    Activity: activity);
            }
        }
        else
        {
            // Left by a game, a failsafe or 0 RPM turned off: the minute's guard still applies (review, 2026-11-11).
            if (_smartIdle) _idleExitAt = _clock();
            _smartIdle = false;
        }

        // Curve style: the fans follow the activity's learned curve on the input smoothed over 15 s; the PI below only runs
        // for a limit (memory, chips, VRM, core, the ceiling) over its own target, and can only add fan (spec, 2026-11-09).
        bool curveStyle = o.SmartStyle == SmartStyle.Curve;
        LearnedCurve? curve = null;
        double curveDemand = 0, curveIn = 0, curveTarget = profile.TargetHotspotC;
        bool limitActive = false, readable = true;
        if (curveStyle)
        {
            bool noHotspot = input == "core";
            double raw = noHotspot ? smoothedC + (o.SmartInput == SmartInput.Average ? CoreToAverageC : CoreToHotspotC) : smoothedC;
            // A non-number would stick in the average and read as the minimum: full speed instead until a reading.
            readable = double.IsFinite(raw);
            if (readable) _curveInputC = _curveInputC is double ci ? ci + (raw - ci) * dt / (CurveSmoothSeconds + dt) : raw;
            else _curveInputC = null;
            curveIn = _curveInputC ?? 0;
            var curveActivity = CurveActivity;
            curve = CurveFor(curveActivity);
            curveDemand = readable ? curve.PercentAt(curveIn) : _range.Max;
            var limits = votes.Skip(1).Where(v => v.Error > 0).ToList();
            limitActive = limits.Count > 0;
            if (limitActive) { steer = limits.MaxBy(v => v.Error); error = steer.Error; }
            if (limitActive && !_curveLimitWas) _smartRunning = false; // the limit's PI starts from where the fans are
            _curveLimitWas = limitActive;
            // With 0 RPM on, the fans run only from the stop temperature to the gap above it at light load: an average there
            // always read as over a nearby target, and the curve only ever went up (review, 2026-11-09).
            double zeroBand = (targetScale ? o.SmartIdleStopBelowC : o.SmartIdleStopBelowC - 8) + o.SmartIdleStopGapC;
            string? why = failsafe is not null ? "failsafe" : !readable ? "no reading" : limitActive ? "limit active" : noHotspot ? "no hotspot"
                        : !powerKnown ? "unsteady power"
                        : o.SmartIdleStop && lightActivity && curveIn < zeroBand ? "0 RPM band"
                        : _applied is int atNow && atNow <= _range.Min && curveIn < curveTarget ? "at minimum" : null;
            _winPowerSmooth = _winPowerSmooth is double wp ? wp + (power - wp) * dt / (CurveSmoothSeconds + dt) : power;
            if (_winActivity != curveActivity)
            {
                if (_winActivity is not null) why ??= "activity changed";
                ResetWindow(curveActivity);
            }
            // Steady: the 15 s power within 5 % of the window's mean, and at least 1 % of the limit (4 W) at idle.
            else if (why is null && _winTicks > 0
                     && Math.Abs(_winPowerSmooth.Value - _winPowerSum / _winTicks) > Math.Max(0.05 * (_winPowerSum / _winTicks), 0.01))
                why = "unsteady power";
            if (why is not null) ResetWindow(curveActivity);
            else
            {
                (_winTicks, _winSeconds, _winTempSum, _winPowerSum) = (_winTicks + 1, _winSeconds + dt, _winTempSum + curveIn, _winPowerSum + _winPowerSmooth.Value);
                if (_winSeconds >= CurveWindowSeconds)
                {
                    double avg = _winTempSum / _winTicks;
                    double[] before = [.. curve.Percents];
                    double? step = curve.Learn(avg, curveTarget);
                    CurveDecided?.Invoke(new CurveDecision(curveActivity, avg, curveTarget, step, before, [.. curve.Percents]));
                    // A step is under the 5 % output hold: held, it never reached the fans, and the next window saw the same
                    // temperature and stepped again, 6 % before they moved (review, 2026-11-11).
                    if (step is not null) (curveDemand, _heldDemand) = (readable ? curve.PercentAt(curveIn) : _range.Max, null); // this tick on the new curve
                    ResetWindow(curveActivity);
                }
            }
            CurveTick = new CurveTick(curveActivity, curveTarget, readable ? curveIn : double.NaN, curveDemand, false, limitActive ? steer.Name : null, null,
                                      (int)_winSeconds, why);
        }
        else CurveTick = null;

        // 4. Proportional-integral on the steering error, on top of the learned load estimate.
        Learn(_applied is int fanNow ? fanNow / 100.0 : null);
        double tableFeedForward = Airflow.Estimate(predicted);
        // The model corrects the table's level, it doesn't replace it: the gap between them eases in over ModelEaseSeconds,
        // and the table keeps everything fast (look-ahead, holds through dips, averaged bursts). Used directly, the model's
        // steeper fan-per-watt and its refitting on noisy readings swung the fans on a light game's bursts (477 % of
        // movement vs 312 %), dropped them 33 % in a 5 s loading screen and made the look-ahead peak hotter (simulation).
        double? modelFan = o.SmartLearnedModel ? Thermal.FanFor(predicted, primaryTarget) : null;
        double gap = modelFan is double mf ? Math.Clamp(mf, _range.Min, _range.Max) - tableFeedForward : 0;
        // Slow even after a target change: easing in over 20 s for 90 s after one stacked on the temperature correction,
        // ran the fans to 99 % and undershot a new 62 °C target to 57.9 °C, average miss 1.48 -> 2.02 °C (simulation).
        _modelOffset += (gap - _modelOffset) * dt / (ModelEaseSeconds + dt);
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
        if (!_smartRunning)
        {
            // Bumpless: pick the integral so the first output is where the fans already are. If that needs an
            // integral pushing against the error (e.g. positive while far below target), the gap is the
            // proportional term saturating, not a lasting offset: start at zero and let the ramp limit move
            // the fans from where the driver had them. (Seen in a diagnostic log: +60 at 43 °C below target.)
            double now0 = _applied ?? _readTarget() ?? feedForward;
            double bumpless = now0 - feedForward - tune.Kp * effective;
            _integral = bumpless * effective < 0 ? 0 : Math.Clamp(bumpless, -60, 60);
            _smartRunning = true;
            _stableTicks = 0; // that integral is the gap from whatever ran before, not a lesson about this load
            // Not in Curve style, where this runs each time a limit trips: the hold and the ceiling's held high outlast it,
            // or a limit flickering at its target dropped the high the envelope holds (review, 2026-11-09).
            if (!curveStyle) { _heldDemand = null; _ceilingEnv = null; }
        }

        double unclamped = feedForward + tune.Kp * effective + _integral;
        bool pinnedHigh = unclamped >= _range.Max && effective > 0, pinnedLow = unclamped <= _range.Min && effective < 0;
        // While the look-ahead is adding fan, being briefly below target is its doing, not a lasting surplus:
        // don't let the integral unwind, or it's missing when the projected heat actually arrives.
        // Not the smoothed light-profile estimate: it sits above power after a burst ends, with no heat on its way.
        bool leading = !smoothLoad && predicted > power + 0.01;
        if (!pinnedHigh && !pinnedLow && !(leading && effective < 0)) _integral = Math.Clamp(_integral + tune.Ki * effective * dt, -60, 60);
        else if (_integral * effective < 0) _integral *= Math.Exp(-dt / 10); // pinned, and the integral points the wrong way: drain it

        // 5. Learning: holding the target with a steady integral means the load estimate is off for this
        //    card at this power. After 20 s on target, move it into the airflow table a little at a time.
        // "On target" allows for the hotspot's normal jitter: a tight dead band alone would never stay put for 20 s.
        _stableTicks = Math.Abs(error) <= Math.Max(tune.DeadbandC, 1.5) && !pinnedHigh && !pinnedLow && failsafe is null
                       && powerKnown && Math.Abs(slope) < 0.01 ? _stableTicks + 1 : 0;
        double learned = 0;
        // Not the table while the model corrects it: the correction would take back whatever the table learned, and the two
        // would chase each other into the table's limits. The residual on top of the model instead.
        var into = _usedModel ? (LearnResidual ? Residual : null) : Airflow;
        if (!curveStyle && _stableTicks >= 20 && Math.Abs(_integral) > 0.5 && into is not null)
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
        else if (!curveStyle && useResidual && powerKnown && failsafe is null && effective != 0)
        {
            if (effective < 0 && _tempTrend <= ClimbingCPerSecond && feedForward > _range.Min)
                learned = Residual.Learn(predicted, -Math.Min(ResidualDownPerSecond * dt, feedForward - _range.Min));
            else if (effective > 0 && feedForward < _range.Max)
                learned = Residual.Learn(predicted, Math.Min(2 * ResidualDownPerSecond * dt, _range.Max - feedForward));
            if (learned != 0) Residual.KeepRising(Airflow.Estimate, lowered: learned < 0);
        }

        // Small moves are the temperature's wobble: hold. On the uncapped demand, so full speed is left as easily as it's
        // reached: holding the capped value kept the fans at 100% for 5 minutes under target (log, 2026-10-27).
        double demand = feedForward + tune.Kp * effective + _integral;
        double? limitDemand = curveStyle && limitActive ? demand : null;
        if (curveStyle) demand = limitDemand is double ld ? Math.Max(curveDemand, ld) : curveDemand;
        bool hold = Holds(demand, _heldDemand, _range);
        if (CurveTick is { } ct) CurveTick = ct with { Held = hold, LimitPercent = limitDemand };
        if (hold) demand = _heldDemand!.Value;
        else _heldDemand = demand;
        int target100 = failsafe is not null ? 100 : (int)Math.Round(Math.Clamp(demand, _range.Min, _range.Max));
        _lastSmart = new
        {
            activity = activity.ToString(), activityReason = _activity.Reason, profile,
            steering = steer.Name, votes = votes.Select(v => new { v.Name, v.Value, v.Target, error = Math.Round(v.Error, 2) }),
            power = Math.Round(power, 3), slope = Math.Round(slope, 4), predicted = Math.Round(predicted, 3),
            feedForward = Math.Round(feedForward, 2), proportional = Math.Round(tune.Kp * effective, 2),
            integral = Math.Round(_integral, 2), unclamped = Math.Round(unclamped, 2), pinnedHigh, pinnedLow,
            learned = Math.Round(learned, 4), stableTicks = _stableTicks, target = target100, held = hold,
            curve = CurveTick is { } cvt ? new
            {
                demand = Math.Round(cvt.DemandPercent, 1), inputC = Math.Round(cvt.InputC, 2), cvt.Held, cvt.Limit,
                limitPercent = cvt.LimitPercent is double lp ? Math.Round(lp, 1) : (double?)null, window = cvt.WindowSeconds, cvt.Blocked,
            } : null,
            model = new
            {
                samples = Thermal.Samples, used = _usedModel, fanForTarget = modelFan is double f ? Math.Round(f, 1) : (double?)null,
                tableFan = Math.Round(tableFeedForward, 1), offset = Math.Round(_modelOffset, 2), residual = Math.Round(residual, 2),
                roomC = Math.Round(Thermal.RoomC, 1),
                steadyAtFanC = _applied is int a && Thermal.SteadyC(power, a) is double ss ? Math.Round(ss, 1) : (double?)null,
            },
        };

        var ramped = curveStyle ? o with { RampUpPerSecond = CurveRampUpPerSecond, RampDownPerSecond = CurveRampDownPerSecond }
                                : o with { RampUpPerSecond = tune.RampUp, RampDownPerSecond = tune.RampDown };
        // A failsafe shows the reading, not the 15 s average; no readable input shows no temperature, not 0 °C (review).
        double? shown = !curveStyle || failsafe is not null ? temp : readable ? curveIn : null;
        IReadOnlyList<double>? curveNow = curve?.Percents.ToArray();
        if (Drive(target100, jump: failsafe is not null, ramped, dt) is { } blocked) return blocked;

        string what = activity == ActivityKind.Unknown ? "" : $"{activity} · ";
        if (failsafe is not null)
            return Status = new(FanMode.Smart, _applied, $"Full speed: {failsafe}", AlertSeverity.Warning, SourceTempC: shown, Curve: curveNow, Activity: activity);
        if (_overrides >= OverridesBeforeWarning)
            return Status = new(FanMode.Smart, _applied, $"Auto {_applied}%, but another program keeps changing the fans. Close other fan tools.",
                                AlertSeverity.Warning, SourceTempC: shown, Curve: curveNow, Activity: activity);
        // "Can't hold the ceiling" with hysteresis: 3 s over at full fans to say so, 3 s under to stop.
        bool overAtMax = o.CeilingC > 0 && _applied >= _range.Max && ceilingInput > ceiling;
        bool underCeiling = !(ceilingInput > ceiling - 0.5);
        _ceilingTicks = overAtMax ? Math.Max(1, _ceilingTicks + 1) : underCeiling ? Math.Min(-1, _ceilingTicks - 1) : _ceilingTicks;
        if (_ceilingTicks >= 3) _ceilingWarning = true;
        else if (_ceilingTicks <= -3) _ceilingWarning = false;
        if (_ceilingWarning)
            return Status = new(FanMode.Smart, _applied, $"Auto · {what}fans at maximum and {ceilingName} {ceilingInput:F0} °C is still over the {ceiling:F0} °C ceiling",
                                AlertSeverity.Warning, SourceTempC: shown, Curve: curveNow, Activity: activity, Steering: steer.Name);
        if (curveStyle)
            return Status = new(FanMode.Smart, _applied, $"Auto · {what}{_applied}% · curve {input} {(readable ? $"{curveIn:F1} °C" : "no reading")} → {curveTarget:F0} °C" +
                                (limitActive ? $" · {steer.Name} over its target" : ""),
                                SourceTempC: shown, Activity: activity, Steering: limitActive ? steer.Name : "curve", Curve: curveNow);
        return Status = new(FanMode.Smart, _applied, $"Auto · {what}{_applied}% · {steer.Name} {steer.Value:F1} °C → {steer.Target:F0} °C",
                            SourceTempC: shown, Curve: curveNow, Activity: activity, Steering: steer.Name);
    }

    /// <summary>Auto's input: the hotspot (core without one), or the average of core and hotspot.</summary>
    private static (double? Temp, string Name) SmartSource(FanOptions o, FanTemps t)
    {
        if (o.SmartInput == SmartInput.Average && t.CoreC is double core && t.HotspotC is double hot)
            return ((core + hot) / 2, "average");
        return (t.HotspotC ?? t.CoreC, t.HotspotC is null ? "core" : "hotspot");
    }
}
