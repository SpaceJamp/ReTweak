# Auto: a learned fan curve

Date: 2026-11-09. Status: design, for review.

## Why

Auto today chases a temperature target with a PI controller on top of a learned power-to-fan estimate. In games that
pumps and runs loud. Frostpunk on 2026-11-09, steady 250-270 W, 68 heavy minutes in the log:

- the fans changed speed 12-27 times a minute, travelling 92-178 % a minute, between 30 % and 100 % inside one minute;
- the minute fan average was 62-79 % (median 70 %, p90 83 %);
- hotspot 66-70 °C average (peaks 69-76 °C) against the Gaming target of 65 °C on Auto's input.

Power was steady while the fans swung: the controller oscillates around a tight target.

Goal: fewer fan changes and lower fan speeds in games, by driving the fans from a fan curve that learns, per
activity, how much fan the card needs.

## What you asked for

- Auto runs on a fan curve that adjusts itself to keep the fan noise down.
- 100 % fan at 72 °C on Auto's input (this PC steers by the average of core and hotspot: about 76 °C hotspot, since
  the hotspot ran 4.2 °C above the average in Frostpunk).
- Gaming aims for 68 °C on Auto's input (about 72 °C hotspot).
- Curve points from 45 °C to 72 °C, every 3 °C (10 points), with the percentages spread out.

Assumed, not said: the 78 °C hotspot ceiling, the failsafes, the power cuts and 0 RPM work as today; the other
activities keep their targets.

## Behaviour

### The curve

Every activity (Idle, Desktop, Video, Gaming, Compute) has its own curve on the same 10 temperatures of Auto's input:

| °C    | 45 | 48 | 51 | 54 | 57 | 60 | 63 | 66 | 69 | 72  |
|-------|----|----|----|----|----|----|----|----|----|-----|
| Fan % | 30 | 33 | 37 | 42 | 48 | 55 | 63 | 72 | 86 | 100 |

That's the starting curve for every activity. Between points the fan % is linear. Below 45 °C it's the first point;
at and above 72 °C it's 100 %. The 72 °C point is pinned at 100 % and never learns. Every point is kept inside the
driver's range (30-100 % on this card), and the curve never falls as the temperature rises.

### Steady fans

- The curve reads Auto's input smoothed over about 15 s (an exponential average, τ = 15 s), not the 1-2 s Auto uses now.
- The fans move only when the curve's answer is 5 % or more away from the speed they hold (Auto's existing
  output hold, `FanController.Holds`, which already lets the demand through at the ends of the range).
- Ramps: up at most 5 %/s, down at most 1.5 %/s.

### Self-tuning

A tuning step runs after 3 minutes of steady load in one activity: board power within ±5 % of its 3-minute average,
the same activity throughout, and none of the exclusions below. It compares the 3-minute average of the smoothed
input (T) with the activity's target:

- T more than 2 °C under target: the curve goes down, by up to 2 % (quieter).
- T more than 1 °C over target: the curve goes up, by up to 3 % (cooler).
- Otherwise nothing changes.

Every point learns, the nearest most: the two points either side of T (the point at or below T and the next one
above; T = 64 °C: the 63 and 66 °C points) move the full step, and each point further out moves half as much as its
neighbour nearer T (3 °C further: half, 6 °C: a quarter, and so on). Below 45 °C the 45 °C point is the nearest; at
69 °C or above, the 69 °C point. The 72 °C point is pinned and never moves. Points are kept as decimals, so the small
moves far out add up; the chart and the log show them rounded.

After a step, points are clamped to the driver range and made non-decreasing (a point below a raised one is
lowered no further than its neighbour; a point above a lowered one stays at least its neighbour). The 72 °C point
stays 100 %. A new 3-minute window starts after every step.

No tuning step while:

- a failsafe, the ceiling, or a memory, memory-chip or VRM limit is pushing the fans (see Safety);
- the fans sit at the driver minimum and T is under target (they can't go lower);
- the input has no hotspot (see Edge cases);
- Auto style is Target.

### Targets

Gaming's target in this PC's settings becomes 68 °C (from 65). The other activities keep theirs (Idle 40, Desktop 45,
Video 47, Compute 65 here). The code's defaults for new installs don't change.

### Safety (unchanged)

- Failsafes: 100 % at once, as now.
- The hotspot ceiling (78 °C) and the memory, memory-chip and VRM limits keep their votes. When any of them is over
  its own target, Auto's existing vote-and-PI path runs as today and the fans get the higher of that and the curve:
  a limit can add fan above the curve, never take it below.
- Power cuts, the fan watchdog and 0 RPM at idle (SmartIdleStop) work as today.

## Where it lives

- `LearnedCurve` (new, ReTweak.Core): the 10 points of one activity; `PercentAt(tempC)`; `Learn(avgTempC, targetC)`
  applying one tuning step; clamping and the non-decreasing rule. No I/O, no clock.
- `FanController.Smart.cs`: in Curve style, `SmartTick` uses the curve of the active profile for the output, keeps its
  activity, votes, ceiling, failsafe and status stages, and runs the steady-window bookkeeping for tuning.
- Storage: `AirflowStore` saves the curves per GPU in `%LocalAppData%\ReTweak\fan-curves.json` (elevated: the same
  link-safe write as `airflow.json`), every 10 minutes and at exit, as the airflow table is. `ResetLearned` clears them.
- Settings: `FanOptions.SmartStyle` (new enum: `Curve`, default, and `Target`, today's Auto). Settings → Auto shows it;
  `--set Fans.SmartStyle Target` works as other enums do.
- Dashboard: in Auto with Curve style, the fan chart draws the active activity's learned curve and a dot at the
  current input and fan, as Curve mode draws its own curve.
- Log and report: see Diagnostics for fine-tuning below.
- Linux: all of it is in Core, so the service's `--run` gets it unchanged.

## Diagnostics for fine-tuning

Asked for on 2026-11-09 ("add diagnostics to help fine tune it"). All at the diagnostic log's Info level (Events),
except the per-tick detail at Debug.

- **Curve minute** (once a minute in Auto with Curve style, a new log event `"curve minute"`): activity, target,
  the active curve's 10 points (rounded to 0.1), input average and maximum, fan average, fan changes and total travel,
  ticks the 5 % hold kept the fans still, ticks a limit added fan above the curve (and which limit), seconds into the
  current tuning window, and how many ticks each reason blocked tuning: `unsteady power`, `activity changed`,
  `limit active`, `at minimum`, `no hotspot`, `failsafe`.
- **Tuning decision** at the end of every 3-minute window: `"curve learned"` when points moved (activity, step, window
  average, target, points before and after), or `"curve kept"` when the average was inside the band (average, target).
  A window cut short logs nothing; its reason shows in the next curve minute.
- **Debug tick**: the existing Smart tick object gains `curve` (demand from the curve, smoothed input, held or not,
  limit demand if any, window seconds).
- **Report**: `ReTweak.Cli --curve-report [folder]` reads the diagnostic logs (default: this user's diagnostics
  folder; the elevated app's is `%ProgramData%\ReTweak\diagnostics`) and prints per activity: minutes in Curve style,
  fan changes per minute, fan average, input average against target, minutes a limit added fan, tuning steps down/up
  and kept, the top blocking reasons, and the latest curve next to the starting curve. Read-only; works on Linux.

## Edge cases

- No hotspot reading: the input falls back to the core plus 4 °C (the core-to-average gap measured in Frostpunk was
  4.2 °C) and tuning pauses, so nothing is learned on the wrong scale.
- Activity switch: the new activity's curve applies through the normal ramps, no jump.
- `fan-curves.json` missing, unreadable or with a curve that breaks the rules (wrong count, out of range, falling):
  the starting curve is used for that activity, the problem is logged, nothing else is reset.
- Auto style Target: behaves exactly as Auto does now; all its existing checks keep passing.

## Testing

New `--simulate` checks, each run once against the code without what it tests and seen to fail:

1. Steady 260 W on the simulated card: after 5 minutes, at most one fan change a minute, and the input holds at
   66-70 °C.
2. Three steady minutes under target lower the curve: the two points around T by 2 %, the next ones out by 1 %,
   then 0.5 %, and 72 °C not at all; over target the same shape upwards with 3 %.
3. The 72 °C point stays 100 %, the curve never falls, every point stays in the driver range.
4. The ceiling still forces 100 %; a memory-chip limit adds fan above the curve.
5. No hotspot: input = core + 4 °C, and no tuning step.
6. Save and reload of `fan-curves.json`; a damaged file gives the starting curve for that activity.
7. `ResetLearned` clears the curves.

8. Curve minute: counts per blocking reason, hold ticks and limit ticks match a scripted run; `--curve-report` on a
   log written by that run prints the same counts.

Then the usual six-reviewer bug scan of the change, and a Frostpunk session on the RTX 5080 compared with today's
log: fan changes per minute (12-27 now), minute fan average (median 70 % now) and hotspot.

## Not in this change

- Editing the learned curve by hand, or a separate curve per game.
- Learning from noise (no microphone); "quieter" means lower and steadier fan %.
- Changing Curve mode (the user's own 5-point curve) or Driver mode.
