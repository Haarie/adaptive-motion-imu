# Motion auto-tune per car: design

Date: 2026-11-29 · plugin baseline 1.3.22 · rig: 4-corner nullCAT, SimHub limits 7°

## Intent
Haarie wants SimHub's motion effects set for **the most realistic feel per car**, without tuning by feel. The car drives laps
in AI mode; the plugin switches each platform effect on alone, measures it with the IMU against the car's real motion from
the game, and sets its slider. Every car gets its own setup.

"Realistic" here means (agreed):
1. **Proportional**: twice the g gives twice the cue, no clipping at the limits.
2. **The same cue per g for every car** (option A): 1 g braking gives the same seat pitch in every car, so a car that brakes
   harder also pitches more, as in reality. The scale is set by the most demanding car.

## Goals
- A **Tune** tab: pick nothing, just start; the plugin tunes the car currently loaded (game data: car + track).
- Isolation runs for the six **Main platform** effects: Pitch, Roll, Surge to pitch, Sway to roll, Heave,
  Rear traction loss to roll.
- Per effect: measure the seat response per unit of game input, set the effect's intensity so it matches the common target.
- Store the result per car; apply it automatically when that car is loaded.
- Never leave SimHub's profile in a test state: save before, restore after, recover after a crash.

## Non-goals (now)
- Haptics (suspension, rumble strips, ABS, engine…): the IMU only sees them as vibration; later.
- Driving the AI itself or controlling the game: Haarie starts an AI session (or "AI drives for me") himself.
- Games other than those SimHub reports car/track for (works for any, tested on Assetto Corsa).

## Anti-goals
- A tune that clips: an effect that pushes the platform into its limits/overflow is a failure even if "on target".
- Changing SimHub's profile permanently without a way back.
- Tuning while the closed loop softens the motion (the measurement would include the plugin's own correction).

## Constraints (facts)
- SimHub Motion API (`http://127.0.0.1:8888/api/Motion/…`, GET requests that change state):
  `ProfileDetails` (effects, EffectInstanceId, ScalingRanges with RangeId and bounds, gains), `SetEffectIsolated/{id}/{bool}`,
  `DisableAllEffectIsolations`, `SetEffectMotionStrength/{id}/{RangeId}/{pct}` (Easy-mode intensity, 100 % = SimHub default),
  `SetEffectGain/{id}/{pct}`, `EffectsActivity/{since}` (per effect per 100 ms: Contribution 0-1, Overflow %).
- SimHub profiles are **per game, not per car**: per-car values live in the plugin and are written into the active profile
  through the API when the car changes.
- Game data available in the plugin: speed, gear, AccelerationSurge/Sway/Heave (m/s²), car model, track; car body
  orientation (OrientationPitch/Roll) and yaw rate from SimHub's GameData (to be read like the other fields).
- IMU: seat pitch/roll (0.05° residual vs command in recent logs), cue accelerations; ~70 ms rig delay.
- Rig: SimHub limits ±7° pitch/roll; mechanical max 9.09° pitch, 16.9° roll; soft limiter 15 % in SimHub on pitch/roll.

## Approaches considered
1. **Isolation runs**, one effect at a time: clean signal, ~20-30 min AI laps per car.
2. **One session, separated afterwards** with EffectsActivity + regression: ~5 min, but braking moves Pitch and Surge to
   pitch together, so the split is unreliable.
3. **Hybrid: isolation for the six platform effects, haptics later**. **Chosen** (Haarie): reliable, and the platform
   effects carry most of the realistic feel.

## How it works

### Per effect: input signal and measured response
| Effect | Game input (x) | Measured on the seat (y) |
|---|---|---|
| Surge to pitch | longitudinal acceleration (g) | seat pitch (°) |
| Sway to roll | lateral acceleration (g) | seat roll (°) |
| Pitch | car body pitch (°) | seat pitch (°) |
| Roll | car body roll (°) | seat roll (°) |
| Heave | vertical acceleration (g) | seat heave cue (g) (IMU vertical) |
| Rear traction loss to roll | rear slip / yaw-rate error (game) | seat roll (°) |

Gain of an effect = slope of y over x, lag-compensated by the measured rig delay, at the current intensity. *(My call:)* fit
only samples where the seat is between 25 % and 80 % of the limit: below that the signal is noise, above it SimHub's soft
limiter (15 %) and the closed-loop knee bend the curve. SimHub's intensity is close to linear, so the new intensity =
current × target / measured gain; one correction lap confirms it (iterate once more if off by > 5 %).

### Targets (the "same cue per g")
- A **target table** with one value per effect, shared by all cars, e.g. Surge to pitch 4.0 °/g, Sway to roll 3.0 °/g,
  Pitch 1.0 °/°, Roll 1.0 °/°, Heave 0.25 g/g, Traction loss 1.0 °/unit. *(Starting values: builder's call, see below.)*
- **Scaled by the most demanding car**: after a tune, if that car's combined platform demand would exceed 85 % of the limits
  (the closed loop's knee) or show Overflow, the plugin proposes lowering the whole target table (all cars) by the factor
  needed, and re-applying it to the cars already tuned (intensities scale linearly, no new laps).

### A tune run
1. Haarie may sit in the rig during the run *(my call)*: it is normal driving motion, capped by SimHub's limits and the
   plugin's hard trip; the safety rule "nobody in the rig" stays for the verification test only.
   Preconditions: game running with a car loaded; rig verified; nullCAT online; SimHub Motion API reachable; closed loop
   temporarily set to pass-through (gains 1.0) during the run.
2. Save the current profile values (all six effects: enabled, isolated, intensity per RangeId, gain) to the plugin settings
   with a "tune in progress" flag.
3. For each effect: isolate it (`SetEffectIsolated` true), wait for 2 laps (lap counter from the game; 3 min when laps are not reported) *(my call)* of AI
   driving, collect samples, compute the gain, set the intensity, 1 confirmation lap, next effect.
   Skip an effect whose input never gets large enough (e.g. no kerbs/traction loss): keep its current value, report it.
4. `DisableAllEffectIsolations`, restore the other settings, store the result as the car's setup, clear the flag.
5. Show a report: per effect measured gain before/after, new intensity, the car's peak demand vs the limits.

### Applying per car
On car change (or plugin start with a car loaded): if the car has a setup, write its six intensities into the active profile;
if not, write back the profile's own values (saved the first time the plugin changed anything). A small badge
"TUNED: <car>" / "NOT TUNED" in the live view.

### Recovery
Plugin start with the "tune in progress" flag set: restore the saved profile values and disable all isolations, then report.
Stop button at any time does the same. SimHub restarting mid-tune leaves isolation on in SimHub's profile: the recovery
covers that.

### UI: Tune tab
- Car/track, AI hint ("start an AI session: the plugin does the rest"), Start / Stop.
- Progress: current effect, lap/time left, live slope estimate, samples collected.
- Table of the car's setup and the target table (editable, with "apply to all tuned cars").
- List of tuned cars (date, track, re-tune, delete).

## Left to the builder
- Starting values of the target table (use the Lotus/E30 logs at Zolder/Spa: pick targets that put the most demanding
  logged car at ~85 % of 7° in its hardest braking and cornering).
- Exact traction-loss input signal (which game field is most robust in AC).
- Which RangeId per effect to use (from ProfileDetails ScalingRanges; usually "ScalingRange").
- Robust fit method and minimum sample criteria.
- Whether to use SetEffectMotionStrength (intensity) or SetEffectGain when an intensity bound is reached.
