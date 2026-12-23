# ReTweak

<img src="docs/icon.png" alt="ReTweak icon" width="96" align="right">

ReTweak watches and cools NVIDIA graphics cards on Windows and Linux. It reads the **12V-2x6 power connector** pin by
pin, shows every temperature the card has (the RTX 50 hotspot included), and runs the fans with **Auto**, a controller
that learns your card and what you're doing with it. It began as a GPU Tweak III replacement that also runs on Linux.

> [!IMPORTANT]
> **Personal, non-commercial use only** ([PNC-1.2](LICENSE)). Commercial use needs written permission.

> [!NOTE]
> ReTweak is written with AI help (Claude Code). Every change runs through simulated scenarios on Windows and Linux and
> is checked against real logs from an RTX 5080.

## Contents

- [At a glance](#at-a-glance)
- [Install](#install)
- [Fans](#fans)
- [Power and clocks](#power-and-clocks)
- [Protection](#protection)
- [Voltages](#voltages)
- [GPU hotspot](#gpu-hotspot)
- [The Linux service](#the-linux-service)
- [Security (Windows)](#security-windows)
- [Logs](#logs)
- [Command line](#command-line)
- [Building](#building)
- [License](#license)

## At a glance

- **Readings:** temperatures, clocks, load, board power, fan % and RPM, VRAM, and why the clocks are held back, on any
  NVIDIA card (NVML). Also the VBIOS, PCIe link, Resizable BAR and CUDA version.
- **Connector:** voltage and current on each of the six pins, on ASUS cards with Power Detector+ (ROG Astral and
  similar). On other RTX 50 cards (Windows), the whole connector's voltage and current from NVIDIA's own power monitor:
  over-current and low voltage, but not one pin carrying too much. How both are read:
  [docs/power-detector.md](docs/power-detector.md).
- **Temperatures:** the core to 0.01 °C and memory on RTX 50, eight board sensors (VRMs and more) on ASUS cards, and the
  RTX 50 hotspot and die spread with PawnIO or the Linux module.
- **Fans:** Auto, Driver, Fixed and Curve, plus a Manual switch with a slider on the dashboard and in the tray menu.
- **Power and clocks:** a power limit, an undervolt, and clock offsets that only go down. Never an overclock, never a
  voltage write.
- **Protection:** alerts, failsafe fan speeds, automatic power cuts, a fan watchdog, and checks that spot a connector or
  fan wearing out over weeks.
- **Windows:** a tray icon showing the worst alert, notifications, start at logon as admin, an installer and a daily
  update check.
- **Linux:** the same window on Wayland, a CLI, and a systemd service that runs the fans from boot.

## Install

> **Use at your own risk.** ReTweak changes fan speeds, power limits and clocks, and can cut power or shut the PC down
> by itself. There's no warranty ([LICENSE](LICENSE)) and the author isn't liable for damage. You accept these terms
> on first launch, and again whenever they change, before anything starts. The CLI's `--run` and `--fan` need them
> accepted too, in the window or with `ReTweak.Cli --disclaimer` (type `I AGREE`). Each answer goes in
> `disclaimer.log` beside `settings.json`.

First close GPU Tweak III, Armoury Crate's fan service and any other fan tool. Two programs setting the same fans fight,
and ReTweak tells you when it sees that.

### Windows

1. Download `ReTweak-setup-b<build>.exe` from the [latest release](https://github.com/SpaceJamp/ReTweak/releases/latest).
   The `.sha256` beside it checks the download.
2. Run it. ReTweak goes into `C:\Program Files\ReTweak`, with a Start menu entry.
3. To update, run a newer installer. ReTweak checks GitHub once a day and shows **Build N available** when there's a
   new release. It never downloads or installs anything itself.

Uninstalling removes the program and the logon task, and keeps your settings and logs.

**From source** (the .NET 10 SDK):

```powershell
powershell -ExecutionPolicy Bypass -File tools/install.ps1
```

This builds a self-contained Release and installs it to the same place after one UAC prompt. Run it again to update,
or with `-Uninstall` to remove it. Your settings (`%LocalAppData%\ReTweak`) and logs stay.

### Linux

You need the NVIDIA driver and a Wayland desktop (KDE Plasma, GNOME, Hyprland, Sway and so on).

**Arch and Arch-based:**

```bash
sudo pacman -S --needed git base-devel
git clone https://github.com/SpaceJamp/ReTweak.git
cd ReTweak/linux/arch && makepkg -si
```

Open **ReTweak** from the app menu (or run `retweak`). It offers to turn on the ReTweak service: click **Turn on** and
enter your password. The service then runs the fans and power from boot, window open or not, with the settings you
pick in the window.

- **Update:** `git pull` in the `ReTweak` folder, then `makepkg -si` again.
- **Remove:** `sudo systemctl disable --now retweak && sudo pacman -R retweak`

**Other distros:** build an AppImage with `tools/make-appimage.sh` (needs the .NET 10 SDK and `appimagetool`). Run
`./ReTweak-x86_64.AppImage` for the window or `./ReTweak-x86_64.AppImage cli` for the CLI, and never with `sudo` from a
folder you own. For fan and power control, unpack it (`--appimage-extract`), copy `squashfs-root/usr/bin` to
`/opt/retweak` as root, and use the service. Or `dotnet publish` `src/ReTweak.App` and `src/ReTweak.Cli` with
`-c Release -r linux-x64 --self-contained`.

Optional:

- **Connector pins (ASUS Power Detector+):** load `i2c-dev` now and at every boot:
  `sudo modprobe i2c-dev && echo i2c-dev | sudo tee /etc/modules-load.d/i2c-dev.conf`
- **RTX 50 hotspot:** the kernel module in [linux/retweak-hotspot](linux/retweak-hotspot).

The window needs Wayland: on X11, XWayland, a bare console or WSL it says so and exits. The CLI works everywhere.

## Fans

| Mode | What it does |
|---|---|
| **Auto** (default) | ReTweak's own controller, below. |
| **Driver** | The card's own curve. A safety net steps in only if the hotspot or memory gets too hot, or the hotspot pulls far ahead of the core (poor cooler contact). It can be turned off. |
| **Fixed** | One speed. The **Manual** switch on the dashboard and tray menu is the shortcut: it turns on Fixed, the slider sets the speed live, and turning it off goes back to your previous mode. |
| **Curve** | Five points you drag, or the Quiet, Balanced and Performance presets. It follows the core, hotspot, memory or the hottest, with optional 0 RPM below a temperature you set. A GPU Tweak III profile export's fan curve can be imported (Settings, or `--import-gputweak <file>`); nothing else in it is read. |

In every mode where ReTweak writes the fan speed, the fans go to 100 % at the core, hotspot or memory **failsafe**
(88, 105 and 100 °C by default), and at the memory-chip and VRM limits (105 °C, with PawnIO).

### How Auto works

**It works out what you're doing:** Idle, Desktop, Video, Gaming or Compute (rendering, AI, encoding). It goes by GPU,
video-engine and memory load, power swings, and which programs use the GPU, in the background too, not only the
window in front. A line under the fan status says why, such as `Gaming: RobloxPlayerBeta 78 % load`.

- Games come from your games list, a Steam library or a game folder (`C:\Games` by default; add more in Settings →
  Auto). A game counts as Gaming from its first second running, in front or not (behind a video, minimized), and
  until 20 s after it closes (Roblox reopens to join another experience). A compute program in front, or a browser or
  player showing a video, switches at once both ways, except that Compute waits up to 30 s for a program that only paused (training between
  epochs). Anything found by load alone switches after 3 s, and back to a
  lighter activity after 30 s.
- History lists each game you played in Auto, with totals per game and the one you're playing now: how long, the peak core, hotspot and memory temperatures, the average
  power and the fastest fan speed. A notification sums it up when the game closes.
- AI tools (llama.cpp, KoboldCpp, vLLM and others) are Compute. Wallpaper Engine is never a game.
- Wayland doesn't say which window is in front, so on Linux a Steam game (native or Proton) counts while it runs.

**Each activity learns its own fan curve.** It has 10 points from 45 °C up to the **top point** (72 °C by default),
3 °C apart, starting at 30 33 37 42 48 55 63 72 86 100 %. You set the top point in Settings → Auto: "Auto
curve: top point" (60-90 °C) and "fan at the top point" (100 % by default). Auto never learns those two, nothing
below the top point runs faster than its fan speed, and the curve never drops as the temperature rises. Moving the
top point reshapes what was learned instead of discarding it.

**It learns from steady stretches.** After 3 minutes of steady load (the same activity, power within ±5 %), Auto
compares the average temperature with the activity's target (60-70 °C hotspot by default, under an 80 °C ceiling):

- More than 2 °C under the target, the nearby points drop 2 % (quieter).
- More than 1 °C over it, they rise 3 % (cooler).
- Nothing is learned while a limit or failsafe drives the fans, at the minimum speed, or without a hotspot reading.

**Each recognised game learns a curve of its own**, saved as `game:<name>` in `fan-curves.json`.

**It moves the fans calmly.** The input is smoothed over 15 s, and the fans move only when the curve asks for 5 % or
more: up to 5 %/s up and 1.5 %/s down. Each sensor keeps its own limit (hotspot, core, memory and each memory chip,
VRMs), and the fans get the curve or the limit's need, whichever is higher.

**0 RPM (optional).** At light load (under 25 % power) and below the temperature you pick, Auto lets the driver stop
the fans. They come back 5 °C higher (`--set Fans.SmartIdleStopGapC 3` to change that), or when power stays above
30 %, and then run for at least a minute. If the driver keeps them spinning anyway, Auto takes them back after 45 s.

**Optional extras** (Settings → Auto):

- A power limit and an undervolt cap per activity, for example 70 % on the desktop and your full limit in games.
- **Target** style, the older controller that holds each target directly, with look-ahead on rising load
  (`--set Fans.SmartStyle Target`).
- An experimental thermal model that predicts the fan speed a target needs at the current power
  (`--set Fans.SmartLearnedModel true`).

**Reset what Auto learned** clears the curves, airflow table and model, for after a repaste, a new cooler or a new
case. It's all stored per GPU in `fan-curves.json`, `airflow.json` and `thermal.json`; `ReTweak.Cli --curve-report`
sums up what Auto has learned from the logs.

Opened without admin rights, ReTweak starts the admin copy through its logon task, so Auto behaves the same however
you open it.

## Power and clocks

- **Power limit** (50-100 % of the card's default, never above it). An activity's own limit in Auto takes over from it.
- **Clock offsets** lower the core (to -1000 MHz) and memory (to -2000 MHz) clocks, and never raise them. The memory
  clock shows as the effective rate, as in GPU Tweak III.
- **Undervolt** (off by default): caps the core clock, then allows a positive core offset, up to +1000 MHz, so the
  card reaches that clock at a lower voltage. The cap goes on before the offset and comes off after it, so the card is
  never overclocked, even for a moment. Start a little under your usual game clock with the offset at 0, and raise it
  in small steps: too much crashes games or the driver.
- **Boost cap:** by default the core never runs above the card's rated boost (Windows only).

ReTweak sets these at every start and again after sleep. The offsets and the cap outlast ReTweak until you set them
back to 0, turn the undervolt off, or reboot.

## Protection

### When something goes wrong

- **Failsafes:** the fans go to 100 % at the failsafe temperatures, in every mode where ReTweak writes the fan speed.
- **Hand-back:** exiting, choosing Driver, losing temperature readings for 3 s, or a failed write hands the fans back
  to the driver's curve.
- **Fan watchdog:** the admin copy starts a small helper (`--fan-watchdog`). If ReTweak crashes, is killed or hangs for
  15 s, the helper hands the fans back. `ReTweak.Cli --fan auto` does it by hand.
- **Overheat cut:** fans at full speed and a failsafe still holding for 10 s drop the power limit to the driver's
  minimum. It comes back after 60 s without a failsafe.
- **Connector cut** (optional, Settings → Power): a critical connector alert cuts power to the minimum until the pins
  read normally for 60 s.
- **Failing fan cut:** a fan that stops, or runs under half its sibling's speed, drops the power limit to the minimum and
  caps the core at 1500 MHz until it reads normally for a minute.
- **Last resort (Windows):** with a fan failing, the power already cut and the card still at a failsafe for 30 s,
  ReTweak shuts Windows down after a 60-second warning (`shutdown /a` cancels). Fan readings alone never trigger it: a
  loose RPM wire reads 0 too.

Your own power limit returns only when no cut is left.

### Alerts

Tuned on an RTX 5080 Astral at 400 W. The connector chip updates about every 600 ms, which sets how fast connector
alerts can fire.

| Alert | Warning | Critical |
|---|---|---|
| Pin current | 7.6 A | 9.5 A (the pin's rating) |
| Pin voltage | under 11.64 V or over 12.60 V | under 11.40 V |
| Voltage spread between pins (at 10 A or more) | 40 mV | 100 mV |
| Current imbalance (at 10 A or more) | ×1.25 | ×1.70 |
| Voltage falling or current rising | heading for critical within 5 s | |
| PCIe slot current (NVIDIA's monitor, RTX 50 on Windows) | 5.5 A for 5 s (the slot's rating, 66 W) | 6.6 A for 3 s |
| ASUS chip and NVIDIA's monitor disagree on the connector (at 10 A or more) | 30 s averaged, over 15 % and 2 A apart | |
| Connector sensor frozen or not answering | 10 s without new data (5 min under 10 A), or reads failing for 3 s | |
| Core temperature | 83 °C | 88 °C |
| Memory temperature | 90 °C | 100 °C |
| Hotspot (RTX 50) | 95 °C | 105 °C |
| Die spread (hotspot minus the coolest sensor) | 40 °C | 50 °C |
| Fan at 0 RPM while set to 40 % or more | after ~10 s | |
| Fan under half its sibling's RPM | after ~30 s | |

Temperature alerts take 2–3 s, pin alerts 1–2 s. A healthy RTX 5080 shows a die spread of about 4 °C at idle and
around 32 °C at full load. The hotspot thresholds haven't been load-tested yet.

### Wear over weeks

Two checks compare today's readings with the card's own first ones, to catch slow wear long before the alerts above.
Both only warn: they never cut power or clocks, and they clear once the readings recover.

| Check | Compares | Warns at | Kept in |
|---|---|---|---|
| **Connector contact getting worse** | The newest hour at 150 W or more (from the last 30 days) against the first two hours | imbalance up ×0.08 or spread up 8 mV | `connector-wear.json` |
| **Fan slowing down over time** | Each fan's RPM at a speed setting, newest 30 steady minutes against its first 30 there | 8 % slower | `fan-wear.json` |

A steady fan minute is one with the same setting all minute, ReTweak driving the fans, no failsafe and every fan
turning. Each warning clears at half its line, so a reading hovering at the line doesn't keep raising it. Over 17 days
on the RTX 5080 Astral, the connector's weekly averages stayed within ×0.015 and 1 mV of the start, and each fan
within about 1 % of its RPM.

Both are kept per GPU beside `settings.json`. After fitting a new cable, fan or card, delete the matching file to
start over.

## Voltages

The 16-pin connector carries 12 V. Its specification allows 5 % either way: 11.40 V to 12.60 V.

| Voltage on a pin | What it means | What ReTweak does |
|---|---|---|
| over 12.60 V | the power supply runs high | warns |
| 11.64-12.60 V | normal: about 12.00 V at idle, a little lower under load | nothing |
| 11.40-11.64 V | sagging: a weak cable, plug or power supply | warns |
| under 11.40 V | outside the specification | critical (can cut power, if turned on) |

The pins should also read almost the same. One pin lower than the others under load means more resistance on that
pin: a plug not fully pushed in, or a damaged or worn contact.

| Gap between the highest and lowest pin (at 10 A or more) | What ReTweak does |
|---|---|
| under 40 mV | nothing (an RTX 5080 Astral shows about 20 mV) |
| 40-100 mV | warns |
| over 100 mV | critical (can cut power, if turned on) |

A voltage still falling fast, on course to pass 11.40 V within 5 s, warns before it gets there. Settings → Alert
thresholds changes every line above.

**Where the voltages come from:**

- **ASUS cards with Power Detector+** (ROG Astral and similar): each of the six pins, from the card's own chip, about
  every 600 ms. Everything above applies.
- **Other RTX 50 cards** (Windows): the whole connector, from NVIDIA's own sensor. It can't see single pins, so there's
  no gap check. It also reads lower than the ASUS chip (11.83 V against 11.99 V on the same RTX 5080), so it only warns,
  and only under 11.40 V, and never cuts power.

## GPU hotspot

RTX 50 drivers no longer hand the hotspot to applications. It's still in the GPU's registers, but only a kernel driver
can read them, so every tool that shows it uses one.

- **Windows:** install [PawnIO](https://pawnio.eu/), turn on **Read the RTX 50 hotspot with PawnIO** in Settings (off by
  default, so no kernel driver loads unless you choose it), and run ReTweak as admin. ReTweak loads only PawnIO's own signed
  NVIDIA module (LGPL-2.1, bundled unchanged in `src/ReTweak.Core/PawnIo`), which can read nothing but a 24-byte block
  of temperature registers on GB202–GB207 chips. Without PawnIO, everything else still works.
- **Linux:** the read-only DKMS module in [linux/retweak-hotspot](linux/retweak-hotspot). RTX 30/40 hotspots aren't
  read on Linux yet.

How the register was found: [docs/power-detector.md](docs/power-detector.md#hotspot-on-rtx-50-2026-10-19).

## The Linux service

The service ([linux/retweak.service](linux/retweak.service)) runs `ReTweak.Cli --run`, the window's control loop
without the window. Fan and power writes need root.

- **Settings:** turned on from the window, the service follows the window's `settings.json` and picks up changes
  within 5 s. That link lives in a file only root can write (`/root/.local/share/ReTweak/service-owner`), and symlinks
  are refused. Turned on by hand, it uses root's own settings: `sudo retweak-cli --settings` to see them,
  `--set <name> <value>` to change one, then restart the service.
- **Status:** the service writes `/run/retweak/status.json` every second, and the window shows it on the fan card.
  Connector alerts, which only root can read, show on the dashboard and as notifications.
- **One at a time:** the service, `--run` and `--fan` share a lock, so a second controller is refused.
- **The window** runs as you, with settings in `~/.local/share/ReTweak`. It has a tray icon where the desktop has a
  tray, notifications, and an *Open at login* option.

## Security (Windows)

ReTweak needs admin rights for the hotspot, fans, power and clocks, so it's careful about what it trusts:

- It's installed under Program Files, which only admins can change.
- It doesn't follow junctions or symlinks in the folders it writes to, and holds those folders open while writing.
- It loads `nvml.dll` and `nvapi64.dll` only from System32, starts system tools by full path, and turns off .NET
  startup hooks.
- **Start with Windows** adds a Task Scheduler task (`ReTweak`) that runs the installed copy at logon with highest
  privileges, so there's no UAC prompt. Only the installed copy may have it.

**Security check** (Settings → Security, or `ReTweak.Cli --security-check`) is a read-only audit of:

- the program folder and the logon task;
- the PawnIO module hash and the PawnIO driver signature;
- the data folders;
- UAC-bypass registry entries and code-injection environment variables;
- risky hardware drivers (WinRing0, RTCore64, old ASUS AsIO/IOMap) and other fan tools;
- UAC, Memory Integrity, the vulnerable driver blocklist and Secure Boot.

Each finding says what to do. `ReTweak.Cli --hold-test` checks the folder protections on your PC.

## Logs

Pick a level in Settings → Diagnostics, or start with `--debug` for one run at full detail. Logs are JSON lines
(`diag-<date>-<time>-<pid>.jsonl`), 10 MB per file, 100 MB kept.

| | Admin / root | Your user |
|---|---|---|
| Windows | `%ProgramData%\ReTweak\diagnostics` | `%LocalAppData%\ReTweak\diagnostics` |
| Linux | `/var/log/retweak` | `~/.local/share/ReTweak/diagnostics` |

| Level | What's recorded |
|---|---|
| Events | Startup, settings changes, alerts, fan mode and activity changes (with the reason), a summary every minute (fans, temperatures, power, what held the clocks back, the top GPU programs), a connector summary every minute, Auto's curve and model minutes, NVIDIA driver errors, crashes, and the session's energy at exit. |
| Detailed | Every sensor reading, connector frame and fan decision, and the timing of each driver call. |
| Everything | Raw hotspot register reads, 10 a second. |

**Save diagnostics to Desktop** zips the logs, settings, recent connector CSVs, a system summary and the security
check, ready to attach to an issue. Without the window: `ReTweak.Cli --diagnostics-bundle [folder]` (with `sudo` to
include the service's logs).

## Command line

`ReTweak.Cli` is installed beside the app. From source, run `dotnet run --project src/ReTweak.Cli --` and then the
options.

| Command | Does |
|---|---|
| *(none)* | A snapshot of every GPU |
| `--alerts --log run.csv --duration 900` | Watch for alerts and log the connector |
| `--replay run.csv` | Check a log again against the current alert rules |
| `--fans` | Fan count, range and speeds |
| `--fan smart` / `curve` / `60` | Take the fans (admin); Ctrl+C gives them back |
| `--fan auto` | Give the fans back to the driver |
| `--run` | The control loop without the window (what the Linux service runs) |
| `--settings`, `--set <name> <value>` | Show or change settings, with the window's checks |
| `--export-settings <file>`, `--import-settings <file>` | Back up or restore settings (an import is checked first and refused whole if anything is out of range) |
| `--curve-report` | What Auto has learned, per activity and game |
| `--security-check` | The security audit |
| `--diagnostics-bundle [folder]` | Zip the logs and settings |
| `--bench` | Connector sensor latency and noise |
| `--simulate` | The test scenarios (no GPU needed) |
| `--version`, `--license`, `--disclaimer` | Build, license, accept the terms |

An unknown option is refused with the full list. Exit codes: 0 OK, 1 failed. `--security-check` returns 2 for a
failed check and 1 for a warning; `--fan` and `--run` return 3 until the terms are accepted.

## Building

```bash
dotnet build
dotnet run --project src/ReTweak.App
dotnet run --project src/ReTweak.Cli -- --simulate
```

CI builds every pull request and runs `--simulate` on Windows and on Arch Linux (the official `archlinux` container with
Arch's .NET). A copy run from the build folder gets a security-check warning that its folder can be changed without
admin rights; that's expected, so use the installed copy day to day.

| Folder | Contents |
|---|---|
| `src/ReTweak.Core` | Driver interop, sensors, fan control, alerts, logging |
| `src/ReTweak.App` | The Avalonia window, tray and notifications |
| `src/ReTweak.Cli` | Command line, simulations, benchmark, log replay |
| `linux/` | systemd service, Arch package, hotspot kernel module |
| `tools/` | Installers, AppImage builder, icons, load-test analysis |
| `research/` | Scripts used to reverse-engineer the connector sensor |
| `docs/` | Protocol and measurement notes |

**Build numbers:** ReTweak has no version, only a build number: the count of git commits plus the short hash, shown as
`build 399 (ba349a2)`. A build with uncommitted changes is marked modified. Releases are tagged `b<build>`.

## License

Copyright (c) 2026 SpaceJamp. Licensed under the **Personal and Non-Commercial Use License (PNC-1.2)**:

- You may use, study, change and share ReTweak for personal, non-commercial use.
- Selling it, using it in a business or making money with it needs written permission.
- Modified versions you share must keep this license, include their source, and credit: "Based on software by
  SpaceJamp, licensed under PNC-1.2."

For a commercial license, [open an issue](https://github.com/SpaceJamp/ReTweak/issues). The full terms are in
[LICENSE](LICENSE), and `ReTweak.Cli --license` prints them.

Other licenses in this repository:

- The Linux kernel module (`linux/retweak-hotspot`) is GPL-2.0.
- PawnIO's NVIDIA module (`src/ReTweak.Core/PawnIo`) is LGPL-2.1.
- Releases published before PNC-1.2 remain GPL-3.0.

ReTweak isn't affiliated with or endorsed by ASUS or NVIDIA. GPU Tweak, ROG and Astral are trademarks of ASUSTeK
Computer Inc.; NVIDIA, NVAPI and NVML are trademarks of NVIDIA Corporation.
