# ReTweak

<img src="docs/icon.png" alt="ReTweak icon" width="96" align="right">

GPU monitoring and fan control for NVIDIA cards, on Windows and Linux. ReTweak keeps an eye on the **12V-2x6 power
connector** one pin at a time, reads every temperature the card has (including the RTX 50 hotspot), and drives the fans
with **Auto**, a controller that learns your card and what you're doing with it.

It started as a replacement for ASUS GPU Tweak III that also runs on Linux.

> [!IMPORTANT]
> **Personal, non-commercial use only** ([PNC-1.2](LICENSE)). Any commercial use needs written permission.

> [!NOTE]
> ReTweak is written with AI help (Claude Code). Every change runs through simulated scenarios on Windows and Linux and
> is checked against real logs from an RTX 5080.

## Contents

- [What it does](#what-it-does)
- [Installing](#installing)
- [Fans](#fans)
- [Power and clocks](#power-and-clocks)
- [Safety features](#safety-features)
- [Alerts](#alerts)
- [GPU hotspot](#gpu-hotspot)
- [Linux](#linux)
- [Admin rights and security (Windows)](#admin-rights-and-security-windows)
- [Logs and diagnostics](#logs-and-diagnostics)
- [Command line](#command-line)
- [Building and contributing](#building-and-contributing)
- [License](#license)

## What it does

| Area | Details |
|---|---|
| Readings | Temperatures, clocks, load, board power, fan % and RPM, VRAM, and the reason the clocks are being held back. Works on any NVIDIA card (NVML). |
| Card info | VBIOS, PCIe link speed, Resizable BAR, CUDA version. |
| Connector | Voltage and current on each of the six pins, on ASUS cards with Power Detector+ (ROG Astral and similar). See [docs/power-detector.md](docs/power-detector.md). |
| Temperatures | Core to 0.01 °C and memory on RTX 50; eight board sensors (VRMs and more) on ASUS cards; the RTX 50 hotspot and die spread with PawnIO or the Linux module. |
| Fans | Auto, Driver, Fixed and Curve modes, plus a Manual switch with a slider on the dashboard and in the tray menu. |
| Power and clocks | Power limit, undervolt, and clock offsets that only go down. Never an overclock, never a voltage write. |
| Protection | Alerts, failsafe fan speeds, three automatic power cuts and a fan watchdog. |
| Windows | Tray icon that shows the worst alert, notifications, start at logon as admin, an installer and a daily update check. |
| Linux | The same window on Wayland, a CLI, and a systemd service that controls the fans from boot. |

## Installing

> **Use at your own risk.** ReTweak changes fan speeds, power limits and clocks, and can cut power or shut the PC down
> on its own. There's no warranty ([LICENSE](LICENSE)), and the author isn't liable for damage. On first launch, and
> whenever these terms change, you have to accept them before anything starts. The CLI's `--run` and `--fan` need them
> accepted too, from the window or with `ReTweak.Cli --disclaimer` (type `I AGREE`). Each answer is saved to
> `disclaimer.log` beside `settings.json`.

Close GPU Tweak III, Armoury Crate's fan service and any other GPU fan tool first. Two programs setting the same fans
fight each other; ReTweak tells you when it sees that happening.

### Windows

1. Get `ReTweak-setup-b<build>.exe` from the [latest release](https://github.com/SpaceJamp/ReTweak/releases/latest).
   A `.sha256` file is beside it if you want to check the download.
2. Run it. ReTweak goes into `C:\Program Files\ReTweak` with a Start menu entry.
3. To update, run a newer installer. ReTweak checks GitHub once a day and shows a **Build N available** button when
   there's a new release. It never downloads or installs anything itself.

The uninstaller removes the program and the logon task, and leaves your settings and logs.

**Building it yourself** takes the .NET 10 SDK:

```powershell
powershell -ExecutionPolicy Bypass -File tools/install.ps1
```

That builds a self-contained Release and installs it to the same place after one UAC prompt. Run it again to update.
Add `-Uninstall` to remove it. Your settings (`%LocalAppData%\ReTweak`) and logs stay either way.

### Linux

You need the NVIDIA driver and a Wayland desktop (KDE Plasma, GNOME, Hyprland, Sway and so on).

**Arch and Arch-based:**

```bash
sudo pacman -S --needed git base-devel
git clone https://github.com/SpaceJamp/ReTweak.git
cd ReTweak/linux/arch && makepkg -si
```

Open **ReTweak** from the app menu (or run `retweak`). It offers to turn on the ReTweak service: click **Turn on** and
enter your password. From then on the service runs the fans and power at boot, with or without the window, using the
settings you pick in the window.

- **Update:** `git pull` in the `ReTweak` folder, then `makepkg -si` again.
- **Remove:** `sudo systemctl disable --now retweak && sudo pacman -R retweak`

**Other distros:** build an AppImage with `tools/make-appimage.sh` (needs the .NET 10 SDK and `appimagetool`). Run it
as `./ReTweak-x86_64.AppImage` for the window or `./ReTweak-x86_64.AppImage cli` for the CLI. Don't run it with
`sudo` from a folder you own. For fan and power control, unpack it (`--appimage-extract`), copy `squashfs-root/usr/bin`
to `/opt/retweak` as root, and use the service. You can also `dotnet publish` `src/ReTweak.App` and `src/ReTweak.Cli`
with `-c Release -r linux-x64 --self-contained`.

Extras:

- **Connector pins (ASUS Power Detector+):** load `i2c-dev` now and at every boot:
  `sudo modprobe i2c-dev && echo i2c-dev | sudo tee /etc/modules-load.d/i2c-dev.conf`
- **RTX 50 hotspot:** the kernel module in [linux/retweak-hotspot](linux/retweak-hotspot).

The window won't run on X11, XWayland, a bare console or WSL. It says so and exits, and the CLI still works there.

## Fans

| Mode | What happens |
|---|---|
| **Auto** (default) | ReTweak's own controller, described below. |
| **Driver** | The card's built-in curve. A safety net takes over only if the hotspot or memory gets too hot, or the hotspot pulls far ahead of the core (a sign of poor cooler contact). The safety net can be turned off. |
| **Fixed** | One speed. The **Manual** switch on the dashboard and tray menu is a shortcut: it switches to Fixed, the slider sets the speed live, and switching it off returns to your previous mode. |
| **Curve** | Five points you drag, or the Quiet, Balanced and Performance presets. It can follow the core, hotspot, memory or whichever is hottest, with optional 0 RPM below a temperature you set. You can also import the fan curve from a GPU Tweak III profile export (Settings, or `--import-gputweak <file>`); only the fan curve is read. |

Whatever the mode, if ReTweak is writing fan speeds they go to 100 % at the core, hotspot or memory **failsafe**
(88, 105 and 100 °C by default), and at the memory-chip and VRM limits (105 °C, with PawnIO).

### How Auto works

**It works out what you're doing.** Idle, Desktop, Video, Gaming or Compute (rendering, AI, encoding), from GPU,
video-engine and memory load, power swings, and which programs are using the GPU. That includes programs in the
background, not just the window in front. Under the fan status, a short line says why: for example
`Gaming: RobloxPlayerBeta 78 % load`.

- Games are recognised from your games list, a Steam library, or a game folder (`C:\Games` by default; add more in
  Settings → Auto). A game stays Gaming through loading screens, menus and alt-tabs, and only drops to Desktop a minute
  after it was last seen.
- AI tools (llama.cpp, KoboldCpp, vLLM and others) count as Compute. Wallpaper Engine is never a game.
- On Linux, Wayland doesn't say which window is in front. A Steam game (native or Proton) counts while it's running at
  all.

**Each activity gets its own learned fan curve.** There are 10 points from 45 °C up to the **top point** (72 °C by default),
3 °C apart, starting at 30 33 37 42 48 55 63 72 86 100 %. The top point is set in Settings → Auto: "Auto
curve: top point" (60-90 °C) and "fan at the top point" (100 % by default). Auto never learns these, and nothing below the
top point runs faster than its fan speed. The curve never goes down as the temperature goes up. Changing the top point
reshapes what was learned rather than throwing it away.

**It learns from steady stretches.** After 3 minutes at a steady load (same activity, power within ±5 %), Auto compares
the average temperature with the activity's target (60-70 °C hotspot by default, under an 80 °C ceiling):

- More than 2 °C below the target, the nearby points drop 2 % (quieter).
- More than 1 °C above it, they rise 3 % (cooler).
- It doesn't learn while a limit or failsafe is driving the fans, at the minimum speed, or without a hotspot reading.

**Each recognised game learns its own curve**, saved as `game:<name>` in `fan-curves.json`.

**It moves the fans calmly.** Auto smooths its input over 15 s and moves the fans only when the curve asks for 5 % or
more of a change: up to 5 %/s up and 1.5 %/s down. Each sensor still has its own limit (hotspot, core, memory and each
memory chip, VRMs), and the fans get whichever is higher, the curve or the limit's need.

**0 RPM (optional).** At light load (under 25 % power) and below the temperature you pick, Auto lets the driver stop the
fans. They come back 5 °C higher (`--set Fans.SmartIdleStopGapC 3` to change that), or when power stays above 30 %, then run
for at least a minute. If the driver keeps the fans spinning anyway, Auto takes them back after 45 s.

**Optional extras** (Settings → Auto):

- A power limit and an undervolt cap for each activity, say 70 % on the desktop and your full limit in games.
- **Target** style, the older controller that holds each target directly, with look-ahead on rising load
  (`--set Fans.SmartStyle Target`).
- An experimental thermal model that predicts the fan speed a target needs at the current power
  (`--set Fans.SmartLearnedModel true`).

**Reset what Auto learned** clears the curves, airflow table and model, for after a repaste, new cooler or new case.
Everything is stored per GPU in `fan-curves.json`, `airflow.json` and `thermal.json`. `ReTweak.Cli --curve-report`
summarises what Auto has learned from the logs.

Without admin rights, opening ReTweak starts the admin copy through its logon task, so Auto behaves the same however
you open it.

## Power and clocks

- **Power limit** (50-100 % of the card's default, never above it). A per-activity limit in Auto overrides it.
- **Clock offsets** shift the core (down to -1000 MHz) and memory (down to -2000 MHz) clocks and never raise them.
  The memory clock is shown as the effective rate, like GPU Tweak III shows it.
- **Undervolt** (off by default): caps the core clock, then allows a positive core offset, up to +1000 MHz, so the
  card reaches that clock at a lower voltage. The cap goes on before the offset and comes off after it, so the card is
  never overclocked, even for a moment. Start a little under your usual game clock with the offset at 0 and raise it
  in small steps. Too much crashes games or the driver.
- **Boost cap:** by default the core never runs above the card's rated boost (Windows only).

ReTweak sets these at every start and again after sleep. The offsets and the cap stay in place after ReTweak exits,
until you set them back to 0, turn the undervolt off, or reboot.

## Safety features

- **Failsafes:** fans go to 100 % at the failsafe temperatures in every mode where ReTweak is writing fan speeds.
- **Hand-back:** exiting, choosing Driver mode, losing temperature readings for 3 s, or a failed write gives the fans
  back to the driver's curve.
- **Fan watchdog:** the admin copy starts a small helper (`--fan-watchdog`). If ReTweak crashes, is killed or hangs
  for 15 s, the helper hands the fans back to the driver. `ReTweak.Cli --fan auto` does the same by hand.
- **Overheat power cut:** if the fans are at full speed and a failsafe still holds for 10 s, the power limit drops to
  the driver's minimum. It comes back after 60 s without a failsafe.
- **Connector power cut** (optional; Settings → Power): a critical connector alert cuts power to the minimum until the
  pins read normally for 60 s.
- **Failing fan cut:** if a fan stops, or runs at under half the speed of its sibling, the power limit drops to the
  minimum and the core clock is capped at 1500 MHz until the fan reads normally for a minute.
- **Last resort (Windows):** if a fan is failing, the power is already cut, and the card still sits at a failsafe for
  30 s, ReTweak shuts Windows down after a 60-second warning. Run `shutdown /a` to cancel. Fan readings alone never
  trigger it, because a loose RPM wire also reads 0.

Your own power limit comes back only when no cut is active.

## Alerts

Tuned on an RTX 5080 Astral pulling 400 W. The connector chip updates about every 600 ms, which sets how fast
connector alerts can fire.

| Alert | Warning | Critical |
|---|---|---|
| Pin current | 7.6 A | 9.5 A (the pin's rating) |
| Pin voltage | under 11.64 V or over 12.60 V | under 11.40 V |
| Voltage spread between pins (at 10 A or more) | 40 mV | 100 mV |
| Current imbalance (at 10 A or more) | ×1.25 | ×1.70 |
| Voltage falling or current rising | heading for critical within 5 s | |
| Connector contact getting worse (over weeks, at 150 W or more) | imbalance up ×0.08 or spread up 8 mV on the first 2 hours of use | |
| Connector sensor frozen or not answering | 10 s without new data (5 min at under 10 A) or reads failing for 3 s | |
| Core temperature | 83 °C | 88 °C |
| Memory temperature | 90 °C | 100 °C |
| Hotspot (RTX 50) | 95 °C | 105 °C |
| Die spread (hotspot minus the coolest sensor) | 40 °C | 50 °C |
| Fan at 0 RPM while set to 40 % or more | after ~10 s | |
| Fan under half its sibling's RPM | after ~30 s | |
| Fan slowing down over time (same speed setting) | 8 % under its own RPM from the first 30 minutes at that speed | |

Temperature alerts take 2–3 s; pin alerts 1–2 s. A healthy RTX 5080 has a die spread of about 4 °C at idle and around
32 °C at full load. The hotspot thresholds haven't been load-tested yet.

The wear check compares your newest hour of loaded use (from the last 30 days) with the first two hours ReTweak saw, kept
per GPU in `connector-wear.json`. Over 17 days on the RTX 5080 the weekly averages stayed within ×0.015 and 1 mV of the
start. After fitting a new cable that's a little worse than the old one, delete that file to start over.

The fan check compares each fan's RPM at a speed setting with its own first 30 steady minutes there (the setting held
all minute, ReTweak driving the fans), kept per GPU in `fan-wear.json`. The RTX 5080 Astral held each fan within about
1 % for 17 days. Unlike the stopped and much-slower fan alerts, it never cuts power. After replacing a fan or the card,
delete that file to start over.

## GPU hotspot

RTX 50 drivers no longer give the hotspot to applications. It's still in the GPU's registers, but only a kernel driver
can read it, which is why every tool that shows it uses one.

- **Windows:** install [PawnIO](https://pawnio.eu/) and run ReTweak as admin. ReTweak loads only PawnIO's own signed
  NVIDIA module (LGPL-2.1, bundled unchanged in `src/ReTweak.Core/PawnIo`), which can read nothing but a 24-byte block
  of temperature registers on GB202–GB207 chips. Without PawnIO, everything else still works.
- **Linux:** the read-only DKMS module in [linux/retweak-hotspot](linux/retweak-hotspot). RTX 30/40 hotspots aren't
  read on Linux yet.

How the register was found: [docs/power-detector.md](docs/power-detector.md#hotspot-on-rtx-50-2026-10-19).

## Linux

The service ([linux/retweak.service](linux/retweak.service)) runs `ReTweak.Cli --run`: the same control loop as the
window, without it. Fan and power writes need root.

- **Settings:** turned on from the window, the service follows the window's `settings.json` and picks up changes
  within 5 s. That link is kept in a file only root can write (`/root/.local/share/ReTweak/service-owner`), and
  symlinks are refused. Turned on by hand, it uses root's own settings: `sudo retweak-cli --settings` to see them,
  `--set <name> <value>` to change one, then restart the service.
- **Status:** the service writes `/run/retweak/status.json` every second, and the window shows it on the fan card.
  Connector alerts, which only root can read, appear on the dashboard and as notifications.
- **One at a time:** the service, `--run` and `--fan` share a lock, so a second controller is refused.
- **Window:** runs as you, with settings in `~/.local/share/ReTweak`. It has a tray icon where the desktop has a tray,
  notifications, and an *Open at login* option.

## Admin rights and security (Windows)

ReTweak needs admin rights for the hotspot, fans, power and clocks, so it is careful about what it trusts:

- It's installed under Program Files, which only admins can change.
- It doesn't follow junctions or symlinks in the folders it writes to, and holds those folders open while writing.
- It loads `nvml.dll` and `nvapi64.dll` only from System32, starts system tools by full path, and turns off .NET
  startup hooks.
- **Start with Windows** creates a Task Scheduler task (`ReTweak`) that runs the installed copy at logon with highest
  privileges, so there's no UAC prompt. It is only allowed for the installed copy.

**Security check** (Settings → Security, or `ReTweak.Cli --security-check`) is a read-only audit covering:

- the program folder and the logon task;
- the PawnIO module hash and the PawnIO driver signature;
- the data folders;
- UAC-bypass registry entries and code-injection environment variables;
- risky hardware drivers (WinRing0, RTCore64, old ASUS AsIO/IOMap) and other fan tools;
- UAC, Memory Integrity, the vulnerable driver blocklist and Secure Boot.

Each finding comes with what to do. `ReTweak.Cli --hold-test` checks the folder protections on your PC.

## Logs and diagnostics

Pick a level in Settings → Diagnostics, or start with `--debug` for one run at full detail. Logs are JSON lines
(`diag-<date>-<time>-<pid>.jsonl`), 10 MB per file, 100 MB kept.

| | Admin / root | Your user |
|---|---|---|
| Windows | `%ProgramData%\ReTweak\diagnostics` | `%LocalAppData%\ReTweak\diagnostics` |
| Linux | `/var/log/retweak` | `~/.local/share/ReTweak/diagnostics` |

| Level | What's recorded |
|---|---|
| Events | Startup details, settings changes, alerts, fan mode and activity changes (with the reason), a summary every minute (fans, temperatures, power, what limited the clocks, top GPU programs), a connector summary every minute, Auto's curve and model minutes, NVIDIA driver errors, crashes, and the session's energy on exit. |
| Detailed | Every sensor reading, every connector frame, every fan decision, and timing for each driver call. |
| Everything | Raw hotspot register reads, 10 per second. |

**Save diagnostics to Desktop** zips the logs, settings, recent connector CSVs, a system summary and the security
check, ready to attach to an issue. Without the window: `ReTweak.Cli --diagnostics-bundle [folder]` (with `sudo` to
include the service's logs).

## Command line

`ReTweak.Cli` is installed beside the app. From source, use `dotnet run --project src/ReTweak.Cli --` followed by the
options.

| Command | Does |
|---|---|
| *(none)* | Snapshot of every GPU |
| `--alerts --log run.csv --duration 900` | Watch for alerts and log the connector |
| `--replay run.csv` | Re-check a log against the current alert rules |
| `--fans` | Fan count, range and speeds |
| `--fan smart` / `curve` / `60` | Take the fans (admin); Ctrl+C gives them back |
| `--fan auto` | Give the fans back to the driver |
| `--run` | The control loop without the window (what the Linux service runs) |
| `--settings`, `--set <name> <value>` | Show or change settings, with the same checks as the window |
| `--export-settings <file>`, `--import-settings <file>` | Back up or restore settings (imports are checked first and refused if anything is out of range) |
| `--curve-report` | What Auto has learned, per activity and game |
| `--security-check` | The security audit |
| `--diagnostics-bundle [folder]` | Zip the logs and settings |
| `--bench` | Connector sensor latency and noise |
| `--simulate` | The test scenarios (no GPU needed) |
| `--version`, `--license`, `--disclaimer` | Build, license, accept the terms |

Unknown options are rejected with the full list. Exit codes: 0 OK, 1 failed. `--security-check` returns 2 for a failed
check and 1 for a warning. `--fan` and `--run` return 3 if the terms aren't accepted yet.

## Building and contributing

```bash
dotnet build
dotnet run --project src/ReTweak.App
dotnet run --project src/ReTweak.Cli -- --simulate
```

CI builds every pull request and runs `--simulate` on Windows and on Arch Linux (the official `archlinux` container
with Arch's .NET). A copy run from the build folder gets a warning in the security check that its folder can be
changed without admin rights. That's expected; use the installed copy day to day.

| Folder | Contents |
|---|---|
| `src/ReTweak.Core` | Driver interop, sensors, fan control, alerts, logging |
| `src/ReTweak.App` | The Avalonia window, tray and notifications |
| `src/ReTweak.Cli` | Command line, simulations, benchmark, log replay |
| `linux/` | systemd service, Arch package, hotspot kernel module |
| `tools/` | Installers, AppImage builder, icons, load-test analysis |
| `research/` | Scripts used to reverse-engineer the connector sensor |
| `docs/` | Protocol and measurement notes |

**Build numbers:** ReTweak has no version number, only a build number: the number of git commits plus the short hash,
shown as `build 391 (36ed00c)`. A build made with uncommitted changes is marked as modified. Releases are tagged
`b<build>`.

## License

Copyright (c) 2026 SpaceJamp. Licensed under the **Personal and Non-Commercial Use License (PNC-1.2)**:

- You may use, study, change and share ReTweak for personal, non-commercial use.
- Selling it, using it for a business, or making money with it needs written permission.
- Modified versions you share must keep this license, include their source, and credit: "Based on software by
  SpaceJamp, licensed under PNC-1.2."

For a commercial license, [open an issue](https://github.com/SpaceJamp/ReTweak/issues). The full terms are in
[LICENSE](LICENSE), and `ReTweak.Cli --license` prints them.

Other licenses inside this repository:

- The Linux kernel module (`linux/retweak-hotspot`) is GPL-2.0.
- PawnIO's NVIDIA module (`src/ReTweak.Core/PawnIo`) is LGPL-2.1.
- Releases published before PNC-1.2 remain GPL-3.0.

ReTweak isn't affiliated with or endorsed by ASUS or NVIDIA. GPU Tweak, ROG and Astral are trademarks of ASUSTeK
Computer Inc.; NVIDIA, NVAPI and NVML are trademarks of NVIDIA Corporation.
