# ReTweak

> **Free for personal, non-commercial use** under the [PNC-1.2 license](LICENSE). Commercial use needs written permission.

<img src="docs/icon.png" alt="ReTweak icon" width="96" align="right">

A lightweight, source-available successor to ASUS GPU Tweak III for NVIDIA cards, for Windows and Linux. It watches the
**12V-2x6 power connector** pin by pin and warns early when something is going wrong, shows every temperature the card
has (the RTX 50 hotspot included), and runs **Auto**, its own fan controller.

> [!NOTE]
> **Built with AI.** I made ReTweak with the help of AI (Claude Code). I wanted everything GPU Tweak III gives my card,
> on Linux too, so I could finally leave Windows behind. Every change is checked against simulations on Windows and
> Linux and against real logs from my own RTX 5080. I know theres LACT but I wanted something made for what I needed it to do.

## Features

- **GPU stats** on any NVIDIA card through NVML: temperatures, clocks, load, board power, fans, VRAM, and what is
  holding the clocks back right now (power limit, temperature, voltage reliability limit, idle and so on).
- **Card details:** VBIOS version, PCIe link (the fastest the card and slot both support), Resizable BAR and CUDA version.
- **Per-pin voltage and current** on ASUS cards with Power Detector+ (e.g. ROG Astral), read straight from the card's
  monitor chip; see [docs/power-detector.md](docs/power-detector.md).
- **Temperatures:** precise core (0.01 °C) and memory on RTX 50; on ASUS cards, memory from the board sensors GPU
  Tweak III uses, plus 8 board sensors (VRMs, core, memory and more).
- **RTX 50 hotspot** (optional; [PawnIO](#gpu-hotspot) on Windows, a small kernel module on Linux), with the die
  spread (hotspot minus the coolest of the four die sensors, a cooler-contact check) and NVIDIA's die average. A read
  whose maximum is below its coolest sensor is thrown away.
- **Early-warning alerts:** pin over-current, low or high voltage, pin-to-pin voltage spread, current imbalance, fast
  voltage drops or current ramps, a frozen sensor, high core, memory or hotspot temperature, high die spread, a fan that
  stopped or runs much slower than its sibling.
  See [alert defaults](#alert-defaults).
- **Fan control:** [Auto](#auto), the card's own curve with a safety net, a fixed speed, or a 5-point curve.
- **Power limit** in Settings (50-100 % of the card's default: never above it), optionally one per activity in Auto
  (say 70 % on the desktop, yours in games), and an
  emergency power cut when the fans can't hold a failsafe, or (optional) on a critical connector alert.
- **Undervolting and underclocking**, no overclocking: a core clock cap with a core offset (off until you turn it on), and
  core and memory offsets down. ReTweak never sets a voltage. By default the core clock never goes above the card's rated
  boost (GPU Boost otherwise runs past it when there's headroom); Settings → Clocks turns that off. Windows only: the
  Linux driver doesn't report the rated boost.
- **Diagnostic log** and a one-click diagnostics bundle.
- **Windows:** runs in the notification area (closing the window keeps monitoring; the icon shows the worst active
  alert), notifications for alerts, optional start with Windows as administrator.
- **Linux:** the same window (Wayland desktops), a CLI, and a systemd service that runs the control loop at boot.

## Install

> **Use at your own risk.** ReTweak changes fan speeds, the power limit and clock offsets, and can cut the power on its
> own. It comes with no warranty (see its [license](LICENSE)), and its author isn't responsible for any damage or other harm. The first time
> the window opens (and again if these terms change), it asks you to accept this, and ReTweak doesn't start until you do.
> The CLI's `--run` and `--fan` need it accepted too: in the window, or with `ReTweak.Cli --disclaimer` at a terminal
> (type `I AGREE`; `sudo -H ReTweak.Cli --disclaimer` for a service on its own settings). Until then the Linux service stops instead of restarting every 5 s: after accepting, `sudo systemctl restart retweak`.
> Every answer is recorded in `disclaimer.log` next to `settings.json`, whatever the diagnostic log is set to.

### Windows

**Installer:** download `ReTweak-setup-b<build>.exe` from the [latest release](https://github.com/SpaceJamp/ReTweak/releases/latest)
(its `.sha256` is beside it) and run it. It installs to `C:\Program Files\ReTweak`, and running a newer one updates. ReTweak
checks for a newer release once a day and shows a "Build N available" button; it never downloads or runs anything itself.

**From source:** ReTweak runs as administrator, so install it where only administrators can change it. You need the .NET
10 SDK and an NVIDIA driver:

```bash
powershell -ExecutionPolicy Bypass -File tools/install.ps1
```

This builds a self-contained Release (ReTweak carries its own .NET runtime) and, after one UAC prompt, installs it to
`C:\Program Files\ReTweak` and adds it to the Start menu for all users. Opening it while ReTweak runs in the tray brings
its window up. Right-clicking the tray icon opens a small menu in the app's style: core and hotspot temperature, fans,
board power, the fan mode and the connector power cut (animated unless Windows' animation effects are off). Run it
again to update. Settings and learned data stay in `%LocalAppData%\ReTweak`. The CLI comes with it: `"C:\Program Files\ReTweak\ReTweak.Cli.exe" --curve-report` (or `--license`, `--version`), run from an elevated terminal for the fan and power commands.

`-Uninstall` closes ReTweak (the fans go back to the driver) and removes the Program Files folder, the Start menu entry,
the Start with Windows task and the notification registration older builds made. Your settings, learned data and
diagnostic logs stay, and it says where.

Close GPU Tweak III and other fan tools first. ReTweak warns when another program keeps changing the fan speed.

### Linux

You need an NVIDIA card with the NVIDIA driver, and a Wayland desktop (KDE Plasma, GNOME, Hyprland, Sway...).

**Arch (and Arch-based distros):**

1. Install the build tools:

   ```bash
   sudo pacman -S --needed git base-devel
   ```

2. Download ReTweak:

   ```bash
   git clone https://github.com/SpaceJamp/ReTweak.git
   ```

   While the repository is private, git asks you to sign in: use your GitHub name and a
   [personal access token](https://github.com/settings/tokens) as the password.

3. Build and install it (this also installs .NET, and asks for your password):

   ```bash
   cd ReTweak/linux/arch && makepkg -si
   ```

4. Open **ReTweak** from your app menu (or type `retweak`). It asks to turn on the ReTweak service: click
   **Turn on** and enter your password. That's it: the service controls the fans and power from now on, even after a
   reboot or with the window closed, and it follows the settings you change in the window.

**To update:** in the `ReTweak` folder, run `git pull`, then step 3 again.

**To uninstall:**

```bash
sudo systemctl disable --now retweak && sudo pacman -R retweak
```

**Optional:**
- **ASUS cards with Power Detector+** (the per-pin connector readings): run these once.

  ```bash
  sudo modprobe i2c-dev
  echo i2c-dev | sudo tee /etc/modules-load.d/i2c-dev.conf
  ```

- **RTX 50 hotspot:** a small kernel module, see [linux/retweak-hotspot](linux/retweak-hotspot).

<details>
<summary><b>Other distros (AppImage)</b></summary>

One AppImage holds the window and the CLI. Build it with the .NET 10 SDK and
[appimagetool](https://github.com/AppImage/appimagetool/releases) on your PATH:

```bash
tools/make-appimage.sh   # artifacts/appimage/ReTweak-x86_64.AppImage
```

```bash
./ReTweak-x86_64.AppImage                # the window
./ReTweak-x86_64.AppImage cli            # the CLI as your user: a snapshot; add --fans, --settings...
./ReTweak-x86_64.AppImage cli --simulate
```

An AppImage needs FUSE, which desktop installs have; without it, add `--appimage-extract-and-run`. Fans and power need
root: don't `sudo` the AppImage where it sits, since anything running as you can replace a file you own. Unpack it
instead (`./ReTweak-x86_64.AppImage --appimage-extract`, then copy `squashfs-root/usr/bin` to `/opt/retweak` as root) and
use `/opt/retweak/ReTweak.Cli` or the [service](#linux-details). The service also hands the fans back when it stops, and
that shouldn't depend on mounting an image. Or build the two programs yourself with `dotnet publish src/ReTweak.App` and
`dotnet publish src/ReTweak.Cli` (`-c Release -r linux-x64 --self-contained`).

</details>

The window needs Wayland (no X11 or XWayland). Without it (an X11 session, a console, or WSL) it says so and exits, and
the CLI does everything except the window. See [Linux details](#linux-details) for how the service works.

## Fan control

Four modes, on the dashboard and in Settings:

- **Auto** (default): ReTweak's own controller, below.
- **Driver:** the card's own curve. The **safety net** leaves the driver in charge and only steps in when the hotspot or
  memory gets too hot, or the hotspot runs far ahead of the core (poor cooler contact). You can turn it off.
- **Fixed:** one speed.
- **Curve:** 5 points; drag them on the dashboard or pick Quiet / Balanced / Performance. It can follow the core,
  hotspot, memory or the hottest of them. Speed changes are ramped and the temperature averaged, so the fans don't step
  on short spikes. Optional 0 RPM below a temperature you choose.

Every mode that writes goes to full speed at a core, hotspot or memory **failsafe** (88 / 105 / 100 °C by default),
and at the memory-chip and VRM limits (105 °C each, with PawnIO).

### Auto

Auto works out what you're doing (idle, desktop, video, gaming, rendering/AI/encoding) from GPU, video-engine and
memory load, how power swings, and the program in front. Each activity has a target (60-70 °C hotspot by default,
each with its own tuning: Quiet, Balanced or Tight) under an **80 °C hotspot ceiling**. A game stays a game through
loading screens, menus and alt-tabs: it drops to Desktop a minute after the game was last seen (a video still counts as
Video at once).

**Auto style: Curve** (the default from November 2026; Settings → Auto → Auto style, or `--set Fans.SmartStyle Target`
for the controller below):

- Each activity has its own **learned fan curve** on Auto's input: 10 points from 45 °C to the **top point** (72 °C by default,
  every 3 °C), starting at 30 33 37 42 48 55 63 72 86 100 %. The top point is yours, never learned: Settings → Auto → "Auto
  curve: top point" (60-90 °C) and "fan at the top point" (100 % by default), which also caps the curve below it. The limits
  can still push the fans higher and the failsafes go to 100 %. A new top reshapes the learned curves onto the new spacing
  instead of resetting them. The curve never falls as the temperature rises.
- The curve reads the input smoothed over 15 s; the fans move only once the curve's answer is 5 % or more away, at up to
  5 %/s up and 1.5 %/s down. Steady load gives steady fans.
- **It learns:** after 3 minutes of steady load (one activity, power within ±5 %), it compares the average with the
  activity's target. More than 2 °C under: the two points around that temperature go down 2 % and each point further out
  half as much (quieter). More than 1 °C over: up 3 % the same way (cooler). No learning while a failsafe, the ceiling or a
  memory, memory-chip or VRM limit is pushing the fans, at the minimum fan speed, or without a hotspot reading (then the
  core plus 4 °C stands in).
- The ceiling, the failsafes and the memory, memory-chip and VRM limits still watch each sensor: when one is over its
  target, Auto's controller runs for it and the fans get the higher of that and the curve.
- **A curve per game:** a recognised game (on the Games list, in a game folder or a Steam library) learns its own curve
  from the default while it's busy, on Gaming's target and limits. Its lobbies stay on Desktop's curve, and games found
  only by load or fullscreen share Gaming's. They're saved as `game:<name>` in `fan-curves.json`.
- The dashboard shows the activity's (or the game's) curve, the target (dashed) and where the card is now. The curves are kept per GPU
  in `fan-curves.json` next to `airflow.json`; **Reset what Auto learned** resets them too, and so does changing Auto's
  input (hotspot or average), since a curve learned on one runs a few °C off on the other.
- To fine-tune: the diagnostic log (Events or more) has a **curve minute** a minute (the curve, fan average and changes,
  input against target, how long a limit was over its target, and every reason a window couldn't learn) and a **curve learned** /
  **curve kept** line per window. `ReTweak.Cli --curve-report` sums them up per activity and game.

**Auto style: Target** (Auto until 2026-11) holds each activity's target with the controller described below.

- **A power limit per activity** (optional; Settings → Auto, or `--set Fans.Activities.Desktop.PowerLimitPercent 70`):
  while you're doing that, the card runs at that limit, so it draws less (and runs cooler) when it doesn't need the
  power. Empty means your own limit. Only Auto knows the activity, so only Auto applies them; power cuts still come
  first, and exiting ReTweak gives your own limit back. The dashboard's power tile names the activity whose limit is on.
- **Import a GPU Tweak III fan curve** (Settings → Fan control → Curve → Import from GPU Tweak III…, or
  `--import-gputweak <profile.xml>`): reads a GT III profile export's fan curve (fan 1 and fan 2 at the higher speed per
  point, by core temperature) into the Curve. Only the fan curve: never its clocks or voltage curve. The fan mode stays
  as it is; choose Curve to use it.
- **Settings export/import** (Settings → Settings file, or `--export-settings <file>` / `--import-settings <file>`):
  a backup, or your settings on another PC, Windows or Linux. An import is checked first and refused whole if any
  part is out of range, or over 1 MB; this PC's accepted disclaimer, Linux service prompt, log folder, diagnostics level
  and game folders stay. A settings file that can't be read isn't exported (defaults would wipe yours when restored).
- **Efficiency** on the board power tile: core clock per 100 W under load over the last minute (seconds under 50 % load
  left out), and the energy the card used this session. An undervolt raises the first: a higher clock at the same
  power, or the same clock at less.
- **An undervolt cap per activity** (optional; Settings → Auto, with the undervolt on): the same rule for the undervolt's
  clock cap, say a lower cap on the desktop and for video and yours in games. Empty means your own cap. Like your own
  cap, the one in force stays set after
  ReTweak exits, until ReTweak sets another, you turn the undervolt off, or the PC restarts.
- **Every sensor votes** against its own limit: the hotspot and its 4 sensors, core, memory or each memory chip, ASUS
  VRMs. The one closest to its limit sets the speed.
- **Games:** a game in front always counts as Gaming, even in a lobby, if it's on your games list (Roblox by default),
  runs from a Steam library, or runs from a game folder (`C:\Games` by default; Settings → Auto → Add folder). While it's
  that light, Auto runs it on the Desktop settings when they're cooler. It turns busy the moment it reaches 45 % GPU load
  or 30 % of the power limit (so a game drawing real power counts even at low load), and light again only after a
  minute under 35 % load and 22 % of the limit, so a game alternating busy and calm scenes stays busy.
- **Games on Linux:** Wayland doesn't say which window is in front, so there a Steam game counts while it's running at
  all, even minimized, and it outranks video and renders: any process started from a `steamapps/common` folder, native
  or through Proton (Proton and the Steam runtime themselves don't count). The games list and game folders are Windows-only.
- **Steady speed:** Auto holds a speed through the temperature's normal wobble and moves once the change needed is 5 %
  or more.
- **Look-ahead:** a rising load is projected a few seconds ahead (per activity; off for idle, desktop and video). On the
  light profiles (idle, desktop, video, a light game) the load estimate follows power averaged over about 20 s instead,
  so a few seconds' burst doesn't swing the fans.
- **Learning:** Auto learns how much airflow your card needs at each power level, per GPU.
- **Learned thermal model (experimental, off by default; Settings → Auto → Advanced, or `--set Fans.SmartLearnedModel true`):** Auto
  also fits a small physical model of your card while it runs: how fast power heats it and how much the fans cool it,
  relative to the room, with cooling growing faster than the fan % (fan^1.5, fixed; recursive least squares, older readings
  fading over minutes). It answers "what fan holds this
  target at this power" for any target, and eases that in over 2 minutes as a correction to the airflow table, which keeps
  the fast parts (look-ahead, holds through dips). Where the model is off (it reads warm at gaming power on a bursty game),
  a slow correction per power level learns from the temperature itself, down while under target and twice as fast up
  while over it (`airflow-residual.json`). **Reset what Auto learned** (Settings → Auto) forgets the table, the model and
  its correction, for a new cooler, a repaste or a new case; they relearn as Auto runs. It learns whenever Auto drives the fans, and at Auto's 0 RPM too once
  every fan reads 0 RPM (that's where it learns how the card cools with no fan). It starts after about 3 minutes of use
  and is kept between sessions, per GPU, in `thermal.json` next to `airflow.json`, saved every 10 minutes and when
  ReTweak exits (a reboot can end it without the exit). Once it's trusted, the dashboard shows what it says your fans need
  at the current load, for the target and 5 °C above it, so you can pick targets by noise. It also shows how far off the model is: the average gap between the temperature it predicts and the real one over
  the last 30 steady minutes (a minute whose peak stays within 2 °C of its average), and whether it reads warm or cool. In simulation it held a game's
  target ~2.4 °C closer on average with no more fan changes; on bursty light loads the fans move more. The Debug log's
  `model` fields show what it predicts.
- **0 RPM (optional):** at light load (idle, desktop, video, a listed game while it's light like a lobby, under 25 % power averaged over 5 s) and below a temperature you choose,
  the driver gets the fans so they can stop. They come back 5 °C higher (Settings → Auto, or `--set Fans.SmartIdleStopGapC 3`), or once that averaged power passes 30 % (a one-second spike doesn't count), and then run at least a minute. The temperature is
  Auto's input: the hotspot, or the core/hotspot average if Auto holds that (a few °C below the hotspot tile); 8 °C lower on
  the core when there's no hotspot reading; the dashboard
  shades the 0 RPM zone on that scale, up to the back-on temperature while the fans are stopped.

With PawnIO (Windows) or the kernel module (Linux), Auto also sees the hotspot and per-chip memory temperatures.

### What ReTweak writes

Monitoring is read-only. ReTweak writes fan speeds (always in Auto, Fixed and Curve; in Driver only when the safety net
steps in), the power limit and the clock offsets you set. All of these need administrator rights (root on Linux); on Windows the dashboard
offers *Restart as administrator*, and Start with Windows starts it elevated.
After sleep (a gap of more than 30 s between its once-a-second checks) ReTweak writes the power limit and clock offsets
again, in case the driver put its defaults back; during a power cut it writes the cut again instead.

- Switching to Driver, exiting, losing the temperature reading for 3 s or a failed write hands the fans back to the
  driver's own curve.
- **Fan watchdog:** a manual fan speed outlives the program that set it. The elevated ReTweak starts a small copy of
  itself (`--fan-watchdog`) that waits for it; if ReTweak is killed, crashes or hangs for 15 s, the watchdog hands every
  fan back to the driver's curve. `ReTweak.Cli --fan auto` does the same by hand.
- **Emergency power cut:** if the fans are already at full speed and a sensor stays at its failsafe for 10 s, ReTweak
  lowers the power limit to the driver's minimum (with a notification) and gives your limit back after 60 s without a
  failsafe. The card's firmware still throttles near its limit; this acts earlier, at your failsafe temperatures.
- **Connector power cut** (optional, off by default; Settings → Power, or `--set ConnectorPowerCut true`): on cards
  with ASUS Power Detector+, a **critical** connector alert (a pin over its current, current imbalance, pin voltages
  diverging, or a pin's voltage too low) cuts the power limit to the driver's minimum with a notification, and gives
  your limit back once the pins have been normal for 60 s. Less current is the only thing that helps a pin that's
  overloaded or making poor contact. It's the idea behind MSI's GPU Safeguard+ (which measures in MSI power supplies and
  drops to 75 %), from the card's own pin readings instead. With both cuts on, your limit comes back when neither is.
- **No overclocking.** The clock offsets (Settings → Clocks, or `--set CoreClockOffsetMhz -100` /
  `--set MemoryClockOffsetMhz -500`) shift the core and memory clocks at full performance through NVML, without
  touching voltage, and only down: core -1000 to 0, memory -2000 to 0, clamped to your card's range. 0 leaves the card
  alone. The memory clock ReTweak shows is the effective rate, as GPU Tweak III shows it (twice what NVML reports), so it
  moves by the memory offset: -200 shows as 200 MHz lower. ReTweak sets them each time it starts, and they stay set after it exits: to remove them, set 0 in Settings
  while ReTweak runs, or reboot.
- **Undervolt** (off until you turn it on: Settings → Clocks, or `--set UndervoltEnabled true` and
  `--set CoreClockCapMhz 2700`): caps the core clock (NVML's locked clocks, from the card's lowest clock up to the cap,
  never above its own top clock: 3090 MHz on an RTX 5080), and only then lets the core offset go positive, up to +1000.
  The offset lifts the voltage-frequency curve, so the card reaches the cap at a lower voltage; the cap stops it going
  faster. Less voltage means less heat and power at about the same clock, and ReTweak still never sets a voltage: the
  driver picks it. So it's never an overclock, not even for a moment: the cap is set before a positive offset and only
  removed after the offset is back to 0 or below, and a positive offset isn't written at all if the cap couldn't be set.
  Like the offsets, the cap stays set after ReTweak exits, until you turn the undervolt off or reboot. Start with a cap a
  little under your usual game clock and the offset at 0, then raise the offset in small steps: too much crashes games
  or the driver. The dashboard shows the cap ReTweak (or the Linux service) has actually set; NVML can't read it back.

ReTweak never changes voltages.

## GPU hotspot

RTX 50 drivers no longer report the GPU hotspot to applications. The value is still in the GPU's temperature
registers, but only kernel drivers may read those, so every tool that shows it (HWMonitor, HWiNFO,
LibreHardwareMonitor) uses one.

**Windows: [PawnIO](https://pawnio.eu/).**
- **Optional.** Without it, the hotspot tile says what's missing and everything else works.
- **Open source and signed.** The official build only loads signed modules. ReTweak loads one: PawnIO's own NVIDIA
  module (LGPL-2.1, bundled unmodified in `src/ReTweak.Core/PawnIo`), which can only read a 24-byte block of
  temperature registers (`0xAD0A90`) on GB202-GB207 GPUs.
- **Needs administrator rights.** Install PawnIO from [pawnio.eu](https://pawnio.eu/) and run ReTweak as administrator.

**Linux:** the read-only kernel module in [linux/retweak-hotspot](linux/retweak-hotspot) (DKMS; Arch and Fedora steps
included) gives the hotspot and memory-chip temperatures. Without it, ReTweak as root tries to map the registers itself,
which most distro kernels block. The RTX 30/40 hotspot isn't read on Linux yet.

How the register was found: [docs/power-detector.md](docs/power-detector.md#hotspot-on-rtx-50-2026-10-19).

## Linux details

The CLI runs on Linux through NVML: monitoring, `--fans`, `--fan`, and `--run`, which runs the app's control loop
headless with your saved settings (fans, power limit, emergency cut, alerts). Writing needs root.

- **Start at boot:** [linux/retweak.service](linux/retweak.service) runs `--run` as a systemd service and hands the fans
  back to the driver however it stops.
- **Its settings:** turned on from the window, the service follows the window's settings file (checked every 5 s), so
  whatever you change in the window reaches it. Which file is kept in `/root/.local/share/ReTweak/service-owner`, which
  only root can write; a file reached through a symlink is refused. Turned on by hand, it uses root's own
  `/root/.local/share/ReTweak/settings.json` (a Windows `settings.json` works as is): `sudo retweak-cli --settings` shows
  them and `--set` changes one, checked like the Settings window (`--set PowerLimitPercent 85`, `--set Fans.Mode Smart`,
  `--set Fans.Activities.Gaming.TargetHotspotC 65`); restart the service to apply. To make a hand-started service follow
  the window instead: `echo ~/.local/share/ReTweak/settings.json | sudo tee /root/.local/share/ReTweak/service-owner`.
- **What it's doing:** the service writes its status to `/run/retweak/status.json` every second, and the window's fan
  card shows it ("The ReTweak service controls the fans: ..."). Its connector alerts (the pins are read as root, so only
  the service sees them) show on the dashboard and as desktop notifications, like the window's own temperature alerts.
- **One controller:** the service, `--run` and `--fan` take a lock on root's `/run/retweak-control.lock`, so a second one is
  refused, from any shell. The kernel frees it however the holder ends.
- **The window** (Avalonia, the same as on Windows) monitors as your user, with settings in
  `~/.local/share/ReTweak`. It has a tray icon when your desktop has a tray (KDE, or GNOME with the AppIndicator
  extension; Wayland can't place the styled menu, so the tray uses your desktop's own menu), desktop notifications for
  warnings and critical alerts, and *Open ReTweak when you log in* in Settings (an entry in `~/.config/autostart`).
- **Connector pins (ASUS Power Detector+):** read as root through the nvidia driver's I2C bus. Load i2c-dev once and at
  every boot: `sudo modprobe i2c-dev` and `echo i2c-dev | sudo tee /etc/modules-load.d/i2c-dev.conf`. The snapshot says
  where the chip was found, or why not.
- **Diagnostic log:** `--debug`, or `--set DiagnosticsLevel Info` (or `Debug`, `Trace`). As root it goes to
  `/var/log/retweak`, as your user to `~/.local/share/ReTweak/diagnostics`; see [Diagnostic log](#diagnostic-log)
  for how to read it. `ReTweak.Cli --diagnostics-bundle` zips it all up, like the app's "Save diagnostics".

## Diagnostic log

Settings → Diagnostics turns on a detailed log (or start the app or CLI with `--debug` for one run at full detail).
Files are JSON lines (`diag-<date>-<time>-<pid>.jsonl`, one object per line with `t`, `lvl`, `cat`, `msg` and
`data`), 10 MB each, the newest 100 MB kept, written from a background thread. They go to:

| | As administrator / root | As your user |
|---|---|---|
| Windows | `%ProgramData%\ReTweak\diagnostics` (only administrators can change it; everyone can read it) | `%LocalAppData%\ReTweak\diagnostics` |
| Linux | `/var/log/retweak` | `~/.local/share/ReTweak/diagnostics` (`$XDG_DATA_HOME/ReTweak/diagnostics` if set) |

To watch one live on Linux, or pick out the fan summaries and activity changes (`jq` needed for the second):

```bash
tail -f "$(ls -t ~/.local/share/ReTweak/diagnostics/diag-*.jsonl | head -n 1)"
jq -c 'select(.msg=="minute" or .msg=="activity changed" or .msg=="game profile changed")' ~/.local/share/ReTweak/diagnostics/diag-*.jsonl
```

Use `/var/log/retweak` (with `sudo`) instead when ReTweak runs as root.

| Level | Adds |
|---|---|
| Events | startup environment (driver, GPU, PawnIO, admin, other fan tools running), settings changes, alerts raised and cleared, fan mode and activity changes, a game switching between light and busy, a fan summary every minute (activity, target, fan % average, highest and lowest, how often and how far the fans moved, each fan's average RPM, temperatures, the share of the minute each reason held the clocks back, the PCIe retry counter, the energy used, the three programs using the GPU most), a **connector minute** (highest pin current and which pin, lowest pin voltage and which pin, worst imbalance and pin-voltage spread under load, average and highest watts: a cable getting worse shows here before any alert), a **model minute** when Auto's thermal model has readings (on or off, trusted, room estimate, the fan it says the target needs against the fan used over the minute with 0 RPM seconds as 0 %, and the temperature it predicts at that fan against the real one, and how far off it is over the last 30 steady minutes), the **energy** of the whole session when ReTweak exits, **NVIDIA driver errors** with the clock offsets, power limit and readings at the time (Windows: the System event log's nvlddmkm and display-reset events, checked every minute, the first check also the last day's;           **Linux**: NVML's Xid events), PCIe link errors when the retry counter rises, how long each tray menu took to open (Windows), errors and crashes with stack traces |
| Detailed | every sensor snapshot (all temperatures, clocks and what holds them back, load, power, fans in % and RPM, PCIe retries), every connector frame, every fan-controller decision with its internal terms, driver-call timing (count, mean, p95, max, failures per NVML / NVAPI / I2C / PawnIO call every 10 s, plus any slow or failed call) |
| Everything | raw hotspot register reads at 10 Hz |

**Save diagnostics to Desktop** zips the logs, settings, the latest connector CSVs, an environment summary and (Windows)
the security check, ready to attach to an issue. Without the window (the Linux service, a terminal):
`ReTweak.Cli --diagnostics-bundle [folder]`, to the Desktop or your home folder by default. Run it with `sudo` to
include the service's logs (`/var/log/retweak`) and the settings it runs on (the window's, when it follows them); the
zip then lands in root's home, or give a folder under it.

## Running as administrator safely (Windows)

The elevated ReTweak never lets files or registry keys your normal account controls redirect it. It doesn't follow
junctions or symlinks in folders it writes to (settings, learned airflow, logs), only writes CSV logs and the
diagnostics zip inside your profile, keeps its diagnostic log in an admin-only folder, starts `explorer.exe` and
`schtasks.exe` by full path without ShellExecute, and checks that a newly registered logon task really runs ReTweak.
While it writes in your profile it holds every folder on the way open, so none can be swapped for a junction mid-write.
Its own driver calls (`nvml.dll`, `nvapi64.dll`) load from System32 only; the installed copy's other files sit in Program
Files, where only administrators can change them. .NET startup hooks are off.

`ReTweak.Cli --hold-test`, run as administrator, checks the folder holds on your PC: held folders can't be renamed, and
junctions and folders outside your profile are refused.

**Security check** (Settings → Security, or `ReTweak.Cli --security-check`, also in the diagnostics zip): a read-only
audit of ReTweak's program folder (can your normal account change what the elevated logon task runs?), the bundled
PawnIO module's hash, the logon task, the PawnIO driver's signature, ReTweak's data folders, per-user registry entries
used by UAC-bypass malware, other risky hardware drivers (WinRing0, RTCore64, older ASUS AsIO/IOMap, with version and
whether loaded) and fan tools, environment variables that inject code into .NET programs (profilers, startup hooks,
DOTNET_ROOT), and Windows protections (UAC, Memory Integrity, the vulnerable driver blocklist, Secure Boot). Each item
says what it found and what to do about it.

### Start with Windows

Settings → *Start with Windows* registers a Task Scheduler task named `ReTweak` that runs `ReTweak.exe --minimized` at
logon for your account with highest privileges, so ReTweak starts elevated without a UAC prompt each time. It runs on
battery too. Creating or removing the task needs administrator rights once: if ReTweak isn't running as administrator,
Windows asks when you save. Check it with `schtasks /Query /TN ReTweak`. An installed copy moves a task that points at
another folder to itself. Only the installed copy (in Program Files) can be set to start with Windows: a copy in a folder
you own could be swapped by any program you run, and the task would start it as administrator with no prompt.

## Alert defaults

Tuned against a 400 W load test on an RTX 5080 Astral (see the docs). The sensor publishes new data about every
600 ms, which sets the alert latency.

| Condition | Warning | Critical | Latency |
|---|---|---|---|
| Pin current | 7.6 A | 9.5 A (pin rating) | ~1.8 s / ~1.2 s |
| Pin voltage | < 11.64 V or > 12.60 V | < 11.40 V | ~1.8 s / ~1.2 s |
| Pin-to-pin voltage spread (≥ 10 A load) | 40 mV | 100 mV | |
| Current imbalance (≥ 10 A load) | ×1.25 | ×1.70 | |
| Voltage falling / current rising | projected to hit critical within 5 s | | ~1.8 s after the trend starts |
| Sensor frozen or not responding | 10 s without new data (5 min under 10 A: an idle chip repeats itself for minutes) / 10 failed reads | | |
| GPU core temperature | 83 °C | 88 °C | ~3 s / ~2 s |
| Memory temperature | 90 °C | 100 °C | ~3 s / ~2 s |
| GPU hotspot (RTX 50) | 95 °C | 105 °C | ~3 s / ~2 s |
| Die spread (hotspot above the coolest sensor) | 40 °C | 50 °C | |
| Fan reads 0 RPM while set to 40 % or more (stopped, or a loose RPM-sensor wire) | yes | | ~10 s |
| Fan much slower: under half its sibling's RPM, both set alike at 40 % or more | yes | | ~30 s |

A healthy RTX 5080 shows a die spread of about 4 °C at idle and up to about 32 °C at full load. The hotspot thresholds
are placeholders until load-tested on this card.

## CLI

```bash
dotnet run --project src/ReTweak.Cli                      # snapshot of every GPU
dotnet run --project src/ReTweak.Cli -- --alerts --log logs/run.csv --duration 900
dotnet run --project src/ReTweak.Cli -- --replay logs/run.csv   # re-check a log against current alert rules
dotnet run --project src/ReTweak.Cli -- --curve-report          # Auto's learned curves, per activity, from the diagnostic logs
dotnet run --project src/ReTweak.Cli -- --simulate              # scripted scenarios, no hardware needed
dotnet run --project src/ReTweak.Cli -- --bench                 # sensor latency and noise
dotnet run --project src/ReTweak.Cli -- --fans                  # fan count, range, speeds
dotnet run --project src/ReTweak.Cli -- --fan smart             # Auto (or curve, or 60 = fixed 60%), admin; Ctrl+C restores
dotnet run --project src/ReTweak.Cli -- --fan auto              # hand the fans back to the driver
dotnet run --project src/ReTweak.Cli -- --run                   # the app's control loop, headless (the Linux service uses it)
dotnet run --project src/ReTweak.Cli -- --settings              # show the saved settings; --set <name> <value> changes one
python tools/analyze_load.py logs/run.csv
```

An option the CLI doesn't know (a typo) is refused with the list of all of them, and a flag where a value belongs
(`--replay --debug`) counts as a missing value. A command that fails exits with 1 (`--security-check`: 2 for a failed
check, 1 for a warning; `--fan` and `--run`: 3 before the disclaimer is accepted).

## Development

```bash
dotnet build
dotnet run --project src/ReTweak.App
```

Run from the build folder, the security check warns that the program folder is user-writable: expected for
development, but use the installed copy for Start with Windows.

Every pull request and push to `main` is built and runs the simulations (`--simulate`, no GPU needed) on Windows and
Arch Linux, in the official `archlinux` container with Arch's own .NET package
([.github/workflows/ci.yml](.github/workflows/ci.yml)).

| Path | What |
|---|---|
| `src/ReTweak.Core` | NVML/NVAPI interop, sensors, fan controller, alert engine, loggers |
| `src/ReTweak.App` | Avalonia dashboard (Windows, and Wayland on Linux), tray and notifications |
| `src/ReTweak.Cli` | Console readout, alerts, benchmark, simulations, log replay, the headless control loop |
| `linux/` | systemd service, Arch PKGBUILD and the hotspot kernel module |
| `tools/` | Windows installer, Linux AppImage builder, icon generator, load-test analysis |
| `research/` | Reverse-engineering scripts used to recover the sensor protocol |
| `docs/` | Protocol and measurement notes |

**Build number:** ReTweak has no version number, only a build number: the git commit count and the short commit hash,
stamped at build time (`Directory.Build.props`): `build <commits> (<hash>)`, with ", modified" when built with
uncommitted changes. Settings → About, `ReTweak.Cli --version` and the security check show it in full; the title bar
shortens it to `build <commits>` (`+` when modified). Every diagnostic log records `<commits>.<hash>` (`.dirty` when
modified), the diagnostics zip is named `ReTweak-diagnostics-b<commits>-<date>.zip`, and the Arch package's version is
`<commits>.g<hash>`.

## License

Copyright (c) 2026 SpaceJamp

ReTweak is licensed under the **Personal and Non-Commercial Use License (PNC-1.2)**: free to use, study, change and
share for personal, non-commercial use. Selling it, using it in or for a business, or using it to make money needs
written permission. Modified versions you share must stay under the same license, with their source and a credit:
"Based on software by SpaceJamp, licensed under PNC-1.2." Full terms: [LICENSE](LICENSE). For commercial licensing,
open an issue at https://github.com/SpaceJamp/ReTweak/issues. The app shows the license on the dashboard, in Settings →
License and in the first-run disclaimer; `ReTweak.Cli --license` prints it.

Not under PNC-1.2: the Linux kernel module (`linux/retweak-hotspot`) stays GPL-2.0, as the kernel requires, and PawnIO's
NVIDIA module (`src/ReTweak.Core/PawnIo`) is LGPL-2.1 ([its COPYING](src/ReTweak.Core/PawnIo/COPYING)). Releases
published before this license stay under GPL-3.0.

ReTweak is an independent project and is not affiliated with or endorsed by
ASUS or NVIDIA. "GPU Tweak", "ROG" and "Astral" are trademarks of ASUSTeK
Computer Inc.; NVIDIA, NVAPI and NVML are trademarks of NVIDIA Corporation.
