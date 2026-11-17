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

### Phase 2 (2026-11-16): card control, F6, F7, F5 setter side
Done. Both projects build; --simulate runs 270 scenarios, all pass (268 before: 2 static-helper checks became knob tests, and 2
regression checks were added; each new one was run against the old code and failed there).
- F5 (setter side): `CardWrite` (Ok / NoPermission / NotSupported / Failed + display text, from the NVML code) replaces
  `FanWrite` and the `string?` errors of SetPowerLimitPercent, SetClockOffset, SetCoreClockCap, SetFanSpeed and
  RestoreAutoFans. Logs keep the text in their `error` field. FanWatchdog.RestoreAllFans uses the monitor's restore
  (`GpuMonitor.RestoreFans`, every fan tried even when one refuses) instead of its own NVML loop.
- F6 (CardKnobs.cs): `ICard` (`MonitorCard` for a real card, a fake in the simulation), and one object per value:
  `PowerLimitKnob` (applied, the power-held marker and its start adoption, the cut with its 5 s retry, the sleep re-write,
  the give-back at exit; the one power-limit write path: Apply, Tick, the cut, sleep and Dispose all go through it),
  `ClockCapKnob` (applied/clamped/source, the cap marker read once at start and then kept in memory), `ClockOffsetKnob`
  (core, memory; start adoption only with our cap marker). `ClockKnobs` holds the three in the one safe order, the retry
  timer (10 s / 5 min) and the one rule `CoreOffsetFor(settings, capOn)`.
- F7: `GpuSession` (Core) owns the AlertEngine, ConnectorSampler and GpuControl for one GPU, wires `Connector`, and ticks
  Sample → BoardWatts → ProcessGpu → control Tick. The app's PollGpu, the CLI's --run and --alerts call it (--alerts with
  `control: false`). One alert log: `GpuSession.LogRaised/LogCleared` ("alert" Warn/Info, "alert cleared"), also used for
  the app's mirrored service alerts; the CLI keeps its console lines. `ReleaseOnExit` gives --run the app's
  ProcessExit + UnhandledException hand-back. The app reads the Linux service status once per tick, before the tiles.
- GpuControl split: `LearnedKeeper` (AirflowStore.cs: load + "no learned curves" note, 10-minute save, exit save, reset),
  `DriverErrorWatch` (Xid / event-log polling, cursor, notify rule), `FanMinuteLog` (curve decisions, curve minute, minute,
  model minute, PCIe warning, ModelAccuracy), `SessionEnergy` (FanMinute.cs, one formula). GpuControl keeps the knobs, the
  cuts and the order of a tick. The model minute takes Auto's input per tick from the controller (`SmartInputC`, beside
  `SmartTargetC`) instead of re-deriving it from the minute's summary.
- GpuControl has a second constructor for the simulation (card, claim, fans, folder, wall clock, ticks, event log).

Bugs fixed / behaviour changes (all fall out of the change):
- A GPU without fans now gets the sleep re-apply, the cap/offset retries, the driver-error checks, the per-tick power
  limit hold and the session energy; it returned before them (control.md 5). Its power guard runs as before (in control only).
- The tick's retry compared a positive core offset with the setting even without the undervolt's cap (the drifted copy):
  a +200 left on the card while the cap was refused was never retried down to 0. It now uses the same rule as Apply.
- The cap marker is read once at start and then follows the writes in memory: a marker file that couldn't be written no
  longer makes a cap ReTweak set look absent after sleep.
- Alert log lines: --run wrote "alert raised" at Error/Warn without `Since`; it now writes the app's "alert" at Warn/Info.
  --alerts now logs alerts too (it logged none).
- --run hands the fans and power back on an unhandled exception (it had only ProcessExit).
- The app's clock-cap tile showed the Linux service's cap a tick late; the CoreClockCap / session energy tiles now show
  this tick's (the control tick runs before the tiles, not after).
- Model minute `steeringAvgC`/its max: the average of Auto's own per-tick input, not of the minute's core/hotspot/average
  columns; the same value when the input didn't change kind within the minute.

Left for later:
- GpuSession isn't tested without hardware: it needs a GpuMonitor (NVML); its parts (knobs, GpuControl on a fake card)
  are. A monitor interface belongs with the sensor interfaces (F12, Phase 6).
- Marker files are still named by the device-list position (control.md 1); the claim (ControlClaim, control.md 4), the
  activity-override helper (control.md 3) and `Connector` as a settable property stay: not in this phase's list.
- AlertEngine's key-prefix protocol (IsConnectorDanger) is Phase 3; the app's other service-status uses and the shutdown
  owner are Phase 5.
- Review of phase 2 found one regression, fixed: the periodic learned save had lost its InControl guard (an unelevated
  window would have saved its stale copy over the controller's files every 10 minutes). Also unlisted but equivalent:
  --run now polls in the app's order (Sample, BoardWatts, ProcessGpu, Tick) and disposes control before the sampler.

### Phase 3 (2026-11-16): alerts, F8 and F12's alert constants
Done. Both projects build; --simulate runs 275 scenarios, all pass (270 before: 5 checks added in `AlertSplitCheck`; the
four for behaviour changes were run with their change reverted and failed there). Apart from the new checks and the reworded
frozen-chip detail line, the --simulate output is identical to before (diffed line by line).
- `Alert` carries `Source` (Connector, Sensor, Stale, Temperature, Fan) and `CutsPower`, set where it's raised. GpuControl's
  connector cut tests `Critical && CutsPower` (IsConnectorDanger and its key list are gone), ServiceLink.OnlyFromService tests
  Source Temperature / Fan, the dashboard blanks its connector tiles on Source Sensor. Keys, titles, details, severities and
  the "alert" / "alert cleared" / "connector minute" log lines are unchanged; the service's status.json gains the two fields.
- AlertEngine is now the shared board (one key table in raise order, one lock, Raised/Cleared, Active, Options) and the
  debounce state machine, which takes a `Debounce(Warn, Critical, Clear)` per call. `ConnectorAlerts` (ConnectorAlerts.cs,
  `Alerts.Connector`): pins, spread, imbalance, trends, sensor not responding, frozen; counts chip frames from AlertOptions.
  `GpuAlerts` (GpuAlerts.cs, `Alerts.Gpu`): temperatures, die spread, fans; counts samples (seconds): warning 3, critical 2,
  clear 15 (`GpuAlerts.Temperatures`, `ClearSamples`); fans use only their 10 s / 30 s wait.
- One staleness rule, `ConnectorAlerts.Frozen(quiet, lastAmps, boardWatts, options)`: StaleAfter under load, at idle also
  IdleQuietAllowed (300 s); the 12 V is a named `RailVolts`. The zero-time marker is gone; BoardWatts moved from the sampler
  to the connector engine (GpuSession feeds it as before). Same decisions as StaleQuiet + StaleAfter for every valid setting.
- One pin rule: `ConnectorAlerts.PinLevels` (amps, low, high) used by the alerts; `PinLevel` (their worst) by PinViewModel.
- Constants: `ConnectorReading.PinCount` (detector, sampler's EMA, CSV header and parser, Simulate) and `IsLoaded` (engine and
  ConnectorMinute); AlertOptions.PinCriticalAmps defaults to `PinRatedAmps`; `Plausible.Celsius` (Models.cs) for the hotspot,
  memory chips, die average, NVAPI's precise sensors and the ASUS board sensors; `CsvLogger.Parse` reads what Write writes
  (--replay uses it, no column indexes in the CLI).
- AlertOptions is unchanged in names and shape: settings.json loads as before.

Bugs fixed / behaviour changes:
- Fan alerts are debounced once: a fan at 0 RPM while set to spin warns after 10 s (was ~12 s), a much slower fan after 30 s
  (was ~32 s), as documented. README's alert table updated (~10 s / ~30 s). Clearing is unchanged (15 samples).
- Temperature and fan debounce no longer follow Alerts.CriticalFrames / WarningFrames / ClearFrames (documented as chip
  frames). With the defaults the timing is the same (2 / 3 / 15 s); only a settings.json that changed those now leaves the
  temperatures at their 2 / 3 / 15 s.
- The dashboard's pin bar turns warning-coloured above WarnHighVolts (12.60 V), as the "voltage high" alert does; it stayed green.
- One plausible range, above 0 and below 150 °C; the ASUS board sensors now drop 0 °C and below (was kept down to -39 °C;
  a glitch could read as cool memory or VRMs). NVAPI's precise sensors keep their old 130 °C upper bound on top of it
  (review: its memory reading has no cross-check, so a 130-150 °C glitch would raise a false critical).
- Each connector frame (and each GPU sample) is checked against one options set; Update re-read Options per alert before, so
  a settings change mid-frame could mix two sets.
- --replay of a row with too few columns reports a FormatException message (was an IndexOutOfRange one); both are caught.

Left for later:
- An older service's status.json has no Source: its alerts read as Connector, so a window newer than the service would
  show the service's temperature alerts beside its own until both are updated (they ship together).
- AlertOptions still mixes connector and GPU thresholds in one record (kept for settings.json; Phase 4 owns the settings
  table); the fan thresholds stay constants; the trend slope floors (-0.02 V/s, 0.2 A/s) stay inline; Imbalance's own 0.5 A
  idle cutoff stays beside MinLoadAmpsForBalance; the unreachable Info branch in the debounce stays (F13).
- ConnectorSampler: "connector read failed" still logs every 100 ms while the bus fails; interval/smoothing parameters,
  the two ways to attach a log and the engine it makes when given none stay (F13, Phase 6). ConnectorMinute still uses
  FanMinute.Length for its minute.
- The AsusPowerDetector's `(5 - i) * 4` register layout and 24-byte read still assume 6 pins (the chip's format, not the count).

### Phase 4 (2026-11-16): settings rules and the CLI, F9 (Core) and F11
Done. Both projects build; --simulate runs 281 scenarios, all pass (275 before: 6 checks added, 5 in `SettingRulesCheck` and
one for the curve log's field names). Apart from the new checks the --simulate output is identical to before (diffed line by
line; only the follower's timing figure differs run to run).
- Rules table (SettingRule.cs): `SettingRule<T>` (path, label, min, max, unit, get, set, whole, OnLoad = ResetSection / Clamp /
  Drop, an off value, a message template, the repair's name). One table per section: `FanOptions.Rules` (22 fields, in
  Validate's order), `FanOptions.ActivityRules` (target, look-ahead, power limit, cap; the last two Drop), `AlertOptions.Rules`
  (temperature and die-spread floors/ceilings, the 7 frame counts), `AppSettings.Rules` (power limit, offsets, cap, on the
  existing constants). Defaults stay in the record initialisers (`rule.Get(new FanOptions())`). Validate reads the table first,
  then the curve and the rules between fields (target below failsafe, warning below critical, the offsets' undervolt rule) on
  the table's values. `AppSettings.Checked` repairs from the table: each Clamp group in one line ("Auto's curve top was brought
  into 60-90 °C and 20-100 %"), each Drop rule, the power limit; the NaN branches and the literal `5` are gone. Curve point range
  is `FanOptions.CurvePointMinC/MaxC` (GpuTweakProfile uses it).
- `AlertOptions.Validate` moved beside AlertOptions (with MaxFrames); both sections implement `ISettingsSection` and
  `AppSettings.Problem()` checks every such property (no hand chain).
- `LoadResult(Settings, Problems, Unreadable, KeptBadCopy)` from `AppSettings.Load` replaces `[ThreadStatic] LoadProblems` and the
  "settings.json unreadable" prefix test; `Checked` returns its problems. Callers: Update (no longer clobbers anything),
  ExportSaved, Import, With, SettingsFollower (its `load` returns a LoadResult; unreadable is never applied), App startup
  (`KeptBadCopy` replaces the "junction" text test), CLI, Simulate.
- `ServiceLink.SettingsFileInUse()`: --settings, --set's note, --import-gputweak, export/import, --security-check,
  --diagnostics-bundle and the bundle's settings.json. --run reads its settings once (`RunStart.Read`, one SettingsFollower) and
  takes the log level from them.
- Per-field policy: `[Setting(SettingPolicy.Answered | ThisPc)]` on DisclaimerVersion and ServicePromptShown, `ThisPc` on
  LogFolder, DiagnosticsLevel and Fans.GameFolders. --set refuses Answered by the attribute; Import keeps every ThisPc property
  (by reflection over the sections).
- One elevation flag `TrustedPaths.IsElevated` (LogonTask.IsElevated, Elevation.IsAdmin, GpuControl.CanWrite's and the CLI's
  `Environment.IsPrivilegedProcess` gone). `AppFolders.Data` holds the data folder (AppSettings.Folder and Diag read it; Diag no
  longer imports AppSettings). `Diag.ElevatedFolder`, `Diag.LogPattern`. One fan-tool list `SecurityCheck.FanTools` /
  `RunningFanTools()` (bundle and check). One task name `LogonTask.AppTaskName`.
- `TrustedPaths.OpenUserFile` / `ReadUserFile` (plain path when elevated, size cap on the open file and while reading, opened-as-named
  on Windows): Load, the .bad copy, Import, DisclaimerTerms, GpuTweakProfile, the bundle's copies, --curve-report.
- CLI: `Args.Value` (present, has a value, not another --flag) for every option with a value; `Args.Unknown` refuses an unknown
  flag with the usage (the header comment became the `Usage` text, now listing --disclaimer, --curve-report, --import-gputweak,
  --export/--import-settings). Every command returns its code; only `return` at the top sets it (no `Environment.ExitCode`).
  Replay.cs holds --replay. `CurveLearned` / `CurveKept` records (CurveMinute.cs, field names via JsonPropertyName) are written by
  FanMinuteLog and read by CurveReport; the Simulate fixture uses them. Bench's `samples` is a constant.

Bugs fixed / behaviour changes:
- Import read a file of any size (Load caps at 1 MB) and without the opened-as-named check: now refused over 1 MB ("can't read it:
  over 1024 kB"). Check fails with the old File.ReadAllText (run).
- The app said "a copy is kept as settings.json.bad" for an unreadable file that was never read (over 1 MB, a link refused
  as administrator, an IO error): now only when a copy was made (`KeptBadCopy`).
- --run: the log level came from the followed file (Off when it wouldn't read) while root's own file was in force; now both
  from the one read. The followed file is read once at start (was twice); --fan reads your settings once (was up to 3 times).
- --replay/--set/--duration/--log: a following --flag is no value (`--replay --debug` opened a file called "--debug"; `--set X
  --debug` tried "--debug" as the value). An unknown flag exits 1 with the usage (it ran the snapshot).
- --simulate exits 1 on any failure (the count lost its low 8 bits on Linux: 256 failures exited 0). Bench's "Only N valid reads"
  exits 1 (was 0).
- --security-check, --diagnostics-bundle and the bundle's settings.json use the settings file in use: on a Linux service following
  the window's file, that one (was root's own). The security check's fan-tool list now also finds HWiNFO, HWMonitor and LACT (the
  bundle's list); "GPU Tweak", "ASUSGPUFan", "Afterburner" match what the longer names did.
- A GT III profile over the cap says "over 976 kB" (was "over 1 MB"); its 1,000,000 cap now counts bytes as well as characters.
- When several things are wrong at once, the first message can differ: Fans' table ranges come before the curve and the rules
  between fields, and Problem() checks the sections in declaration order (Alerts before Fans). Each single problem has its old
  words. Checked's repair lines come in table order.

What Phase 5 should use from the table: per field, `Label`, `Unit`, `Min`/`Max` (NumericUpDown Minimum/Maximum; ±Infinity for a
one-sided alert threshold), `Whole` (decimals), `Off` (the ceiling's 0), `Get(new T())` for "reset to defaults", `Get`/`Set` to
bind create/reset/empty-check/save from one list instead of five; `FanOptions.ActivityRules` with "{kind}" for the per-activity
row; `AppSettings.Problem()` for Save. The "kept on import" caption can be built from `SettingPolicy.ThisPc` (it omits
ServicePromptShown today).

Left for later:
- Pin current, voltages, spread and imbalance (exclusive "above 0"/"x1.00" rules), the TimeSpans, the curve points and the
  memory-chip/VRM targets have no rows; Games/GameFolders limits stay in Validate.
- Not tested in --simulate: RunStart (reads the real settings), the exit codes at the top level, the fan-tool list (live processes).
- --run still doesn't apply a followed DiagnosticsLevel change until restart; the app and CLI still each copy "elevated: secure
  the folder, then Configure"; ServiceLink.OwnerFile's non-Linux branch, the three Update overloads and SecurityCheck.Run's
  parameters stay (F13); dispatch is still by `args.Contains` order (`--simulate --fan 50` runs simulate).
- The bug scan by several agents was not run by this phase (no subagents here): do it before merging.
- Checked after phase 4: this PC's real settings.json gives identical --settings output on 74afc06 and on the phase 4 tree.

### Phase 5a (2026-11-17; started by an agent, finished inline)
- F4: FanStatus is the one snapshot: curve with its own temperatures (CurvePoints), chart target/ceiling, curve activity,
  profile, failsafe state, input/axis, and a structured `FanWhy` (+ `FanSensor`, `FanInput`). `FanChartState.From` (Core,
  FanChart.cs) builds the chart's state and dot from one status; MainWindow draws it and caches on record equality.
- Tests: 22 status-text checks now assert FanWhy/Sensor/Input/Steering/Profile; two keep text where the wording is the
  point ("0.0 °C" not shown, the 106 °C peak named). The refused-write check now asserts the curve shown is Desktop's
  (the status carries the curve after a refused write, which the dashboard's old fallback did by hand).
- F9 window side: `Dialogs` holds Message/Ask (SettingsWindow's copies removed); the service prompt answer goes through
  the view model's one change path; Alerts' 17 and Fans' 22 number fields are each declared once in a `NumberFields<T>`
  list (fill, reset, empty check, save), replacing four hand lists. Labels stay the window's own (the rules table's are
  worded for error messages).
- Left: the "this PC's own" caption stays hand-written (the field it omits, ServicePromptShown, is invisible to users);
  combo items still follow enum order (UI-only, not reachable by --simulate).

### Phase 5b (2026-11-17, inline)
- Quick actions: one list of fan-mode labels (`MainViewModel.FanModeLabels`, in `FanModeOrder`) and one cut label feed the
  dashboard, the Windows tray menu and the Linux tray; one `CanToggleCut` rule for both trays (the Windows menu's binding
  plus code override is gone). Bug fixed: the Linux tray's enable states were set once and went stale when the service
  started or stopped; they're now refreshed with the menu.
- Bug fixed: "already logging to this folder" compared by prefix, so C:\Logs2 counted as C:\Logs; it compares folders.
- Surplus removed: `HasBoardTemps`, `partial` on view-model classes, the always-true OS check for --minimized,
  identical caption/label styles merged, `Diagnostics.Folder` alias, DrawFanCurve's X/Y wrappers.
- Already done by phase 2: the Linux service status is read once per tick.
- Left deliberately (UI-only, can't be run or tested here, and each would rework working behaviour on two desktops):
  the IDesktopShell rewrite (tray/notifications/close-to-tray per OS), the MainViewModel split, the single shutdown owner,
  the tray menu's open/close animation flags, the disclaimer's `done` flag. Revisit with a way to run the UI.

### Phase 6 (2026-11-17, inline)
- Dead code removed: ConnectorSampler's never-passed interval/smoothing parameters (now constants), NvApi.I2CRead's
  never-passed speed parameter, NvidiaHotspot's `_ = channels`. Earlier phases already removed ActivityReason, AlertEngine's
  unused uptime, Bench's samples parameter.
- Checked and kept (not dead): HotspotSummary/ConnectorReading.DieAverageC (the dashboard shows it), GpuMonitor.HotspotWindow
  (the CLI waits it out), Nvml.ClockType and NvApi.I2CSpeed members (they mirror the native APIs).
- Left deliberately: F12's IHotspotSource/IRegisterBus interfaces. It would rewire hardware register access (PawnIO,
  retweak_hotspot, BAR0, i2c-dev) that can't be run or tested here, for structure only. The `SupportedOSPlatform("windows")`
  assembly attributes stay: removing them turns on platform-analyzer warnings across Core for no behaviour change.

### Phase 7: comments (2026-11-17, inline)
- 968 line comments reviewed by a filter for ones with no outside reason (no log/review/date, hardware, user request, or
  causal word) and by hand: nearly all explain a why from outside the code and stay. Removed the two that restated code
  ("Axis titles.", "Rotated about its own centre..."); `---- section ----` dividers stay as navigation in long files.
- Short `///` summaries checked: they state units, sources and null meanings, not the code; kept.
- Stale doc references after the refactor fixed (found by building with XML docs on): a `paramref` to a parameter that
  no longer exists in ClockCapKnob and FanChartState.PreviewPercent, an ambiguous `cref` to AppSettings.Update. Plus one
  nullable warning in a test. The build with docs is now warning-free.

### Phase 8: tests (2026-11-17, inline)
- Removed, could not fail: "the service-owner file is root's" (on Linux it's defined that way, elsewhere `!IsLinux() ||`),
  "the chart's lookup gives the controller's fan %" (the same function both sides), "a log deleted mid-rotation" (tested
  .NET's FileInfo, never Diag).
- Removed, duplicates or constants: the SmartStyle round-trip plus default (enum --set is covered by Fans.Mode), "Default
  fan settings are valid" (same expression as the game-folder check), the output-hold truth table (the 420 W burst check
  drives it through the controller).
- Rewritten to behaviour: the two learning-step checks no longer pin each delta (-2/-1/-0.5, 3/1.5/0.75); they check
  direction, most movement around the input, less further out, the top fixed, the curve rising. Verified they fail on a
  uniform step.
- Internals dropped from checks: the curve report's printed "80°" (its TopC is the check), the thermal model's parameter
  values after a reset (untrusted, no readings, no answer already cover it). Status-text checks were moved to FanWhy in 5a.
- Setup failures no longer pass: a counted `Skip` (shown in the summary) replaces passes that tested nothing: the Linux
  symlink case (skipped on this machine: no symlink rights), 8.3 names when unavailable, the Linux-only and Windows-only
  groups; the elevated junction-write check now requires the junction to exist; HoldTest checks the junction was made.
- --simulate: 277 scenarios, all passing, 2 skipped here.

### Phase 9: checks (2026-11-17)
- Behaviour comparison against c80bd7d on this PC's real files: `--curve-report` on the real logs is identical. `--settings`
  showed a regression from phase 5a: the computed `FanOptions.UnknownProfile` was serialized into settings.json as if it
  were a setting. Fixed with [JsonIgnore], and a new check fails on any computed property in a saved settings record
  (verified failing without the fix). `--settings` is identical again.
- App/CLI final check, fixed: Import now follows Save's rule (an unreadable settings.json refused the import while Save
  applied; now both apply and say "not saved"); the disclaimer's answer not saved is said; the pin count comes from
  ConnectorReading.PinCount; the core offset is read from the card once per tick, not twice; orphaned doc comments moved
  or removed; a replay catch that can't happen removed; the CLI argument checks have their own check.
- Not done from it (judged not worth it or deliberate): passing the view model's change path into SettingsWindow (the window
  keeps its Merge-on-save path; both now follow the same in-force rule), moving the model text into Core, the copied
  fan-status brush, XAML constants (160 px, 60 s labels), Usage vs Args.Known check, Simulate's old per-group PASS/FAIL
  printers (they also count; only the style differs).
- Core final check, fixed: a cut written again after waking ignored a refusal (pre-existing; the card could stay at full
  power for the rest of the cut) and now goes through the cut's retry, with a check that fails on the old code; the VRM
  reading picks sensors by place, not label (check added, fails on the old code); the 72 °C fallback for a curve's
  temperatures is gone (callers pass the curve's own); the minute log reads the curve from the status; an unreachable
  Info branch and a hard-coded 100 % power ceiling removed.
- Not done from it, judged not worth the risk now: removing FanController's live properties that duplicate the status
  (FailsafeActive, ZeroRpm*, SmartTargetC, SmartProfile: GpuControl and tests read them, and the tick-exception path has to
  decide which wins), the restore delegate returning CardWrite, a ClaimIfElevated helper for the CLI, Diag.Flush to
  replace the bundle's 300 ms wait.

## Result (2026-11-17)
- Branch refactor/untangle, 9 phases plus two rounds of checks. --simulate: 280 scenarios, all passing (2 skipped on this
  machine: the Linux symlink case and the Linux hotspot reader). `--settings` and `--curve-report` on this PC's real files
  give output identical to c80bd7d.
- Not run: the app's UI, anything on Linux, anything writing to the card. Deliberately left items are listed per phase.
