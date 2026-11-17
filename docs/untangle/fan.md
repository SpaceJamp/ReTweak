# Fan area: what should change together

Scope: src/ReTweak.Core/FanController.cs, FanController.Smart.cs, FanController.Driver.cs, FanOptions.cs, LearnedCurve.cs,
CurveMinute.cs, FanMinute.cs, ThermalModel.cs, AirflowStore.cs, AdaptiveAuto.cs, PowerEmergency.cs, FanWatchdog.cs,
Efficiency.cs, ClockLimits.cs. Callers read: GpuControl.cs, AppSettings.cs, GpuMonitor.cs, Interop/Nvml.cs, App/MainWindow.axaml.cs,
App/ViewModels.cs, App/Program.cs, App/App.axaml.cs, Cli/Simulate.cs, Cli/CurveReport.cs. Read-only review; nothing edited.

## 1. The input's scale (hotspot / average / core) is a string plus loose offsets

- Fix idea: one `InputScale` value (enum or small record) made once per tick by SmartSource. It carries the name, the offset to the hotspot scale (0, CoreToAverageC, CoreToHotspotC/8) and the raw reading. Every "- 8", every `input == "core"` and every chart shift reads from it.
  - src/ReTweak.Core/FanController.Smart.cs:60 — `profile.TargetHotspotC - 8`: core-scale offset as a bare literal (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:85 — `o.FailsafeTempC - 8`: the same literal 8, with another meaning (the core vote's target) (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:96 — `o.CeilingC - 8`: core ceiling offset, literal again (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:178 — `o.SmartIdleStopBelowC - 8` (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:237 — the same stop-below expression as :178, copied, not reused (hidden link)
  - src/ReTweak.Core/FanController.cs:121 — `CoreToHotspotC = 8` exists, but none of the five `- 8` sites above use it (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:98-99 and :221 — the same `SmartInput == Average ? CoreToAverageC : CoreToHotspotC` choice written twice (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:102 — `inputNow` works out SmartSource's formula again ((core+hot)/2, hotspot, core). SmartSource already returned that value as `raw` (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:58, 85, 98, 102, 220 — the scale is tested with string compares on "hotspot"/"average"/"core" that SmartSource (:422-423) makes. A renamed label silently changes the steering (hidden link)
  - src/ReTweak.Core/FanController.cs:82 — the comment says `"hotspot" or "core"`, but "average" is a third value. The string contract has already drifted (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:94-96 — the ceiling picks hotspot or core again with its own null check, separate from the input choice (hidden link)
  - src/ReTweak.Core/FanOptions.cs:124, 143 and AdaptiveAuto.cs:16 — "8 °C lower" written into the docs as a third copy of the offset (hidden link)
  - src/ReTweak.Core/FanMinute.cs:61 and GpuControl.cs:232-233 — the "average" input is worked out again for the minute log. With no hotspot, GpuControl reads `AverageAvgC` (null), while SmartSource falls back to the core. The model minute then drops a value the controller did steer on (hidden link)
  - src/ReTweak.Core/GpuControl.cs:220 — the minute's target is `SmartProfile.TargetHotspotC`. The controller steers on `TargetHotspotC - 8` without a hotspot, and on SmartTargetCoreC for Unknown, so the logged target is not the one used. Fan.SmartTargetC (used at :244) is the right one (hidden link)

## 2. One "attack / hold / ease-down" filter and one EMA, copied many times

- Fix idea: a tiny `HeldHigh` type (value, heldUntil; Update(x, now, dt, heavy)) and one `Ema(ref double? x, raw, dt, seconds)` helper.
  - src/ReTweak.Core/FanController.Smart.cs:50-57 and :116-122 — the temperature envelope and the ceiling envelope are the same algorithm (HoldBandC, HeavyHoldSeconds, HeavyEaseDownSeconds), copied with small differences (only the first is gated on `heavy`) (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:142-144 — the power hold is a third take on "hold while within a band of the high", with its own 0.05 band (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:45 and :142 — the `_leadHold - 0.05` band is written twice (hidden link)
  - `x + (raw - x) * dt / (T + dt)` appears 9 times: FanController.cs:443; FanController.Smart.cs:56, 69, 122, 149, 167, 224, 242, 284 (hidden link: copied formula)
  - src/ReTweak.Core/FanController.Smart.cs:303 and :317 — the integral clamp ±60 is written twice (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:323 — `Math.Max(tune.DeadbandC, 1.5)`: 1.5 is "the hotspot's normal jitter", the same idea and value as HoldBandC (FanController.cs:60), but written as a separate literal (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:74 and :109 — the `primaryLimit - 3` failsafe margin is written twice. Separately, `ceiling - 3` at :124 (twice on that line) is the ceiling's start (hidden link)

## 3. SmartTick is two controllers in one 400-line method

- Fix idea: split SmartTick into a shared front (activity and profile, votes, holds, 0 RPM) that returns a context, then `CurveStyleTick` and `TargetStyleTick`. Move the Curve style's tuning window into a `CurveTuner` class next to LearnedCurve that owns the `_win*` fields.
  - src/ReTweak.Core/FanController.Smart.cs:214, 308, 329, 347, 359-360, 388, 391, 410 — eight `curveStyle` branches thread through one method. A Target-style change has to read the Curve paths and the other way round (needless link)
  - src/ReTweak.Core/FanController.cs:122-132 vs FanController.Smart.cs:237-267 — the tuning window's state and constants (`_win*`, CurveWindowSeconds, ResetWindow) live in FanController.cs, its logic in Smart.cs, and LearnedCurve.cs:5-6 says "the caller decides when a stretch was steady". Window logic sits between three places (hidden link: related code split)
  - src/ReTweak.Core/FanController.cs:37-92 — every Smart field is declared in FanController.cs while the logic is in FanController.Smart.cs. The partial split by "job" (comment :17-18) splits fields from their users (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:268 then :362 — CurveTick is built with `Held: false, LimitPercent: null`, then patched with `with` 90 lines later. Readers of the property in between see half-filled data (hidden link: call order)
  - src/ReTweak.Core/FanController.Smart.cs:233 vs :308 — the bumpless restart is shared, but `if (!curveStyle)` keeps the hold and ceiling envelope only in Curve style. A style-specific rule sits inside the shared step (special case: the design didn't plan for the PI being re-entered often by Curve style's limits)
  - src/ReTweak.Core/FanController.Smart.cs:288 — `if (!o.SmartLearnedModel) Residual.Clear()` runs every tick, Curve style included, where the residual is never used (special case)

## 4. Resetting controller state is spread over many sites

- Fix idea: group Smart state into a `SmartState` object (or a few: Envelope, Ease, Integral, CurveInput). Give it named resets per event (EnterMode, InputChanged, StyleChanged, WriteFailed, Released). SetOptions, TickCore, Drive, ReleaseToDriver and ResetLearning then call one reset each.
  - `_smartRunning = false` is set in 10 places: FanController.cs:191, 283, 286, 338, 420, 514; FanController.Smart.cs:194, 233; plus the `!_smartRunning` gate at Smart.cs:295. A new PI field has to be added to every one by hand (hidden link)
  - `RestartCurve()` is called from 9 places: FanController.cs:173, 186, 287, 291, 300, 308, 422, 427; FanController.Smart.cs:195 (hidden link)
  - src/ReTweak.Core/FanController.cs:311-317 vs :414-423 — "start Auto over" is a mode-change list in SetOptions and a different input-change list in TickCore (one clears `_envelope/_easedTarget/_modelLastC`, the other `_slowPower/_leadHold/_ceilingEnv/_powerTrend`). Nothing shows which set is complete (hidden link)
  - src/ReTweak.Core/FanController.cs:177-194 — ResetLearning clears `_tempTrend`, `_modelOffset`, `_stableTicks`, `_heldDemand` by hand, a third partial list (hidden link)
  - src/ReTweak.Core/FanController.cs:336-337 and :348-351 — the ZeroRpmZone/Stopped pair is cleared in two places and copied into Status in two places. TickCore must set the properties so TickLocked can merge them afterwards (hidden link: call order)
  - src/ReTweak.Core/FanController.cs:442 — Auto's smoothing uses `SmartProfile` from the previous tick, because the profile is chosen later in SmartTick (the comment admits it) (hidden link: call order)
  - src/ReTweak.Core/FanController.Smart.cs:17 — `_activity.Games/GameFolders` are copied from the options on every tick instead of in SetOptions (needless link)

## 5. Status building copied

- Fix idea: small status helpers (`BlockedStatus(error)`, `FailsafeStatus(...)`, `OverrideStatus(mode)`), plus a local `Smart(text, severity)` in SmartTick that fills SourceTempC, Curve and Activity once.
  - src/ReTweak.Core/FanController.cs:408-410 and :518-520 — the blocked-write status (both the Driver and other-mode texts) is copied word for word (hidden link)
  - src/ReTweak.Core/FanController.cs:232 and :398 — "Automatic (driver)" literal twice (hidden link)
  - "Full speed: {failsafe}" status at FanController.cs:430, 473; FanController.Smart.cs:397; FanController.Driver.cs:56 (hidden link)
  - "another program keeps changing the fans" at FanController.cs:475 and FanController.Smart.cs:399 (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:397-415 — five `new FanStatus(FanMode.Smart, _applied, ..., SourceTempC: shown, Curve: curveNow, Activity: activity)` repeat the same tail (hidden link)
  - src/ReTweak.Cli/Simulate.cs:531, 537, 545, 554 — checks match on Status.Text prose ("curve", "ceiling over its target", "curve core"). Rewording a status breaks a check, and nothing in FanController shows that (hidden link)

## 6. Drive takes a whole FanOptions for three fields

- Fix idea: `Drive(int target, bool jump, double rampUp, double rampDown, double dt, FanMode mode)`.
  - src/ReTweak.Core/FanController.Smart.cs:388-389 — the tuning's ramp rates are smuggled into Drive by building `o with { RampUpPerSecond = ... }` (needless link)
  - src/ReTweak.Core/FanController.cs:482, 489-490, 518 — Drive reads only RampUp, RampDown and Mode from the options (needless link: shallow parameter)
  - src/ReTweak.Core/FanOptions.cs:285 — SmartTuning carries RampUp, RampDown and SmoothingSeconds that silently override the user's RampUpPerSecond, RampDownPerSecond and SmoothingSeconds (FanOptions.cs:93-96) in Auto. Two settings for one knob, and the user's do nothing in Auto (hidden link)

## 7. Error and restore contracts between FanController and GpuMonitor / Nvml

- Fix idea: return a typed result from the fan writes (`FanWriteError { Permission, Other }`), and let one side own the "undo half a write" rule.
  - src/ReTweak.Core/FanController.cs:509 — `error.Contains("administrator")` decides permission versus a retry. Interop/Nvml.cs:256-257 keeps "administrator" in the Linux text only so this match works (the comment there says so) (hidden link)
  - src/ReTweak.Core/FanController.cs:516 — calls `_restore()` after a failed write "to undo the fans that did change", but GpuMonitor.SetFanSpeed (GpuMonitor.cs:440) already rolls those fans back. The same rule is in two places (hidden link: copied logic)
  - src/ReTweak.Core/FanWatchdog.cs:98-115 — RestoreAllFans re-implements GpuMonitor.RestoreAutoFans (GpuMonitor.cs:448-463) straight on NVML, with its own Init and Shutdown (hidden link: copied logic)
  - src/ReTweak.Core/FanController.cs:236 — the GpuMonitor constructor reads the driver target from fan 0 only, so override detection (Drive :497-498) never sees a tool fighting fan 1 or 2 (special case: the design assumed all fans move together)
  - src/ReTweak.Core/FanController.cs:498 — `> 2` override tolerance, a bare literal (special case)

## 8. The learned state is five pieces handled one by one by GpuControl

- Fix idea: one `LearnedState` record (airflow, thermal, residual, curves, curves input) with `AirflowStore.Load(gpu)` / `Save(gpu, state)` and `FanController.Load(state)` / `LearnedCopy()`. The "residual belongs to its model" rule then lives in one place.
  - src/ReTweak.Core/GpuControl.cs:77-85 — four separate loads in a set order, plus a rule (residual only if `Thermal.Samples > 0`) that belongs to the model (hidden link)
  - src/ReTweak.Core/GpuControl.cs:552-554 and :567-573 — the same four saves are written twice (reset and periodic save), in different orders and error handling (hidden link)
  - src/ReTweak.Core/FanController.Smart.cs:288 vs GpuControl.cs:80 — "the correction belongs to the model" is enforced at runtime in SmartTick and at load time in GpuControl (hidden link: one rule split)
  - src/ReTweak.Core/GpuControl.cs:85 + Cli/Simulate.cs:760 — LoadCurves must come before the first `Options =`, or SetOptions' CurvesInput check (FanController.cs:297) resets the curves. Only a comment in the simulation says so (hidden link: call order)
  - src/ReTweak.Core/AirflowStore.cs:49-53 — the curves' SmartInput is stored as a fake activity key `"SmartInput": [n]` inside the curves dictionary. The file format relies on no ActivityKind being called "SmartInput" (hidden link)
  - src/ReTweak.Core/AirflowStore.cs:32-34 and :49-51 — LoadCurves and LoadCurvesInput each read and parse fan-curves.json; GpuControl calls both back to back (needless link)
  - src/ReTweak.Core/AirflowStore.cs:32, 49, 55 — a `folder` parameter only for the simulation, on the curve methods only. The other three stores can't be redirected (special case: tests need a store root, so it was added per method)
  - src/ReTweak.Core/AirflowStore.cs:10 — the class is named after the airflow table but stores the thermal model, the residual and the curves too (needless link: name hides the content)
  - src/ReTweak.Core/AirflowStore.cs:91-95 — a damaged file is replaced by a fresh dictionary, which drops every other GPU's entry in that file (special case: swallowed JsonException; the design didn't plan for keeping other keys)
  - src/ReTweak.Core/AirflowStore.cs:74-78, 102-106 — catch-all `Exception` turned into a Warn and null (special case: an accepted best-effort store, fine, but it hides programming errors too)

## 9. The curve's top point (72 °C, 45 °C start, 10 points) is copied

- Fix idea: the curve carries its own temperatures everywhere. Put `Temps` in FanStatus next to `Curve` (or a `CurveSnapshot(Temps, Percents)`), and drop the 72 defaults.
  - src/ReTweak.Core/LearnedCurve.cs:11, 26; CurveMinute.cs:10, 22, 28; FanOptions.cs:149; Cli/CurveReport.cs:12, 20 — the default top 72 is written 8 times (hidden link)
  - src/ReTweak.Core/LearnedCurve.cs:13 and FanOptions.cs:148 — the 45 °C start and 10-point count are in the code and in the options doc (hidden link)
  - src/ReTweak.Core/LearnedCurve.cs:53-55 — static PercentAt defaults `temps` to TempsC (top 72). That is wrong for any other top, and only Simulate.cs:953 omits it (surplus/trap)
  - src/ReTweak.Core/LearnedCurve.cs:11 — `TempsC` is used only as that default (surplus)
  - src/ReTweak.App/MainWindow.axaml.cs:487, 575 — the dashboard rebuilds the curve's temperatures from `LearnedCurve.Spread(o.SmartCurveTopC)` instead of reading the curve's own `Temps`. FanStatus.Curve (FanOptions.cs:312) carries percents with no temperatures (hidden link)
  - src/ReTweak.Core/GpuControl.cs:222 — CurveMinute gets the top from `_settings.Fans.SmartCurveTopC`, not from the curve whose points it logs (hidden link)
  - src/ReTweak.Core/LearnedCurve.cs:66 — the doc says "the last point (100 %) never moves", but the top is now `_max` (SmartCurveTopPercent) (hidden link: stale doc)
  - src/ReTweak.Core/AppSettings.cs:229-249 vs FanOptions.cs:226-230 — the ranges 1-15, 60-90, 20-100 and 25-70 are written in both Validate and the load-time clamp (hidden link: copied values)

## 10. Live controller properties vs the Status snapshot

- Fix idea: everything the UI reads per tick goes into FanStatus (one atomic snapshot), as was already done for ZeroRpmZone.
  - src/ReTweak.Core/FanController.cs:207-218, 253 — SmartTargetC, ChartTargetC, ChartCeilingC, CurveActivity, SmartProfile and FailsafeActive are read live by ViewModels.cs:502, 528-541. The comment at FanController.cs:350 says live reads can be torn, and the zone was moved into Status for that reason; these were not (hidden link: two conventions)
  - src/ReTweak.App/ViewModels.cs:522, 526-527, 534 — the zero-RPM state can be read from three properties, one atomic (FanZeroRpm) and two not (needless link)
  - src/ReTweak.App/ViewModels.cs:541 and FanController.Smart.cs:20 — the fallback profile `new ActivityProfile(SmartTargetHotspotC, SmartPriority, 3)` is copied, lead 3 included (hidden link)

## 11. Options record: mappings and settings that duplicate each other

- Fix idea: one `FanSource` -> (reading, failsafe, name) table on FanOptions, used by SourceTemp, Validate and the chart.
  - src/ReTweak.Core/FanOptions.cs:218-224, FanController.cs:529-535, App/MainWindow.axaml.cs:440-442 — three switches over FanSource (failsafe per source, reading per source, chart failsafe line). The chart's copy leaves out the min-of-three rule for Hottest (hidden link)
  - src/ReTweak.Core/FanOptions.cs:295-301 + MainWindow.axaml.cs:429 — SourceName gives a string that the chart then switches on again to get the label ("core" => "GPU core") (hidden link)
  - src/ReTweak.Core/FanOptions.cs:81, FanController.cs:456 and :563 — HysteresisC is both the curve's step-down band and Curve mode's 0 RPM back-on gap. Auto has its own SmartIdleStopGapC for the second job (needless link: one setting, two reasons to change)
  - src/ReTweak.Core/FanOptions.cs:88-90 vs :133, 144-146 — two 0 RPM setting sets (ZeroRpm and ZeroRpmBelowC, SmartIdleStop and SmartIdleStopBelowC/GapC) and two engines (FanController.cs:454-464, FanController.Smart.cs:176-210) for one idea (surplus/variance)
  - src/ReTweak.Core/FanOptions.cs:56-65 — `FanTemps.From` and `Stopped` take GpuSnapshot and Interop.ForegroundApp, so the settings/data-types file depends on the monitor and on interop (needless link: stable settings import volatile readers)
  - src/ReTweak.Core/FanOptions.cs:130-133 — the doc says "under 25% power", which copies the literals in FanController.Smart.cs:188-189 (0.30, 0.25, -5, -10, 60 s), all inline (hidden link)
  - src/ReTweak.Core/FanOptions.cs:121 + FanController.Smart.cs:60 — SmartTargetCoreC is used only when the activity is Unknown. Otherwise the core target is the profile's minus 8 (special case: no per-activity core target in the design)
  - src/ReTweak.Core/FanOptions.cs:248-249 vs FanController.Smart.cs:74 — Validate checks activity targets only against the hotspot failsafe. On the core scale (target - 8 vs FailsafeTempC 88) that is patched at runtime by `Math.Min(primaryTarget, primaryLimit - 3)` (special case: validation doesn't know the scale)
  - src/ReTweak.Core/FanOptions.cs:12-13 — an orphan `<summary>What Auto holds at its target.</summary>` stacked above SmartStyle's summary (dead doc)
  - src/ReTweak.Core/FanController.cs:103-104 — ResetLearning's summary ("Forgets everything ...") sits on LearnedCopy; ResetLearning at :177 has none (dead/misplaced doc)
  - src/ReTweak.Core/AirflowStore.cs:29-31 — doc text outside any tag after `</summary>` (dead doc)

## 12. AirflowModel internals: bucket geometry repeated

- Fix idea: private `const double MaxPower = 1.2` and `static double BucketPower(int i)` / `BucketPos(double p)`.
  - src/ReTweak.Core/AdaptiveAuto.cs:266, 296, 308, 321 — `1.2 / (Buckets - 1)`, or its inverse, written four times (hidden link)
  - src/ReTweak.Core/AdaptiveAuto.cs:276, 290, 307 + FanController.Smart.cs:132, 138 — the 1.2 power cap is in both files (hidden link)
  - src/ReTweak.Core/AdaptiveAuto.cs:294 and FanController.Smart.cs:8 — the built-in estimate "25 + 55·p" is written in code and in the doc (hidden link)
  - src/ReTweak.Core/AdaptiveAuto.cs:241-326 — AirflowModel lives in the activity classifier's file (AdaptiveAuto.cs); the two change for different reasons (needless link)
  - src/ReTweak.Core/ThermalModel.cs:11-33 — ModelAccuracy is used only by GpuControl and ViewModels, yet sits in ThermalModel.cs (needless link)

## 13. ThermalModel / ModelAccuracy small copies

  - src/ReTweak.Core/ThermalModel.cs:58 and :72 — the starting θ (1, 0.01, 0.05) is written twice. The field initializer is surplus because the constructor calls Reset (hidden link and surplus)
  - src/ReTweak.Core/ThermalModel.cs:108 and :127 — the room clamp 10-45 °C is written twice (hidden link)
  - src/ReTweak.Core/ThermalModel.cs:30, 32 + App/ViewModels.cs:514 — the "5 minutes" minimum is in two properties and in UI text (hidden link)

## 14. Power cuts

  - src/ReTweak.Core/PowerEmergency.cs:22, 58 — `fansAtMax` matters only to the hail-mary instance. PowerCuts passes `true` for the connector (special case: a parameter for one caller; the connector cut is not a fan rule)
  - src/ReTweak.Core/PowerEmergency.cs:11, 20 — ReleaseAfter (60 s) is shared, while triggerAfter is per instance. The connector's release time can't differ without a code change (special case)
  - src/ReTweak.Core/PowerEmergency.cs:12 — the nested `enum Action` shadows System.Action inside the file and its callers (`PowerEmergency.Action.Cut`) (needless link)
  - src/ReTweak.Core/GpuControl.cs:484 — "fans at max" is worked out by the caller as `st.Percent >= Fan.Range.Max`. FanController knows it already (`_applied >= _range.Max`, used at FanController.Smart.cs:402) (hidden link)

## 15. FanWatchdog

  - src/ReTweak.Core/FanWatchdog.cs:73-89 — user32 P/Invoke in Core. It is safe only because App/Program.cs:21 passes `uiWindowClass: null` off Windows and App.axaml.cs:87 starts the watchdog on Windows only. The OS gate lives in the callers (hidden link)
  - src/ReTweak.Core/FanWatchdog.cs:8-11 vs :63-69 — the doc says the fans are restored "if it didn't exit cleanly", but Run always restores after any exit (unless another copy holds the claim) (hidden link: stale doc)
  - src/ReTweak.Core/FanWatchdog.cs:64-68 — 3 retries with `Thread.Sleep(2 s)` (special case: the design has no wait-for-driver signal after a refused restore)
  - src/ReTweak.Core/FanWatchdog.cs:31 — `catch (Exception) { return false; }` swallowed. The caller logs only "couldn't start", with no reason (special case)
  - src/ReTweak.Core/FanWatchdog.cs:58-59 — ArgumentException means 0, InvalidOperationException is swallowed (special case: exit races in Process)
  - Linux: a killed CLI `--run` or Linux service leaves a manual fan speed with no watchdog. The safety net is Windows-only by caller choice (special case: Linux-first logic not in Core)

## 16. Other special cases in FanController (what the design didn't account for)

  - src/ReTweak.Core/FanController.cs:432 — Driver mode skips the missing-core path when the hotspot or memory is present (the source-temperature abstraction doesn't fit the safety net, which has its own inputs)
  - src/ReTweak.Core/FanController.cs:433 — a missed reading returns the previous Status unchanged for up to 3 ticks (no "stale" state in FanStatus)
  - src/ReTweak.Core/FanController.cs:401 — a failsafe skips BlockedRetry (the retry timer didn't plan for urgency)
  - src/ReTweak.Core/FanController.cs:578, 595 — `Release(bool now)` exists for Dispose alone (exit is the one caller that must ignore the refusal back-off)
  - src/ReTweak.Core/FanController.Driver.cs:21 — `cool` gets a core-only clause when there's no hotspot or memory reading (the safety net was designed for hotspot and memory inputs)
  - src/ReTweak.Core/FanController.Driver.cs:31 — the assist caps at 100, then Drive clamps to `_range.Max`. Two caps (range not used up front)
  - src/ReTweak.Core/FanController.Smart.cs:23-25 — the light-game rule borrows Desktop's whole profile only if Desktop's target is lower (a light game has no profile of its own)
  - src/ReTweak.Core/FanController.Smart.cs:132 — unknown power counts as 0.35 (no "unknown load" path in the feed-forward)
  - src/ReTweak.Core/FanController.Smart.cs:238-241 — Curve style never learns without a hotspot ("no hotspot") or at minimum fan (the curve has no core-scale version)
  - src/ReTweak.Core/FanController.Smart.cs:264 — after a learning step, the output hold is dropped by hand (the 5 % hold didn't plan for learned steps under 5 %)
  - src/ReTweak.Core/FanController.Smart.cs:316-318 — integral freezes or drains under "leading" (look-ahead) and pinning (anti-windup patched per cause)
  - src/ReTweak.Core/FanController.Smart.cs:329, 332 — inline 20 ticks, 0.5, 0.02 learning constants (not named next to the other tuning)
  - src/ReTweak.Core/FanController.Smart.cs:403-406 — ceiling-warning hysteresis with inline 3 ticks and 0.5 °C (no shared debounce helper)
  - src/ReTweak.Core/FanController.cs:20-21 — MissedTempsBeforeRelease 3 and OverridesBeforeWarning 3 are the same number for unrelated reasons (fine; listed so nobody merges them)

## 17. Surplus

  - src/ReTweak.Core/FanController.cs:54, 60, 66, 77, 90, 118, 121, 122, 199 — public constants (TargetEaseSeconds, HeavyEaseDownSeconds, HeavyHoldSeconds, HoldBandC, OutputHoldPercent, CeilingGain, LightPowerSeconds, CurveSmoothSeconds, CoreToAverageC, CoreToHotspotC, CurveWindowSeconds, CurveRampUp/DownPerSecond, ResidualDownPerSecond). No caller outside the class reads any of them (surplus public surface)
  - src/ReTweak.Core/FanWatchdog.cs:16 — `HangAfter` public, read only inside (surplus)
  - src/ReTweak.Core/PowerEmergency.cs:11 — `TriggerAfter` public, read only inside (surplus)
  - src/ReTweak.Core/FanController.cs:197 — `LearnResidual` setter only for the simulation's comparison (Simulate.cs:1421) (a test seam on a production type)
  - src/ReTweak.Core/FanMinute.cs:45-49 — `ProgramName` init only for the simulation (Simulate.cs:1495). Fine as a seam, but it swallows every Exception (special case)
  - src/ReTweak.Core/ClockLimits.cs:6-18 — reason bits not in the table (0x2, 0x800 and up) are dropped silently. A new driver reason reads as "nothing" (special case: no "other" bucket)
  - src/ReTweak.Core/Efficiency.cs:29, 33 — the drift reset and the `>= 10` minimum are inline literals (minor)

Not checked: GpuControl and the App files beyond the call sites named; Simulate.cs coverage of each finding; whether the live properties are really read from another thread on Linux (service).
