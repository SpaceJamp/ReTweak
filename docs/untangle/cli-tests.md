# ReTweak CLI + test suite: structural review (read-only)

Scope: src/ReTweak.Cli/Program.cs, CurveReport.cs, Bench.cs, HoldTest.cs, Simulate.cs (3106 lines, 250 `Check(` calls).
Core/App read only to see what the CLI calls. Nothing was run; every line below was read against the code.
Paths are relative to `C:\Users\Yeti\Documents\Gpu tweak 3\ReTweak\`.

## Part 1: structure

### Hidden links (copied logic between CLI and app/Core)

- Fix idea: one Core "poll tick" (Sample -> connector.BoardWatts -> alerts.ProcessGpu -> control.Tick) used by the app's timer and both CLI loops.
  - src/ReTweak.Cli/Program.cs:453-456 — the --run loop copies the app's PollGpu order (src/ReTweak.App/ViewModels.cs:366-368: Sample, BoardWatts, ProcessGpu) by hand (copied logic)
  - src/ReTweak.Cli/Program.cs:533-535 — RunAlerts has a third copy of Sample -> BoardWatts -> ProcessGpu (copied logic)
  - src/ReTweak.Cli/Program.cs:402-416 vs src/ReTweak.App/ViewModels.cs:269-280 — AlertEngine + ConnectorSampler + `control.Connector = alerts` wiring is built twice, each with the "only when there is a sampler" rule (copied logic)
  - src/ReTweak.Cli/Program.cs:417-418, 526-527, 467, 531 — the same Ctrl+C/ManualResetEventSlim/Stopwatch/--duration loop skeleton appears twice in Program.cs (copied logic)
  - src/ReTweak.Cli/Program.cs:403-413 vs src/ReTweak.App/ViewModels.cs:587,621 — alert diag lines differ: CLI writes "alert raised" at Error/Warn, the app writes "alert" at Warn/Info. The same event has two log schemas, and a log reader must know both (divergent copy)
  - src/ReTweak.Cli/Program.cs:420 vs src/ReTweak.App/ViewModels.cs:285-286 — the app also disposes the control on UnhandledException. --run only has ProcessExit, so a throw in the loop can leave manual fans and a power cut behind on Windows. Linux has ExecStopPost `--fan auto` as a backstop (divergent copy, not run-tested)

- Fix idea: one `SettingsSource` in Core that resolves "the settings file in use" (followed file on Linux, else AppSettings.FilePath) and loads it once; every command takes it.
  - src/ReTweak.Cli/Program.cs:167, 185, 206 — `(OperatingSystem.IsLinux() ? ServiceLink.FollowedSettings(out _) : null) ?? AppSettings.FilePath` is pasted 3 times (copied logic)
  - src/ReTweak.Cli/Program.cs:230 — --set resolves it a 4th way, to warn and not to write (copied logic)
  - src/ReTweak.Cli/Program.cs:33-34 vs 352-360 — at --run start, RunDiagLevel builds a SettingsFollower and calls Initial(). RunFan then builds a second one and reads the followed file again: two timed reads (copied logic)
  - src/ReTweak.Cli/Program.cs:34 vs 359 — they also disagree when the followed file won't read. RunDiagLevel gives DiagLevel.Off, but RunFan runs on root's own AppSettings.Load(), so the log level and the settings in force come from different files (divergent copy)
  - src/ReTweak.Cli/Program.cs:443-451 — a followed change is applied to control and alerts but not to Diag. The app re-applies DiagnosticsLevel live (src/ReTweak.App/ViewModels.cs:313), so --run ignores a log-level change until restart (divergent copy)
  - src/ReTweak.Cli/Program.cs:115, 131 — --security-check and --diagnostics-bundle use AppSettings.Load() (root's own under sudo), not the followed file that --settings shows as "the one the service uses" (inconsistent resolution)
  - src/ReTweak.Cli/Program.cs:371-373, 381 — --fan calls AppSettings.Load() up to 4 times for one run (CapAtRatedBoost twice on "smart", then the disclaimer) (surplus re-reads)

- Fix idea: export the elevated log folder from Diag (for example `Diag.ElevatedFolder`) and use `Diag.LogFiles`.
  - src/ReTweak.Cli/Program.cs:88-89 — re-derives %ProgramData%\ReTweak\diagnostics and /var/log/retweak, copied from src/ReTweak.Core/Diag.cs:52-53 (copied logic)
  - src/ReTweak.Cli/Program.cs:93 — `Directory.GetFiles(f, "diag-*.jsonl")` repeats the file pattern from src/ReTweak.Core/Diag.cs:241, 265 (copied logic)
  - src/ReTweak.Cli/Program.cs:126-128 vs src/ReTweak.App/Diagnostics.cs:57-58 — the bundle folder rule differs: the CLI uses `Directory.Exists(desktop)` and the app uses `TrustedPaths.IsAllowedUserFolder(desktop)` (divergent copy)
  - src/ReTweak.Cli/Program.cs:35-48 vs src/ReTweak.App/Diagnostics.cs:27-38 — the "elevated: EnsureAdminOnlyFolder, then Configure" rule is copied. The app catches a Configure throw; the CLI doesn't (divergent copy)

- Fix idea: typed records for the "curve learned"/"curve kept" log payloads (like CurveMinuteSummary), shared by the writer and CurveReport.
  - src/ReTweak.Cli/CurveReport.cs:39, 55-61 vs src/ReTweak.Core/GpuControl.cs:90-95, 223 — the message strings and the anonymous-object field names ("activity", "step", "after") are a stringly contract between two files (hidden link)
  - src/ReTweak.Cli/CurveReport.cs:12, 20 vs src/ReTweak.Core/CurveMinute.cs:10, 22 — the old-log default `TopC = 72` is written in 4 places (copied constant)
  - src/ReTweak.Cli/Simulate.cs:1082-1088 — the test builds these lines by hand, so a field rename in GpuControl still passes (fixture duplicates producer)
  - src/ReTweak.Cli/CurveReport.cs:24 vs src/ReTweak.Cli/Program.cs:105 — the 1 MB cap is written twice: once as MaxLineChars, once as a literal passed into ReadLines (copied constant)

### Conventions callers must know

- Fix idea: one `ArgValue(args, "--flag")` helper (present, has a value, value not `--x`), and reject unknown flags.
  - src/ReTweak.Cli/Program.cs:87, 127, 161, 198, 480, 550 — the `idx + 1 < args.Length && !StartsWith("--")` check is hand-rolled 6 times (copied logic)
  - src/ReTweak.Cli/Program.cs:138, 220 — --replay and --set skip the `--` check, so `--replay --debug` tries to open a file called "--debug" (inconsistent)
  - src/ReTweak.Cli/Program.cs:52-276 — dispatch goes by `args.Contains` order, so `--simulate --fan 50` silently runs simulate. Only --import-gputweak (161) and export/import (198) refuse extra flags (special case)
  - src/ReTweak.Cli/Program.cs:278 — an unknown or misspelt flag (`--fna 50`) falls through to the snapshot with no error (special case)
  - src/ReTweak.Cli/Program.cs:27 — `--debug` is matched case-sensitively; the app matches it OrdinalIgnoreCase (src/ReTweak.App/Diagnostics.cs:24) (divergent)
  - src/ReTweak.Cli/Program.cs:3-23 — the header list leaves out --disclaimer, --curve-report, --import-gputweak, --export-settings and --import-settings (doc drift)

- Fix idea: every command returns an exit code. Only the top level sets Environment.ExitCode.
  - src/ReTweak.Cli/Bench.cs:10 and src/ReTweak.Cli/Program.cs:477, 480-481 — Bench and RunAlerts set Environment.ExitCode inside; HoldTest, RunFan and Simulate return it (two conventions)
  - src/ReTweak.Cli/Bench.cs:25 — "Only N valid reads" returns with exit code 0 (swallowed failure)
  - src/ReTweak.Cli/Program.cs:152 — `ExitCode = Simulate.Run()` is the failure count. On Linux only the low 8 bits survive, so exactly 256 failures exit 0 (special case). `> 0 ? 1 : 0` as at line 141 avoids it

- Exit-handler ordering:
  - src/ReTweak.Cli/Program.cs:30-32, 419-421 — ProcessExit handlers must run in order (dispose the control, then close the log). --run does this by `-=` and re-`+=` of ShutdownLog, and a later handler added anywhere breaks it (convention). It also adds ShutdownLog when diagnostics were off (harmless, but still surplus)
  - src/ReTweak.Cli/Program.cs:420, 469 — control.Dispose runs twice (explicitly, then at ProcessExit). This depends on GpuControl.Dispose being idempotent and thread-safe (src/ReTweak.Core/GpuControl.cs:645 catches ApplicationException for it) (convention)
  - src/ReTweak.Cli/Program.cs:367 — reads the static AppSettings.LoadProblems right after Load. It works only on the same thread with no Load in between (src/ReTweak.Core/ServiceLink.cs:117 says so) (global side channel)

- Six-pin assumption:
  - src/ReTweak.Cli/Bench.cs:39, src/ReTweak.Cli/Simulate.cs:158 (Replay), src/ReTweak.Cli/Simulate.cs:3105 (Pins) — `pin < 6`/`Range(0, 6)` is hard-coded. Bench and Replay index `Pins[pin]` and `c[1 + 2*i]` without checking the count. Program.cs:142 catches IndexOutOfRangeException to cover it (convention + swallowed programming error)

### Needless links

- Fix idea: move `Replay` out of the test harness, into its own CLI file or into Core next to AlertEngine.
  - src/ReTweak.Cli/Simulate.cs:140-166 — --replay is a user command, yet it lives in the test-suite class and shares nothing with it (needless link)
  - src/ReTweak.Cli/Program.cs:142-143 — its catch list (IndexOutOfRange, Format, Argument, NotSupported) stands in for missing CSV validation in Replay (swallowed exceptions)

- Fix idea: one test harness. HoldTest's checks become Simulate checks gated on elevation, or both share one Check/MakeJunction helper.
  - src/ReTweak.Cli/HoldTest.cs:16, src/ReTweak.Cli/Simulate.cs:282-286, 1132-1136 — there are three `Check` helpers. DieSpreadCheck's local one prints a different format from Simulate.Check (copied helper)
  - src/ReTweak.Cli/HoldTest.cs:39-40, src/ReTweak.Cli/Simulate.cs:1673-1674, 3070-3071 — the `cmd /c mklink` process boilerplate is pasted 3 times. HoldTest uses `Environment.SystemDirectory`, Simulate uses `TrustedPaths.SystemExe` (copied logic)
  - src/ReTweak.Cli/HoldTest.cs:44-46 vs src/ReTweak.Cli/Simulate.cs:3081-3088 — both check "WriteFileSafely refuses through a junction" (duplicate test in two harnesses; HoldTest only runs by hand)

### Surplus

- src/ReTweak.Cli/Bench.cs:7 — the `samples = 300` parameter is never passed (surplus option)
- src/ReTweak.Cli/Simulate.cs:1410, 1420 — RunPlant's `ThermalModelState? model` is never passed by any caller, so `fc.Thermal.Load(model)` always loads null (dead parameter)
- src/ReTweak.Cli/Simulate.cs:1405-1411 — RunPlant has 17 parameters. `refuse`, `mode`, `reportStopped`, `residual` and `style` are each used by one test only. A plant-options record would keep call sites readable (surplus surface)
- src/ReTweak.Cli/Simulate.cs:1125-1129 — FakeFans.Tick takes only core/hotspot/memory, so 52 call sites write `x.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(...))` by hand. Add a `Tick(fc, FanTemps)` overload (missing helper causes duplication)
- src/ReTweak.Cli/Simulate.cs:351 — FakeFans' `<summary>` is orphaned above BugScan2Check (two summaries stacked), and FakeFans at 1111 has none. The thermal-model summary at 1393-1397 sits on the PlantRun record, not on RunPlant (misplaced docs)
- src/ReTweak.Cli/Simulate.cs (27 `Guid.NewGuid` temp paths, 23 `finally`) — the temp-file/temp-dir plus `.bad` cleanup pattern is repeated. Some copies have no finally: 1462-1471, 2190-2195, 2448-2467. A `TempDir : IDisposable` helper covers all (copied boilerplate)
- src/ReTweak.Cli/Program.cs:508 — `logIdx + 1 < args.Length` is already guaranteed by line 480 (dead condition)
- src/ReTweak.Cli/Program.cs:459-460 — `control.EmergencyActive || control.ConnectorCutActive` is computed twice in one call (surplus)
- src/ReTweak.Cli/Program.cs:470 — "Fans handed back" prints whenever InControl, also in Driver mode where nothing was held (misleading text)

### Special cases

- src/ReTweak.Cli/Program.cs:380-381 — the disclaimer gate is skipped when a followed path exists, even if that file won't read and root's own is in force (special case, per its comment)
- src/ReTweak.Cli/Program.cs:385-387 — exit code 3 exists only for one systemd rule (RestartPreventExitStatus=3). This is a hidden link to linux/retweak.service (special value)
- src/ReTweak.Cli/Program.cs:338-339 — `GpuControl.CanWrite ? TryClaim : null` then `CanWrite && claim is null`: --fan auto takes a claim only when it can write (special case)
- src/ReTweak.Cli/Program.cs:457 — the status file is written only if `saved && IsLinux && CanWrite && InControl` (OS-only branch inside the shared loop)
- src/ReTweak.Cli/Program.cs:281 — `Thread.Sleep(GpuMonitor.HotspotWindow)` before the first snapshot (sleep). This is fine, but it is the only sleep outside the loops
- src/ReTweak.Cli/Program.cs:491 — the beep runs as `Task.Run` and is Windows-only (fine). Fire-and-forget, so exceptions there are unobserved (swallowed)
- src/ReTweak.Cli/CurveReport.cs:64 — JsonException, InvalidOperationException and KeyNotFoundException are swallowed per line. That is right for damaged lines, but it also hides a renamed field (see the typed-records fix above)
- src/ReTweak.Cli/HoldTest.cs:12-13 — returns 9 for "not applicable", a third exit-code meaning (special value)

### HoldTest checks that pass when their setup failed

- src/ReTweak.Cli/HoldTest.cs:39-43 — mklink's exit code is never checked. If no junction was made, HoldPlainFolder(j) on a missing folder throws IOException (src/ReTweak.Core/TrustedPaths.cs:190), so "a junction can't be held" PASSes without a junction (can't fail). Rewrite: assert `Directory.Exists(j)` and that it is a reparse point first
- src/ReTweak.Cli/HoldTest.cs:44-46 — same for "WriteFileSafely refuses to write through a junction": a missing `j` also throws IOException (can't fail without setup)

## Part 2: tests (Simulate.cs)

Kinds: (a) repeats implementation, (b) tied to internals, (c) can't fail / constant, (d) duplicate.

### Can't fail or self-comparison (c): remove

- src/ReTweak.Cli/Simulate.cs:432-434 "Linux: the service-owner file is root's, whatever HOME says" — on Linux `ServiceLink.OwnerFile` is defined as `RootOwnerFile` (src/ReTweak.Core/ServiceLink.cs:28), and elsewhere `!IsLinux() ||` makes it true. It always passes (c). Remove
- src/ReTweak.Cli/Simulate.cs:953-954 "Curve: the chart's lookup on a curve's points gives the controller's fan %" — the instance `PercentAt` is the static one (src/ReTweak.Core/LearnedCurve.cs:49), so the function is compared with itself (c). Remove, or rewrite to check that the dashboard actually calls `LearnedCurve.PercentAt`
- src/ReTweak.Cli/Simulate.cs:1460-1473 "Logs: a log deleted mid-rotation doesn't break the size check" — it never calls Diag. It tests .NET's FileInfo caching, which no ReTweak change can break (c). Remove (the pure FilesToDelete check at 1455 stays), or rewrite against Diag's rotation with a file deleted after the listing
- src/ReTweak.Cli/Simulate.cs:1631-1640 (inside "Linux service link", 1645) — `catch (Exception) { linked = true; }`: where a symlink can't be made (Windows without dev mode or admin), the symlink sub-check passes (c). Rewrite: count it as skipped, not passed
- src/ReTweak.Cli/Simulate.cs:1688-1692 (inside "Log file link check", 1693) — `shortOk = true` when 8.3 names aren't available: passes untested (c). Rewrite as an explicit skip
- src/ReTweak.Cli/Simulate.cs:3081-3088 "Trusted paths: safe write ... through a junction refused when elevated" — elevated, with no junction made, the write to a missing folder throws IOException and `refused` is true, so it passes (c). Rewrite: require `haveLink` as 3075 does
- src/ReTweak.Cli/Simulate.cs:2988-2992, 3061 — LinuxHotspotCheck and TrustedPathsCheck print "SKIP" with no Check. Skips are neither counted nor reported in the total (c, harness). Rewrite: a `Skip(name)` that is counted and printed in the summary

### Constant/default checks (c): remove or keep one as an explicit "defaults" test

- src/ReTweak.Cli/Simulate.cs:486-488 "Curve: --set Fans.SmartStyle target round-trips, and Curve is the default" — half of it is `new FanOptions().SmartStyle == SmartStyle.Curve` (c). The round trip duplicates 1557-1560 (d). Remove
- src/ReTweak.Cli/Simulate.cs:788 (inside "Curve top", 793) — `Spread(72)` equal to the literal 45..72 restates the formula at src/ReTweak.Core/LearnedCurve.cs:13 (a). Rewrite to behaviour: evenly spaced, first 45, last = top
- src/ReTweak.Cli/Simulate.cs:2336-2339 "New installs default to Auto (smart) under an 80 °C ceiling" — checks the default Mode and CeilingC constants (c). Keep only if defaults are a spec; otherwise remove
- src/ReTweak.Cli/Simulate.cs:1898 (inside "Never above the rated boost", 1897) — `stock.CapAtRatedBoost` is a default constant (c). Drop that clause

### Duplicates (d): merge

- src/ReTweak.Cli/Simulate.cs:1338 "Default fan settings are valid", 1572 "Settings: the default game folder passes the checks on this OS", 2337 (inside 2336) — the same expression `new FanOptions().Validate() is null` three times (d). Keep 1572, remove the others
- src/ReTweak.Cli/Simulate.cs:296-298 "Without #5 the hottest sensor stands in" and 1385-1388 "Hotspot is channel #5; hottest of #1-#4 if #5 is invalid" — the same NvidiaHotspot.Hotspot fallback (d). Merge into one
- src/ReTweak.Cli/Simulate.cs:1190 "Not running as administrator" (Curve), 2206 "A permission error isn't retried" (Fixed), 1037 "Curve: a permission error isn't retried" (Smart/Curve style) — the same `Writes == 1` on a refused write per mode (d). Make one check over the modes
- src/ReTweak.Cli/Simulate.cs:2100 "A failsafe right after a failed write still goes to full speed" (Fixed), 1048 (Curve style, hotspot), 1058 (Curve style, core) — the same retry-bypass path three times (d). Make one check over the modes
- src/ReTweak.Cli/Simulate.cs:671 "Curve: a hotspot failsafe still goes straight to 100 %", 2306 "Auto (smart): hotspot failsafe still goes straight to 100%", 805 (failsafe clause inside "Curve top") — the same failsafe for each style (d). Make one check over the styles
- src/ReTweak.Cli/Simulate.cs:1579-1583 "Power limit: never above 100 %" and 1586-1590 "Settings: one Problem() check" — both assert `Problem()?.StartsWith("Power limit must be 50-100 %")` (d, and (b) on message text). Merge
- src/ReTweak.Cli/Simulate.cs:1029-1031 "Curve: takes over from wherever the driver had the fans" and 2300-2302 "Auto (smart) takes over..." — the same bumpless start for two styles, and 2301's ±10 % tolerance is looser (d). Make one check over the styles with the tighter bound

### Repeats the implementation (a): rewrite to behaviour

- src/ReTweak.Cli/Simulate.cs:451-453 "Curve: under target the two points around it drop 2 %, each further one half as much" — pins every delta (-2, -1, -0.5, 0) of the tuning formula (a). Rewrite: points near the input move most, the effect falls off with distance, the top doesn't move, the curve stays monotonic
- src/ReTweak.Cli/Simulate.cs:458-460 "Curve: over target from 69 °C up, 69 rises 3 %, 66 half, 63 a quarter" — same: pins step constants (a). Rewrite as above
- src/ReTweak.Cli/Simulate.cs:843-846 "Power cut: written when it starts, and again every 5 s" — a truth table of `GpuControl.WriteCut(bool,bool,bool,bool)` that restates its boolean expression (a/b). Rewrite through GpuControl against a fake monitor, or drop it
- src/ReTweak.Cli/Simulate.cs:839-842 "Start: an offset left on the card counts as applied" — a truth table of the static helper `LeftOnCard` (a/b). Same treatment
- src/ReTweak.Cli/Simulate.cs:925-926, 929-930, 937-938 "Chart: ... (80 - 8)", "(Gaming 68 - 8)", "held at 88 - 3" — these restate the controller's offsets (8 °C core offset, 3 °C margin) as literals (a). Rewrite: the chart line equals the temperature where the controller actually starts acting (find it with RunPlant)
- src/ReTweak.Cli/Simulate.cs:2017-2018 (inside "Connector power cut", 2035) — `danger`/`harmless` key lists mirror IsConnectorDanger's list (a). The overload sub-check right after (2026) is the behaviour; keep that one

### Tied to internals (b): rewrite to structured status or observable output

- Fix idea: give FanStatus a structured reason (for example an enum Why {Curve, CurveCore, Ceiling, Failsafe(source), ZeroRpm, Driver, ForeignWriter, CoolerContact, RestoreRefused}) and assert on it, not on Text.
  - src/ReTweak.Cli/Simulate.cs:531, 537, 586, 1030 `Text.Contains("curve")`; 554 `"curve core"`; 545 `"ceiling over its target"`; 581, 2256 `"0 RPM"`; 671, 2305 `StartsWith("Full speed")`; 858, 1259, 2278 `"core"`; 868 `"VRM"`; 988 `!"ceiling"`; 995 `!"0.0 °C"`; 1314 `"cooler contact"`; 1349 `"106"`; 2187 `"hasn't taken"` and `== "Automatic (driver)"`; 2333 `"another program"`; 2500-2501 `"→ 40 °C"`/`"→ 57 °C"`; 2768 `"ceiling"` — 28 status-text substring asserts; rewording any message breaks them (b)
  - src/ReTweak.Cli/Simulate.cs:2721, 2783 `Steering == "hotspot ceiling"`/`"memory chips"` — Steering is a free string (b). Same fix
  - src/ReTweak.Cli/Simulate.cs:1895 "the dashboard names the cap" — asserts CapSource strings "rated boost"/"undervolt" (b). Use an enum
  - src/ReTweak.Cli/Simulate.cs:835-836 "Curve top: ... --curve-report labels the points on it" — `topText.Contains("80°")` on printed report text (b). Assert `topReport[0].TopC == 80` and drop the text half
  - src/ReTweak.Cli/Simulate.cs:1850 `coldWhy.Contains("fan 1: point 1")`, 1853 `Note.Contains("dropped")`, 1855 `Note.Contains("higher speed")`, 1944 `unknownActivity.Contains("Gaming")` — error/note message substrings (b). Keep only where the text is the user-facing contract

- Private-state proxies:
  - src/ReTweak.Cli/Simulate.cs:609-618 "Curve: leaving Auto clears the curve tick, so no stale curve minutes are logged" — asserts the internal `fc.CurveTick is null`, not "no minute is logged" (b). Rewrite: drive a CurveMinute from the ticks and assert no summary after the switch
  - src/ReTweak.Cli/Simulate.cs:897 (inside "a learning step reaches the fans at once", 896) — compares to `fc.CurveTick.DemandPercent`, an internal (b). Rewrite: the fans move within N s of CurveDecided
  - src/ReTweak.Cli/Simulate.cs:2886 (inside "Reset what Auto learned", 2901) — `Thermal.Parameters.SequenceEqual(newModel.Parameters)` and `RoomC ==` compare internal model state (b). `FanFor(...) is null` and `!Trusted` already cover the behaviour
  - src/ReTweak.Cli/Simulate.cs:375-377 "Auto: the output hold doesn't keep the fans off 100 %" — a truth table of the static `FanController.Holds` (b). Rewrite with RunPlant at a demand past 100 %: the fans reach 100
  - src/ReTweak.Cli/Simulate.cs:360-367 "Connector: a chip quiet at idle ... isn't 'frozen'" — tests the static `ConnectorSampler.StaleQuiet` instead of the stale alert (b). Acceptable as a unit, but an AlertEngine-level case like StaleCheck (127) would survive a refactor
  - src/ReTweak.Cli/Simulate.cs:425-426 "Settings: an activity set to null goes back to its defaults" — the detail reads the static `AppSettings.LoadProblems` side channel (b, detail only, so harmless)

### Harness notes (Simulate)

- src/ReTweak.Cli/Simulate.cs:11, 13-15 — the static `_failures` is reset in Run(). Calling a check method outside Run() would carry over counts (shared mutable state)
- src/ReTweak.Cli/Simulate.cs:52-66 — check groups are plain calls in a fixed list. A group added but not listed never runs, and nothing reports that
- src/ReTweak.Cli/Simulate.cs:1663, 2477, 1570, 1961 — Windows-only and Linux-only parts pass or skip silently on the other OS, so one CI OS leaves them untested (OS special cases)
