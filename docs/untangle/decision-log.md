# Untangle ReTweak: decision log (2026-11-16)

Branch `refactor/untangle` from `main` c80bd7d (build 348). Additions chosen: Comments, Tests.
Problem lists (verified file:line findings): `fan.md`, `control.md`, `settings.md`, `app.md`, `cli-tests.md` in this folder.
Safety net: `dotnet run --project src/ReTweak.Cli -- --simulate` (all scenarios must pass after every phase), plus `dotnet build` of App and Cli.
Rule for every fix: pieces that change together end up together, pieces that don't aren't tied, everything depends on what changes less.
Intended behaviour stays the same, except bugs a fix removes (listed as "bug fixed" in the phase notes).

## Fixes, each above the problems it solves (details in the named list)

### F1. Auto's input is one value, made once per tick (fan.md "InputScale")
SmartSource returns an `InputScale` (name, offset to the hotspot scale, reading). Every target/0 RPM/ceiling/chart shift reads it.
- bare `- 8` at five sites in FanController.Smart.cs, `CoreToHotspotC` unused; string compares "hotspot"/"average"/"core"
- GpuControl's model-minute log re-derives the target and input on its own rules
- chartShift / targetScale / stopBelow computed separately (0 RPM band at Smart.cs:178 and :232)

### F2. SmartTick: a shared front, then one tick per style; the curve's tuning window lives with the curve (fan.md "split SmartTick", "SmartState", "Ema/HeldHigh")
Front: activity, profile, input, votes, 0 RPM. Then CurveStyle and TargetStyle each produce a demand. A `CurveTuner` beside LearnedCurve owns the window. Smart state grouped with named resets per event. One `Ema` helper and one `HeldHigh` type.
- 400-line method with eight `curveStyle` branches
- `_smartRunning = false` in 10 places, `RestartCurve()` from 9; SetOptions, TickCore, ResetLearning clear different partial lists
- envelope hold/ease copied for temperature, ceiling and power; EMA formula written 9 times
- `_clock()` read twice per tick; window reset twice on an activity change; background integral in Curve style

### F3. What Auto learned is one record with one load and one save (fan.md "LearnedState", control.md persistence)
`LearnedState` (airflow, thermal, residual, curves, curves' input) loaded and saved by AirflowStore in one call; FanController takes and gives it whole.
- GpuControl loads/saves five pieces one by one; saves written twice in different orders; reset vs save differ
- "residual belongs to its model" split between GpuControl and SmartTick
- LoadCurves must run before the first `Options =` (only a comment says so)
- curves' input saved as a fake activity key

### F4. The status is the one snapshot the UI reads (fan.md "status snapshot", "curve carries its temps", app.md "FanChartState", cli-tests.md "structured reason")
FanStatus carries everything a frame needs: the curve with its temperatures, chart target/ceiling, curve activity, profile, failsafe state, zero-RPM zone, and a structured `Why` reason. UI and tests read that, not live controller properties or text.
- ChartTargetC, ChartCeilingC, CurveActivity, SmartProfile, FailsafeActive read live by ViewModels
- the chart rebuilds the curve's temperatures from settings (`LearnedCurve.Spread(o.SmartCurveTopC)`), 72 default written 8 times
- the chart reads ~15 VM properties and hand-builds a cache key from 9
- 28 tests assert on status-text substrings

### F5. Typed results from writes to the card (fan.md, control.md "result codes")
Setters return `Ok | NoPermission | NotSupported | Failed(text)`; text is for display.
- FanController detects permission by `error.Contains("administrator")`
- half-write rollback in both Drive and GpuMonitor.SetFanSpeed; FanWatchdog re-implements RestoreAutoFans

### F6. One object per value ReTweak holds on the card (control.md "HeldKnob")
Power limit, clock cap, core offset, memory offset: each owns wanted/applied, start-time adoption, its marker file, retries and the sleep re-apply.
- power limit written four ways (GpuControl.cs:359, 269, 491, 582)
- "positive offset only under the undervolt cap" copied at :134 and :180 and drifted
- fanless GPU skips sleep re-apply, cap retries, driver-error checks (bug)

### F7. One GpuSession per GPU in Core runs the poll tick (control.md "GpuSession", cli-tests.md loop, app.md service sync)
Owns monitor + ConnectorSampler + AlertEngine + GpuControl wiring and the Sample → BoardWatts → ProcessGpu → Tick order. App timer and both CLI loops call it.
- Sample/BoardWatts/ProcessGpu/Tick copied in ViewModels.cs:366, Program.cs:453, :533 (orders already differ)
- alert logging drifted (CLI "alert raised" Error/Warn vs app "alert" Warn/Info); `--run` lacks the app's crash handler
- GpuControl does persistence, driver-error polling, model-minute logging, session energy: each moves to its owner
- Linux service sync read twice per tick in UpdateFans (ViewModels.cs:444, :481), copies differ

### F8. Alerts carry what they are (control.md "Alert Source", engine split)
`Alert.Source` and `Alert.CutsPower` set where raised; consumers test fields. Connector engine (per chip frame) and GPU/fan engine (per 1 s sample) each with their own debounce unit; one staleness rule.
- key-prefix parsing ("amps:", "vlow:", "temp:", "fan:", "sensor") in GpuControl.IsConnectorDanger, ServiceLink, ViewModels
- debounce documented in chip frames, counted per sample; fan alerts debounced twice (12 s, not 10 s) (bug)
- PinViewModel copies AlertEngine's pin rule and skips WarnHighVolts (bug)

### F9. Settings rules declared once (settings.md "metadata table", app.md "SettingsWindow from a field table", "one settings-change path")
One table per section: path, default, min, max, unit, label, repair-or-reset. Validate, Checked, the Settings window (create/reset/empty-check/save), README and tests read it. `LoadResult` replaces the `[ThreadStatic] LoadProblems` + magic prefix. One "settings file in use" function. One app path for applying a settings change. Per-field policy marked on the field.
- one new setting = 10 edits in 5 files; range copied 4-5 times, default 2-4 times
- NaN branches in Checked are dead; `5` hard-coded vs `new FanOptions()`
- Problem() chains sections by hand; alert validation in AppSettings
- "settings.json unreadable" prefix matched in 4 places; App checks text for "junction"
- CLI resolves the settings file 3-4 ways; followed file read twice at --run start (log level disagrees)
- six copies of saving a setting in the app, two drop the error
- combo order must match enum order, nothing checks

### F10. One platform shell in the app (app.md "platform shell", "quick actions", "shutdown owner")
Quick actions (fan mode, connector cut) defined once with labels and enable rules; Windows tray, Linux tray and dashboard render them. Tray/notifications/close-to-tray behind one shell per OS. One owner for shutdown.
- fan-mode labels typed 4 times by index; cut's enable rule in 3 versions; Linux tray enable set once
- 36 `OperatingSystem.Is*` checks; `_exiting`, `_toldAboutTray`, `_minimizedForNoTray`; App waits a guessed 3 s for the tray
- static `Notifications.Tray`/`Enabled` set by two modules, read by a third
- shutdown split over AppDomain hooks never unsubscribed, three Closed handlers, constructor order in comments
- MainViewModel 656 lines in 40 of the last 200 commits

### F11. CLI conventions (cli-tests.md)
One `ArgValue` helper, unknown flags rejected, every command returns its exit code, Replay out of the test class, Diag exposes its folders and log files, typed curve-decision log records shared by writer and CurveReport.

### F12. Sensors behind interfaces, built per platform (control.md "IHotspotSource", plausibility, constants)
Hotspot sources and register buses as interfaces from one factory per platform; each backend owns its paths and text. One `Plausible.Celsius`, pin count on the reading, CsvLogger parses what it writes.

### F13. Surplus: delete (all lists, "dead code" groups)
Nvml.Timeout, ClockType.Sm/Video, NvApi's I2CSpeed parameter, ConnectorSampler interval/smoothing parameters, AlertEngine Info branch, `_ = channels`, HotspotSummary.DieAverageC, GpuMonitor.HotspotWindow, Bench `samples`, RunPlant `model`, ServiceLink Windows branch, `partial` with no other part, three elevation flags → one, BuildInfo's Windows-only attribute on Core.

## Phases (each: build both, --simulate all pass, commit)
1. Fan controller internals: F1, F2, F3, F5 (fan side). Files: FanController*.cs, LearnedCurve.cs, AirflowStore.cs, ThermalModel.cs, FanOptions.cs (source table), Simulate.cs.
2. Card control: F6, F7, F5 (setter side), GpuControl split. Files: GpuControl.cs, GpuMonitor.cs, new session/knob files, ViewModels.cs and Program.cs loop parts.
3. Alerts: F8.
4. Settings: F9 (Core part) + CLI F11.
5. App: F4 (UI side), F9 (window), F10.
6. Sensors: F12, F13.
7. Comments pass.
8. Tests pass.
9. Check with subagents; repeat until nothing worth fixing.

## Phase notes
(appended as phases finish)

### Phase 1 (2026-11-16): fan controller internals, F1, F2, F3, F5 fan side
Done. Both projects build; all 268 --simulate scenarios pass, and the whole --simulate output is identical to c80bd7d's
(compared line by line; only a timing figure in one settings check differs run to run).
- F1: SmartSource makes one `InputScale` per tick (kind hotspot/average/core, reading, curve shift); targets, ceiling,
  0 RPM band, core vote and chart shift read it (`OnInput`, `CurveShiftC`, named constants). No bare `- 8` or string
  compare on the input name left; the scale-change check compares the kind.
- F2: SmartTick = `SmartFront` (activity, profile, held temperature, eased target, votes, ceiling, load) returning a
  `SmartContext`, then `SmartZeroRpm`, then `TargetStyleTick` or `CurveStyleTick`; shared `RunLoop` (PI + learning),
  `HoldOutput`, `DriveSmart`, `LogSmart`. `CurveTuner` (LearnedCurve.cs) owns the input smoothing and tuning window. Smart
  fields sit with their code in FanController.Smart.cs. Resets named per event: `SmartOptionsChanged`, `SmartModeChanged`,
  `SmartInputChanged`, `SmartWriteFailed`, `SmartReleased`, `SmartFansStopped`, `SmartNoReading`, `SmartAfterGap`,
  `SmartForget`; `_smartRunning` is written only by `RestartLoop` and the bumpless start. `Ema.Next` replaces the copied
  EMA formula; `HeldHigh` replaces the temperature and ceiling envelopes. `_clock()` read once per tick; the window is
  reset once on an activity change; CurveTick is built once, after the hold.
- F3: `LearnedState` (airflow, thermal, residual, curves, curves' input); `AirflowStore.Load(gpu)` / `Save(gpu, state)`;
  the controller takes it in its constructor (so loading before the first `Options` can't be got wrong) and gives it
  back with `LearnedCopy()`. Files and formats unchanged (fan-curves.json keeps the "SmartInput" key).
- F5 (fan side): `SetFanSpeed` returns `FanWrite` (Ok / NoPermission / Failed + display text); permission is told by
  the NVML code, not by "administrator" in the text. The half-write rollback lives only in FanController.Drive
  (`_restore()` hands every fan back); SetFanSpeed no longer rolls back on its own (FanController is its only caller).

Bugs fixed / behaviour changes (all fall out of the change):
- GpuControl's "minute" `TargetC` and "model minute" target use `Fan.SmartTargetC` (the target actually steered on);
  without a hotspot it was the hotspot-scale target, 8 °C off (fan.md 1). Same value whenever a hotspot is read.
- "model minute" `steeringAvgC` with the Average input and no hotspot falls back to the hotspot, then the core, as
  SmartSource does; it was null and the minute was dropped from ModelAccuracy (fan.md 1).
- The reset's save tries all four files and reports the first error; it stopped at the first failure before, unlike
  the periodic save (fan.md 8). Periodic save order is now airflow, thermal, residual, curves (files are independent).
- fan-curves.json is read once at start (was twice). airflow-residual.json is now read even when no thermal model
  loaded (the controller still drops it then): only a damaged residual file would now log its Warn in that case.

Left for later:
- GpuControl's model-minute still re-derives the steering reading from the minute's summary (FanMinute has no
  per-tick input): Phase 2 (GpuControl split / minute logging owner).
- FanWatchdog.RestoreAllFans still re-implements RestoreAutoFans on NVML; other setters' typed results: Phase 2 (F5
  setter side).
- Curve style still runs the PI every tick in the background (needed for the bumpless limit start); the power hold
  is not a HeldHigh (it decays, not eases); "8 °C" in docs/comments, status helpers, live chart properties: F4 / Phase 7.
