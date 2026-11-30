# What's new

## Build 386 (after build 370)

Found by reading a week of diagnostic logs from an RTX 5080 Astral on a new board. Every change has a simulation check
(`ReTweak.Cli --simulate`), except the window-only ones noted below.

### Auto fan control

- **0 RPM tells the truth.** When Auto hands the fans to the driver, the status now says what they're really doing:
  "fans stopped by the driver" or "the driver is still running the fans at 550 RPM".
- **0 RPM takes the fans back when the driver won't stop them.** If they're still turning 45 s after a handover, Auto
  takes them back onto its curve and only tries again at lower power.
- **Fewer short fan restarts.** After a 0 RPM stop the fans come back once the temperature has stayed at the back-on
  point for 10 s, not on the first second of a short burst (or at once 8 °C above it).
- **Faster on a sudden heavy load, calm on short bursts.** A rise of 8 °C that lasts 5 s is followed at once instead of
  over ~20 s; few-second bursts (local AI) stay smoothed.

### What Auto thinks you're doing

- **A "Why" line** under the fan status names the reason and the program doing the GPU work, in front or not.
- **Each program's own GPU share counts.** Heavy load is a game only when a game makes it, not the Windows desktop
  compositor and a browser. A game busy behind another window is still Gaming.
- **Local AI is Compute:** llama-server, koboldcpp, vllm, trtexec and Bionic, also in the background.
- **A glance at a video during a game stays Gaming;** a minute of video alone is Video.
- **Wallpaper Engine isn't a game** (wallpaper32/64 and its settings window).

### Readings and sleep

- **Impossible readings are refused:** the junk NVML returns during a driver update (a million watts) and a 0 °C core
  just after waking.
- **The clock cap is back within seconds after waking**, not 5 minutes later.
- **No false alarms around sleep:** no "connector sensor not responding" at each wake, no "fans may still be at
  ReTweak's speed" while asleep.
- **Alert pop-ups don't go quiet when the clock goes back** (daylight saving, a time sync).

### Window and installer

- **Manual fan control:** a switch and a live speed slider (30-100 %) on the dashboard and in the tray. Off returns to
  the mode before. Window code, not covered by the simulation.
- **The installer starts ReTweak through Start with Windows' task** when it has one, so it comes up on your own
  settings right away.
