# Motion auto-tune per car Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Tune tab that, while the AI drives, isolates SimHub's six platform effects one by one, measures each with the IMU against the car's game data, sets its intensity to a shared per-g target, and stores/applies the result per car.

**Architecture:** SimHub-independent logic in `Core/` (fit, targets, session state machine, per-car store, ProfileDetails parser) behind a small `IMotionProfileApi` interface, unit-tested with fakes; one HTTP client in `IO/` for SimHub's Motion API; wiring and UI in the plugin and a new `SettingsControl.Tune.cs`.

**Tech Stack:** C# / .NET Framework 4.8, WPF (code-built), SimHub plugin SDK; tests: `plugin/tools/check.sh` (Mono, `Tests/CoreTests.cs`); release: `plugin/tools/build_release.sh`.

**Spec:** `docs/superpowers/specs/2026-11-29-motion-auto-tune-design.md`

## Global Constraints
- Effects tuned (exact SimHub names): `Pitch`, `Roll`, `Surge to pitch`, `Sway to roll`, `Heave`, `Rear Traction loss to roll`. Haptics untouched.
- Same cue per g for every car: one shared `TargetTable`; per car only intensities are stored.
- Fit only samples where the seat is between 25 % and 80 % of the limit (pitch/roll), lag-compensated.
- Per effect: 2 laps (game `CompletedLaps`), or 180 s when laps don't advance; then 1 confirmation lap (or 90 s); re-correct once if off by > 5 %.
- Peak demand of a tuned car above 85 % of the limit (or any `Overflow`) → propose scaling the whole TargetTable for all cars.
- During a tune the closed loop is pass-through (gains 1.0, no transform).
- Before any profile change: back up all six effects (enabled, isolated, RangeId, intensity) with a `TuneInProgress` flag; Stop, crash recovery at start, or the end of the run restores isolation off and the backup's non-tuned values.
- SimHub Motion API base `http://127.0.0.1:8888/api/Motion/`; all calls are GET.
- Game accelerations from SimHub are in m/s²: divide by 9.81 for g.

## Review Focus
1. **SimHub Motion API not reachable / SimHub restarted mid-tune** → the session stops, nothing half-applied stays: isolation off, backup restored at the next reachable moment. (Task 3 test `Tune_ApiFailureMidRun_Aborts_AndRestores`, Task 6 recovery test.)
2. **Car changed or game closed mid-tune** → abort and restore; never store a setup under the wrong car. (Task 3 test `Tune_CarChange_Aborts`.)
3. **Effect with no input** (no traction loss, Heave on a smooth track) → skipped with its current value kept and reported, not set to a huge intensity from a near-zero slope. (Task 1 `Fit_TooFewSamples_ReturnsNull`, Task 3 `Tune_SkipsEffectWithoutInput`.)
4. **Inverted effect** (negative slope) → reported as "inverted", intensity not changed. (Task 2 `NewIntensity_NegativeSlope_ReturnsNull`.)
5. **Intensity outside SimHub's editable bounds** → clamped to the bound and reported "limited by SimHub's range". (Task 2 `NewIntensity_ClampsToBounds`.)

---

### Task 1: Effect response fit
**Files:** Create `Core/EffectFit.cs`; Test `Tests/CoreTests.cs`

**Interfaces:**
- Produces: `public sealed class FitResult { public double Slope; public double R2; public int N; }`
  `public static class EffectFit { public static FitResult Fit(double[] x, double[] y, double[] t, double lagSec, double yMin, double yMax, int minN = 300); }`
  — `x` game input, `y` seat response, `t` time (s), samples where `yMin ≤ |y| ≤ yMax` after shifting `y` back by `lagSec`; least-squares slope through the origin; null when fewer than `minN` samples or `R2 < 0.5`.

- [ ] Step 1: tests `Fit_RecoversSlopeWithLag` (y = 4·x delayed 0.07 s + noise 0.05 → Slope 4.0 ±0.1), `Fit_ExcludesSaturatedSamples` (y clipped at 6 with yMax 5.6 → slope still 4.0 ±0.15), `Fit_TooFewSamples_ReturnsNull` (100 samples → null).
- [ ] Step 2: run `bash plugin/tools/check.sh` → the three FAIL.
- [ ] Step 3: implement `EffectFit.Fit`.
- [ ] Step 4: run → PASS, all earlier tests still pass.
- [ ] Step 5: commit `Core: effect response fit`.

### Task 2: Targets and intensity math
**Files:** Create `Core/TuneTargets.cs`; Test `Tests/CoreTests.cs`

**Interfaces:**
- Produces: `public enum TuneEffect { Pitch, Roll, SurgeToPitch, SwayToRoll, Heave, TractionLossToRoll }`
  `public static class TuneEffects { public static string SimHubName(TuneEffect e); public static bool IsRoll(TuneEffect e); public static bool IsHeave(TuneEffect e); }`
  `public sealed class TargetTable { public Dictionary<TuneEffect,double> PerUnit; public static TargetTable Defaults(); public void Scale(double f); }`
  `public static class TuneMath { public static double? NewIntensity(double currentPct, double measuredSlope, double target, double minPct, double maxPct, out bool clamped); public static double ScaleFactorFor(double peakDemandFraction, double knee = 0.85); }`
- Defaults (starting values, refined in Task 8 from the logs): SurgeToPitch 4.0 °/g, SwayToRoll 3.0 °/g, Pitch 1.0 °/°, Roll 1.0 °/°, Heave 0.25 g/g, TractionLossToRoll 0.10 °/(°/s).

- [ ] Step 1: tests `NewIntensity_Linear` (current 60 %, slope 5.0, target 4.0 → 48), `NewIntensity_ClampsToBounds` (needs 260 %, max 200 → 200, clamped true), `NewIntensity_NegativeSlope_ReturnsNull`, `ScaleFactor_AboveKnee` (peak 0.95 → 0.85/0.95), `ScaleFactor_BelowKnee_IsOne`.
- [ ] Step 2: run → FAIL.  - [ ] Step 3: implement.  - [ ] Step 4: run → PASS.  - [ ] Step 5: commit `Core: tune targets and intensity math`.

### Task 3: Tune session state machine
**Files:** Create `Core/TuneSession.cs`; Test `Tests/CoreTests.cs`

**Interfaces:**
- Consumes: Task 1 `EffectFit`, Task 2 `TuneMath`, `TargetTable`, `TuneEffect`.
- Produces:
  `public interface IMotionProfileApi { ProfileSnapshot Read(); void SetIsolated(string effectId, bool on); void DisableAllIsolations(); void SetIntensity(string effectId, string rangeId, double pct); }` (throws on failure)
  `public sealed class EffectState { public string Name, EffectId, RangeId; public bool Enabled, Isolated; public double IntensityPct, MinPct, MaxPct; }`
  `public sealed class ProfileSnapshot { public List<EffectState> Effects; public EffectState Find(string name); }`
  `public sealed class TuneSample { public double T, InputX, SeatY, SeatLimit; public int Laps; public string Car; }`
  `public enum TunePhase { Idle, Measuring, Confirming, Done, Aborted }`
  `public sealed class EffectResult { public TuneEffect Effect; public double? SlopeBefore, SlopeAfter, IntensityBefore, IntensityAfter; public string Note; }`
  `public sealed class TuneSession { public TuneSession(IMotionProfileApi api, TargetTable targets, string car, double lagSec, double lapTimeoutSec = 180); public TunePhase Phase; public TuneEffect Current; public List<EffectResult> Results; public ProfileSnapshot Backup; public string AbortReason; public void Start(); public void Add(TuneSample s); public void Stop(string reason); }`
  — `Add` routes the sample to the current effect (input/seat chosen by the caller per `Current`), advances on laps/timeout, fits, sets intensity, confirms, next; `Stop`/abort → `DisableAllIsolations` + restore Backup intensities of untouched effects.

- [ ] Step 1: tests with a `FakeApi` (records calls, can throw): `Tune_RunsAllSixInOrder` (synthetic samples with slope 2× target → each intensity halved, Phase Done, isolation off at end), `Tune_SkipsEffectWithoutInput` (Heave samples all below 25 % → Note "no input", intensity unchanged), `Tune_CarChange_Aborts` (sample with another Car → Aborted, no results stored), `Tune_ApiFailureMidRun_Aborts_AndRestores` (SetIntensity throws on effect 3 → Aborted, DisableAllIsolations called), `Tune_ConfirmOffBy10Pct_CorrectsOnce`.
- [ ] Step 2: run → FAIL.  - [ ] Step 3: implement.  - [ ] Step 4: run → PASS.  - [ ] Step 5: commit `Core: tune session`.

### Task 4: SimHub Motion API client and ProfileDetails parser
**Files:** Create `Core/ProfileDetailsParser.cs`, `IO/SimHubMotionApi.cs`; Test `Tests/CoreTests.cs` + fixture `Tests/profile_details.json` (captured read-only from Haarie's SimHub `GET /api/Motion/ProfileDetails`)

**Interfaces:**
- Consumes: Task 3 `IMotionProfileApi`, `ProfileSnapshot`, `EffectState`.
- Produces: `public static class ProfileDetailsParser { public static ProfileSnapshot Parse(string json); }` (uses `MiniJson`; Name, EffectInstanceId, IsEnabled, IsIsolated, ScalingRanges[0] RangeId/current/min/max)
  `public sealed class SimHubMotionApi : IMotionProfileApi { public SimHubMotionApi(string baseUrl = "http://127.0.0.1:8888/api/Motion/"); }` (HttpWebRequest, 2 s timeout, throws on non-200)

- [ ] Step 1: tests `Parse_FindsSixPlatformEffects` (fixture: all six names present, ids non-empty, Pitch intensity 60, Surge to pitch 70), `Parse_MissingEffect_IsAbsentNotCrash`.
- [ ] Step 2: run → FAIL.  - [ ] Step 3: implement parser + client.  - [ ] Step 4: run → PASS; client checked against a local fake server (python `http.server` returning the fixture, logging GETs): `Read()` matches, `SetIntensity` hits `/SetEffectMotionStrength/{id}/{rangeId}/{pct}`.
- [ ] Step 5: commit `Tune: SimHub Motion API client`.

### Task 5: Per-car store, backup and recovery
**Files:** Create `Core/CarSetupStore.cs`; Modify `AdaptiveMotionSettings.cs`; Test `Tests/CoreTests.cs`

**Interfaces:**
- Produces: `public sealed class CarSetup { public string Car, Track; public DateTime When; public Dictionary<string,double> IntensityByEffectName; public double PeakDemand; }`
  `public sealed class CarSetupStore { public Dictionary<string,CarSetup> Cars; public Dictionary<string,double> BaseIntensities; public TargetTable Targets; public void ScaleAll(double f); public Dictionary<string,double> IntensitiesFor(string car); }` — untuned car → `BaseIntensities`.
  Settings fields: `public CarSetupStore Tune = new CarSetupStore(); public bool TuneInProgress; public ProfileSnapshot TuneBackup;`

- [ ] Step 1: tests `IntensitiesFor_TunedCar`, `IntensitiesFor_UntunedCar_ReturnsBase`, `ScaleAll_ScalesTargetsAndCars` (×0.9 on intensities and targets).
- [ ] Step 2/3/4: FAIL → implement → PASS.  - [ ] Step 5: commit `Tune: per-car store`.

### Task 6: Plugin wiring
**Files:** Modify `AdaptiveMotionPlugin.cs`; Test `Tests/CoreTests.cs` (recovery helper)

**Interfaces:**
- Consumes: Tasks 1-5.
- Produces (plugin): `public TuneSession Tune { get; }`, `public bool StartTune(out string why)`, `public void StopTune(string reason)`, `public bool Tuning`; properties `Tune.Active`, `Tune.Effect`, `Tune.Progress`, `Tune.CarTuned`; static helper `TuneRecovery.Restore(IMotionProfileApi api, ProfileSnapshot backup)` (Core) with test `Recovery_DisablesIsolationAndRestoresIntensities`.
- Game inputs read in `DataUpdate` (via `Prop`): `OrientationPitch`, `OrientationRoll`, `AccelerationSurge`/`Sway`/`Heave` (÷9.81), `OrientationYawVelocity`, `SpeedKmh`, `CompletedLaps`, `CarModel`. Traction-loss input = |yaw rate − (sway accel / speed)| in °/s (speed > 30 km/h only).
- Seat values from the estimator (`PitchDeg`, `RollDeg`, `CueHeaveG`); `SeatLimit` = SimHub limit (pitch or roll).
- Blockers: game running + car known; verified; API reachable; nullCAT online; no test/capture running.
- While `Tuning`: `ProxyActive` treats the run as pass-through (gains 1.0).
- Car change: apply `IntensitiesFor(car)` through the API (first change ever: store `BaseIntensities` from `Read()`).
- At `Init`: `TuneInProgress` → `TuneRecovery.Restore` when the API answers (retry every 10 s for 2 min), then clear the flag.
- After Done: store `CarSetup`, check `PeakDemand` (max |seat| / limit over the confirm laps) → `ScaleFactorFor`; if < 1, post a note proposing the scale (UI applies it).

- [ ] Step 1: recovery test → FAIL.  - [ ] Step 2: implement wiring + helper.  - [ ] Step 3: `check.sh` PASS and `build_release.sh` builds against the real SimHub.  - [ ] Step 4: commit `Tune: plugin wiring`.

### Task 7: Tune tab
**Files:** Create `SettingsControl.Tune.cs`; Modify `SettingsControl.cs` (add tab after Verify)

- Shows: car/track, "start an AI session; you may sit in the rig" hint, Start / Stop (Sim-Spares button style), current effect + laps/time left + live slope, per-effect result table (before → after, notes), the car's setup, the target table (editable, "apply to all tuned cars"), tuned cars list (date, track, re-tune, delete), the scale proposal with an Apply button.
- [ ] Step 1: build with `build_release.sh` (real WPF); stub compile excludes `SettingsControl*`.  - [ ] Step 2: commit `Tune: tab`.

### Task 8: End-to-end check, defaults from logs, docs, release
- [ ] Step 1: derive TargetTable defaults from the 21/22/29 Nov logs (Lotus at Zolder/Spa, E30 at Zolder): per effect the target that puts the most demanding car's 99th-percentile demand at 85 % of 7°; update `TargetTable.Defaults()` and its test.
- [ ] Step 2: simulated run: fake Motion API server + synthetic sample feed through `TuneSession` (all six effects, one abort, one recovery) → expected calls logged.
- [ ] Step 3: plugin manual section "Tune" + README; rebuild PDFs.
- [ ] Step 4: release 1.4.0 on the beta channel after Haarie's OK; first real run: one car, Haarie watching.
