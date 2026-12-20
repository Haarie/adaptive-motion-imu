using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SimHub.Plugins;
using SimSpares.AdaptiveMotion.Core;
using SimSpares.AdaptiveMotion.IO;

namespace SimSpares.AdaptiveMotion
{
    /// <summary>
    /// Motion auto-tune: drives SimHub's Motion API (isolate one effect, measure the seat, set the strength) while the
    /// car laps in AI mode, and applies each car's tuned strengths when that car is loaded.
    /// All Motion API calls run on one worker thread, never on SimHub's data thread.
    /// </summary>
    public partial class AdaptiveMotionPlugin
    {
        internal readonly SimHubMotionApi MotionApi = new SimHubMotionApi();
        private readonly BlockingCollection<Action> _tuneWork = new BlockingCollection<Action>();
        private Thread _tuneThread;
        private volatile TuneSession _tune;
        private string _appliedCar;
        private double _oriPitch = double.NaN, _oriRoll = double.NaN, _yawRate = double.NaN;
        private int _laps;
        private volatile string _activeProfile;     // SimHub's active motion profile (read every 5 s on the worker)
        private Timer _profileTimer;

        /// <summary>SimHub's active motion profile, as last read (null = not read yet / API not answering).</summary>
        public string ActiveProfile => _activeProfile;
        public string TuneProfile => Settings.Tune.ProfileName;
        public bool TuneProfileActive => !string.IsNullOrEmpty(Settings.Tune.ProfileName) && string.Equals(_activeProfile, Settings.Tune.ProfileName, StringComparison.Ordinal);

        public TuneSession Tune => _tune;
        public bool Tuning { get { var t = _tune; return t != null && (t.Phase == TunePhase.Measuring || t.Phase == TunePhase.Confirming || t.Phase == TunePhase.Checking); } }
        public bool CarTuned => !string.IsNullOrEmpty(_carName) && Settings.Tune.Cars.ContainsKey(_carName);
        /// <summary>A proposal after a tune: scale all cars by this factor (below 1 = the rig ran out of room).</summary>
        public double TuneScaleProposal { get; private set; } = 1;

        private void TuneInit()
        {
            _tuneThread = new Thread(() => { foreach (var a in _tuneWork.GetConsumingEnumerable()) { try { a(); } catch (Exception e) { Note("Motion tune: " + e.Message); } } })
            { IsBackground = true, Name = "AdaptiveMotion tune" };
            _tuneThread.Start();
            Settings.Tune.MigrateLastApplied();
            Settings.Tune.MigrateTypes();         // from 1.4.x: the reference car becomes the reference of its type   // from 1.4.1: hand edits made since the last reference run are kept, not reverted
            if (Settings.TuneInProgress && Settings.TuneBackup != null) _tuneWork.Add(RecoverFromInterruptedTune);
            if (string.IsNullOrEmpty(Settings.Tune.ProfileName) && (Settings.Tune.Cars.Count > 0 || Settings.Tune.BaseIntensities.Count > 0))
            {
                // 1.4.0 tuned into the main profile without a ceiling check: those results are not kept
                Settings.Tune.Cars.Clear(); Settings.Tune.BaseIntensities.Clear(); SaveSettings();
                Note("Motion tune: the tunes from 1.4.0 were removed (they could push effects into their ceiling). Choose your auto-tune profile on the Tune tab.");
            }
            _profileTimer = new Timer(_ => { if (!Tuning && !_tuneWork.IsAddingCompleted) try { _tuneWork.Add(ReadActiveProfile); } catch { } }, null, 2000, 5000);
        }

        /// <summary>SimHub was closed during a tune: put the effects back as they were (retry 2 minutes while SimHub's API starts).</summary>
        private void RecoverFromInterruptedTune()
        {
            for (int i = 0; i < 13; i++)
            {
                try
                {
                    TuneRecovery.Restore(MotionApi, Settings.TuneBackup);
                    Settings.TuneInProgress = false; Settings.TuneBackup = null; SaveSettings();
                    Note("Motion tune: the last tune was interrupted; SimHub's motion effects are restored to how they were before it");
                    return;
                }
                catch { Thread.Sleep(10000); }
            }
            Note("Motion tune: could not restore the effects after an interrupted tune (SimHub Motion API not answering); it is retried at the next start");
        }

        private void ReadActiveProfile()
        {
            ProfileSnapshot snap;
            try { snap = MotionApi.Read(); _activeProfile = snap.Name; } catch { _activeProfile = null; return; }
            if (TuneProfileActive && !Tuning) AdoptHandEdits(snap);
        }

        /// <summary>Worker thread: strengths you changed by hand in SimHub are kept for the car, never put back.</summary>
        private void AdoptHandEdits(ProfileSnapshot snap)
        {
            string car = Settings.Tune.LastAppliedCar;
            var changed = Settings.Tune.AdoptManualChanges(CarSetupStore.FromSnapshot(snap));
            if (changed.Count == 0) return;
            SaveSettings();
            bool tuned = car != null && Settings.Tune.Cars.ContainsKey(car);
            Note("Kept your SimHub changes (" + string.Join(", ", changed.Select(k => k.Replace("|", " · "))) + ") for " +
                 (tuned ? car : "untuned cars") +
                 (tuned && string.Equals(car, Settings.Tune.ReferenceCar, StringComparison.OrdinalIgnoreCase) ? "; it is the reference car: press MEASURE REFERENCE CAR to update the targets" : ""));
            LogEvent("TUNE ADOPT " + (car ?? "") + " " + string.Join(";", changed));
        }

        /// <summary>UI: tune and apply only in SimHub's currently active profile (a clone of your normal one).</summary>
        public void BindTuneProfile()
        {
            _tuneWork.Add(() =>
            {
                var snap = MotionApi.Read();
                _activeProfile = snap.Name;
                bool changed = Settings.Tune.BindProfile(snap.Name);
                Settings.Tune.BaseIntensities = CarSetupStore.FromSnapshot(snap);
                _appliedCar = null;
                if (!string.IsNullOrEmpty(_carName)) Settings.Tune.MarkApplied(_carName, Settings.Tune.BaseIntensities);
                SaveSettings();
                Note("Motion tune works in SimHub profile \"" + snap.Name + "\"" + (changed ? " (tuned cars of the previous profile removed)" : ""));
            });
        }

        private void TuneEnd()
        {
            _profileTimer?.Dispose();
            if (Tuning) StopTune("SimHub is closing");
            _tuneWork.CompleteAdding();
            _tuneThread?.Join(5000);
        }

        /// <summary>Why a tune cannot start now (empty = ready). Does not call SimHub's API.</summary>
        public List<string> TuneBlockers()
        {
            var b = new List<string>();
            if (!_gameRunning) b.Add("start the game and put the car on track in AI mode");
            else if (string.IsNullOrEmpty(_carName)) b.Add("the car is not known yet: wait until the car is on track");
            if (!Settings.LevelCaptured || !VerificationValid) b.Add("run the verification first (Verify tab): the tune measures through the IMU");
            if (!SensorFresh) b.Add("the IMU box is not sending data");
            var nc = Nullcat.Status;
            if (Settings.NullcatApiEnabled && nc.Reachable)
            {
                string nb = nc.Blocker();
                if (nb != null) b.Add(nb);
                else if (nc.Parked) b.Add("nullCAT is parked: unpark it first");
            }
            if (string.IsNullOrEmpty(Settings.Tune.ProfileName)) b.Add("choose the auto-tune profile: select your clone in SimHub, then press Use active SimHub profile");
            else if (_activeProfile == null) b.Add("SimHub's Motion API does not answer yet");
            else if (!TuneProfileActive) b.Add("SimHub's active profile is \"" + _activeProfile + "\": select \"" + Settings.Tune.ProfileName + "\" in SimHub");
            if (Verifying || CentreRunning) b.Add("a test or centre capture is running");
            if (Tuning) b.Add("a tune is already running");
            else if (_tune != null && _tune.Phase == TunePhase.Idle) b.Add("a tune is starting");   // second click before the worker started it
            return b;
        }

        public bool StartTune(out string why) => StartTune(false, out why);

        /// <summary>reference = measure this car as it is (nothing changes); its response becomes the target for all cars.</summary>
        public bool StartTune(bool reference, out string why)
        {
            var b = TuneBlockers();
            if (b.Count > 0) { why = string.Join("; ", b); return false; }
            if (!MotionApi.Reachable()) { why = "SimHub's Motion API does not answer (http://127.0.0.1:8888)"; return false; }
            double lag = PitchTracking.Valid ? PitchTracking.DelayMs / 1000.0 : 0.1;
            string type = CarType;
            var ts = new TuneSession(MotionApi, reference ? Settings.Tune.Targets : Settings.Tune.TargetsFor(type), _carName, lag) { IncludeTractionLoss = Settings.TuneIncludeTractionLoss, MeasureOnly = reference };
            _tune = ts;
            TuneScaleProposal = 1;
            _tuneWork.Add(() =>
            {
                ts.Start();
                if (ts.Phase == TunePhase.Aborted) { Note("Motion tune did not start: " + ts.AbortReason); return; }
                if (!string.Equals(ts.Backup.Name, Settings.Tune.ProfileName, StringComparison.Ordinal))
                { ts.Stop("SimHub's active profile is not the auto-tune profile"); AfterTune(ts); return; }
                Settings.TuneInProgress = true; Settings.TuneBackup = ts.Backup;
                if (Settings.Tune.BaseIntensities.Count == 0) Settings.Tune.BaseIntensities = CarSetupStore.FromSnapshot(ts.Backup);
                SaveSettings();
                LogEvent((reference ? "TUNE REFERENCE " : "TUNE START ") + _carName + " (" + type + ")");
                Note("Motion tune started for " + _carName + ": keep the car lapping in AI mode and sit in the rig as when you drive (your weight changes how the seat moves)");
            });
            why = null;
            return true;
        }

        public void StopTune(string reason)
        {
            var ts = _tune;
            if (ts == null) return;
            _tuneWork.Add(() => { ts.Stop(reason); AfterTune(ts); });
        }

        /// <summary>SimHub data thread: one sample per update while tuning, and per-car strengths on a car change.</summary>
        private void TuneTick(double now)
        {
            var ts = _tune;
            if (ts != null && Tuning)
            {
                if (!_gameRunning) { StopTune("the game stopped"); return; }
                var st = State;
                var s = new TuneSample { T = now, Laps = _laps, Car = _carName, OnLimiter = Limiter.Engaged };
                if (ts.Phase == TunePhase.Checking)
                {
                    double lp = Settings.Rig.MaxPitchDeg > 0 ? Math.Abs(st.PitchDeg) / Settings.Rig.MaxPitchDeg : 0;
                    double lr = Settings.Rig.MaxRollDeg > 0 ? Math.Abs(st.RollDeg) / Settings.Rig.MaxRollDeg : 0;
                    s.SeatY = Math.Max(lp, lr); s.SeatLimit = 1; s.InputX = 0;
                }
                else
                {
                    var e = ts.Current;
                    s.InputX = TuneInput(e);
                    s.SeatY = TuneEffects.IsHeave(e) ? st.CueHeaveG : TuneEffects.IsRoll(e) ? st.RollDeg : st.PitchDeg;
                    s.SeatLimit = TuneEffects.IsHeave(e) ? Settings.Controller.HeaveLimitG : TuneEffects.IsRoll(e) ? Settings.Rig.MaxRollDeg : Settings.Rig.MaxPitchDeg;
                }
                _tuneWork.Add(() =>
                {
                    var before = ts.Phase;
                    ts.Add(s);
                    if (ts.Phase == TunePhase.Done || ts.Phase == TunePhase.Aborted) { if (before != ts.Phase) AfterTune(ts); }
                });
                return;
            }
            if (_gameRunning && !string.IsNullOrEmpty(_carName) && _carName != _appliedCar && !Tuning)
            {
                if (!Settings.Tune.TypeByCar.ContainsKey(_carName)) { string c0 = _carName, g0 = _gameName; _tuneWork.Add(() => { Settings.Tune.TypeByCar[c0] = CarTypes.Guess(g0, c0); SaveSettings(); }); }
                _appliedCar = _carName;
                _lastCar = _carName;
                if (Settings.Tune.Cars.Count > 0 && Settings.Tune.BaseIntensities.Count > 0)
                {
                    string car = _carName;
                    _tuneWork.Add(() => ApplyCar(car));
                }
            }
        }

        /// <summary>The game signal each effect responds to, in the unit of its target (°, g, °/s).</summary>
        private double TuneInput(TuneEffect e)
        {
            const double G = 9.81;
            switch (e)
            {
                case TuneEffect.Pitch: return _oriPitch;
                case TuneEffect.Roll: return _oriRoll;
                case TuneEffect.SurgeToPitch: return _gSurge / G;
                case TuneEffect.SwayToRoll: return _gSway / G;
                case TuneEffect.Heave: return _gHeave / G;
                case TuneEffect.TractionLossToRoll:
                    // yaw rate the car has minus the yaw rate its lateral acceleration explains (signed slide, °/s)
                    if (!(_speedKmh > 30) || double.IsNaN(_yawRate) || double.IsNaN(_gSway)) return double.NaN;
                    return _yawRate - _gSway / (_speedKmh / 3.6) * 180 / Math.PI;
            }
            return double.NaN;
        }

        private void AfterTune(TuneSession ts)
        {
            if (ts.Phase == TunePhase.Aborted)
            {
                if (ts.RestoreFailed) { Note("Motion tune stopped (" + ts.AbortReason + ") and the effects could not be restored: they are restored at the next SimHub start"); return; }
                Settings.TuneInProgress = false; Settings.TuneBackup = null; SaveSettings();
                Note("Motion tune stopped: " + ts.AbortReason + ". SimHub's effects are back as they were.");
                LogEvent("TUNE ABORT " + ts.AbortReason);
                return;
            }
            if (ts.Phase != TunePhase.Done) return;
            var now = MotionApi.Read();
            string car = _carName;
            if (ts.MeasureOnly)
            {
                string rtype = Settings.Tune.TypeOf(car, _gameName);
                var measured = ts.Results.Where(r => r.SlopeBefore.HasValue && r.SlopeBefore.Value > 0).ToDictionary(r => r.Effect, r => r.SlopeBefore.Value);
                int n = measured.Count;
                var sides = new Dictionary<string, double>();
                foreach (var r in ts.Results)
                    if (r.SideBefore != null)
                        foreach (var kv in r.SideBefore) if (kv.Value > 0) sides[TargetTable.SideKey(r.Effect, kv.Key)] = kv.Value;
                Settings.Tune.RegisterReference(rtype, car, measured, CarSetupStore.FromSnapshot(now), sides);
                bool others = Settings.Tune.Cars.Keys.Any(k => !string.Equals(k, car, StringComparison.OrdinalIgnoreCase));
                Settings.Tune.Cars[car] = new CarSetup { Car = car, Track = _trackName, When = DateTime.Now, IntensityByEffectName = CarSetupStore.FromSnapshot(now), PeakDemand = ts.PeakDemand };
                Settings.TuneInProgress = false; Settings.TuneBackup = null; _appliedCar = car;
                Settings.Tune.MarkApplied(car, CarSetupStore.FromSnapshot(now));
                SaveSettings();
                LogEvent("TUNE REFERENCE DONE " + car);
                Note("Reference car " + car + " (" + rtype + ") measured: " + n + " effect targets taken over, nothing changed in SimHub" + (others ? ". Re-tune the other " + rtype + " cars to match it." : "."));
                return;
            }
            var strengths = CarSetupStore.FromSnapshot(now);
            string ctype = Settings.Tune.TypeOf(car, _gameName);
            // effects the tune left alone (Heave; Traction loss in AI laps) get the type's preset (or its own reference's) strength
            var handSet = new List<string>();
            if (!string.IsNullOrEmpty(Settings.Tune.ReferenceCar) && !string.Equals(car, Settings.Tune.ReferenceCar, StringComparison.OrdinalIgnoreCase))
                foreach (var r in ts.Results.Where(r => !r.IntensityAfter.HasValue && (r.Effect == TuneEffect.Heave || r.Effect == TuneEffect.TractionLossToRoll)))
                {
                    var eff = now.Find(TuneEffects.SimHubName(r.Effect));
                    if (eff == null) continue;
                    foreach (var kv in Settings.Tune.PresetStrengths(ctype, r.Effect))
                    {
                        string rid = kv.Key.Substring(kv.Key.IndexOf('|') + 1);
                        var rg = eff.Ranges.FirstOrDefault(x => x.Id == rid);
                        if (rg == null) continue;
                        double v = Math.Max(rg.MinPct, Math.Min(rg.MaxPct, kv.Value));
                        MotionApi.SetIntensity(eff.EffectId, rid, v);
                        strengths[kv.Key] = v;
                        handSet.Add(TuneEffects.SimHubName(r.Effect) + " " + v.ToString("F0") + " %");
                    }
                }
            Settings.Tune.Cars[car] = new CarSetup { Car = car, Track = _trackName, When = DateTime.Now, IntensityByEffectName = strengths, PeakDemand = ts.PeakDemand };
            Settings.TuneInProgress = false; Settings.TuneBackup = null;
            _appliedCar = car;
            Settings.Tune.MarkApplied(car, strengths);
            SaveSettings();
            LogEvent("TUNE DONE " + car + " (" + ctype + ")");
            if (handSet.Count > 0) Note(ctype + " preset applied to " + car + ": " + string.Join(", ", handSet));
            Note("Motion tune done for " + car + ": " + string.Join(", ", ts.Results.Select(r => TuneEffects.SimHubName(r.Effect) + " " +
                (!r.IntensityAfter.HasValue ? (r.Note ?? "kept")
                 : r.SideIntensityBefore.Count > 1 && r.SideIntensityAfter.Count > 1
                    ? string.Join(" / ", r.SideIntensityBefore.Keys.OrderBy(k => k).Select(k => TuneSession.SideName(r.Effect, k) + " " +
                        r.SideIntensityBefore[k].ToString("F0") + "→" + (r.SideIntensityAfter.TryGetValue(k, out var a) ? a : r.SideIntensityBefore[k]).ToString("F0") + " %"))
                    : r.IntensityBefore.GetValueOrDefault().ToString("F0") + "→" + r.IntensityAfter.Value.ToString("F0") + " %"))));
            double f = TuneMath.ScaleFactorFor(ts.PeakDemand);
            if (f < 1)
            {
                TuneScaleProposal = f;
                Note(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "This car used {0:F0} % of the rig's travel: scaling all cars to {1:F0} % keeps every car inside the limits (Tune tab)", ts.PeakDemand * 100, f * 100));
            }
        }

        /// <summary>Worker thread: set SimHub's strengths for this car (tuned values, or the profile's own for an untuned car).</summary>
        private void ApplyCar(string car)
        {
            var snap = MotionApi.Read();
            _activeProfile = snap.Name;
            if (!string.Equals(snap.Name, Settings.Tune.ProfileName, StringComparison.Ordinal)) return;   // never touch another profile
            AdoptHandEdits(snap);   // edits made for the previous car are kept before anything is applied
            var want = Settings.Tune.IntensitiesFor(car);
            var after = CarSetupStore.FromSnapshot(snap);
            int n = 0;
            foreach (var e in snap.Effects)
                foreach (var r in e.Ranges)
                    if (want.TryGetValue(CarSetupStore.Key(e.Name, r.Id), out double pct) && Math.Abs(pct - r.Pct) > 0.05)
                    { MotionApi.SetIntensity(e.EffectId, r.Id, pct); after[CarSetupStore.Key(e.Name, r.Id)] = pct; n++; }
            Settings.Tune.MarkApplied(car, after);
            SaveSettings();
            if (n > 0) Note((Settings.Tune.Cars.ContainsKey(car) ? "Tuned motion strengths applied for " : "Profile motion strengths restored for untuned car ") + car);
        }

        public string CarName => _carName ?? "";
        /// <summary>The loaded car, else the last car seen (also after a restart), so its type can be set without the game running.</summary>
        public string LastCar => !string.IsNullOrEmpty(_carName) ? _carName : !string.IsNullOrEmpty(_lastCar) ? _lastCar : Settings.Tune.LastAppliedCar ?? "";
        private string _lastCar;
        /// <summary>Type of the loaded (or last) car (chosen on the Tune tab, else guessed).</summary>
        public string CarType => Settings.Tune.TypeOf(LastCar, _gameName);
        public string TypeOfCar(string car) => Settings.Tune.TypeOf(car);

        /// <summary>UI: the loaded (or last) car's type.</summary>
        public void SetCarType(string type) => SetCarType(LastCar, type);

        /// <summary>UI: any car's type.</summary>
        public void SetCarType(string car, string type)
        {
            if (string.IsNullOrEmpty(car) || string.IsNullOrEmpty(type) || !Settings.Tune.Types.ContainsKey(type)) return;
            if (string.Equals(Settings.Tune.TypeOf(car), type, StringComparison.OrdinalIgnoreCase) && Settings.Tune.TypeByCar.ContainsKey(car)) return;
            Settings.Tune.TypeByCar[car] = type;
            SaveSettings();
            if (Settings.Tune.Cars.ContainsKey(car)) Note(car + " is now " + type + ": press START TUNE to tune it to the " + type + " targets");
        }

        /// <summary>UI: a type's percentage changed; its tuned cars follow, the loaded car right away.</summary>
        public void SetTypeFactor(string type, TuneEffect e, double factor)
        {
            Settings.Tune.SetTypeFactor(type, e, factor);
            SaveSettings();
            string car = _carName;
            if (!string.IsNullOrEmpty(car) && Settings.Tune.Cars.ContainsKey(car) && !Tuning) _tuneWork.Add(() => ApplyCar(car));
        }
        public string TrackName => _trackName ?? "";
        public bool GameRunning => _gameRunning;

        /// <summary>UI: forget a car's tune (it gets the profile's own strengths next time it is loaded).</summary>
        public void DeleteCar(string car)
        {
            if (!Settings.Tune.Cars.Remove(car)) return;
            SaveSettings();
            if (car == _carName) { _appliedCar = null; if (Settings.Tune.BaseIntensities.Count > 0) _tuneWork.Add(() => ApplyCar(car)); }
        }

        /// <summary>UI: a target changed; tuned cars follow it, the loaded car right away.</summary>
        public void SetTuneTarget(TuneEffect e, double value)
        {
            Settings.Tune.SetTarget(e, value);
            SaveSettings();
            string car = _carName;
            if (!string.IsNullOrEmpty(car) && Settings.Tune.Cars.ContainsKey(car) && !Tuning) _tuneWork.Add(() => ApplyCar(car));
        }

        /// <summary>UI: accept the scale proposal (or any factor) for every car and the targets.</summary>
        public void ScaleAllCars(double f)
        {
            Settings.Tune.ScaleAll(f);
            TuneScaleProposal = 1;
            SaveSettings();
            string car = _carName;
            if (!string.IsNullOrEmpty(car) && Settings.Tune.Cars.ContainsKey(car)) _tuneWork.Add(() => ApplyCar(car));
        }

        private void ReadTuneGameData(object nd)
        {
            _oriPitch = Num(Prop(nd, "OrientationPitch"));
            _oriRoll = Num(Prop(nd, "OrientationRoll"));
            _yawRate = Num(Prop(nd, "OrientationYawVelocity"));
            double l = Num(Prop(nd, "CompletedLaps"));
            _laps = double.IsNaN(l) ? 0 : (int)l;
        }

        private void AttachTuneProperties()
        {
            this.AttachDelegate("Tune.Active", () => Tuning);
            this.AttachDelegate("Tune.Effect", () => Tuning ? TuneEffects.SimHubName(_tune.Current) : "");
            this.AttachDelegate("Tune.Progress", () => _tune?.Progress ?? "");
            this.AttachDelegate("Tune.CarTuned", () => CarTuned);
        }
    }
}
