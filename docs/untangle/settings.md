# Settings area: structural review (read-only)

Root: `C:\Users\Yeti\Documents\Gpu tweak 3\ReTweak\src`. Paths below are relative to that root. All line numbers checked against the working tree on 2026-11-16.

## Trace: one setting end to end (Fans.SmartIdleStopGapC, Fans.SmartCurveTopC / SmartCurveTopPercent)

| Step | Where | What is copied there |
|---|---|---|
| Declare + default | ReTweak.Core/FanOptions.cs:146, :149-150 | default 5 / 72 / 100 |
| Validate (range + message) | ReTweak.Core/FanOptions.cs:227, :229-230 | 1-15, 60-90, 20-100 |
| Clamp on load (repair, not reset) | ReTweak.Core/AppSettings.cs:229-233, :235-243 | range again (literals 1,15 / 60,90 / 20,100), range again in the problem text, default again (literal `5` for the gap at :232; `new FanOptions().SmartCurveTopC` at :240) |
| Settings window: create control | ReTweak.App/SettingsWindow.cs:270, :273-274 | label; no Minimum/Maximum, so the range is not shown |
| Settings window: place in layout | ReTweak.App/SettingsWindow.cs:537 | |
| Settings window: reset to defaults | ReTweak.App/SettingsWindow.cs:432-433 | |
| Settings window: "needs a number" list | ReTweak.App/SettingsWindow.cs:589 | |
| Settings window: save | ReTweak.App/SettingsWindow.cs:604-606 | the int rounding of SmartCurveTopPercent |
| --set | ReTweak.Core/AppSettings.cs:296-337 (reflection) | nothing per setting |
| --settings / Describe / Merge / Import / Export | reflection / JSON | nothing per setting |
| Docs | README.md:176-179 (72 °C, 60-90 °C, 100 %), README.md:251 (5 °C) | default and range again |
| Regression check | ReTweak.Cli/Simulate.cs:746-749, :811-814 | range bounds again (1, 90, 100) |
| Consumers | FanController.Smart.cs:181,188,200,237; FanController.cs:112,144,305-307; LearnedCurve.cs:11 (`Spread(72)`), :13 (45 °C bottom); MainWindow.axaml.cs:487,575; GpuControl.cs:222 | LearnedCurve.cs:11 repeats the 72 default; :13 hard-codes the 45 °C bottom that the 60 °C minimum must stay above |

**Count:** a new numeric Fans setting shown in the Settings window takes **10 edits today in 5 files**, before any consumer: FanOptions (2: declaration, Validate), AppSettings.Checked (1), SettingsWindow (5: create, place, reset, NaN list, save), README (1), Simulate (1, under the regression-check rule). The range ends up written 4-5 times and the default 2-4 times. --set, --settings, Merge, Import and Export need no edit, because they are reflection- or JSON-driven. That is the one part of the design that already works.

---

## Findings

- Fix idea: **one table of setting metadata (path, default, min, max, unit, label, repair-or-reset) in Core, read by Validate, Checked, the Settings window and the docs/tests.** A plain `static readonly` array of records keyed by property name is enough, with no attribute framework.
  - ReTweak.Core/FanOptions.cs:227 and ReTweak.Core/AppSettings.cs:229-232: the 1-15 gap range is written twice, plus a third time in the problem text at :231. Nothing ties them together (hidden link).
  - ReTweak.Core/FanOptions.cs:229-230 and ReTweak.Core/AppSettings.cs:235-241: the 60-90 / 20-100 curve-top ranges are copied, and copied again in the message at :237 (hidden link).
  - ReTweak.Core/FanOptions.cs:226 and ReTweak.Core/AppSettings.cs:245-248: the 25-70 stop-temperature range is copied (hidden link).
  - ReTweak.Core/AppSettings.cs:232: the NaN fallback is the literal `5`, but :240 and :248 use `new FanOptions().X`. A changed default at FanOptions.cs:146 would not reach :232 (hidden link).
  - ReTweak.Core/AppSettings.cs:227-249: one hand-written repair block per field. The fields that "clamp instead of resetting the whole Fans section" are an ad hoc list, so every other Fans field still resets the curve, failsafes and targets over one bad value (special case: the design had no per-field repair policy).
  - ReTweak.Core/AppSettings.cs:229, :235, :245: the `double.NaN` branches cannot be reached from a file. The `Json` options at :16 keep the default strict number handling, so NaN does not deserialize, and --set's `JsonNode.Parse("NaN")` throws. No `NumberHandling` appears anywhere in src (surplus).
  - ReTweak.App/SettingsWindow.cs:139-140: `Num` sets no Minimum/Maximum, so the window cannot show or enforce a range. Some labels embed ranges from constants (power :246, offsets :255-256, cap :265) and the Fans labels embed none. The range is learned only from the error on Save (hidden link, inconsistent convention).
  - README.md:176-179, :251: the defaults (72 °C, 100 %, 5 °C) and the range (60-90 °C) are copied by hand (hidden link).
  - ReTweak.Cli/Simulate.cs:749, :814: the expected clamp results (1, 90, 100) are copied from the ranges (hidden link; could read the table instead).
  - ReTweak.Core/LearnedCurve.cs:11: `Spread(72)` repeats the FanOptions.cs:149 default. LearnedCurve.cs:13 hard-codes the 45 °C bottom, which the 60 °C minimum at FanOptions.cs:229 must stay above. No check ties the two (hidden link).
  - ReTweak.App/SettingsWindow.cs:272 and FanOptions.cs:147-148 and README.md:176: "spread evenly from 45 °C" is restated in three comments (hidden link to LearnedCurve.cs:13).
  - ReTweak.Core/GpuTweakProfile.cs:102: the 20-110 °C curve-point range copies FanOptions.cs:206. It is pre-checked so the message can name GT III's numbering, then rechecked at :84 (hidden link).
  - ReTweak.Core/AppSettings.cs:42, :70, :89: the power, cap and offset ranges are constants, but the Fans ranges are literals in Validate. There are two conventions for the same job (hidden link).

- Fix idea: **bind the Settings window's Fans controls from one list (control, getter, setter) instead of 5 hand-kept lists.**
  - ReTweak.App/SettingsWindow.cs:203-354 (create), :501-545 (place), :426-445 (reset), :587-591 (NaN list), :593-638 (save): every Fans field is listed five times. Missing one from the reset or NaN list is silent (hidden link).
  - ReTweak.App/SettingsWindow.cs:188-200 and :560-582: the Alerts section has the same create/reset/save/NaN-list repetition (`boxes` at :560) (hidden link).
  - ReTweak.App/SettingsWindow.cs:426-445: fanReset does not reset `fanMode`, and it leaves fields not shown in the window (MemoryTargetC, VrmTargetC, the limits) as they were. Whether that is intended is not stated anywhere, and reading the code cannot settle it (special case, unverified intent).
  - ReTweak.App/SettingsWindow.cs:649, :651-652, :655: the NaN fallbacks (100, 0, current cap) for power, offsets and cap repeat the defaults in AppSettings.cs:32, :52-53 and :69 (hidden link).
  - ReTweak.App/SettingsWindow.cs:207 and ViewModels.cs:176: the mode combo's item order must match `MainViewModel.FanModeOrder`. The combo text is a separate literal array (hidden link).
  - ReTweak.App/SettingsWindow.cs:213-229, :335: `SelectedIndex = (int)f.SmartStyle / SmartInput / SmartPriority / Source`, read back with `(Enum)SelectedIndex`. Item order must equal enum order; nothing checks it (hidden link).
  - ReTweak.App/SettingsWindow.cs:356 and GpuTweakProfile.cs:16: the 5-point editor and the 5-point import are two separate constants (`CurvePoints`, `Points`) that must agree (hidden link).
  - ReTweak.App/SettingsWindow.cs:717-724 (`DiagIndex`) and :656-658: Warn and Error have no list entry, so there is a special mapping plus a "keep unless changed" rule (special case: the list does not cover the enum).

- Fix idea: **make the load result a value, `LoadResult(AppSettings Settings, IReadOnlyList<string> Problems, bool Unreadable)`, instead of the `[ThreadStatic] LoadProblems` global plus a magic string prefix.**
  - ReTweak.Core/AppSettings.cs:120-121: `LoadProblems` is thread-static global state. Every caller must call Load (or Checked) and then read LoadProblems on the same thread, before any other Load. That is a call order callers must just know (hidden link).
  - ReTweak.Core/AppSettings.cs:285: `Checked` writes the global as a side effect. `With` (:334-335) and `Import` (:450-454) rely on that side effect to detect repairs (hidden link).
  - ReTweak.Core/AppSettings.cs:393: `Update` calls `Load`, which overwrites the caller's LoadProblems from an earlier Load (hidden link).
  - ReTweak.Core/ServiceLink.cs:117, :162: SettingsFollower must capture LoadProblems inside the worker thread because the value is thread-static. The comment at :117 documents the workaround (hidden link).
  - "settings.json unreadable" string prefix used as a typed flag: AppSettings.cs:171, :187 (producers); AppSettings.cs:394, :431, ServiceLink.cs:177, App.axaml.cs:59 (consumers). Rewording the message breaks four callers silently (hidden link).
  - ReTweak.App/App.axaml.cs:62: `!unreadable.Contains("junction")` parses the message text to decide whether a .bad copy exists (hidden link; special case).
  - ReTweak.Core/AppSettings.cs:384-385, :412: three `Update` overloads that only drop out-parameters (surplus pass-through).

- Fix idea: **one `AppSettings.Problem()` that covers every top-level field through the metadata table, with AlertOptions validation moved beside AlertOptions.**
  - ReTweak.Core/AppSettings.cs:99-101: Problem() chains power, then ClockOffsetProblem, then Fans, then Alerts by hand. A new top-level numeric field is not checked unless someone remembers to add it here, and again in Checked :269-287 (hidden link).
  - ReTweak.Core/AppSettings.cs:103, :251-252: Validate exceptions are caught and turned into a message ("a section in a shape Validate didn't expect"). The swallow covers null collections that the model allows (special case: null-safety was not designed in).
  - ReTweak.Core/AppSettings.cs:490-510: `Validate(AlertOptions)` and `MaxFrames` (:123) live in AppSettings, while the record is in AlertEngine.cs:11 and FanOptions validates itself. Rules are split from their type (needless link).
  - ReTweak.Core/FanOptions.cs:251-254: FanOptions.Validate reads `AppSettings.PowerLimitMinPercent` and the related constants, so FanOptions and AppSettings depend on each other (needless link).
  - ReTweak.Core/AppSettings.cs:214-226: the activity power and cap ranges are checked again in Checked with the same constants, as two near-identical blocks (hidden link; could be one loop over the rule).
  - ReTweak.Core/AppSettings.cs:258-259: to keep Games and GameFolders through a reset, Checked revalidates the whole FanOptions twice (needless link: whole-section validation reused as a field check).
  - ReTweak.Core/AppSettings.cs:279, :284: `ClockOffsetProblem()` is evaluated twice (surplus).
  - ReTweak.App/ViewModels.cs:214-215: SetFanCurve validates a stale in-memory copy before `Update`, which validates the fresh one again through Problem() at AppSettings.cs:398 (surplus; the stale check can refuse what the fresh one accepts).
  - ReTweak.App/ViewModels.cs:219-220: `if (error is not null) return error; return null;` is `return error;` (surplus).

- Fix idea: **mark per-field policy in one place: "answered, not --set" (DisclaimerVersion, ServicePromptShown) and "this PC's own, kept on import" (DisclaimerVersion, ServicePromptShown, LogFolder, DiagnosticsLevel, Fans.GameFolders).**
  - ReTweak.Core/AppSettings.cs:299-301: `With` refuses two names by string compare (special case for two fields).
  - ReTweak.Core/AppSettings.cs:455-459: Import keeps a hand list of PC-local fields (hidden link).
  - ReTweak.App/SettingsWindow.cs:507: the caption restates that list in prose and omits ServicePromptShown (hidden link, already drifted).
  - ReTweak.Core/AppSettings.cs:436-438: the doc comment restates the list a third time (hidden link).

- Fix idea: **one "which settings file is in use" function in Core (`ServiceLink.SettingsFileInUse()`) instead of the CLI recomputing it per command.**
  - ReTweak.Cli/Program.cs:167, :185, :206: the expression `(OperatingSystem.IsLinux() ? ServiceLink.FollowedSettings(out _) : null) ?? AppSettings.FilePath` is copied three times (hidden link).
  - ReTweak.Cli/Program.cs:224-231: --set alone writes `AppSettings.FilePath`, then prints a note when the service follows another file. It is the one command that does not use the expression above (special case).
  - ReTweak.Core/DiagnosticsBundle.cs:104: `Path.Combine(AppSettings.Folder, "settings.json")` rebuilds `AppSettings.FilePath` (AppSettings.cs:15). It also bundles root's file, not the followed one, on a Linux service (hidden link).
  - ReTweak.Cli/Program.cs:371-373: `AppSettings.Load()` runs up to twice per branch only to copy CapAtRatedBoost and SmartInput into test defaults (surplus; special case per field).
  - ReTweak.Core/ServiceLink.cs:28: the non-Linux branch (`AppSettings.Folder/service-owner`) has no caller. FollowedSettings and SettingsFollower are reached only under `IsLinux()` (Program.cs:33, :167, :185, :206, :230, :352) (surplus).

- Fix idea: **one "read a user-controlled file safely when elevated" helper in TrustedPaths (size cap, opened-as-named check, Linux shortcut) used by every reader.**
  - ReTweak.Core/AppSettings.cs:152-161 (`ReadChecked`): the only reader with a size cap and handle check (hidden link: the others should match).
  - ReTweak.Core/AppSettings.cs:450: Import uses `File.ReadAllText` with only the path check at :442. There is no size cap, although Load caps at 1 MB (hidden link).
  - ReTweak.Core/DisclaimerTerms.cs:54-55: IsPlainPath followed by ReadAllText, a check-then-use race that ReadChecked avoids (hidden link).
  - ReTweak.Core/GpuTweakProfile.cs:33-39: its own capped reader (MaxChars) with no elevated check (hidden link).
  - ReTweak.Core/ServiceLink.cs:51: ReadStatus does a plain ReadAllText (hidden link, acceptable as root-written).
  - ReTweak.Core/AppSettings.cs:150 (`KeepsBadCopy`) and TrustedPaths.cs:154-156: the Linux-elevated gap ("shortcut") is handled in two places that must agree (hidden link).
  - ReTweak.Core/DiagnosticsBundle.cs:119 and Diag.cs:245: each checks for a reparse point by attributes before opening, a pattern repeated per file (hidden link).

- Fix idea: **one elevation flag (`TrustedPaths.IsElevated`) used everywhere.**
  - ReTweak.Core/LogonTask.cs:22: a second elevation test (WindowsPrincipal.IsInRole) that can disagree with `Environment.IsPrivilegedProcess` (TrustedPaths.cs:23) (hidden link).
  - ReTweak.App/Elevation.cs:13: a third copy, `Elevation.IsAdmin`; ReTweak.Cli/Program.cs:46, :326 call `Environment.IsPrivilegedProcess` directly (surplus).

- Fix idea: **diagnostics folder rule in one place; Diag should not import AppSettings.**
  - ReTweak.Core/Diag.cs:50-53: the low-level logger reads `AppSettings.Folder`, so stable code imports the volatile settings type (needless link). Move the folder rule to a small paths type.
  - ReTweak.Cli/Program.cs:88-89: rebuilds `%ProgramData%\ReTweak\diagnostics` and `/var/log/retweak` by hand next to `Diag.DefaultFolder` (hidden link).
  - ReTweak.Core/Diag.cs:65: the folder compare is OrdinalIgnoreCase on Linux too, where paths are case-sensitive (special case).
  - ReTweak.Core/Diag.cs:66, :69: `_level = level` is set twice (surplus).
  - ReTweak.Core/Diag.cs:100: `Wait(2s)` then swallows the AggregateException (retry/timeout special case).
  - ReTweak.Core/Diag.cs:227, :247: exceptions are swallowed in the writer loop and in deletion (documented; best effort).
  - ReTweak.Core/DiagnosticsBundle.cs:77: `Thread.Sleep(300)` to "let the writer catch up". Diag has no flush-and-wait API, so a sleep stands in for one (special case).

- Fix idea: **one list of other fan tools, one task name.**
  - ReTweak.Core/SecurityCheck.cs:43 `FanTools` and ReTweak.Core/DiagnosticsBundle.cs:41-45 `otherFanTools`: two different lists of the same thing (hidden link, already drifted: HWiNFO, HWMonitor and lact are in one list only).
  - ReTweak.Core/SecurityCheck.cs:88, :239 and ReTweak.App/Autostart.cs:24: the task name "ReTweak" is a literal in three places (hidden link).
  - ReTweak.Core/SecurityCheck.cs:65, :67, :88: AutostartElevated runs schtasks twice in one check, and the autostart check runs it a third time (surplus).
  - ReTweak.Core/LogonTask.cs:144: a general `LogonTask(name)` class with a ReTweak-specific Description string (needless link: a parameter-free product detail inside a general type).

- Other special cases and surplus (no shared fix)
  - ReTweak.Core/BuildInfo.cs:4-7: assembly-wide `[SupportedOSPlatform("windows")]` and the DLL search-path attribute sit in BuildInfo.cs. They have nothing to do with build info (needless link). The Windows-only claim is wrong for a Core that runs on Linux first: it hides every platform-analyzer warning on Linux paths (requirement not accounted for: Linux first).
  - ReTweak.Core/LogonTask.cs:17: `[SupportedOSPlatform("windows")]` repeats the assembly-wide attribute (surplus).
  - ReTweak.Core/BuildInfo.cs:21-22: parses the legacy "<version>+" prefix that "never" occurs (surplus).
  - ReTweak.Core/FanOptions.cs:12-13: two `<summary>` tags on SmartStyle; the first is orphaned from a deleted type (dead doc).
  - ReTweak.Core/SecurityCheck.cs:243-244, :272-273: duplicated or misplaced `<summary>` tags; the DriverPath summary sits on DriverRunning (dead doc).
  - ReTweak.Core/SecurityCheck.cs:24, :80: the module hash and "0.2.11" are restated in the message text (hidden link to the bundled Nvidia.bin).
  - ReTweak.Core/SecurityCheck.cs:248: the write-rights set must match tools\install.ps1, as the comment says, and nothing checks it (hidden link).
  - ReTweak.Core/SecurityCheck.cs:45-46: `Run(exePath, dataFolder, diagnosticsFolder, logFolder)` has one production caller (DiagnosticsBundle.cs:65), which always passes the same globals (needless parameterisation).
  - ReTweak.Core/TrustedPaths.cs:29-31: `SystemExe` special-cases explorer.exe (an `if` for one value).
  - ReTweak.Core/TrustedPaths.cs:52, :113: exceptions are swallowed into `false`, which is safe-by-default but loses the reason (swallowed exception).
  - ReTweak.Core/TrustedPaths.cs:225-226, :235, :255-257: P/Invoke constants are split across three places in the file, with three EntryPoint aliases of GetFileInformationByHandleEx (surplus spread; one generic declaration would do).
  - ReTweak.Core/LogonTask.cs:68: `catch (IOException) { }` when deleting the temp XML (swallowed exception).
  - ReTweak.Core/LogonTask.cs:76-77: Remove always tries unelevated first and ignores `elevate` on the first try (special case).
  - ReTweak.Core/ServiceLink.cs:54: every exception becomes null ("next second") (swallowed exception, deliberate).
  - ReTweak.Core/ServiceLink.cs:142, :151, :159: the timeout, MaxBlocked=3 and re-read-on-timeout are retry logic for a FIFO case (special case; documented).
  - ReTweak.Core/Interop/WindowsEventLog.cs:62-63: an unparsable event time becomes `DateTime.UtcNow`, so a bad record looks new (special case).
  - ReTweak.Core/Interop/WindowsEventLog.cs:38: XmlException is swallowed per event (deliberate).
  - ReTweak.Core/GpuTweakProfile.cs:110-120: `At` copies FanOptions.CurvePercent (FanOptions.cs:269-279) without the rounding (hidden link).
  - ReTweak.Core/DisclaimerTerms.cs:49-60: the whole log is rewritten on every answer, and a failure is swallowed into Diag.Warn (special case for the elevated append).
  - ReTweak.App/ViewModels.cs:346: an exception filter with a side effect (`when (Diag.IsOn(...) && LogRefused(ex))`) and an empty body. It works, but the logging hides in the filter (special case).
