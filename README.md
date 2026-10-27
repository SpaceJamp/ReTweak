# ReTweak

<img src="docs/icon.png" alt="ReTweak icon" width="96" align="right">

A lightweight successor to ASUS GPU Tweak III for NVIDIA cards, focused first on
**monitoring the 12V-2x6 power connector** and warning early when something is
going wrong.

- GPU stats on any NVIDIA card through NVML (temperature, clocks, load, board power, fans, VRAM)
- **Per-pin voltage and current** on ASUS cards with Power Detector+ (e.g. ROG Astral), read directly from the card's monitor chip; see [docs/power-detector.md](docs/power-detector.md)
- **GPU hotspot on RTX 50**, optional: needs the PawnIO driver (see [below](#gpu-hotspot-and-pawnio)). Also the
  die spread (hotspot minus the coolest of the four die sensors, a cooler-contact check) and NVIDIA's die average.
  A read whose maximum is below its coolest sensor is thrown away.
- **Temperatures**: precise core (0.01 °C) and memory on RTX 50; on ASUS cards, memory comes from the
  board sensors GPU Tweak III uses, plus 8 board sensors (VRM, core, memory and more)
- **Early-warning alerts**: pin over-current, low/high voltage, pin-to-pin voltage spread, current imbalance, fast voltage drops or current ramps, frozen sensor, high core, memory or hotspot temperature, high die spread (40 / 50 °C by default; a healthy RTX 5080 shows ~4 °C at idle and up to ~32 °C at full load)
- **Fan control**: **Auto** is ReTweak's own controller. It works out what you're doing (idle, desktop,
  video, gaming, rendering/AI/encoding) from GPU, video-engine and memory load, how power swings and the
  foreground app, and holds a target per activity (60-70 °C hotspot by default) under an **80 °C ceiling**.
  A game in front always counts as Gaming, even in a lobby, if it's on your games list (Roblox by default), runs
  from a Steam library or from a game folder (`C:\Games` by default); while it's that light, Auto runs it on the Desktop
  settings (target, tuning, look-ahead) when they're cooler (Windows; set in Settings → Auto).
  Every sensor votes against its own limit (hotspot and its 4 sensors, core, memory or each memory chip,
  ASUS VRMs) and the one closest to its limit sets the speed; a rising load is projected a few seconds
  ahead, and it learns how much airflow your card needs at each power level. It holds a speed through the
  temperature's normal wobble and moves once the change needed is 5% or more. With PawnIO it sees the
  hotspot and per-chip memory temperatures too. Optional 0 RPM in Auto: at light load (idle, desktop, video,
  under 25% power) and below a hotspot temperature you choose, the driver gets the fans so they can stop; they
  come back 5 °C higher and then run at least a minute. Also: Driver (the card's own curve) with a safety net, a fixed speed, or a 5-point curve (drag the points
  on the dashboard, or pick Quiet / Balanced / Performance). The curve can follow the core, hotspot,
  memory or the hottest of them; speed changes are ramped and the temperature averaged so the fans don't
  step on short spikes; optional 0 RPM below a temperature you choose. Full speed at a core, hotspot or
  memory failsafe in every mode that writes. The Auto safety net leaves the driver in charge and only steps in
  when the hotspot or memory gets too hot, or the hotspot runs far ahead of the core (poor cooler contact)
- Detailed **diagnostic log** and a one-click diagnostics bundle (see [below](#diagnostic-log))
- Windows notifications for alerts (from the tray icon)
- Runs in the notification area: closing the window keeps monitoring; the tray icon shows the worst active alert
- Optional start with Windows as administrator (`--minimized`, tray only; see below), CSV logging and adjustable thresholds in Settings
  (stored in `%LocalAppData%\ReTweak\settings.json`)

Monitoring is read-only. The one thing ReTweak writes to the GPU is fan speed: always in Auto,
Fixed and Curve, and in Driver mode only when the safety net steps in (hotspot or memory too hot;
you can turn it off in Settings). All of these need ReTweak to run as administrator:

- It uses NVML's documented fan calls and needs administrator rights (the dashboard offers
  *Restart as administrator*). Start with Windows starts it elevated (see below).
- Switching to Driver, exiting, losing the temperature reading for 3 s or a failed write hands
  the fans back to the driver's own curve. At the failsafe temperature (88 °C by default)
  the fans go to 100%.
- If ReTweak is killed outright (Task Manager, crash) or hangs for 15 s, its fan watchdog hands the fans
  back to the driver's curve (`ReTweak.Cli --fan auto` does the same by hand).
- Close GPU Tweak III and other fan tools first. ReTweak warns when another program keeps
  changing the fan speed.

## GPU hotspot and PawnIO

RTX 50 drivers no longer report the GPU hotspot to applications. The value is still in the GPU's
temperature registers, but Windows only lets kernel drivers read those, so every tool that shows it
(HWMonitor, HWiNFO, LibreHardwareMonitor) uses a driver. ReTweak uses [PawnIO](https://pawnio.eu/):

- **Optional.** Without PawnIO, the hotspot tile says what's missing and everything else works:
  connector monitoring, temperatures, alerts.
- **Open source and signed.** The official build only loads signed modules. ReTweak loads one:
  PawnIO's own NVIDIA module (LGPL-2.1, bundled unmodified in `src/ReTweak.Core/PawnIo`), which can only
  read a 24-byte block of temperature registers (`0xAD0A90`) on GB202-GB207 GPUs.
- **Needs administrator rights.** Install PawnIO from [pawnio.eu](https://pawnio.eu/) and run ReTweak
  as administrator. Unelevated, the tile says so.

How the register was found: [docs/power-detector.md](docs/power-detector.md#hotspot-on-rtx-50-2026-10-19).

## Linux

The CLI runs on Linux (`dotnet publish src/ReTweak.Cli -c Release -r linux-x64 --self-contained`), through NVML:
monitoring, `--fans`, `--fan`, and `--run`, which runs the app's control loop headless with your saved settings
(fans, power limit, emergency cut, alerts). Writing needs root. Not on Linux yet: the RTX 30/40 hotspot.

The app window (Avalonia) builds for Linux too: `dotnet publish src/ReTweak.App -c Release -r linux-x64 --self-contained`.
Run as your user it monitors; fan and power changes need root, so leave those to the `--run` service. It needs a desktop
session's X11 libraries (libICE, libSM, libX11; every desktop Arch or Fedora install has them). No tray icon,
notifications or Start with Windows on Linux.

- **Connector pins (ASUS Power Detector+):** read as root through the nvidia driver's I2C bus. Load i2c-dev once and at
  every boot: `sudo modprobe i2c-dev` and `echo i2c-dev | sudo tee /etc/modules-load.d/i2c-dev.conf`. The snapshot
  says where the chip was found, or why not.
- **Start at boot:** [linux/retweak.service](linux/retweak.service) runs `--run` as a systemd service and hands the
  fans back to the driver however it stops. Settings live in `/root/.local/share/ReTweak/settings.json` (a Windows
  `settings.json` works as is); `sudo ReTweak.Cli --settings` shows them and `--set` changes one, checked like the
  Settings dialog: `sudo ReTweak.Cli --set PowerLimitPercent 85`, `--set Fans.Mode Smart`, or a per-activity Auto
  target: `--set Fans.Activities.Gaming.TargetHotspotC 65`.
- **Diagnostic log:** `--debug`, or `--set DiagnosticsLevel Info` (or `Debug`, `Trace`) for `--run`. As root it goes
  to `/var/log/retweak`. The diagnostics bundle is app-only.
- **RTX 50 hotspot and memory-chip temperatures:** install the small read-only kernel module in
  [linux/retweak-hotspot](linux/retweak-hotspot) (DKMS, Arch and Fedora steps included); Auto then steers by both, as on
  Windows. Without it, ReTweak as root tries to map the hotspot registers itself, which most distro kernels block.

## Diagnostic log

For tracking down problems, Settings → Diagnostics turns on a detailed log (or start the app or
CLI with `--debug` for one run at full detail). Files are JSON lines (10 MB each, the newest 100 MB kept), written
from a background thread, in `%ProgramData%\ReTweak\diagnostics` when running as administrator (only
administrators can change that folder; everyone can read it) or `%LocalAppData%\ReTweak\diagnostics` otherwise:

| Level | Adds |
|---|---|
| Events | startup environment (driver, GPU, PawnIO, admin, other fan tools running), settings changes, alerts raised and cleared, fan mode changes, a fan summary every minute (activity, target, fan % and temperatures, average and max), errors and crashes with stack traces |
| Detailed | every sensor snapshot (all temperatures, clocks, load, power, fans), every connector frame, every fan-controller decision with its internal terms, driver-call timing (count, mean, p95, max, failures per NVML / NVAPI / I2C / PawnIO call every 10 s, plus any slow or failed call) |
| Everything | raw hotspot register reads at 10 Hz |

**Save diagnostics to Desktop** zips the logs, settings, the latest connector CSVs and an
environment summary, ready to attach to an issue.

## Running as administrator safely

The elevated ReTweak never lets files or registry keys your normal account controls redirect it:
it doesn't follow junctions or symlinks in folders it writes to (settings, learned airflow, logs),
only writes CSV logs and the diagnostics zip inside your profile, keeps its diagnostic log in an
admin-only folder, starts `explorer.exe` and `schtasks.exe` by full path without ShellExecute, and
checks that a newly registered logon task really runs ReTweak. While it writes in your profile it holds
every folder on the way open, so none can be swapped for a junction mid-write. Native DLLs (`nvml.dll`,
`nvapi64.dll`) load from System32 only, and .NET startup hooks are off.

**Fan watchdog**: a manual fan speed outlives the program that set it. The elevated ReTweak starts a small
copy of itself (`--fan-watchdog`) that waits for it; if ReTweak is killed or crashes, the watchdog hands every
fan back to the driver's curve.

**Emergency power cut**: if the fans are already at full speed and a sensor stays at its failsafe for 10 s,
ReTweak lowers the power limit to the driver's minimum (with a notification) and gives your limit back after
60 s without a failsafe. The card's own firmware still throttles near its limit; this acts earlier, at your
failsafe temperatures.

`ReTweak.Cli --hold-test`, run as administrator, checks the folder holds on your PC: held folders can't be
renamed, and junctions and folders outside your profile are refused.

**Security check** (Settings → Security, or `ReTweak.Cli --security-check`, also in the diagnostics
zip): a read-only audit of ReTweak's program folder (can your normal account change what the
elevated logon task runs?), the bundled PawnIO module's hash, the logon task, the PawnIO driver's
signature, ReTweak's data folders, per-user registry entries used by UAC-bypass malware, other
risky hardware drivers (WinRing0, RTCore64, older ASUS AsIO/IOMap, with version and whether loaded) and fan
tools, environment variables that inject code into .NET programs (profilers, startup hooks, DOTNET_ROOT), and Windows
protections (UAC, Memory Integrity, the vulnerable driver blocklist, Secure Boot). Each item says
what it found and what to do about it.

## Version

The version is set in `Directory.Build.props` (`VersionPrefix`); each build adds a build number
(the git commit count) and the short commit hash: `<version> (build <commits>, <hash>)`, with ", modified" when
built with uncommitted changes. It's shown in Settings → About, `ReTweak.Cli --version` and the security check. The
title bar shortens it to `v<version> · build <commits>`, with `+` when modified (its tooltip has the full one); every
diagnostic log records `<version>+<commits>.<hash>` (`.dirty` when modified), and the diagnostics zip is named
`ReTweak-diagnostics-<version>-b<commits>-<date>.zip`.

## Layout

| Path | What |
|---|---|
| `src/ReTweak.Core` | NVML/NVAPI interop, ASUS sensor, background sampler, alert engine, CSV logger |
| `src/ReTweak.App` | Avalonia dashboard (Windows and Linux; tray and notifications on Windows) |
| `src/ReTweak.Cli` | Console readout, live alerts, benchmark, simulations, log replay |
| `tools/analyze_load.py` | Analyze a logged load test |
| `research/` | Reverse-engineering scripts used to recover the sensor protocol |
| `docs/` | Protocol and measurement notes |

## Install

ReTweak runs as administrator, so for everyday use install it where only administrators can change it:

```bash
powershell -ExecutionPolicy Bypass -File tools/install.ps1
```

This builds a self-contained Release (ReTweak carries its own .NET runtime) and installs it to
`C:\Program Files\ReTweak`, after one UAC prompt, and adds ReTweak to the Start menu (for all users; opening it while
ReTweak runs in the tray brings its window up). If Start with Windows is on, the installed copy moves the logon task to
itself. Run it again to update. Settings and learned data stay in `%LocalAppData%\ReTweak`.

To uninstall, run it with `-Uninstall`: it closes ReTweak (the fans go back to the driver) and removes the Program Files
folder, the Start menu entry, the Start with Windows task and the notification registration older builds made. Your settings, learned data
and diagnostic logs stay, and it says where.

## Build and run

Requires the .NET 10 SDK and an NVIDIA driver. For development:

```bash
dotnet build
dotnet run --project src/ReTweak.App
```

Run from the build folder, the security check warns that the program folder is user-writable; that's
expected for development, but use the installed copy for Start with Windows.

## CLI

```bash
dotnet run --project src/ReTweak.Cli                      # snapshot of every GPU
dotnet run --project src/ReTweak.Cli -- --alerts --log logs/run.csv --duration 900
dotnet run --project src/ReTweak.Cli -- --replay logs/run.csv   # re-check a log against current alert rules
dotnet run --project src/ReTweak.Cli -- --simulate              # scripted failure scenarios (no hardware)
dotnet run --project src/ReTweak.Cli -- --bench                 # sensor latency and noise
dotnet run --project src/ReTweak.Cli -- --fans                  # fan count, range, speeds
dotnet run --project src/ReTweak.Cli -- --fan smart             # Auto controller (curve, or 60 = fixed 60%), admin; Ctrl+C restores
dotnet run --project src/ReTweak.Cli -- --fan auto              # hand fans back to the driver
python tools/analyze_load.py logs/run.csv
```

## Alert defaults

Tuned against a 400 W load test on an RTX 5080 Astral (see the docs). The sensor
publishes new data about every 600 ms, which sets the alert latency.

| Condition | Warning | Critical | Latency |
|---|---|---|---|
| Pin current | 7.6 A | 9.5 A (pin rating) | ~1.8 s / ~1.2 s |
| Pin voltage | < 11.64 V or > 12.60 V | < 11.40 V | ~1.8 s / ~1.2 s |
| Pin-to-pin voltage spread (≥ 10 A load) | 40 mV | 100 mV | |
| Current imbalance (≥ 10 A load) | ×1.25 | ×1.70 | |
| Voltage falling / current rising | projected to hit critical within 5 s | | ~1.8 s after the trend starts |
| Sensor frozen or not responding | 10 s without new data / 10 failed reads | | |
| GPU core temperature | 83 °C | 88 °C | ~3 s / ~2 s |
| Memory temperature | 90 °C | 100 °C | ~3 s / ~2 s |
| GPU hotspot (RTX 50, PawnIO) | 95 °C | 105 °C | ~3 s / ~2 s |

The hotspot thresholds are placeholders until load-tested on this card.

## Start with Windows

Settings → *Start with Windows* registers a Task Scheduler task named `ReTweak` that runs
`ReTweak.exe --minimized` at logon for your account with highest privileges, so ReTweak starts
elevated (needed for the hotspot) without a UAC prompt each time. It runs on battery too.
Creating or removing the task needs administrator rights once: if ReTweak isn't running as
administrator, Windows asks when you save. Check it with `schtasks /Query /TN ReTweak`.

An installed copy (Program Files) moves a task that points at another folder to itself; to point it
somewhere else, open Settings and save.

## License

Copyright (C) 2026 SpaceJamp

ReTweak is free software: you can redistribute it and/or modify it under the
terms of the GNU General Public License as published by the Free Software
Foundation, either version 3 of the License, or (at your option) any later
version. It is distributed in the hope that it will be useful, but WITHOUT ANY
WARRANTY; see [LICENSE](LICENSE) for the full terms.

ReTweak is an independent project and is not affiliated with or endorsed by
ASUS or NVIDIA. "GPU Tweak", "ROG" and "Astral" are trademarks of ASUSTeK
Computer Inc.; NVIDIA, NVAPI and NVML are trademarks of NVIDIA Corporation.
