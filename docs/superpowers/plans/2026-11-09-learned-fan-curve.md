# Learned Fan Curve Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Auto drives the fans from a per-activity fan curve that learns, so games run with fewer and lower fan changes, with diagnostics to fine-tune it.

**Architecture:** A new pure `LearnedCurve` (Core) holds one activity's 10 points and its tuning rule. `FanController`
keeps one per activity, persists them through `AirflowStore`, and `SmartTick` uses the active one in the new
`SmartStyle.Curve` (default); `SmartStyle.Target` keeps today's PI path untouched. Safety votes keep the PI path and
can only add fan above the curve.

**Tech Stack:** C# / .NET 10, ReTweak.Core, ReTweak.App (Avalonia), ReTweak.Cli `--simulate` (the project's only test
suite: `Check(name, pass, detail)` in `src/ReTweak.Cli/Simulate.cs`).

**Spec:** `docs/superpowers/specs/2026-11-09-learned-fan-curve-design.md`

## Global Constraints

- Curve temperatures (Auto's input, °C): 45, 48, 51, 54, 57, 60, 63, 66, 69, 72.
- Starting fan %: 30, 33, 37, 42, 48, 55, 63, 72, 86, 100. Same for every activity.
- 72 °C point pinned at 100 % (the range max); never learns. Points clamped to the driver range (30-100 % here), non-decreasing.
- Linear between points; below 45 °C the first point; at and above 72 °C 100 %.
- Input smoothing τ = 15 s; output hold `FanController.Holds` (5 %); ramps up 5 %/s, down 1.5 %/s.
- Tuning window 3 min, steady = board power within ±5 % of the window's mean, one activity throughout.
- Under target by more than 2 °C: −2 % at the bracketing points; over by more than 1 °C: +3 %. Each point further out moves half its inner neighbour's amount.
- No tuning while: failsafe, any limit vote over its target, fans at driver minimum with T under target, no hotspot, `SmartStyle.Target`.
- No hotspot: input = core + 4 °C, tuning paused.
- Storage `%LocalAppData%\ReTweak\fan-curves.json` (per GPU, via `AirflowStore`), saved with the airflow table (every `GpuControl.LearnedSaveEvery` = 10 min, at exit), cleared by `ResetLearned`.
- This PC's Gaming target becomes 68 °C (settings only; code defaults unchanged).
- Every fix/feature check is shown to FAIL without its code once, then PASS (memory rule). Linux: all logic in Core.
- Code comments: why only, one line, in the existing house style (dated "review"/"log" notes where they explain a choice).

## Review Focus

1. Alt-tab or a loading screen mid-window: activity or power changes reset the 3-minute window, nothing learned from the mix. → Task 3 check "window resets on activity change".
2. First start with no `fan-curves.json`: starting curves, one Info line, no Warn. → Task 2 check "missing file".
3. Idle 0 RPM (`SmartIdleStop`) still stops the fans in Curve style below `SmartIdleStopBelowC`. → Task 3 check "idle stop".
4. Switching `SmartStyle` Target ↔ Curve while running: no jump to 100 % or to the minimum (ramps apply). → Task 3 check "style switch".
5. Sleep/resume (`ForgetLastReading`): the input smoothing and tuning window restart; no lesson from the gap. → Task 3 check "resume".

---

### Task 1: `LearnedCurve`

**Files:**
- Create: `src/ReTweak.Core/LearnedCurve.cs`
- Test: `src/ReTweak.Cli/Simulate.cs` (new `LearnedCurveCheck()`, called from `Run()` after `BugScan2Check()`)

**Interfaces:**
- Produces:
  - `public sealed class LearnedCurve`
  - `public static IReadOnlyList<double> TempsC { get; }` = the 10 temperatures
  - `public static IReadOnlyList<double> StartPercents { get; }` = the 10 starting %
  - `public LearnedCurve(int minPercent, int maxPercent)` — starting curve, clamped to the range, last point = `maxPercent`
  - `public IReadOnlyList<double> Percents { get; }`
  - `public double PercentAt(double tempC)`
  - `public double? Learn(double avgTempC, double targetC)` — applies one step; returns the step (−2 or +3) or null when inside the band
  - `public bool Load(IReadOnlyList<double>? saved)` — false (keeps current points) when null, count ≠ 10, any point outside the range, decreasing, or last ≠ max
  - `public void Reset()` — back to the starting curve

- [ ] **Step 1: Write the failing checks** in `LearnedCurveCheck()`:
  - `PercentAt`: `c.PercentAt(40) == 30`, `c.PercentAt(45) == 30`, `c.PercentAt(67.5) == 79`, `c.PercentAt(72) == 100`, `c.PercentAt(80) == 100`.
  - Learn down: on a fresh `new LearnedCurve(30, 100)`, `Learn(64, 68)` returns −2; deltas from start are 63 °C: −2, 66 °C: −2, 60 °C: −1, 69 °C: −1, 57 °C: −0.5, 72 °C: 0.
  - Learn up: fresh curve, `Learn(70, 68)` returns +3; T ≥ 69 so the 69 °C point is the nearest: deltas 69 °C: +3, 66 °C: +1.5, 63 °C: +0.75, 72 °C: 0.
  - Band: `Learn(67, 68)` and `Learn(68.9, 68)` return null and change nothing.
  - Rules hold after 200 alternating random steps (`new Random(7)`, T in 40-75, target 68): every point in [30, 100], non-decreasing, last == 100.
  - `Load` refuses `[]`, a 9-point list, `[...start with one 120]`, a decreasing list, and a list ending in 90; accepts the starting list.

- [ ] **Step 2: Run** `dotnet run --project src/ReTweak.Cli -- --simulate` → build error (no `LearnedCurve`).

- [ ] **Step 3: Implement `LearnedCurve`.** Bracket = index of the last temperature ≤ T and the next one (T < 45: index 0 alone; T ≥ 69: index 8 alone). Weight of index i = 0.5^(distance in points from the nearest bracketing index); index 9 weight 0. After applying, clamp to [min, max], then repair order: after a down step sweep from index 8 down to 0 with `p[i] = Math.Min(p[i], p[i+1])`; after an up step sweep 1..9 with `p[i] = Math.Max(p[i], p[i-1])`; set `p[9] = max`. Points stay `double`.

- [ ] **Step 4: Run** `--simulate` → all `LearnedCurve` checks PASS, `All scenarios passed.`

- [ ] **Step 5: Prove the checks bite** — remove the order repair, the 0.5 weighting, and the pin in turn (Edit, from a scratchpad copy; never git checkout), see the matching checks FAIL, restore, PASS.

- [ ] **Step 6: Commit** `git add src/ReTweak.Core/LearnedCurve.cs src/ReTweak.Cli/Simulate.cs` — "Auto: LearnedCurve, a 10-point fan curve that learns".

### Task 2: Style setting, per-activity curves, persistence

**Files:**
- Modify: `src/ReTweak.Core/FanOptions.cs` (enum + property), `src/ReTweak.Core/FanController.cs` (curves, `LearnedCopy`, `ResetLearning`), `src/ReTweak.Core/AirflowStore.cs` (`fan-curves.json`), `src/ReTweak.Core/GpuControl.cs:76-79, 502-531` (load, save, reset)
- Test: `src/ReTweak.Cli/Simulate.cs` (`LearnedCurveCheck()`)

**Interfaces:**
- Consumes: `LearnedCurve` (Task 1).
- Produces:
  - `public enum SmartStyle { Curve, Target }` and `FanOptions.SmartStyle { get; init; } = SmartStyle.Curve`
  - `FanController.CurveFor(ActivityKind activity) -> LearnedCurve` (created on first use with `_range`; `Unknown` has its own)
  - `FanController.LoadCurves(IReadOnlyDictionary<ActivityKind, double[]>? saved)` — per activity `LearnedCurve.Load`; a refused one stays at the start and is logged at Warn once
  - `FanController.LearnedCopy()` returns a 4th element `Dictionary<ActivityKind, double[]> Curves` (copied under `_gate`)
  - `FanController.ResetLearning()` also resets every curve
  - `AirflowStore.LoadCurves(string gpu) -> Dictionary<ActivityKind, double[]>?` and `AirflowStore.SaveCurves(string gpu, Dictionary<ActivityKind, double[]> curves, DiagLevel level = DiagLevel.Info) -> string?`, file `fan-curves.json`, same pattern and link checks as `airflow.json`, values rounded to 3 decimals

- [ ] **Step 1: Write the failing checks:** `--set Fans.SmartStyle Target` round-trips (`new AppSettings().With("Fans.SmartStyle", "target").Fans.SmartStyle == SmartStyle.Target`); a `FanController` (FakeFans) after `CurveFor(Gaming).Learn(64, 68)` gives a `LearnedCopy().Curves[Gaming]` equal to its `Percents`; `ResetLearning()` puts it back to `StartPercents`; `LoadCurves` with a 9-point Gaming list keeps the start for Gaming and loads a valid Desktop list; `AirflowStore.SaveCurves` then `LoadCurves` on a temp GPU name round-trips (delete the file in `finally`); a missing file returns null with no Warn (Review Focus 2).
- [ ] **Step 2: Run** `--simulate` → build errors.
- [ ] **Step 3: Implement** the interfaces above; `GpuControl` loads curves next to `Fan.Airflow.Load`, saves them in `SaveLearned` and `ResetLearned` with the other three.
- [ ] **Step 4: Run** `--simulate` → PASS (no Smart behaviour changed yet: `SmartStyle` isn't read until Task 3).
- [ ] **Step 5: Prove the checks bite** (drop the curves from `ResetLearning`, and from `LearnedCopy`) → FAIL, restore → PASS.
- [ ] **Step 6: Commit** — "Auto: per-activity learned curves, saved in fan-curves.json; Curve/Target style".

### Task 3: Curve style in `SmartTick`

**Files:**
- Modify: `src/ReTweak.Core/FanController.Smart.cs` (output stage and status), `src/ReTweak.Core/FanController.cs` (`ForgetLastReading`, `SetOptions`), `src/ReTweak.Core/FanOptions.cs:288` (`FanStatus` gains `IReadOnlyList<double>? Curve = null`)
- Test: `src/ReTweak.Cli/Simulate.cs` (`LearnedCurveCheck()`, plant runs through `RunPlant`)

**Interfaces:**
- Consumes: `CurveFor`, `LearnedCurve.PercentAt/Learn`, `FanController.Holds`, `SmartStyle`.
- Produces: `FanStatus.Curve` (the active curve's points); `FanController.CurveTick` (a `readonly record struct CurveTick(ActivityKind Activity, double TargetC, double InputC, double DemandPercent, bool Held, string? Limit, double? LimitPercent, int WindowSeconds, string? Blocked)`, set every Curve-style tick, null otherwise) and `event Action<CurveDecision>? CurveDecided` (`readonly record struct CurveDecision(ActivityKind Activity, double AvgC, double TargetC, double? Step, double[] Before, double[] After)`, raised at the end of each full window; `Step` null = kept). `Blocked` is one of `"unsteady power"`, `"activity changed"`, `"limit active"`, `"at minimum"`, `"no hotspot"`, `"failsafe"`, or null.

Behaviour (only when `o.SmartStyle == SmartStyle.Curve`; Target path untouched):
- Input: `SmartSource`'s temp; when its name is `"core"` use core + 4 °C and mark tuning paused. Smoothed with τ = 15 s into a new field (reset on style switch, activity-independent, and by `ForgetLastReading`).
- Activity, idle stop, votes, ceiling and failsafe stages run as now. Limit active = any vote other than the primary (index 0) with `Error > 0`.
- Curve demand = `CurveFor(activity).PercentAt(smoothed)`. Limit active: also run the existing PI on the steering limit vote (its bumpless start already takes over from `_applied`) and use `Math.Max(curve, pi)`. No limit: `_smartRunning = false` so the PI restarts bumpless next time.
- Hold with `Holds(demand, _heldDemand, _range)`; drive with `o with { RampUpPerSecond = 5, RampDownPerSecond = 1.5 }`; failsafe keeps `jump: true` to 100.
- Tuning window: keeps activity, sum of smoothed input, power samples; restarts on activity change, style switch, resume, any exclusion tick, or a power sample outside ±5 % of the window mean. At 180 s: `Learn(mean, profile.TargetHotspotC)`, raise `CurveDecided` (kept or learned), restart. While a tick blocks tuning, `CurveTick.Blocked` names why.
- Status text: `$"Auto · {activity} · {applied}% · curve {inputName} {smoothed:F1} °C → {target:F0} °C"`; `Curve = active Percents`.

- [ ] **Step 1: Write the failing checks** (each a `RunPlant` run with `o = new FanOptions { Mode = FanMode.Smart, Activities = … Gaming target 68 … }` and an activity func returning a fullscreen game sample at 95 % load):
  - Steady 260 W for 20 min: in the last 5 min at most 5 fan changes and the mean hotspot input in 66-70 °C (spec test 1).
  - Same run: the Gaming curve differs from `StartPercents` (it learned) and the 72 °C point is 100.
  - Memory chips over their target from minute 10 (`memoryChips` func returning 100): fan in that stretch ≥ the curve's value at the input (spec test 4, limit adds fan); a 400 W burst with the hotspot past the ceiling reaches 100 %.
  - `hasHotspot: false`: status text contains `"core"`, and the Gaming curve after 20 min equals `StartPercents` (spec test 5).
  - Review Focus 1: activity alternating Gaming/Desktop every 90 s for 20 min → no `"curve learned"` (count via the curve unchanged).
  - Review Focus 3: Desktop at 30 W, input under `SmartIdleStopBelowC` → fans reach 0 / driver as today.
  - Review Focus 4: switch `SmartStyle` Target → Curve at minute 5 of a steady 260 W run → no tick-to-tick fan change above 5 % (ramp).
  - Review Focus 5: `ForgetLastReading()` mid-window, then a step change in input → no learn in that window.
- [ ] **Step 2: Run** `--simulate` → the new checks FAIL (Curve style not implemented), and note which **existing** checks fail now that `SmartStyle` defaults to `Curve`.
- [ ] **Step 3: Implement** the behaviour above.
- [ ] **Step 4: Existing checks.** Every existing check that tests the Target controller (PI, envelope, look-ahead, learned airflow/model) gets `SmartStyle = SmartStyle.Target` in its `FanOptions` and nothing else changed. List each one in the commit message. A check that fails for any other reason is a bug in Step 3: fix the code, not the check.
- [ ] **Step 5: Run** `--simulate` → `All scenarios passed.` If the plant run can't meet the steady-260 W thresholds, stop and report the numbers; do not loosen them without the user.
- [ ] **Step 6: Prove the checks bite** (drop the τ = 15 s smoothing, the limit max, the core + 4 pause, the window reset on activity change) → matching checks FAIL, restore → PASS.
- [ ] **Step 7: Commit** — "Auto: drive the fans from the learned curve (Curve style)".

### Task 4: Curve diagnostics and `--curve-report`

**Files:**
- Create: `src/ReTweak.Core/CurveMinute.cs` (accumulates `CurveTick`s like `ConnectorMinute`; returns a summary once a minute)
- Modify: `src/ReTweak.Core/FanController.Smart.cs` (Debug tick object gains `curve`), `src/ReTweak.Core/GpuControl.cs` (feeds `CurveMinute` from `Fan.CurveTick` each tick and logs `"curve minute"`; logs `CurveDecided` as `"curve learned"` / `"curve kept"`), `src/ReTweak.Cli/Program.cs` (`--curve-report [folder]`), `src/ReTweak.Cli/CurveReport.cs` (new: parsing and printing)
- Test: `src/ReTweak.Cli/Simulate.cs` (`LearnedCurveCheck()`)

**Interfaces:**
- Consumes: `CurveTick`, `CurveDecision`, `CurveDecided` (Task 3), `Diag.DefaultFolder`.
- Produces:
  - `public sealed record CurveMinuteSummary(ActivityKind Activity, double TargetC, double[] Curve, double InputAvgC, double InputMaxC, double FanAvg, int FanChanges, double FanTravel, int HeldTicks, int LimitTicks, string? Limit, int WindowSeconds, IReadOnlyDictionary<string, int> Blocked)` — `Curve` rounded to 0.1; `Limit` the most frequent limit name
  - `public sealed class CurveMinute { public CurveMinuteSummary? Add(TimeSpan now, CurveTick tick, int? appliedPercent, double[] curve) }` — first summary after `FanMinute.Length`, then every minute; resets after each
  - `public static class CurveReport { public static IReadOnlyList<ActivityReport> Read(IEnumerable<string> jsonlLines); public static void Print(IReadOnlyList<ActivityReport> r, TextWriter w); }` with `public sealed record ActivityReport(ActivityKind Activity, int Minutes, double FanChangesPerMinute, double FanAvg, double InputAvgC, double TargetC, int LimitMinutes, int StepsDown, int StepsUp, int Kept, IReadOnlyList<(string Reason, int Ticks)> TopBlocked, double[] LatestCurve)`

- [ ] **Step 1: Write the failing checks:** a scripted 120 s of `CurveTick`s (60 s steady with 20 held ticks, then 30 s `Blocked = "limit active"` with `Limit = "memory chips"`, then 30 s `"unsteady power"`) gives a first summary with `HeldTicks == 20`, `LimitTicks == 30`, `Limit == "memory chips"`, `Blocked["limit active"] == 30`, `Blocked["unsteady power"] == 30` (split across the two minutes as they fell); feeding JSON lines shaped like the log (`{"t":…,"lvl":"Info","cat":"Fan","msg":"curve minute","data":{…}}` and `"curve learned"` with `Step: -2`) to `CurveReport.Read` gives the matching `Minutes`, `StepsDown == 1`, `TopBlocked[0]` and `LatestCurve`. Lines that don't parse are skipped, not fatal.
- [ ] **Step 2: Run** `--simulate` → build errors.
- [ ] **Step 3: Implement** the interfaces; `--curve-report` reads every `diag-*.jsonl` in the folder (newest last), prints the per-activity table and exits 0; a missing folder prints where it looked and exits 1. Lines over 1 MB are skipped.
- [ ] **Step 4: Run** `--simulate` → all passed; run `ReTweak.Cli --curve-report` on this PC's `%ProgramData%\ReTweak\diagnostics` (no curve lines yet: prints "no Curve-style minutes" and exits 0).
- [ ] **Step 5: Prove the checks bite** (count held ticks as changes; drop the reason counts) → FAIL, restore → PASS.
- [ ] **Step 6: Commit** — "Auto: curve diagnostics (curve minute, decisions) and --curve-report".

### Task 5: Dashboard and Settings

**Files:**
- Modify: `src/ReTweak.App/SettingsWindow.cs` (Auto section, near `smartPriority`/`smartInput` at :205-215, :411-412, :511, :569), `src/ReTweak.App/ViewModels.cs` (expose the status curve), `src/ReTweak.App/MainWindow.axaml.cs:360` (`DrawFanCurve`)

**Interfaces:**
- Consumes: `FanStatus.Curve`, `LearnedCurve.TempsC`, `SmartStyle`.
- Produces: `MainViewModel.AutoCurve -> IReadOnlyList<(double TempC, double Percent)>?` (null unless Auto + Curve style has a status curve).

- [ ] **Step 1: Settings:** an "Auto style" ComboBox (`Curve (learns a fan curve)`, `Target (holds a temperature)`) bound like `smartInput`: filled from `f.SmartStyle`, reset-to-defaults sets it, Save writes `SmartStyle = (SmartStyle)Math.Max(0, style.SelectedIndex)`. Tooltip: one sentence each.
- [ ] **Step 2: Dashboard:** in Auto with `AutoCurve` not null, `DrawFanCurve` draws those points (not draggable) with the existing now-dot at (input, fan) and the target line; Target style draws as today. The chart key includes the curve so it redraws when a point moves.
- [ ] **Step 3: Build** `dotnet build ReTweak.slnx` → 0 warnings, 0 errors; `--simulate` → all passed.
- [ ] **Step 4: Run the app from the build folder** (normal user, read-only) and check: Settings shows Auto style with the saved value and Save round-trips it; the dashboard shows the learned curve and dot in Auto. Screenshot or describe what was seen.
- [ ] **Step 5: Commit** — "Auto: show the learned curve; Auto style in Settings".

### Task 6: Docs, settings, install, on-card check

**Files:**
- Modify: `README.md` (Fan control → Auto: the learned curve, its points, tuning, style switch, `fan-curves.json`; "What ReTweak writes" if it lists learned files; Diagnostic log table: `curve minute`, `curve learned`/`curve kept`; the `--curve-report` command)

- [ ] **Step 1: README** per the readme-before-main rule; say in the PR what changed there.
- [ ] **Step 2: Bug scan:** six parallel reviewers over the branch diff (memory rule); fix confirmed findings, each with a check proven to fail without its fix.
- [ ] **Step 3: Commit, push, PR** (`gh pr create`, body with tests run and not run, README check, Co-Authored-By per repo convention).
- [ ] **Step 4: After merge (user's go-ahead):** `tools\install.ps1`; set this PC's Gaming target: `ReTweak.Cli --set Fans.Activities.Gaming.TargetHotspotC 68` (as the user, then confirm with `--settings`).
- [ ] **Step 5: On the card:** a Frostpunk session of 20+ minutes; `ReTweak.Cli --curve-report "%ProgramData%\ReTweak\diagnostics"`, compared with before: fan changes per minute (was 12-27), minute fan average (median 70 %), input against target, steps, top blocking reasons.
