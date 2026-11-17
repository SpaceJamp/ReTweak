# ReTweak.App structural review: what must change together

Scope: src/ReTweak.App (all files). Core read only where the app calls or copies it. Every line number checked against the files as they are now.
Churn (last 200 commits): ViewModels.cs 40, SettingsWindow.cs 34, MainWindow.axaml.cs 27, App.axaml.cs 11, everything else 6 or fewer.

Kinds: **hidden** = must change together, nothing shows it. **needless** = coupling that need not exist. **surplus** = pass-through, dead or never-varying. **special** = a special case (one value, one OS, one caller, swallow, retry, defer, flag) plus the requirement the design missed.

---

## Fix idea 1: one "quick actions" model that every surface binds to (dashboard, Windows tray menu, Linux tray menu, Settings)

The fan mode and the connector cut are offered in four places, each with its own labels, order, visibility and enable rule.
Requirement the design missed: "the same action in several UIs". Fix: a `QuickActions` object on the VM with `IReadOnlyList<(FanMode Mode, string Label)> FanModes`, `CanChangeFanMode`, `CanToggleCut`, `ShowCut`, `ShowFanModes`, all computed once. Every surface binds to it or builds from it.

- src/ReTweak.App/MainWindow.axaml:147-150 — mode buttons "Auto/Driver/Fixed/Curve" as literal ListBoxItems, matched to `FanModeOrder` by index only (hidden)
- src/ReTweak.App/TrayMenu.axaml:63-66 — the same four literal ListBoxItems again (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:152 — a third copy, `string[] names = ["Auto", "Driver", "Fixed", "Curve"]`, comment "in FanModeOrder's order" (hidden)
- src/ReTweak.App/SettingsWindow.cs:207 — a fourth copy with other labels ("Auto (ReTweak holds a target)", ...), also indexed through `MainViewModel.FanModeOrder` (hidden)
- src/ReTweak.App/ViewModels.cs:176 — `FanModeOrder` is the one source but lives in the dashboard VM, so SettingsWindow (206, 595) depends on `MainViewModel` for a Core enum ordering (needless)
- src/ReTweak.App/ViewModels.cs:195-206 — `FanModeIndex` is an int index, not a `FanMode`: every view must know the order (hidden)
- src/ReTweak.App/TrayMenu.axaml:71 + TrayMenu.axaml.cs:42 — cut toggle enabled by a XAML binding (`FanControlsEnabled`) and then overwritten in code (`IsEnabled = false` when no power limit). A local value replaces the binding, so two rules fight over one property (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:182 — Linux tray cut rule `FanControlsEnabled && (PowerLimitInfo is not null || ConnectorPowerCut)`: the Windows rule re-typed by hand (hidden)
- src/ReTweak.App/SettingsWindow.cs:250-251 — Settings cut rule is only `powerLimitInfo is not null`: no "still switchable off" exception, no `FanControlsEnabled`. Three surfaces, three different rules (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:181-182 — Linux tray enable rules are set once at tray creation, never in `Refresh()` (173-179): when the service starts or stops, `FanControlsEnabled` changes and the Linux menu goes stale. The Windows menu is rebuilt per open, so it is fresh (hidden, special)
- src/ReTweak.App/MainWindow.axaml.cs:166-167 — Linux menu hides modes when `!HasFanControl` and the cut when `!HasConnector`; Windows does the same with `IsVisible` bindings (TrayMenu.axaml:54, 70). Copied visibility rule (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:159 + TrayMenu.axaml:70 — label "Cut power on connector trouble" in two places; Settings says "Cut power on a critical connector alert" (SettingsWindow.cs:250) (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:163 vs TrayMenu.axaml:75 — "Exit (stop monitoring)" vs "Exit" with a tooltip (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:160 — Linux tray toggles with `!ViewModel.Settings.ConnectorPowerCut` (reads the VM's copy at click time); Windows passes the toggle's own state (TrayMenu.axaml.cs:43). Two semantics for one action (hidden)
- src/ReTweak.App/MainWindow.axaml:163-165 — preset buttons hard-code `Tag="Quiet|Balanced|Performance"`, which must equal the keys of `FanOptions.Presets` (ReTweak.Core/FanOptions.cs:192-195). SettingsWindow.cs:387 iterates the dictionary instead. A renamed preset silently does nothing on the dashboard (hidden)
- src/ReTweak.App/TrayMenu.axaml:5 — `x:DataType="local:MainViewModel"`: the tray menu binds to the whole dashboard VM to use 9 members (needless)

## Fix idea 2: Core owns the labels, enum lists and numbers; the app reads them instead of re-typing them

Requirement missed: "a Core constant shown in the UI". Fix: Core exposes display lists (enum value + label) and the constants; Settings builds ComboBoxes from them and formats text with them.

- src/ReTweak.App/SettingsWindow.cs:214, 221, 229, 336 — ComboBox items as literal arrays, mapped by `(int)enum` (`SmartStyle`, `SmartInput`, `SmartPriority`, `FanSource`); reordering a Core enum (ReTweak.Core/FanOptions.cs:10-35) silently remaps every saved choice in the UI (hidden)
- src/ReTweak.App/SettingsWindow.cs:301 — `styles = ["Quiet", "Balanced", "Tight"]`, a second copy of the `SmartPriority` labels next to the one at 229 (hidden)
- src/ReTweak.App/SettingsWindow.cs:59-65 + 657-658 + 721-724 — diag levels: list items, an index-to-level switch and a level-to-index switch, three copies of one mapping (hidden)
- src/ReTweak.App/SettingsWindow.cs:269, 320 — "8 °C lower" typed into tooltips; Core has `FanController.CoreToHotspotC = 8` (ReTweak.Core/FanController.cs:121) (hidden)
- src/ReTweak.App/SettingsWindow.cs:253 — "normal for 60 s" typed in; Core has `PowerEmergency.ReleaseAfter` (ReTweak.Core/PowerEmergency.cs:11). ViewModels.cs:477 does use the constant, so the two can drift (hidden)
- src/ReTweak.App/SettingsWindow.cs:272 — comment "spread evenly from 45 °C" copies `LearnedCurve.Spread`'s 45 (ReTweak.Core/LearnedCurve.cs:13) (hidden)
- src/ReTweak.App/SettingsWindow.cs:356 — `const int CurvePoints = 5`: the editor's point count, next to Core's `GpuTweakProfile.Points = 5` (ReTweak.Core/GpuTweakProfile.cs:16) which the import fills into it (407). Same number, no link (hidden)
- src/ReTweak.App/ViewModels.cs:154 — `Enumerable.Range(1, 6)` pins; Core makes `new PinReading[6]` (ReTweak.Core/AsusPowerDetector.cs:90) (hidden)
- src/ReTweak.App/ViewModels.cs:24 + MainWindow.axaml:221 — `BarTrackHeight = 160` and the XAML track `Height="160"` (hidden)
- src/ReTweak.App/ViewModels.cs:68 + MainWindow.axaml:256, 259 — `HistorySeconds = 60` and the chart titles "last 60 s" (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:575 — `AutoCurve is { Count: 10 }` hard-codes the learned curve's 10 points (ReTweak.Core/LearnedCurve.cs:13 `Range(0, 10)`) (hidden)
- src/ReTweak.App/ViewModels.cs:40-49 — `PinViewModel.Update` re-implements the pin alert rule (amps vs warn/critical, low volts) from AlertEngine (ReTweak.Core/AlertEngine.cs:169-175), and misses its third rule: `WarnHighVolts` (176). A pin can raise "voltage high" while its bar stays green (hidden)
- src/ReTweak.App/ViewModels.cs:430 — `_alerts.Active.Any(a => a.Key == "sensor")`: the literal key from AlertEngine.cs:138 (hidden)
- src/ReTweak.App/ViewModels.cs:98 — `ConnectorWatts != "-"`: tests a formatted string for "no reading" (hidden)
- src/ReTweak.App/ViewModels.cs:458-468 — `FanInputs` re-lists what Auto reads ("load, power, video engines", "foreground app" / "running Steam games"): controller knowledge typed into the VM (hidden)
- src/ReTweak.App/ViewModels.cs:322-336 — `FanChartLabel` and `FanHelp`: two switches over `FanMode` in the VM, a third in the chart (MainWindow.axaml.cs:427-429) and a fourth in the captions (521-540) (hidden)

## Fix idea 3: the VM publishes one immutable `FanChartState` per tick (from the controller), and the chart draws that only

Requirement missed: "one repaint shows one tick". Today the chart reads ~15 VM properties one by one, re-derives controller decisions, and builds a hand-made cache key from them.

- src/ReTweak.App/MainWindow.axaml.cs:383-386 — chart cache key: a tuple plus a stringified concatenation of 9 VM properties. Every new input to the drawing must also be added here, or the chart stops redrawing (hidden)
- src/ReTweak.App/ViewModels.cs:522, 526-527, 534 — `FanZeroRpmZone`, `FanZeroRpm` and `FanZeroRpmStopped` are three views of one status. The comment at 525 says `FanZeroRpm` exists "so one repaint can't mix two ticks", yet the key (MainWindow.axaml.cs:384) and the dot (573) read the other two separately (hidden, surplus)
- src/ReTweak.App/MainWindow.axaml.cs:564-582 — `PlaceNowDot` reads `FanTempC`, `FanAppliedPercent`, `CurrentFanPercent`, `FanZeroRpmStopped`, `FanFailsafeActive`, `AutoCurve`, each a fresh read of `_fan.Status` (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:427-429 — axis input re-derived from the mode (`Driver => Core, Smart => Hotspot`), but Auto without a hotspot runs on the core (the controller shifts by `CoreToHotspotC`), so the label says "Hotspot" there (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:440-442 — failsafe line per source re-derived from settings; `Hottest` gets none (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:447-452 — 0 RPM threshold read from settings, then replaced with the controller's when in control: two sources and a rule for choosing (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:476, 514 — dead band from `FanOptions.SmartTuning.For(priority)`: tuning recomputed in the view (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:481-482 — `FanInControl ? controller value : setting` chosen per line in the view (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:487, 575 — `LearnedCurve.Spread(o.SmartCurveTopC)` recomputed twice in the view, from settings that may not be the controller's (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:532 — curve preview re-implements "at or over the failsafe, 100 %" (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:494-497, 521-524, 538-540 — captions rebuilt from settings and profile in the view (hidden)
- src/ReTweak.App/ViewModels.cs:518-547 — 14 fan pass-through properties (`FanOptions`, `FanActivity`, `FanChartTargetC`, `FanChartCeilingC`, `FanCurveActivity`, `FanProfile`, `FanAppliedPercent`, `AutoCurve`, ...) exist only for the chart (surplus, needless: UI depends on `FanController` internals)
- src/ReTweak.App/ViewModels.cs:541 — `FanProfile` fallback `new ActivityProfile(..., 3)`: a magic 3 the chart then draws (special)
- src/ReTweak.App/ViewModels.cs:498-516 — `ModelText` reads `_fan.Thermal`, `_fan.SmartTargetC`, `_fan.Range`, `_control.ModelAccuracy`: four controller internals for one caption (needless)
- src/ReTweak.App/MainWindow.axaml.cs:613 — volt chart scale derived from alert thresholds with a clamp (`Math.Max(12.4, ...)`) for one bad setting (special: requirement "a chart scale from user input" not modeled)
- src/ReTweak.App/MainWindow.axaml.cs:632 — threshold line colour by position (`i == 0 ? Warn : Critical`): the caller's array order sets the colour (hidden)

## Fix idea 4: split MainViewModel (656 lines, in 40 of the last 200 commits)

It formats every tile, owns alert display, Linux service sync, fan status text, chart state, CSV logging, settings persistence, diagnostics. Fix: `GpuTilesViewModel` (PollGpu formatting), `ConnectorViewModel` (pins, history, OnFrame), `FanViewModel` (status, chart state), `AlertsViewModel` (own + service alerts, status), and a thin `MainViewModel` that ticks them.

- src/ReTweak.App/ViewModels.cs:364-436 — `PollGpu` formats 25 tiles, feeds the sampler, the alert engine and the efficiency tracker, and clears connector tiles (needless: grab-bag)
- src/ReTweak.App/ViewModels.cs:102-152 — fields and properties interleaved (`_memTemp` declared at 102, used at 119; `_ratedClocks` doc comment at 130 belongs to 133) (surplus)
- src/ReTweak.App/ViewModels.cs:311-348 — `Apply` sets diagnostics, toasts (a static), alert options, the controller, two fan captions, and starts/stops CSV logging (needless)
- src/ReTweak.App/ViewModels.cs:352-357 + 343-344 — CSV log start/stop with an exception filter that has a side effect (`when (Diag.IsOn(...) && LogRefused(ex))`) and a second catch-all doing the same thing without logging (special: swallowed; requirement "report a refused log folder" handled by a filter trick)
- src/ReTweak.App/ViewModels.cs:340 — "already logging to this folder" by `StartsWith(LogFolder)`: a prefix test, `C:\Logs2` matches `C:\Logs` (hidden, special)
- src/ReTweak.App/ViewModels.cs:91-93, 245-247 — `NoConnectorMessage`, `Subtitle` call `_monitor` for text; GPU choice rule at 241 hidden in the constructor (needless)

## Fix idea 5: one settings-change path in the VM: `Change(Func<AppSettings, AppSettings>)` that saves, applies and reports "not saved" once

Requirement missed: "every quick setting is saved and applied the same way".

- src/ReTweak.App/ViewModels.cs:188-192 — `SetConnectorPowerCut`: Update, Apply, NotSaved (hidden: copy 1)
- src/ReTweak.App/ViewModels.cs:202-203 — `FanModeIndex` setter: the same three steps (copy 2)
- src/ReTweak.App/ViewModels.cs:212-222 — `SetFanCurve`: the same, but returns the error instead of `NotSaved`, so the caller shows it (copy 3, different reporting)
- src/ReTweak.App/MainWindow.axaml.cs:105 — `OfferService` calls `AppSettings.Update` + `ViewModel.Apply` directly, with the overload that drops the error (copy 4, error swallowed: special)
- src/ReTweak.App/MainWindow.axaml.cs:258 + SettingsWindow.cs:669 — Settings saves through `Merge` inside the dialog, then the window calls `Apply` (copy 5: the save happens in the view, the apply in the window)
- src/ReTweak.App/App.axaml.cs:71 — disclaimer version saved with the error-dropping overload (copy 6, special)
- src/ReTweak.App/ViewModels.cs:214 vs 217 — `SetFanCurve` builds `fans` for validation and then builds it again inside the update lambda with a different mode rule (surplus, hidden: the validated value is not the saved value)
- src/ReTweak.App/ViewModels.cs:220-221 — `if (error is not null) return error; return null;` is `return error;` (surplus)
- src/ReTweak.App/ViewModels.cs:204, 219 — `PollGpu()` after a change, "react now rather than in up to a second": callers must know to kick the loop (special)

## Fix idea 6: SettingsWindow from a field table (one row per setting: label, getter, setter, default, range)

781 lines, one 700-line constructor; each setting is written 4-5 times.
Requirement missed: "add a setting". Today that touches the control, the reset handler, the NaN list and the save block.

- src/ReTweak.App/SettingsWindow.cs:144-160, 189-200, 560, 563-582 — every alert threshold written 4 times: create, reset, NaN list, save (hidden)
- src/ReTweak.App/SettingsWindow.cs:209-354, 426-445, 587-591, 593-638 — every fan setting written 4 times the same way; the reset at 426-445 and the save at 593-638 must list the same fields (hidden)
- src/ReTweak.App/SettingsWindow.cs:149-150, 194, 570-571 — the mV-to-V `* 1000` / `/ 1000` conversion in three places (hidden)
- src/ReTweak.App/SettingsWindow.cs:16-17 — six constructor parameters from the VM (`activeLogPath`, `saveDiagnostics`, `powerLimitInfo`, `clockOffsetInfo`, `resetLearning`), one caller (MainWindow.axaml.cs:256) (needless: parameters for one caller)
- src/ReTweak.App/SettingsWindow.cs:745-780 — `Message` and `Ask`, general dialogs, live in SettingsWindow; MainWindow uses them 5 times (MainWindow.axaml.cs:107, 118, 238, 283, 341) (needless: misplaced module)
- src/ReTweak.App/SettingsWindow.cs:676-699 — Autostart change inside the Save click, with `_busy` (719) blocking close during the UAC prompt and messages deferred via `Dispatcher.Post` to show after close (697, 712) (special: flag + Post-to-defer; requirement "a save with a slow, prompting side step" not modeled)
- src/ReTweak.App/SettingsWindow.cs:368-383 — `curveEdited` flag, set true in `FillCurve` then reset to false right after the first fill (382), plus `curveExtra` (369) for curves with more than 5 points (special: requirement "the editor can't show every valid curve")
- src/ReTweak.App/SettingsWindow.cs:705 — on any error all three folds open "the box at fault may be folded away": the error doesn't know its field (special)
- src/ReTweak.App/SettingsWindow.cs:584-585, 649-655 — NaN checks, then `double.IsNaN(...) ? 100 :` fallbacks for the same boxes, which are unreachable once `problem` is set (surplus)
- src/ReTweak.App/SettingsWindow.cs:73, 82-83, 93 — `openDiag` hidden on Linux, and the click handler checks `windows` again (surplus)
- src/ReTweak.App/SettingsWindow.cs:264 — tooltip says boost cap is "Not on Linux", but the toggle is shown and enabled there (special: an OS rule held only in a string)
- src/ReTweak.App/SettingsWindow.cs:533 — game list hidden on Linux but still saved (610-611) (special, documented)
- src/ReTweak.App/SettingsWindow.cs:85, 95, 108-115, 692 — exceptions caught and shown as text (fine at a UI edge; listed for completeness: special)

## Fix idea 7: one platform shell (`IDesktopShell`: Windows / Linux) for tray, notifications, close-to-tray, single instance, autostart, elevation wording

36 `OperatingSystem.Is*` checks in the app, plus about 13 uses of SettingsWindow's `windows` flag. Each module picks the OS itself.
Requirement missed: "the app runs on two desktops with different trays, notifiers and privilege models".

- src/ReTweak.App/MainWindow.axaml.cs:17, 138 — two tray fields (`_tray` Win32, `_linuxTray` Avalonia) in the window (needless)
- src/ReTweak.App/MainWindow.axaml.cs:58-79 — two OS blocks wire the window; `Closing += OnClosing` added in each (70, 76) (special)
- src/ReTweak.App/MainWindow.axaml.cs:242-252 vs 173-179 — two tray update rules: Windows throttles tooltip changes to 2 s and sets a severity icon; Linux sets the tooltip on change, no severity at all (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:19 — `_traySeverity = (AlertSeverity)(-1)`, a sentinel enum value to force the first update (special)
- src/ReTweak.App/MainWindow.axaml.cs:63-65 — the tray also listens to `FanChanged` because a throttled change "waited for the next status change, which may not come": the throttle's lost update fixed by a second event source (special)
- src/ReTweak.App/MainWindow.axaml.cs:201-240 — `OnClosing`: cancel, then `Dispatcher.Post(async ...)`, a D-Bus tray probe, `_exiting` re-checked after each await (214, 220, 229), `_toldAboutTray` (235), `_minimizedForNoTray` (217, 222) so a second close exits. Requirement missed: "close-to-tray needs a way back and a way out on every desktop". A shell with `CanHideToTray` and an Exit path removes all three flags (special)
- src/ReTweak.App/MainWindow.axaml.cs:233-239 — `TellOnce` reads `Notifications.Enabled` to pick toast or dialog (hidden: reads state VM.Apply sets, ViewModels.cs:316)
- src/ReTweak.App/MainWindow.axaml.cs:145-151 + App.axaml.cs:51-53, 113 — App starts hidden for `--minimized`; on Linux without a tray host the window shows itself later. Two modules split one rule "start hidden only if there's a tray" (hidden)
- src/ReTweak.App/MainWindow.axaml.cs:98-123 — Linux service onboarding (`OfferService`) in the window's code-behind (needless)
- src/ReTweak.App/Notifications.cs:13, 16 — static mutable `Tray` (set by MainWindow.axaml.cs:61, cleared at 82) and `Enabled` (set by ViewModels.cs:316): global state set by two modules, read by a third (hidden)
- src/ReTweak.App/Notifications.cs:29 — `Tray is null && !OperatingSystem.IsLinux()`: a per-OS readiness check (special)
- src/ReTweak.App/Notifications.cs:38-39 — OS switch for the transport (special)
- src/ReTweak.App/App.axaml.cs:60-63 — the "settings unreadable" notice is deferred 3 s with `RunOnce`, because the tray (Notifications.Tray) doesn't exist yet. A guessed delay for an ordering dependency (special)
- src/ReTweak.App/App.axaml.cs:45-46, 114, 117-147 — two single-instance "show yourself" mechanisms: a window message on Windows, a named pipe on Linux with an endless 30 s retry loop (143-144) (special: retry)
- src/ReTweak.App/App.axaml.cs:38-40 — `WaitForPreviousInstance(...) || true`: the wait's result is computed and discarded (special, surplus)
- src/ReTweak.App/App.axaml.cs:29 — `catch (UnauthorizedAccessException) { first = false; }` (special: swallowed)
- src/ReTweak.App/App.axaml.cs:53 — `&& (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())`: the app only builds for those two (Program.cs:37), so always true (surplus)
- src/ReTweak.App/ViewModels.cs:179 — `AdminWord` per OS; used at 302, 307, 456 (special)
- src/ReTweak.App/ViewModels.cs:259-267 — `HotspotHelp` per OS, three long texts in the VM (special)
- src/ReTweak.App/ViewModels.cs:464, 466-467, 470 — per-OS fan input names and the restart button "Windows only" (special)
- src/ReTweak.App/SettingsWindow.cs:24 — `bool windows` and ~12 uses (39, 46, 50, 52, 73, 82, 93, 279, 420, 510, 533, 689) (special)
- src/ReTweak.App/Autostart.cs:46-52, 65-84, 93 — two implementations behind one class, picked per call (special); `Set(bool, bool elevate)`: `elevate` means nothing on Linux, and the only two callers pass constants (SettingsWindow.cs:688 `true`, Autostart.cs:99 `false`) (needless: parameter per caller)
- src/ReTweak.App/Autostart.cs:104 — `catch (Exception) { }` (special: swallowed)
- src/ReTweak.App/Elevation.cs:13 + ReTweak.Core/GpuControl.cs:51 + ReTweak.Core/TrustedPaths.cs:23 — `IsAdmin`, `CanWrite`, `IsElevated`: three names for `Environment.IsPrivilegedProcess`. The VM mixes two of them (ViewModels.cs:170 `CanWrite`, 302/455/470 `IsAdmin`) (surplus, hidden)
- src/ReTweak.App/Elevation.cs:18 — `StartElevatedCopy` returns false on Linux; the button is Windows-only already (ViewModels.cs:470) (surplus)
- src/ReTweak.App/Diagnostics.cs:31 — admin-folder check only on elevated Windows (special)
- src/ReTweak.App/LinuxDesktop.cs:22, 55 — swallowed D-Bus errors; `HasTrayHostAsync` is called on every window close (MainWindow.axaml.cs:213) (special)
- src/ReTweak.App/Native/TrayIcon.cs:94 — `catch (Exception) { }` around a balloon (special: swallowed)
- src/ReTweak.App/App.axaml.cs:45 — `TrayIcon.SignalRunningInstance()` returns bool, ignored (surplus)
- src/ReTweak.App/TrayMenu.axaml.cs:176, 181 — OS guards inside a Windows-only window (special, surplus)

## Fix idea 8: Linux service sync in one place (a `ServiceView` read once per tick), not inside `UpdateFans`

- src/ReTweak.App/ViewModels.cs:440-449 vs 481-490 — the service status read, cap and alerts are written twice: once in the no-fans early return, once at the end. The comment at 443 says it was added after it "came after this return" (hidden, special)
- src/ReTweak.App/ViewModels.cs:446 vs 483 — `windowReadsFans: false` vs `s.FanRpms is not null`: the two copies already differ (hidden)
- src/ReTweak.App/ViewModels.cs:442 vs 450 — `_control.Tick(s)` called in both branches, with `!` after "checked above" (special)
- src/ReTweak.App/ViewModels.cs:471 vs 488 — the fan status brush formula copied (hidden)
- src/ReTweak.App/ViewModels.cs:597-617 — service alerts mirrored into the window's list with a "service:" prefix, a severity dictionary and a separate active list that must be set before `OnAlert` (610 comment: call order) (hidden)
- src/ReTweak.App/ViewModels.cs:399 — clock cap `_control.CoreClockCap ?? _serviceCap`, where `_serviceCap` is set later in the same tick by `UpdateFans` (435). PollGpu shows the previous tick's service cap (hidden: a module reading state set after it)

## Fix idea 9: status and emergency text from one function of controller state, with a change event from Core

- src/ReTweak.App/ViewModels.cs:627-647 vs 472-479 — emergency described twice: the status pill and the fan status, with different wording (hidden)
- src/ReTweak.App/ViewModels.cs:640-645 — `ConnectorCutActive` has no event; the pill only updates when an alert or the emergency changes, and the comment says the cut "can outlast its alert" (hidden: depends on another refresh happening)
- src/ReTweak.App/ViewModels.cs:96, 633 — `WorstSeverity` kept in a field `_worst` beside `Status` and `StatusBrush`, all three set by hand in three branches (surplus)
- src/ReTweak.App/ViewModels.cs:583-585 — `OnAlert(Alert)` overload exists only to pass `notify: true` (surplus)

## Fix idea 10: lifetime in one owner (App), not split between VM, window and AppDomain hooks

- src/ReTweak.App/ViewModels.cs:285-286 — the VM subscribes `ProcessExit` and `UnhandledException` to `_control.Dispose()`, never unsubscribed; App.axaml.cs:93 can dispose a half-built VM, MainWindow.axaml.cs:83 disposes it on close, Diagnostics.cs:43 has its own `UnhandledException` hook. Three owners for shutdown (hidden)
- src/ReTweak.App/ViewModels.cs:289-295 — constructor call order matters and is held only in comments ("before the timer", "Last: ...") (hidden: call order)
- src/ReTweak.App/ViewModels.cs:313 + App.axaml.cs:55 — `Diagnostics.Apply` called by App at start and by every `VM.Apply` (hidden: two callers must agree)
- src/ReTweak.App/MainWindow.axaml.cs:80-85 + 185 + App.axaml.cs:98-103 — three `Closed` handlers in two files tear down tray, VM, Linux tray and the process (hidden)
- src/ReTweak.App/App.axaml.cs:12 — `_window` field used only inside `Start` (surplus)

## Fix idea 11: drop the designer-only paths and other surplus

- src/ReTweak.App/MainWindow.axaml.cs:26, 33, 49 — `MainWindow() : this(null!)` for the previewer, then `viewModel is null` checks (special: one caller)
- src/ReTweak.App/TrayMenu.axaml.cs:31, 38 — same for the tray menu (special)
- src/ReTweak.App/TrayMenu.axaml.cs:47-72 — cloak plus three nested `RequestAnimationFrame` calls to hide a first-open flash (special: defer)
- src/ReTweak.App/TrayMenu.axaml.cs:155-172 — close animation via `_closing`/`_closed` flags and a 130 ms `RunOnce` timed to a 120 ms animation (special: sleep-to-defer)
- src/ReTweak.App/TrayMenu.axaml.cs:24-27, 68 — stopwatch and step log for a past flash bug, kept in production at Info (surplus)
- src/ReTweak.App/MainWindow.axaml.cs:397-398 — local `X`/`Y` wrapping `FanX`/`FanY` (surplus)
- src/ReTweak.App/MainWindow.axaml.cs:617-621 — `HistoryChart` class with two get-only properties: a record (surplus)
- src/ReTweak.App/ViewModels.cs:74 — `_fan => _control.Fan` (surplus)
- src/ReTweak.App/ViewModels.cs:94-95, 518 — `AlertOptions`, `Settings`, `FanOptions`: three views of `_settings` (surplus)
- src/ReTweak.App/ViewModels.cs:124 — `HasBoardTemps => HasConnector` (surplus)
- src/ReTweak.App/ViewModels.cs:350, 360, 362 — `LogPath`, `SaveDiagnostics`, `ResetLearning`: pass-throughs that exist to feed SettingsWindow's constructor (surplus)
- src/ReTweak.App/ViewModels.cs:182-185 — `NotSaved` helper: one line, three callers that should be one path (fix idea 5) (surplus)
- src/ReTweak.App/ViewModels.cs:22, 52, 61 — `partial` on three classes with no other part and no source generator in the project (surplus)
- src/ReTweak.App/Diagnostics.cs:17 — `Folder => Diag.DefaultFolder` (surplus)
- src/ReTweak.App/Diagnostics.cs:63-66 — `Reveal`: an OS guard around one Core call (surplus)
- src/ReTweak.App/Native/TrayIcon.cs:97-100 — `Add()` wraps one assignment (surplus)
- src/ReTweak.App/App.axaml:22-29 — styles `TextBlock.caption` and `TextBlock.label` are identical (surplus)
- src/ReTweak.App/LinuxService.cs:13 — `OwnerFile` re-aliases `ServiceLink.RootOwnerFile` (surplus)
- src/ReTweak.App/Disclaimer.cs:19, 66 — `done` flag because `Closing` calls `Answer(false)` after Accept already answered (special: requirement "closing = decline unless answered" modeled by a flag)
