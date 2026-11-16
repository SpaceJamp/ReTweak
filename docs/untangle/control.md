# ReTweak structural review: control, monitor, sensors, alerts, interop

Scope: src/ReTweak.Core/GpuControl.cs, GpuMonitor.cs, Models.cs, NvidiaHotspot.cs, NvidiaThermal.cs, HotspotSampler.cs,
AsusPowerDetector.cs, ConnectorSampler.cs, ConnectorMinute.cs, AlertEngine.cs, CsvLogger.cs, Interop/*.
I read callers in App/ViewModels.cs, Cli/Program.cs, Cli/Simulate.cs, FanController.cs, ServiceLink.cs, PowerEmergency.cs and FanMinute.cs.
Read-only. I checked every line number against the current files. Kinds: (hidden), (needless), (surplus), (special).

## 1. GpuControl: four knobs written to the card, each run by hand-written state spread over six methods

- Fix idea: add one `HeldKnob` class for each value ReTweak writes to the card (power limit, clock cap, core offset, memory offset). It owns these together: what is wanted, what is applied, the "untouched since start" null, start-time adoption, the marker file, the retry timer and the sleep reset. Apply, Tick, ReapplyAfterSleep, PowerGuard and Dispose then only say "want X".
  - GpuControl.cs:28-31 — `_powerLimitApplied`, `_coreOffsetApplied`, `_memoryOffsetApplied`, `_capApplied`, `_capSet` each use null for "untouched since start", 0 for "removed" and >0 for "set". Every reader must know this convention (hidden)
  - GpuControl.cs:357 — `_powerLimitApplied ?? 100`: null stands for 100 %. The start-time rule hides in a default value (hidden)
  - GpuControl.cs:487 — `_powerLimitApplied == 0` is the marker for "a cut is on the card". The value 0 means both "0 %" and "cut" (hidden)
  - GpuControl.cs:115-123 — the start-time adoption rules come only from `!_appliedOnce`, so Apply must run before the first Tick. Nothing enforces this: `_settings` is `new AppSettings()` until then (line 35), and a Tick first would save and compare against defaults (hidden: call order callers must know)
  - GpuControl.cs:120, 123, 142 — `File.Exists(CapHeldFile)` is read three times in one Apply. Each read can give a different answer, and the marker's meaning ("our cap may be on the card") is open-coded three ways (hidden)
  - GpuControl.cs:134 vs 180 — "positive core offset only under the undervolt's cap" is copied. Apply checks `UndervoltEnabled && _capApplied > 0`, but Tick checks only `UndervoltEnabled`. The copies have already drifted (hidden: copied logic)
  - GpuControl.cs:175-196 — the cap/offset retry block in Tick repeats Apply's decisions (offsetHeldBack, offsetLeft, capLeft), then calls `Apply(_settings)` again from inside Tick (line 192). The two paths must agree (hidden)
  - GpuControl.cs:188, 194 — retry intervals of 10 s and then 300 s written as inline `10_000` and `300_000`. The comment at 193 says "now that it's on by default", a requirement (rated-boost cap on by default) that the retry design didn't account for (special)
  - GpuControl.cs:262-271 — ReapplyAfterSleep nulls three fields by hand and writes the cut straight through `_monitor.SetPowerLimitPercent` (269), not through ApplyPowerLimit. Any new knob must be added here too (hidden)
  - GpuControl.cs:491 — the power cut also calls `_monitor.SetPowerLimitPercent` directly and patches `_powerLimitApplied` and `RememberHeld` itself (497). That is a second write path for the same knob (hidden)
  - GpuControl.cs:581-583 — Dispose writes the power limit a fourth way: direct monitor call, then `RememberHeld(null)` (hidden)
  - GpuControl.cs:318, 320 — the marker files `power-held-{_gpu}.txt` and `clock-cap-held-{_gpu}.txt` are keyed by device-list position. GpuMonitor.cs:56-58 makes that position shift when an earlier NVML handle fails. Learned data (AirflowStore) is keyed by GPU name instead, so the two keying rules disagree (hidden)
  - GpuControl.cs:329 vs 341 — the same kind of marker-file write failure is logged at Debug for the cap and at Warn for the power limit. A failed cap marker means the start no longer removes a cap left on the card, so it is not harmless (special: swallowed exception)
  - GpuControl.cs:347 — `catch (Exception) { return null; }` in ReadHeld: an unreadable marker reads the same as "no marker" (special: swallowed exception)
  - GpuControl.cs:354 vs GpuMonitor.cs:310 — the "never above 100 %" clamp sits in both places, once as `AppSettings.PowerLimitMaxPercent` and once as the literal `100`. The comment at 354 says they must agree (hidden: copied value)
  - GpuControl.cs:388 vs 406 — the "inverted range makes Math.Clamp throw" guard is copied for the cap and for the offsets (hidden: copied logic)

## 2. GpuControl does too many unrelated jobs

- Fix idea: move each job to the module that changes for the same reason: the claim to a `ControlClaim` type, learned persistence to FanController (or a LearnedStore), the driver-error watch to GpuMonitor, the per-minute model logging to FanController/FanMinute, and session energy to FanMinute. GpuControl keeps the knobs and the cuts.
  - GpuControl.cs:77-85, 552-554, 567-573 — the list of learned stores (airflow, thermal, residual, curves) is spelled out three times: load, reset and save. A fifth store needs three edits (hidden)
  - GpuControl.cs:553-554 vs 568-573 — ResetLearned saves with `??`, which stops at the first error. SaveLearned saves all four. The two drifted apart, and the comment at 570 says skipping a store caused a bug (hidden: copied logic)
  - GpuControl.cs:87-96 — the control loop logs FanController's curve decisions by reaching into `d.Before/After/Step` (needless: depends on FanController internals)
  - GpuControl.cs:217-254 — the "model minute" log computes load, steering temperature and fan-over-minute from FanMinute summary internals (`Ticks`, `DriverTicks`, `FanAvg`) and ThermalModel (`SteadyC`, `FanFor`). Tuning the fan model means editing the control loop (needless)
  - GpuControl.cs:229 vs Models.cs:79 — `(s.PowerDefaultLimitWatts ?? s.PowerLimitWatts)` duplicates `GpuSnapshot.LoadFraction`, but without its `> 0` guard being shared (hidden: copied logic)
  - GpuControl.cs:22 vs 587 — the session-energy formula `(_sessionEnergyBefore + _sessionEnergyLast - first) / 3.6e6` is written twice (hidden: copied logic)
  - GpuControl.cs:204-214 vs FanMinute.cs:104 — two energy-counter readers with different counter-reset handling. GpuControl carries the energy across a reset, while FanMinute drops the minute (`eEnd >= eBegin`) (hidden: copied logic)
  - GpuControl.cs:435-469 — driver errors branch on the OS inside the control loop: NVML Xid on Linux, the Windows event log on Windows. That is a sensor concern (needless)
  - GpuControl.cs:442 — the Windows event-log interval borrows `FanMinute.Length`, so a change to fan logging cadence moves driver-error polling (needless)
  - GpuControl.cs:426, 447 — "the first Windows check looks back a day and is not notified" is encoded as `AddDays(-1)` plus a Windows-only `earlier` flag (special: one platform)
  - GpuControl.cs:423-424 — the 10-minute notification throttle is an inline literal (special)
  - GpuControl.cs:451-452 — if NVML can't read the offset, it falls back to what ReTweak set. That covers a driver that fails during errors, a requirement the read API didn't model (special)
  - GpuControl.cs:307 — `RatedBoost` only passes `_monitor.RatedCoreClocks(_gpu)?.Boost` through. It is re-read on every call at 130, 131, 177 and 395 (surplus: pass-through)

## 3. Activity overrides and "public for the simulation" statics

- Fix idea: put a single `ActivityOverride(settings, profile)` helper (or an AppSettings method) next to ActivityProfile. Test the knob objects from fix idea 1 directly, not through statics that take the same argument triple.
  - GpuControl.cs:277-278 vs 312-313 — the rule "Smart && AdaptToActivity && profile?.X is int" is copied for the power limit and for the cap (hidden: copied logic)
  - GpuControl.cs:286-299 — WantedCap and CapSource both re-derive EffectiveCap. CapSource recomputes WantedCap to find out which cap won (hidden)
  - GpuControl.cs:126/280, 131/177, 395 — `(settings, Fan?.SmartProfile, RatedBoost)` is threaded by hand into the static helpers at every call site, because the statics are public for Simulate (needless: test shape drives the API)
  - GpuControl.cs:100, 104, 423, 612 — `LeftOnCard`, `WriteCut`, `NotifyDriverError` and `TryClaim` are public only for Simulate. Each one is a slice of an `if` cut out of its context (needless)

## 4. Claim and "someone else controls" checks

- Fix idea: one `ControlClaim` type with `TryTake()` and `HeldByOther()`, the same mechanism on both OSes (the Linux lock file can be probed with a shared-lock attempt). The check should not depend on the CLI writing a status file.
  - GpuControl.cs:597-608 — on Linux, `OtherControls` reads ServiceLink's status file. Only Program.cs:457-460 writes that file, and only when `saved && IsLinux && CanWrite && InControl`. A `--fan` claim holder that doesn't write it reads as "nobody controls" (hidden: module reads a file another sets)
  - GpuControl.cs:170 — `!CanWrite && !OtherControls()` runs every tick, which means a mutex open or a JSON file read each second. FanWatchdog.cs:63 makes the same call (hidden)
  - GpuControl.cs:607 — `catch (Exception) { return true; }`: any error counts as "someone controls" (special: swallowed exception)
  - GpuControl.cs:47, 612-638 — one `ClaimName` string means a mutex name on Windows and a file path on Linux. TryClaim branches on the OS inside (needless: two mechanisms behind one string)
  - GpuControl.cs:645 — `catch (ApplicationException) { }` when ProcessExit disposes from another thread (special: swallowed exception; Dispose is reached from three threads, ViewModels.cs:285-286)
  - GpuControl.cs:51 — `CanWrite` = `Environment.IsPrivilegedProcess`. The same fact is also `Elevation.IsAdmin` (App/Elevation.cs:13), `TrustedPaths.IsElevated` (TrustedPaths.cs:23) and `LogonTask.IsElevated` (LogonTask.cs:22, computed differently) (surplus: four names for one fact)
  - GpuControl.cs:590 — Dispose returns early when another instance controls. It skips `Fan.Dispose` and `_claim.Dispose` on purpose, but an unprivileged instance still runs `Fan.Dispose` (a fan restore that can't succeed) (special)

## 5. Fanless cards and the closing path

- GpuControl.cs:152 — with `Fan is null`, Tick runs only PowerGuard and returns. Sleep re-apply (154), cap/offset retries (175-196), driver-error checks (215) and energy (204) never run for a fanless GPU. The design assumed every controlled card has fans (special)
- GpuControl.cs:150 — once disposed, Tick returns a fake status "ReTweak is closing." because callers read null as "no fans". Null is overloaded (hidden)
- GpuControl.cs:160-167 — catch-all around `Fan.Tick` hands the fans to the driver. This is correct, but it is the only guard: FanController's own failure paths can't say what failed (special: swallowed exception, logged)
- GpuControl.cs:56 — `Connector` is a settable property. The connector cut stays off unless each caller remembers to wire it, and they do it differently: an initializer at ViewModels.cs:280, a later assignment at Program.cs:416 (hidden: call convention)

## 6. Per-GPU loop wiring copied in App and CLI

- Fix idea: one Core `GpuSession` that owns monitor + ConnectorSampler + AlertEngine + GpuControl for one GPU. It wires `Connector`, sets `BoardWatts`, runs `Sample(includeConnector:false) -> ProcessGpu -> Tick` in a fixed order, and pushes `Options` on Apply. App and CLI subscribe to its events.
  - ViewModels.cs:366-368 / Program.cs:453-456 / Program.cs:533-535 — the same "sample without connector, set sampler.BoardWatts, ProcessGpu, Tick" sequence appears three times. The order already differs: the App runs ProcessGpu before Tick, the CLI runs Tick before ProcessGpu (hidden: call order)
  - ConnectorSampler.cs:95-101 — `BoardWatts` is a setter callers must remember to feed every second, or the stale check falls back to the idle rule (hidden)
  - ViewModels.cs:317-318 / Program.cs:447-448 — `alerts.Options = settings.Alerts` must accompany every `control.Apply` (hidden)
  - GpuMonitor.cs:151 — `includeConnector` defaults to true, but every live loop passes false. Only the one-shot print (Program.cs:286) uses the default (special: parameter for one caller)

## 7. Alert keys as a string protocol

- Fix idea: give `Alert` a `Source` enum (Connector, Sensor, Temperature, Fan) and a `CutsPower` flag, set where the alert is raised. Consumers test fields, not key prefixes.
  - GpuControl.cs:472 — `IsConnectorDanger` parses keys `"imbalance"`, `"spread"`, `"amps:"`, `"vlow:"` that AlertEngine.cs:170-192 builds. Rename one and the connector cut silently stops (hidden)
  - ServiceLink.cs:36-37 — filters on the `"temp:"` and `"fan:"` prefixes built at AlertEngine.cs:214-253 (hidden)
  - ViewModels.cs:430 — tests `a.Key == "sensor"`, built at AlertEngine.cs:138 (hidden)

## 8. AlertEngine: two engines with different units in one class

- Fix idea: split it into a connector engine (per chip frame, ~600 ms) and a GPU/fan engine (per 1 s sample), each with its own options record and its own debounce unit. One staleness policy goes in the connector engine.
  - AlertEngine.cs:50-61, 341-342, 369 — `CriticalFrames`, `WarningFrames` and `ClearFrames` are documented as chip frames (~600 ms). ProcessGpu (204-226) uses the same counters per 1 s call, so temperature debounce and clear times are in a different unit than the docs say (hidden)
  - AlertEngine.cs:11-88 — AlertOptions mixes connector thresholds with GPU temperature thresholds, and settings persist them as one record (needless)
  - AlertEngine.cs:231-234 — the fan alert thresholds are `const`s, while every other threshold is in AlertOptions (special: inconsistent configurability)
  - AlertEngine.cs:245, 253 + 341 — fan alerts debounce twice: `Sustained` waits 10 s or 30 s, then Update's leaky counter needs 3 more calls. A stopped fan therefore alerts after about 12 s, not the documented 10 s (hidden: stacked debounce)
  - AlertEngine.cs:249 — `n < 2` special case clears the slow-fan counter (special)
  - AlertEngine.cs:286, 301 — trend slope floors `-0.02` V/s and `0.2` A/s are inline literals, while the other trend knobs are options (special)
  - AlertEngine.cs:336 — `immediate` (sensor and stale only) and `warnFrames` (trend only) are parameters on the general Update that only one family of callers uses (special: parameter for a specific caller)
  - AlertEngine.cs:348 — the `sev == AlertSeverity.Info` branch is unreachable, because no caller passes Info (surplus: dead code)
  - AlertEngine.cs:158 vs 339 — Process captures `Options` once, but Update re-reads `Options` on every call, so an options swap mid-frame mixes two option sets (hidden)
  - AlertEngine.cs:92-93 — the doc says "warnings need 5 frames", but `WarningFrames` defaults to 3 (line 52) (hidden: stale doc of a value)
  - AlertEngine.cs:183 vs ConnectorMinute.cs:30 — the "loaded" rule `TotalAmps >= MinLoadAmpsForBalance && valid.Count >= 2` is copied (hidden: copied logic)
  - AlertEngine.cs:18 vs Models.cs:12 — 9.5 A appears both as `PinCriticalAmps` and as `ConnectorReading.PinRatedAmps` (hidden: copied value)
  - Models.cs:26 — Imbalance has its own idle cutoff (`avg > 0.5` A per pin) beside `MinLoadAmpsForBalance` (10 A total). That makes two definitions of "idle" (hidden)

## 9. Connector staleness policy split between sampler and engine

- ConnectorSampler.cs:92-93, 102 — `StaleQuiet` and `IdleQuietAllowed` (300 s) live in the sampler, while `StaleAfter` (10 s) lives in AlertOptions. One policy is split across two classes (hidden)
- ConnectorSampler.cs:93 — returns `TimeSpan.Zero` as a marker for "not stale", so NoNewData's argument stops being a duration (hidden)
- ConnectorSampler.cs:93 — `minLoadAmps * 12` assumes a 12 V rail to turn amps into board watts, and reuses the balance threshold as the idle threshold (special)
- ConnectorSampler.cs:111 — `Diag.Warn("connector read failed")` fires on every 100 ms tick while the bus fails, with no rate limit. HotspotSampler.cs:122 does rate-limit (special: rate limiting missing)
- ConnectorSampler.cs:22-23, 49-57 — the `interval` and `smoothing` constructor parameters are never passed by any caller (surplus: an extension point that never varies)
- ConnectorSampler.cs:50, 58 vs 37 — two ways to attach a CsvLogger: a constructor argument (CLI) and `SetLog` (App) (surplus)
- ConnectorSampler.cs:59 — creates its own AlertEngine when given none, so the CLI's `--monitor` path (Program.cs:484) gets defaults, not settings.Alerts (special)
- ConnectorSampler.cs:76 — `try { Error?.Invoke(ex); } catch { }` (special: swallowed exception)
- ConnectorSampler.cs:139-144 — a log write failure is swallowed and logging stops (special, deliberate: a full disk)
- ConnectorSampler.cs:169-170 — when the 2 s join times out, Dispose returns without closing the log or the CTS (special: timeout)

## 10. Pin count, minute length and CSV format repeated

- Fix idea: put `ConnectorReading.PinCount = 6`, `IsLoaded(minLoad)` and `SpreadVolts` on the model. Put a shared `Minute` constant in Diag, not in FanMinute. Put `CsvLogger.Parse` next to `Write`.
  - AsusPowerDetector.cs:86-91 / ConnectorSampler.cs:31 / CsvLogger.cs:45 / Simulate.cs:158 — 6 pins is hard-coded in four places. ConnectorSampler.cs:154,160 adds `i < _emaVolts.Length` guards in case they differ (hidden: copied value)
  - CsvLogger.cs:45 vs 55 — the header is fixed at 6 pins, but the row writes however many pins the reading has (hidden)
  - CsvLogger.cs:45-58 vs Simulate.cs:153-159 — the CSV writer is in Core and the only reader is in the CLI, using hard-coded column indexes (`c[15]` for bad_pins, `1 + 2*i`) (hidden: format split across files)
  - ConnectorMinute.cs:37 — the connector's summary period is `FanMinute.Length` (needless: connector code depends on fan code)
  - ConnectorMinute.cs:42 — the reset tuple must list every field by hand, so a new field missed there leaks into the next minute (hidden)
  - ConnectorMinute.cs:27 — the `_maxAmpsPin == 0` special case covers an all-0 A minute (special)
  - CsvLogger.cs:16 vs 26 — `GetDirectoryName(GetFullPath(path))` is computed twice (surplus)
  - CsvLogger.cs:61 — `_disposed` re-checked under the lock for the SetLog/Write race (special: a requirement ConnectorSampler's swap design didn't cover)

## 11. Sensor backends selected by the monitor, with backend internals leaking

- Fix idea: an `IHotspotSource` interface (PawnIO, retweak_hotspot module, BAR0) and an `IRegisterBus` interface (NVAPI I2C, i2c-dev), built by one factory per platform. Each backend owns its paths, its availability enum value and its user note. GpuMonitor asks "hotspot for this PCI device?" and gets a source plus a note.
  - GpuMonitor.cs:77-101 — the monitor branches on the OS, vendor and architecture, and builds the sysfs paths (`/sys/bus/pci/devices/...`, `/sys/kernel/retweak_hotspot/.../channels`) for two sensor classes (needless)
  - GpuMonitor.cs:97 vs NvidiaHotspot.cs:175 — the monitor passes `.../channels`, and NvidiaHotspot derives `memory` as its sibling with `GetDirectoryName`. The path layout is the kernel module's (retweak_hotspot.c:8-13) and must match in three places (hidden)
  - GpuMonitor.cs:92 vs NvidiaThermal.cs:39 — the Blackwell gate is checked outside for the hotspot but inside for the thermal sensors (hidden: same rule placed two ways)
  - GpuMonitor.cs:92 — `(IsWindows() || IsLinux())` inside an arch check: a platform list written at the call site (special)
  - GpuMonitor.cs:99-100 vs NvidiaHotspot.cs:64 — the note "from GPU register via PawnIO" and `Source` ("PawnIO") describe the same backend in two places. ViewModels.cs:252-258 then replaces the note for three states with its own text, so user text for the hotspot lives in three files (hidden)
  - GpuMonitor.cs:75, 89 vs AsusPowerDetector.cs:60, 72 — connector notes are built in both files. `connector chip v{Version:X}` is copied, and only the Linux path logs (GpuMonitor.cs:87) (hidden: copied string)
  - NvidiaHotspot.cs:49-52, 64, 138-161, 167-187, 230-234 — three backends as three nullable fields, picked by if-chains in every method (needless: an interface hidden in a class)
  - NvidiaHotspot.cs:67 + HotspotSampler.cs:137 — `FromModule` is public so that the sampler can special-case laptop sleep. The caller depends on which backend is in use (needless)
  - NvidiaHotspot.cs:74 vs 103 — TryCreateLinux is public (for Simulate) while TryCreate is internal (needless)
  - NvidiaHotspot.cs:119 — up to 2 retries with `Thread.Sleep(200)` inside GpuMonitor's constructor. A refused first read lost the hotspot for the session, and the design had no "probe later" state (special: retry and sleep)
  - NvidiaHotspot.cs:129 — `_ = channels;` (surplus: dead code)
  - NvidiaHotspot.cs:106-107 — throws when the embedded module is missing. The throw goes out of `GpuMonitor.Enumerate`, so a packaging fault fails the whole monitor, not just the hotspot (special)
  - NvidiaHotspot.cs:152, 180 — catch only IOException. An UnauthorizedAccessException from the module file escapes to HotspotSampler.Run, which logs Diag.Error every 100 ms (HotspotSampler.cs:102). The constructor's ReadOnce (HotspotSampler.cs:80) isn't guarded, so the same error fails GpuMonitor's constructor (special)
  - NvidiaHotspot.cs:5-18 + Interop/PawnIo.cs:26-39 + Interop/LinuxBar0.cs:26-55 — the `HotspotAvailability` enum and user-facing sentences are produced inside the interop layer. Interop depends on a domain concept (needless: stable code importing volatile code)
  - Interop/LinuxI2c.cs:71-73, 82 — the same pattern: user advice ("sudo modprobe i2c-dev") inside the syscall wrapper (needless)

## 12. Sensor values and plausibility ranges copied

- Fix idea: one `Plausible.Celsius(v)` range in Models, and one owner per sensor layout (the detector says which board sensors are memory and VRM).
  - NvidiaHotspot.cs:177, 185, 227 / NvidiaThermal.cs:63 / AsusPowerDetector.cs:117 — the plausible range is `0..150`, `0..150`, `0..150`, `<130` and `-40..150`. Each sensor picks its own cutoff (hidden: copied value, already diverged)
  - GpuMonitor.cs:217-220 — the monitor picks the memory temperature from `AsusPowerDetector.MemorySensor1/2` and writes the source label. The detector's layout leaks into the monitor (needless)
  - Models.cs:91 — `VrmMaxC` matches `Name.StartsWith("VRM")` against AsusPowerDetector.cs:29's display names. Renaming a label breaks the VRM reading (hidden)
  - Models.cs:82 vs HotspotSampler.cs:13 — `DieAverageC` is defined twice. The HotspotSummary copy is used only by Simulate.cs:305 (surplus)
  - NvidiaHotspot.cs:40, 220 — `HotspotChannel` and `AverageChannel` (channel indexes) are defined 180 lines apart (minor, hidden)
  - NvidiaThermal.cs:43, 56 / Interop/NvApi.cs:61, 85 — the 32 thermal slots are repeated as literals (hidden: copied value)
  - NvidiaThermal.cs:46 — a ±3 °C agreement window with NVML decides whether the layout is trusted (special: an inline magic number)

## 13. HotspotSampler cadence coupling

- HotspotSampler.cs:122 — `_rejected % 600` means "once a minute" only at the 100 ms `Interval` (line 63) (hidden)
- HotspotSampler.cs:127 — `_tick++ % 10` means "once a second" only at the 100 ms `Interval` (hidden)
- HotspotSampler.cs:121-122 — the rejection reason ("maximum below the coolest sensor") is re-derived outside `NvidiaHotspot.Hotspot`, which owns the rule (NvidiaHotspot.cs:193-202) (hidden: copied logic). Fix: have `HotspotWindow.Add` return why it rejected
- HotspotSampler.cs:137 — "give up after 5 misses, except through the module" (special: laptop sleep and a PawnIO startup hiccup)
- HotspotSampler.cs:148 — Dispose skips closing the handle when the 1 s join times out (special: timeout)
- GpuMonitor.cs:127 — `GpuMonitor.HotspotWindow` only passes `HotspotSampler.WindowLength` through, under a name that collides with the `HotspotWindow` class (surplus: pass-through)

## 14. GpuMonitor internals

- GpuMonitor.cs:141-148 vs 235 — two connector read paths. Only ReadConnector is timed and marked failed; Sample's `d.Detector?.Read()` skips both (hidden: copied logic)
- GpuMonitor.cs:465, 487 — per-GPU state lives in monitor-level dictionaries keyed two ways (`nint` handle for programs, `int` index for Xid sets), not in the `Device` record (hidden)
- GpuMonitor.cs:493-513 — `NextXid` is Linux-only on a cross-platform API, with lazy event-set creation inside a getter (needless)
- GpuMonitor.cs:232 vs 249 — "all or none" fan readings: FanPercents becomes `[]` and FanRpms becomes `null`. AlertEngine.cs:223 and GpuSnapshot consumers must handle both conventions (hidden)
- GpuMonitor.cs:258-288 + Models.cs:42-72 — GpuSnapshot is a 30-field positional record. A new reading means editing the record, the positional constructor call (222-252), LogSnapshot and every Simulate constructor (hidden: shallow mirror that changes in four places)
- GpuMonitor.cs:30-33 — `DllNotFoundException` is translated to "nvml.dll not found", but on Linux the missing file is libnvidia-ml.so.1 (Nvml.cs:18) (special: one platform's message)
- GpuMonitor.cs:36-41 — the failure cleanup disposes hotspot samplers but not detectors. A Linux i2c-dev fd opened by AsusPowerDetector leaks (hidden: ownership)
- AsusPowerDetector.cs:51-54, 63 — the detector is not IDisposable and keeps its LinuxI2c bus open forever. GpuMonitor.Dispose (515-522) can't close it, and the doc defends this as a convention (hidden)
- GpuMonitor.cs:22 — `Gpus` builds a new list on every access. GpuControl.cs:465 and ViewModels.cs:91 call it per use (surplus: allocation for a fixed list)
- GpuMonitor.cs:301, 364, 406, 427, 448 — every setter returns `string?` error text. Callers can't tell "no permission" from "unsupported" without text matching (see fix idea 15)

## 15. Errors as text

- Fix idea: setters return a small result (`Ok | NoPermission | NotSupported | Failed(code)`) and keep the text for display only.
  - Interop/Nvml.cs:256-257 + FanController.cs:509 — FanController detects a permission failure with `error.Contains("administrator")` on ErrorString's sentence. The comment at Nvml.cs:256 admits the link (hidden)
  - GpuControl.cs:548-549 — ResetLearned returns user sentences as its error channel (needless)

## 16. Interop surplus and special cases

- Interop/Nvml.cs:168 — `Timeout = 10` is never used. NextXid passes timeout 0 and checks only Success (surplus: dead code)
- Interop/Nvml.cs:23 — `ClockType.Sm` and `ClockType.Video` are never used (surplus)
- Interop/Nvml.cs:21 — `NotSupported` is used only inside ErrorString (fine; noted with the item above)
- Interop/NvApi.cs:21, 146 — the `I2CSpeed` enum and the `speed` parameter are never passed; every call uses Khz100 (surplus: an extension point that never varies)
- Interop/NvApi.cs:170 — `NvApiException` is public but only thrown and caught inside NvApi (surplus: a public type used only internally)
- Interop/NvApi.cs:164 — `uint unknown = 1; // matches GPU Tweak III` (special: copied magic)
- Interop/LinuxI2c.cs:11 — public only for Simulate's FindBus check (needless)
- Interop/LinuxI2c.cs:109 — `0x0703 /* I2C_SLAVE */` is inline while the other ioctls are named constants (minor)
- Interop/LinuxI2c.cs:50, 56 — `catch (IOException) { continue; }` and an empty catch around the directory scan (special: swallowed exception; `seen` reports what was found)
- Interop/Foreground.cs:24, 54-109 — on Linux, `Read()` returns "a running Steam game" with `Fullscreen` always false. Same API, different meaning per OS, so the fullscreen-based activity rules behave differently (hidden)
- Interop/Foreground.cs:83-109 — Steam game policy (the interpreter list at 91, skipped tool names at 94-97) lives in the interop layer (needless: volatile policy in stable code)
- Interop/Foreground.cs:19-20, 42-45 — static mutable caches. Simulate's fake `/proc` resets them through the `procRoot != _procRoot` check at line 58 (special: test hook in production state)
- Interop/Foreground.cs:39 — `catch (Exception) { return None; }` (special: swallowed exception)
- Interop/Foreground.cs:6-7 — two `<summary>` blocks on one type (minor)
- Interop/WindowsEventLog.cs:63 + GpuControl.cs:444 — an event with an unparseable time gets `DateTime.UtcNow`. GpuControl then moves `_driverErrorsSince` to now, so errors logged between the real time and now are skipped (hidden: fallback value consumed as a cursor)
- Interop/WindowsEventLog.cs:28 — a failed query logs at Debug every minute, so the "not a clean log" signal is invisible at Info (special)
- Interop/WindowsEventLog.cs:38 — `catch (XmlException)` skips one event (special, deliberate)
- Interop/WindowsEventLog.cs:55 — Parse is public for Simulate (needless)
- Interop/PawnIo.cs:70 — a short `returned` silently gives a shorter array, and callers check the length (NvidiaHotspot.cs:160, 183) (hidden: the length contract is split)
