using System;
using System.Collections.Generic;
using System.Linq;
using SimSpares.AdaptiveMotion.Core;

static partial class CoreTests
{
    static void TuneTests()
    {
        FitTests();
        TargetTests();
        SessionTests();
        StoreTests();
        Tune141Tests();
        Tune142Tests();
        CarTypeTests();
        SurgeSplitTests();
    }

    // Fake SimHub Motion API: holds the six effects; each effect's seat response = base[e] * intensity/100 per unit input.
    sealed class FakeApi : IMotionProfileApi
    {
        public ProfileSnapshot Profile = new ProfileSnapshot { Effects = new List<EffectState>() };
        public List<string> Calls = new List<string>();
        public int ThrowOnSetIntensityCall = -1; int _setCalls;
        public bool Down;
        public FakeApi()
        {
            foreach (var e in TuneEffects.Order)
                Profile.Effects.Add(new EffectState { Name = TuneEffects.SimHubName(e), EffectId = "id-" + e, Enabled = true,
                    Ranges = e == TuneEffect.SurgeToPitch
                        ? new List<RangeState> { new RangeState { Id = "Neg", Pct = 100, MinPct = 1, MaxPct = 400 }, new RangeState { Id = "Pos", Pct = 80, MinPct = 1, MaxPct = 400 } }
                        : new List<RangeState> { new RangeState { Id = "ScalingRange", Pct = 100, MinPct = 1, MaxPct = 200 } } });
        }
        public ProfileSnapshot Read() { if (Down) throw new Exception("down"); Calls.Add("Read"); return Clone(Profile); }
        public void SetIsolated(string id, bool on) { if (Down) throw new Exception("down"); Calls.Add($"Iso {id} {on}"); foreach (var f in Profile.Effects) if (f.EffectId == id) f.Isolated = on; }
        public void DisableAllIsolations() { if (Down) throw new Exception("down"); Calls.Add("NoIso"); foreach (var f in Profile.Effects) f.Isolated = false; }
        public void SetIntensity(string id, string range, double pct)
        {
            if (Down) throw new Exception("down");
            if (_setCalls++ == ThrowOnSetIntensityCall) throw new Exception("SimHub gone");
            Calls.Add($"Set {id} {range} {pct:F1}"); foreach (var f in Profile.Effects) if (f.EffectId == id) foreach (var r in f.Ranges) if (r.Id == range) r.Pct = pct;
        }
        public double Intensity(TuneEffect e) => Profile.Find(TuneEffects.SimHubName(e)).IntensityPct;
        public double Range(TuneEffect e, string id) => Profile.Find(TuneEffects.SimHubName(e)).Ranges.First(r => r.Id == id).Pct;
        static ProfileSnapshot Clone(ProfileSnapshot p) => new ProfileSnapshot { Effects = p.Effects.Select(f => f.Clone()).ToList() };
    }

    // Drive the AI: 100 Hz samples, one lap every 60 s. respPerUnit[e] at 100 % intensity; inputs reach seat ~5° at target.
    static double DriveUntilDone(TuneSession ts, FakeApi api, Dictionary<TuneEffect, double> respPerUnit, double maxSec = 4000, string car = "lotus",
                                 Func<TuneEffect, bool> noInput = null, Func<double, string> carAt = null, double ampScale = 1, double sat = double.PositiveInfinity, int delaySamples = 7, Func<TuneEffect, double, double> seat = null)
    {
        double t = 0; var X = new Func<double, double>(s => Math.Sin(2 * Math.PI * 0.11 * s) + 0.4 * Math.Sin(2 * Math.PI * 0.37 * s + 1));
        var hist = new Queue<double>();
        while (t < maxSec && (ts.Phase == TunePhase.Measuring || ts.Phase == TunePhase.Confirming || ts.Phase == TunePhase.Checking))
        {
            var e = ts.Current;
            double amp = ampScale * (TuneEffects.IsHeave(e) ? 1.6 : 5.0 / ts.Targets.PerUnit[e]);   // input that gives ~5° (heave 0.4 g) at the target
            double x = (noInput != null && noInput(e) && ts.Phase != TunePhase.Checking) ? 0.05 * X(t) : amp * X(t);
            hist.Enqueue(x); double xd = hist.Count > delaySamples ? hist.Dequeue() : 0;   // rig (+ smoothing) delay
            double y = ts.Phase == TunePhase.Checking ? 4.0 * X(t) : respPerUnit[e] * api.Intensity(e) / 100.0 * xd;
            if (seat != null && ts.Phase != TunePhase.Checking) { double sy = seat(e, xd); if (!double.IsNaN(sy)) y = sy; }
            y = Math.Max(-sat, Math.Min(sat, y));
            if (noInput != null && noInput(e) && ts.Phase != TunePhase.Checking) y = 0;   // no input: the seat does not move   // effect ceiling (travel limit / soft limiter)
            ts.Add(new TuneSample { T = t, InputX = x, SeatY = y, SeatLimit = TuneEffects.IsHeave(e) && ts.Phase != TunePhase.Checking ? 0.6 : 7, Laps = (int)(t / 60), Car = carAt != null ? carAt(t) : car });
            t += 0.01;
        }
        return t;
    }

    static void StoreTests()
    {
        var st = new CarSetupStore();
        st.BaseIntensities["Pitch|ScalingRange"] = 97;
        st.Cars["lotus"] = new CarSetup { Car = "lotus", IntensityByEffectName = new Dictionary<string, double> { { "Pitch|ScalingRange", 60 } }, PeakDemand = 0.7 };
        Check(Near(st.IntensitiesFor("lotus")["Pitch|ScalingRange"], 60, 1e-9), "IntensitiesFor_TunedCar");
        Check(Near(st.IntensitiesFor("e30")["Pitch|ScalingRange"], 97, 1e-9), "IntensitiesFor_UntunedCar_ReturnsBase");
        double t0 = st.Targets.PerUnit[TuneEffect.SurgeToPitch];
        st.ScaleAll(0.9);
        Check(Near(st.IntensitiesFor("lotus")["Pitch|ScalingRange"], 54, 1e-9) && Near(st.Targets.PerUnit[TuneEffect.SurgeToPitch], t0 * 0.9, 1e-9)
              && Near(st.BaseIntensities["Pitch|ScalingRange"], 97, 1e-9), "ScaleAll_ScalesTargetsAndCars (base untouched)");
        var snap = new ProfileSnapshot();
        snap.Effects.Add(new EffectState { Name = "Surge to pitch", EffectId = "s", Ranges = new List<RangeState> { new RangeState { Id = "Neg", Pct = 41 }, new RangeState { Id = "Pos", Pct = 38 } } });
        var d = CarSetupStore.FromSnapshot(snap);
        Check(d.Count == 2 && Near(d["Surge to pitch|Pos"], 38, 1e-9), "FromSnapshot keys effect|range");

        var st2 = new CarSetupStore();
        st2.Cars["a"] = new CarSetup { IntensityByEffectName = new Dictionary<string, double> { { "Surge to pitch|Neg", 40 }, { "Surge to pitch|Pos", 30 }, { "Pitch|ScalingRange", 80 } } };
        double old = st2.Targets.PerUnit[TuneEffect.SurgeToPitch];
        st2.SetTarget(TuneEffect.SurgeToPitch, old * 1.5);
        var a = st2.Cars["a"].IntensityByEffectName;
        Check(Near(a["Surge to pitch|Neg"], 60, 1e-9) && Near(a["Surge to pitch|Pos"], 45, 1e-9) && Near(a["Pitch|ScalingRange"], 80, 1e-9)
              && Near(st2.Targets.PerUnit[TuneEffect.SurgeToPitch], old * 1.5, 1e-9), "SetTarget_ScalesThatEffectInAllTunedCars");
    }

    static void SessionTests()
    {
        var targets = TargetTable.Defaults();
        var resp = new Dictionary<TuneEffect, double>();
        foreach (var e in TuneEffects.Order) resp[e] = 2 * targets.PerUnit[e];     // every effect twice too strong at 100 %

        var api = new FakeApi(); var ts = new TuneSession(api, targets, "lotus", 0.07) { IncludeTractionLoss = true };   // own laps: all six
        ts.Start();
        DriveUntilDone(ts, api, resp);
        Check(ts.Phase == TunePhase.Done && TuneEffects.Order.All(e => Near(api.Intensity(e), 50, 2.5)) && api.Profile.Effects.All(f => !f.Isolated),
              $"Tune_RunsAllSixInOrder (phase {ts.Phase}, {string.Join(",", TuneEffects.Order.Select(e => api.Intensity(e).ToString("F0")))})");
        Check(ts.Results.Count == 6 && ts.Results.Select(r => r.Effect).SequenceEqual(TuneEffects.Order), "Tune results in order");
        Check(ts.PeakDemand > 0.7 && ts.PeakDemand < 0.85, $"Tune measures the car's peak demand with all effects on ({ts.PeakDemand:F2})");

        api = new FakeApi(); ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
        DriveUntilDone(ts, api, resp, noInput: e => e == TuneEffect.Heave);
        var heave = ts.Results.FirstOrDefault(r => r.Effect == TuneEffect.Heave);
        Check(ts.Phase == TunePhase.Done && heave != null && heave.IntensityAfter == null && Near(api.Intensity(TuneEffect.Heave), 100, 1e-9) && (heave.Note ?? "").Contains("no input"),
              "Tune_SkipsEffectWithoutInput");

        api = new FakeApi(); ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
        DriveUntilDone(ts, api, resp, carAt: t => t < 200 ? "lotus" : "e30");
        Check(ts.Phase == TunePhase.Aborted && (ts.AbortReason ?? "").Contains("car") && TuneEffects.Order.All(e => Near(api.Intensity(e), 100, 1e-9)) && api.Profile.Effects.All(f => !f.Isolated),
              "Tune_CarChange_Aborts (restored, isolation off)");

        api = new FakeApi { ThrowOnSetIntensityCall = 2 }; ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
        DriveUntilDone(ts, api, resp);
        Check(ts.Phase == TunePhase.Aborted && api.Calls.Contains("NoIso") && api.Profile.Effects.All(f => !f.Isolated), "Tune_ApiFailureMidRun_Aborts_AndRestores");

        // SimHub's intensity not quite linear: response at the new intensity is 10 % off -> one correction
        api = new FakeApi(); ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
        var respNl = new Dictionary<TuneEffect, double>(resp);
        bool first = true;
        double t0 = 0; var X = new Func<double, double>(s => Math.Sin(2 * Math.PI * 0.11 * s) + 0.4 * Math.Sin(2 * Math.PI * 0.37 * s + 1));
        var q = new Queue<double>(); int sets = 0;
        while (t0 < 4000 && ts.Phase != TunePhase.Done && ts.Phase != TunePhase.Aborted)
        {
            var e = ts.Current; double x = (TuneEffects.IsHeave(e) ? 1.6 : 5.0 / targets.PerUnit[e]) * X(t0); q.Enqueue(x); double xd = q.Count > 7 ? q.Dequeue() : 0;
            double i = api.Intensity(e) / 100.0;
            double y = ts.Phase == TunePhase.Checking ? 4 * X(t0) : resp[e] * (i < 1 ? i * 1.10 : i) * xd;   // 10 % stronger than linear below 100 %
            ts.Add(new TuneSample { T = t0, InputX = x, SeatY = y, SeatLimit = TuneEffects.IsHeave(e) && ts.Phase != TunePhase.Checking ? 0.6 : 7, Laps = (int)(t0 / 60), Car = "lotus" });
            t0 += 0.01;
        }
        var sp = ts.Results.First(r => r.Effect == TuneEffect.SurgeToPitch);
        Check(ts.Phase == TunePhase.Done && sp.SlopeAfter.HasValue && Math.Abs(sp.SlopeAfter.Value / targets.PerUnit[TuneEffect.SurgeToPitch] - 1) < 0.05 && (sp.Note ?? "").Contains("corrected"),
              $"Tune_ConfirmOffBy10Pct_CorrectsOnce ({sp.SlopeAfter:F2}, {sp.Note})");

        // recovery after a crash
        api = new FakeApi(); var backup = api.Read();
        api.SetIsolated("id-Heave", true); api.SetIntensity("id-Pitch", "ScalingRange", 37); api.SetIntensity("id-SurgeToPitch", "Pos", 12);
        TuneRecovery.Restore(api, backup);
        Check(api.Profile.Effects.All(f => !f.Isolated) && Near(api.Intensity(TuneEffect.Pitch), 100, 1e-9) && Near(api.Range(TuneEffect.SurgeToPitch, "Pos"), 80, 1e-9),
              "Recovery_DisablesIsolationAndRestoresIntensities (all ranges)");

        // game and IMU sign conventions differ per effect: the tune works on the size of the response, not its sign
        {
            var neg = new Dictionary<TuneEffect, double>(); foreach (var e in TuneEffects.Order) neg[e] = -resp[e];
            api = new FakeApi(); ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, neg);
            Check(ts.Phase == TunePhase.Done && Near(api.Intensity(TuneEffect.Pitch), 50, 2.5), "Tune_OppositeSignConvention_TunesMagnitude");
        }

        // small signals (car body pitch/roll of 1-2° → seat ~1.3° peak at the target) are still measured and confirmed
        {
            api = new FakeApi(); ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, resp, ampScale: 0.25);
            var pr = ts.Results.First(r => r.Effect == TuneEffect.Pitch);
            Check(ts.Phase == TunePhase.Done && Near(api.Intensity(TuneEffect.Pitch), 50, 2.5) && pr.SlopeAfter.HasValue, "Tune_SmallSeatSignal_StillMeasuredAndConfirmed");
        }

        // effect with two ranges (Surge to pitch: acceleration / deceleration): both scaled by the same factor
        api = new FakeApi(); ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
        DriveUntilDone(ts, api, resp);
        Check(Near(api.Range(TuneEffect.SurgeToPitch, "Neg"), 50, 2.5) && Near(api.Range(TuneEffect.SurgeToPitch, "Pos"), 40, 2.0), "Tune_ScalesAllRangesOfEffect (keeps SimHub's asymmetry)");

        // parser on the real ProfileDetails (captured read-only from Haarie's SimHub)
        var snap = ProfileDetailsParser.Parse(System.IO.File.ReadAllText("Tests/profile_details.json"));
        Check(TuneEffects.Order.All(e => snap.Find(TuneEffects.SimHubName(e)) != null && !string.IsNullOrEmpty(snap.Find(TuneEffects.SimHubName(e)).EffectId)),
              "Parse_FindsSixPlatformEffects");
        var sp2 = snap.Find("Surge to pitch"); var pi = snap.Find("Pitch");
        Check(Near(pi.IntensityPct, 97, 1e-6) && pi.Ranges[0].Id == "ScalingRange" && Near(pi.Ranges[0].MaxPct, 400, 1e-9)
              && sp2.Ranges.Count == 2 && sp2.Ranges[0].Id == "SeparateScalingRange.Negative" && Near(sp2.Ranges[1].Pct, 38, 1e-6), "Parse reads ranges, strengths and bounds");
        Check(ProfileDetailsParser.Parse("{\"EffectsCollections\":[{\"Effects\":[{\"Name\":\"Pitch\",\"EffectInstanceId\":\"x\",\"ScalingRanges\":[]}]}]}").Find("Heave") == null,
              "Parse_MissingEffect_IsAbsentNotCrash");
    }

    static void TargetTests()
    {
        bool cl;
        Check(Near(TuneMath.NewIntensity(60, 5.0, 4.0, 0, 200, out cl) ?? -1, 48, 1e-9) && !cl, "NewIntensity_Linear");
        Check(Near(TuneMath.NewIntensity(100, 1.0, 2.6, 0, 200, out cl) ?? -1, 200, 1e-9) && cl, "NewIntensity_ClampsToBounds");
        Check(TuneMath.NewIntensity(60, -3.0, 4.0, 0, 200, out cl) == null, "NewIntensity_NegativeSlope_ReturnsNull");
        Check(Near(TuneMath.ScaleFactorFor(0.95), 0.85 / 0.95, 1e-9), "ScaleFactor_AboveKnee");
        Check(TuneMath.ScaleFactorFor(0.70) == 1.0, "ScaleFactor_BelowKnee_IsOne");
        var tt = TargetTable.Defaults();
        Check(tt.PerUnit.Count == 6 && Near(tt.PerUnit[TuneEffect.SurgeToPitch], 3.3, 1e-9) && Near(tt.PerUnit[TuneEffect.SwayToRoll], 3.6, 1e-9), "TargetTable defaults: six effects, surge/sway from the logs");
        tt.Scale(0.5);
        Check(Near(tt.PerUnit[TuneEffect.SwayToRoll], 1.8, 1e-9), "TargetTable.Scale");
        Check(TuneEffects.SimHubName(TuneEffect.TractionLossToRoll) == "Rear Traction loss to roll" && TuneEffects.IsRoll(TuneEffect.SwayToRoll)
              && TuneEffects.IsHeave(TuneEffect.Heave) && !TuneEffects.IsRoll(TuneEffect.Pitch), "TuneEffects names and axes");
    }

    // synthetic effect response: y(t) = slope * x(t - lag) + noise, x a mix of slow sines (braking/cornering-like)
    static void Synth(double slope, double lag, double noise, double seconds, out double[] x, out double[] y, out double[] t, double clip = double.PositiveInfinity, int seed = 1)
    {
        var rnd = new Random(seed); int n = (int)(seconds * 100);
        x = new double[n]; y = new double[n]; t = new double[n];
        Func<double, double> X = s => 1.0 * Math.Sin(2 * Math.PI * 0.11 * s) + 0.4 * Math.Sin(2 * Math.PI * 0.37 * s + 1);
        for (int i = 0; i < n; i++)
        {
            t[i] = i / 100.0; x[i] = X(t[i]);
            double v = slope * X(t[i] - lag) + noise * (rnd.NextDouble() * 2 - 1);
            y[i] = Math.Max(-clip, Math.Min(clip, v));
        }
    }

    static void FitTests()
    {
        Synth(4.0, 0.07, 0.05, 120, out var x, out var y, out var t);
        var f = EffectFit.Fit(x, y, t, 0.07, 0.25 * 7, 0.80 * 7);
        Check(f != null && Near(f.Slope, 4.0, 0.1), $"Fit_RecoversSlopeWithLag ({f?.Slope:F3})");

        Synth(4.0, 0.07, 0.05, 120, out x, out y, out t, clip: 6.0);
        f = EffectFit.Fit(x, y, t, 0.07, 0.25 * 7, 5.6);
        Check(f != null && Near(f.Slope, 4.0, 0.15), $"Fit_ExcludesSaturatedSamples ({f?.Slope:F3})");

        Synth(4.0, 0.07, 0.05, 1, out x, out y, out t);
        Check(EffectFit.Fit(x, y, t, 0.07, 0.25 * 7, 0.80 * 7) == null, "Fit_TooFewSamples_ReturnsNull");
    }

    // ---- 1.4.1: ceiling, step limit, linearity, lag search, profile binding --------------------------------
    static void Tune141Tests()
    {
        var targets = TargetTable.Defaults();
        var resp = new Dictionary<TuneEffect, double>();
        foreach (var e in TuneEffects.Order) resp[e] = 2 * targets.PerUnit[e];   // twice the target at 100 %

        // lag search: 0.3 s delay (smoothing) is found, the slope is not underestimated
        {
            int n = 6000; var x = new double[n]; var y = new double[n]; var t = new double[n];
            for (int i = 0; i < n; i++) { t[i] = i * 0.01; x[i] = Math.Sin(2 * Math.PI * 0.4 * t[i]) + 0.5 * Math.Sin(2 * Math.PI * 1.3 * t[i]); }
            for (int i = 30; i < n; i++) y[i] = 2 * x[i - 30];
            var f = EffectFit.FitBestLag(x, y, t, 0, 0.6, 0.1, 5);
            Check(f != null && Near(f.Slope, 2, 0.05) && Near(f.LagSec, 0.3, 0.021), "FitBestLag_FindsSmoothingDelay");
        }

        // traction loss is not tuned in AI laps unless asked
        {
            var api = new FakeApi(); var ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, resp);
            var tl = ts.Results.First(r => r.Effect == TuneEffect.TractionLossToRoll);
            Check(ts.Phase == TunePhase.Done && Near(api.Intensity(TuneEffect.TractionLossToRoll), 100, 1e-9) && tl.Note != null && tl.Note.Contains("AI"),
                  "Tune_SkipsTractionLossInAiLaps");
        }

        // step limit: an effect 4x too weak moves at most x2 per step
        {
            var weak = new Dictionary<TuneEffect, double>(resp); weak[TuneEffect.Pitch] = targets.PerUnit[TuneEffect.Pitch] / 4;
            var api = new FakeApi(); var ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, weak);
            var sets = api.Calls.Where(c => c.StartsWith("Set id-Pitch ")).Select(c => double.Parse(c.Split(' ').Last(), System.Globalization.CultureInfo.InvariantCulture)).ToList();
            double prev = 100; bool ok = sets.Count > 0;
            foreach (var v in sets) { if (v > prev * 2.0001) ok = false; prev = v; }
            Check(ok, "Tune_StepAtMostDouble");
        }

        // ceiling: the effect's limit input may not drop below the inputs the car really uses
        {
            var weak = new Dictionary<TuneEffect, double>(resp); weak[TuneEffect.SwayToRoll] = targets.PerUnit[TuneEffect.SwayToRoll] / 3;
            var api = new FakeApi();
            api.Profile.Find("Sway to roll").Ranges[0].InputLimit = 2.5;   // limit reached at 2.5 g at 100 %
            var ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, weak);
            // inputs peak ~1.4 * amp; amp = 5/3.6 g -> p98 about 1.9 g; limit input must stay >= p98/0.85 -> intensity <= 100*2.5*0.85/1.9 ~ 112
            var sr = ts.Results.First(r => r.Effect == TuneEffect.SwayToRoll);
            Check(api.Intensity(TuneEffect.SwayToRoll) < 125 && sr.Note != null && sr.Note.Contains("travel limit"), $"Tune_CeilingCapsIntensity ({api.Intensity(TuneEffect.SwayToRoll):F0} %, {sr.Note})");
        }

        // linearity: a response that flattens (ceiling) after the change is put back, not kept
        {
            var weak = new Dictionary<TuneEffect, double>(resp); weak[TuneEffect.Pitch] = targets.PerUnit[TuneEffect.Pitch] / 2;
            var api = new FakeApi(); var ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, weak, sat: 2.0);
            var pr = ts.Results.First(r => r.Effect == TuneEffect.Pitch);
            Check(Near(api.Intensity(TuneEffect.Pitch), 100, 1e-6) && pr.Note != null && pr.Note.Contains("flattens"), "Tune_NonlinearResponse_PutsBack");
        }

        // tiny heave (0.03 g at the seat) is still measured
        {
            var api = new FakeApi(); var ts = new TuneSession(api, targets, "lotus", 0.07); ts.Start();
            DriveUntilDone(ts, api, resp, ampScale: 0.05);
            var hv = ts.Results.First(r => r.Effect == TuneEffect.Heave);
            Check(hv.SlopeBefore.HasValue, "Tune_TinyHeave_Measured");
        }

        // parser: limits, units and the profile name
        {
            var snap = ProfileDetailsParser.Parse(System.IO.File.ReadAllText("Tests/profile_details.json"));
            var sw = snap.Find("Sway to roll").Ranges[0]; var pi = snap.Find("Pitch").Ranges[0];
            Check(snap.Name == "SimHub defaults, adjusted to the platform (200 mm)" && Near(sw.InputLimit, 24.207458 / 9.81, 1e-3) && Near(pi.InputLimit, 7.0212, 1e-3),
                  "Parse_ReadsLimitsInTuneUnits");
        }

        // reference car: measure only, nothing changes, the measured slopes become the targets
        {
            var api = new FakeApi(); var ts = new TuneSession(api, targets, "e30", 0.07) { MeasureOnly = true }; ts.Start();
            DriveUntilDone(ts, api, resp, car: "e30");
            bool untouched = !api.Calls.Any(c => c.StartsWith("Set "));
            var sw = ts.Results.First(r => r.Effect == TuneEffect.SwayToRoll);
            Check(ts.Phase == TunePhase.Done && untouched && sw.SlopeBefore.HasValue && Near(sw.SlopeBefore.Value, resp[TuneEffect.SwayToRoll], 0.05 * resp[TuneEffect.SwayToRoll]),
                  "Tune_MeasureOnly_ChangesNothing_ReportsSlopes");
            var tt = TargetTable.Defaults(); int n = tt.TakeFrom(ts.Results);
            Check(n == 5 && Near(tt.PerUnit[TuneEffect.SwayToRoll], sw.SlopeBefore.Value, 1e-9) && Near(tt.PerUnit[TuneEffect.TractionLossToRoll], TargetTable.Defaults().PerUnit[TuneEffect.TractionLossToRoll], 1e-9),
                  "TargetTable.TakeFrom_UsesMeasuredSlopes_KeepsUnmeasured");
        }

        // profile binding: a new profile starts clean
        {
            var st = new CarSetupStore();
            st.Cars["lotus"] = new CarSetup { Car = "lotus", IntensityByEffectName = new Dictionary<string, double> { { "Pitch|ScalingRange", 275 } } };
            st.BaseIntensities["Pitch|ScalingRange"] = 97;
            bool changed = st.BindProfile("200 mm - autotune");
            Check(changed && st.ProfileName == "200 mm - autotune" && st.Cars.Count == 0 && st.BaseIntensities.Count == 0, "BindProfile_NewProfile_StartsClean");
            st.Cars["e30"] = new CarSetup { Car = "e30" };
            Check(!st.BindProfile("200 mm - autotune") && st.Cars.Count == 1, "BindProfile_SameProfile_KeepsCars");
        }
    }

    // ---- 1.4.2: hand edits in SimHub are adopted, never reverted ---------------------------------------------
    static void Tune142Tests()
    {
        Func<CarSetupStore> mk = () =>
        {
            var st = new CarSetupStore { ProfileName = "p" };
            st.Cars["lotus"] = new CarSetup { Car = "lotus", IntensityByEffectName = new Dictionary<string, double> { { "Surge to pitch|Pos", 51 }, { "Heave|ScalingRange", 73 } } };
            st.BaseIntensities = new Dictionary<string, double> { { "Surge to pitch|Pos", 40 }, { "Heave|ScalingRange", 80 } };
            return st;
        };

        var a = mk(); a.MarkApplied("lotus", a.IntensitiesFor("lotus"));
        var ch = a.AdoptManualChanges(new Dictionary<string, double> { { "Surge to pitch|Pos", 42 }, { "Heave|ScalingRange", 180 } });
        Check(ch.Count == 2 && Near(a.Cars["lotus"].IntensityByEffectName["Surge to pitch|Pos"], 42, 1e-9) && Near(a.IntensitiesFor("lotus")["Heave|ScalingRange"], 180, 1e-9)
              && Near(a.BaseIntensities["Heave|ScalingRange"], 80, 1e-9), "Adopt_TunedCar_StoresHandEdit");
        Check(a.AdoptManualChanges(new Dictionary<string, double> { { "Surge to pitch|Pos", 42.2 }, { "Heave|ScalingRange", 180 } }).Count == 0, "Adopt_SameValues_NothingNew (0.5 % tolerance)");

        var b = mk(); b.MarkApplied("e30", b.IntensitiesFor("e30"));   // untuned car -> base values were applied
        b.AdoptManualChanges(new Dictionary<string, double> { { "Surge to pitch|Pos", 35 }, { "Heave|ScalingRange", 80 } });
        Check(Near(b.BaseIntensities["Surge to pitch|Pos"], 35, 1e-9) && Near(b.Cars["lotus"].IntensityByEffectName["Surge to pitch|Pos"], 51, 1e-9), "Adopt_UntunedCar_UpdatesBaseOnly");

        var c = mk();
        Check(c.AdoptManualChanges(new Dictionary<string, double> { { "Surge to pitch|Pos", 1 } }).Count == 0, "Adopt_NothingAppliedYet_DoesNothing");

        // upgrade from 1.4.1: the reference car's stored values count as last applied, so today's SimHub values are adopted
        var d = mk(); d.ReferenceCar = "lotus"; d.MigrateLastApplied();
        d.AdoptManualChanges(new Dictionary<string, double> { { "Surge to pitch|Pos", 42 }, { "Heave|ScalingRange", 73 } });
        Check(Near(d.Cars["lotus"].IntensityByEffectName["Surge to pitch|Pos"], 42, 1e-9), "MigrateLastApplied_FromReferenceCar");

        // binding another profile clears it
        var e = mk(); e.MarkApplied("lotus", e.IntensitiesFor("lotus")); e.BindProfile("other");
        Check(e.LastAppliedCar == null && e.LastApplied.Count == 0, "BindProfile_ClearsLastApplied");
    }

    // ---- 1.5.0: car types (presets on top of the reference, or an own reference per type) ----------------------
    static void CarTypeTests()
    {
        Check(CarTypes.Guess("AssettoCorsaRally", "Peugeot 306 II Maxi Kit") == "Rally" && CarTypes.Guess("CodemastersDirtRally2", "Volkswagen Golf GTI 16V") == "Rally"
              && CarTypes.Guess("AssettoCorsa", "Lotus Evora GTC") == "GT" && CarTypes.Guess("AssettoCorsa", "Tatuus FA01") == "Formula"
              && CarTypes.Guess("AssettoCorsa", "BMW M3 E30 Gr.A 92") == "Touring" && CarTypes.Guess("AssettoCorsa", "Some Car") == "GT", "CarTypes.Guess");

        Func<CarSetupStore> mk = () =>
        {
            var st = new CarSetupStore { ProfileName = "p" };
            st.Targets.PerUnit[TuneEffect.SurgeToPitch] = 1.4; st.Targets.PerUnit[TuneEffect.Roll] = 0.24;
            st.Cars["lotus"] = new CarSetup { Car = "lotus", IntensityByEffectName = new Dictionary<string, double> { { "Heave|ScalingRange", 130 }, { "Rear Traction loss to roll|TractionLossRange", 72 }, { "Pitch|ScalingRange", 65 } } };
            st.ReferenceCar = "lotus"; st.TypeByCar["lotus"] = "GT";
            st.Types["GT"].ReferenceCar = "lotus"; st.Types["GT"].ReferenceStrengths = new Dictionary<string, double>(st.Cars["lotus"].IntensityByEffectName);
            st.Types["GT"].Measured = new Dictionary<TuneEffect, double> { { TuneEffect.SurgeToPitch, 1.4 }, { TuneEffect.Roll, 0.24 } };
            return st;
        };

        var a = mk();
        var rally = a.TargetsFor("Rally"); var formula = a.TargetsFor("Formula");
        Check(Near(rally.PerUnit[TuneEffect.SurgeToPitch], 1.4 * 0.9, 1e-9) && Near(formula.PerUnit[TuneEffect.Roll], 0.24 * 0.6, 1e-9)
              && Near(a.TargetsFor("GT").PerUnit[TuneEffect.SurgeToPitch], 1.4, 1e-9), "TargetsFor_PresetType_ScalesReference");
        var hv = a.PresetStrengths("Rally", TuneEffect.Heave); var tl = a.PresetStrengths("Drift", TuneEffect.TractionLossToRoll);
        Check(Near(hv["Heave|ScalingRange"], 195, 1e-9) && Near(tl["Rear Traction loss to roll|TractionLossRange"], 72 * 1.6, 1e-9) && hv.Count == 1, "PresetStrengths_HandSetEffects_FromReferenceCar");

        // own reference for Rally: its measured targets and strengths win over the preset
        a.RegisterReference("Rally", "306", new Dictionary<TuneEffect, double> { { TuneEffect.SurgeToPitch, 1.1 } }, new Dictionary<string, double> { { "Heave|ScalingRange", 160 } });
        Check(Near(a.TargetsFor("Rally").PerUnit[TuneEffect.SurgeToPitch], 1.1, 1e-9) && Near(a.TargetsFor("Rally").PerUnit[TuneEffect.Roll], 0.24 * 1.2, 1e-9)
              && Near(a.PresetStrengths("Rally", TuneEffect.Heave)["Heave|ScalingRange"], 160, 1e-9) && a.ReferenceCar == "lotus", "RegisterReference_OwnTypeReferenceWins_GlobalStays");

        // changing a type's percentage rescales the cars of that type only
        var b = mk();
        b.Cars["306"] = new CarSetup { Car = "306", IntensityByEffectName = new Dictionary<string, double> { { "Heave|ScalingRange", 195 } } }; b.TypeByCar["306"] = "Rally";
        b.Cars["f3"] = new CarSetup { Car = "f3", IntensityByEffectName = new Dictionary<string, double> { { "Heave|ScalingRange", 104 } } }; b.TypeByCar["f3"] = "Formula";
        b.SetTypeFactor("Rally", TuneEffect.Heave, 1.2);
        Check(Near(b.Cars["306"].IntensityByEffectName["Heave|ScalingRange"], 156, 1e-9) && Near(b.Cars["f3"].IntensityByEffectName["Heave|ScalingRange"], 104, 1e-9)
              && Near(b.Types["Rally"].Factor[TuneEffect.Heave], 1.2, 1e-9), "SetTypeFactor_RescalesThatTypeOnly");

        // a hand edit on the reference car also updates its type's reference strengths
        var c = mk(); c.MarkApplied("lotus", c.IntensitiesFor("lotus"));
        c.AdoptManualChanges(new Dictionary<string, double> { { "Heave|ScalingRange", 110 }, { "Rear Traction loss to roll|TractionLossRange", 72 }, { "Pitch|ScalingRange", 65 } });
        Check(Near(c.Types["GT"].ReferenceStrengths["Heave|ScalingRange"], 110, 1e-9) && Near(c.PresetStrengths("Rally", TuneEffect.Heave)["Heave|ScalingRange"], 165, 1e-9), "Adopt_ReferenceCar_UpdatesTypeReference");

        // upgrade from 1.4.x: the existing reference becomes the reference of its guessed type
        var d = new CarSetupStore { ProfileName = "p", ReferenceCar = "Lotus Evora GTC" };
        d.Cars["Lotus Evora GTC"] = new CarSetup { Car = "Lotus Evora GTC", IntensityByEffectName = new Dictionary<string, double> { { "Heave|ScalingRange", 73 } } };
        d.Targets.PerUnit[TuneEffect.SwayToRoll] = 1.51;
        d.MigrateTypes("AssettoCorsa");
        Check(d.TypeOf("Lotus Evora GTC", "AssettoCorsa") == "GT" && d.Types["GT"].ReferenceCar == "Lotus Evora GTC" && Near(d.Types["GT"].Measured[TuneEffect.SwayToRoll], 1.51, 1e-9)
              && !d.Types["GT"].Measured.ContainsKey(TuneEffect.Heave) && Near(d.Types["GT"].ReferenceStrengths["Heave|ScalingRange"], 73, 1e-9), "MigrateTypes_ExistingReferenceBecomesGT");
        Check(d.TypeOf("Tatuus FA01", "AssettoCorsa") == "Formula", "TypeOf_UnassignedCar_IsGuessed");
    }

    // ---- 1.5.3: Surge to pitch measured and tuned per side (acceleration / braking) ---------------------------
    static FakeApi SplitApi(double negPct, double posPct)
    {
        var api = new FakeApi();
        api.Profile.Find("Surge to pitch").Ranges = new List<RangeState>
        {
            new RangeState { Id = "SeparateScalingRange.Negative", Pct = negPct, MinPct = 1, MaxPct = 400 },
            new RangeState { Id = "SeparateScalingRange.Positive", Pct = posPct, MinPct = 1, MaxPct = 400 },
        };
        return api;
    }

    static void SurgeSplitTests()
    {
        var targets = TargetTable.Defaults();
        var resp = new Dictionary<TuneEffect, double>(); foreach (var e in TuneEffects.Order) resp[e] = targets.PerUnit[e];
        // seat: acceleration (x<0) 1.6 deg/g at 100 %, braking (x>0) 0.35 deg/g at 100 %  -> one slope fits badly
        Func<FakeApi, Func<TuneEffect, double, double>> seat = api => (e, xd) => e != TuneEffect.SurgeToPitch ? double.NaN
            : xd < 0 ? 1.6 * api.Range(e, "SeparateScalingRange.Negative") / 100 * xd : 0.35 * api.Range(e, "SeparateScalingRange.Positive") / 100 * xd;

        // reference: both sides measured, nothing changed
        {
            var api = SplitApi(100, 100); var ts = new TuneSession(api, targets, "lotus", 0.07) { MeasureOnly = true }; ts.Start();
            DriveUntilDone(ts, api, resp, seat: seat(api));
            var r = ts.Results.First(x => x.Effect == TuneEffect.SurgeToPitch);
            Check(r.SideBefore.ContainsKey(-1) && r.SideBefore.ContainsKey(1) && Near(r.SideBefore[-1], 1.6, 0.08) && Near(r.SideBefore[1], 0.35, 0.02)
                  && !api.Calls.Any(c => c.StartsWith("Set ")), "Split_Reference_MeasuresBothSides");
            var tt = TargetTable.Defaults(); tt.TakeFrom(ts.Results);
            Check(Near(tt.Target(TuneEffect.SurgeToPitch, -1), r.SideBefore[-1], 1e-9) && Near(tt.Target(TuneEffect.SurgeToPitch, 1), r.SideBefore[1], 1e-9)
                  && Near(tt.Target(TuneEffect.SwayToRoll, 1), tt.PerUnit[TuneEffect.SwayToRoll], 1e-9), "TakeFrom_StoresSideTargets");
            Check(r.SideIntensityBefore.Count == 2 && Near(r.SideIntensityBefore[-1], 100, 1e-9) && Near(r.SideIntensityBefore[1], 100, 1e-9)
                  && r.SideIntensityAfter.Count == 0, "Split_Reference_ReportHasBothSides");
        }

        // tune: each side goes to its own target (accel 0.8 -> 50 %, braking 0.7 -> 200 %)
        {
            var t2 = TargetTable.Defaults(); t2.SideTargets["SurgeToPitch|-1"] = 0.8; t2.SideTargets["SurgeToPitch|1"] = 0.7;
            var api = SplitApi(100, 100); var ts = new TuneSession(api, t2, "e30", 0.07); ts.Start();
            DriveUntilDone(ts, api, resp, car: "e30", seat: seat(api));
            Check(Near(api.Range(TuneEffect.SurgeToPitch, "SeparateScalingRange.Negative"), 50, 3) && Near(api.Range(TuneEffect.SurgeToPitch, "SeparateScalingRange.Positive"), 200, 10),
                  $"Split_Tune_EachSideToItsTarget ({api.Range(TuneEffect.SurgeToPitch, "SeparateScalingRange.Negative"):F0} / {api.Range(TuneEffect.SurgeToPitch, "SeparateScalingRange.Positive"):F0})");
            var r2 = ts.Results.First(x => x.Effect == TuneEffect.SurgeToPitch);
            Check(r2.SideIntensityAfter.Count == 2 && Near(r2.SideIntensityAfter[-1], api.Range(TuneEffect.SurgeToPitch, "SeparateScalingRange.Negative"), 1e-9)
                  && Near(r2.SideIntensityAfter[1], api.Range(TuneEffect.SurgeToPitch, "SeparateScalingRange.Positive"), 1e-9)
                  && r2.SideAfter.ContainsKey(-1) && r2.SideAfter.ContainsKey(1), "Split_Tune_ReportHasBothSides");
        }

        // 1.5.4: the seat sits slightly nose-down at zero input (as measured on the rig, about -0.2 deg): both sides still measured
        {
            var api = SplitApi(100, 100); var ts = new TuneSession(api, targets, "lotus", 0.07) { MeasureOnly = true }; ts.Start();
            var sf = seat(api);
            DriveUntilDone(ts, api, resp, seat: (e, xd) => { double v = sf(e, xd); return double.IsNaN(v) ? v : v - 0.25; });
            var r = ts.Results.First(x => x.Effect == TuneEffect.SurgeToPitch);
            Check(r.SideBefore.ContainsKey(-1) && r.SideBefore.ContainsKey(1) && Near(r.SideBefore[-1], 1.6, 0.1) && Near(r.SideBefore[1], 0.35, 0.04),
                  "Split_Reference_SeatOffset_BothSidesMeasured (" + string.Join(", ", r.SideBefore.Select(k => k.Key + ":" + k.Value.ToString("F2"))) + ")");
        }

        // 1.5.4: braking is short and scattered (sample R2 well under 0.5) but linear on average: still measured
        {
            var api = SplitApi(100, 100); var ts = new TuneSession(api, targets, "lotus", 0.07) { MeasureOnly = true }; ts.Start();
            var sf = seat(api); uint lcg = 12345;
            DriveUntilDone(ts, api, resp, seat: (e, xd) =>
            {
                double v = sf(e, xd); if (double.IsNaN(v)) return v;
                lcg = lcg * 1664525u + 1013904223u; double n = ((lcg >> 8) / 16777216.0 - 0.5) * 1.6;   // +-0.8 deg uniform noise
                return xd > 0 ? v + n : v;
            });
            var r = ts.Results.First(x => x.Effect == TuneEffect.SurgeToPitch);
            Check(r.SideBefore.ContainsKey(1) && Near(r.SideBefore[1], 0.35, 0.06) && r.SideBefore.ContainsKey(-1) && Near(r.SideBefore[-1], 1.6, 0.1),
                  "Split_Reference_ScatteredBraking_Measured (" + string.Join(", ", r.SideBefore.Select(k => k.Key + ":" + k.Value.ToString("F2"))) + ")");
        }

        // 1.5.4: only one side measured -> the other side keeps its old target, the single target is not replaced by one side
        {
            var st = new CarSetupStore { ReferenceCar = "lotus" }; st.TypeByCar["lotus"] = "GT";
            st.Targets.PerUnit[TuneEffect.SurgeToPitch] = 1.0;
            st.RegisterReference("GT", "lotus", new Dictionary<TuneEffect, double> { { TuneEffect.SurgeToPitch, 1.9 } }, new Dictionary<string, double>(),
                                 new Dictionary<string, double> { { "SurgeToPitch|-1", 1.9 } });
            Check(st.Targets.HasSides(TuneEffect.SurgeToPitch) && Near(st.Targets.Target(TuneEffect.SurgeToPitch, -1), 1.9, 1e-9) && Near(st.Targets.Target(TuneEffect.SurgeToPitch, 1), 1.0, 1e-9)
                  && Near(st.Targets.PerUnit[TuneEffect.SurgeToPitch], 1.45, 1e-9), "RegisterReference_OneSide_KeepsOtherSide");
            st.RegisterReference("GT", "lotus", new Dictionary<TuneEffect, double> { { TuneEffect.SurgeToPitch, 0.7 } }, new Dictionary<string, double>(),
                                 new Dictionary<string, double> { { "SurgeToPitch|1", 0.7 } });
            Check(Near(st.Targets.Target(TuneEffect.SurgeToPitch, -1), 1.9, 1e-9) && Near(st.Targets.Target(TuneEffect.SurgeToPitch, 1), 0.7, 1e-9), "RegisterReference_OtherSideLater_KeepsFirst");
        }

        // targets per type keep the sides (percentage applies to both)
        {
            var st = new CarSetupStore { ReferenceCar = "lotus" }; st.TypeByCar["lotus"] = "GT";
            st.Targets.SideTargets["SurgeToPitch|-1"] = 1.6; st.Targets.SideTargets["SurgeToPitch|1"] = 0.7;
            var f = st.TargetsFor("Formula");
            Check(Near(f.Target(TuneEffect.SurgeToPitch, -1), 1.6 * 1.15, 1e-9) && Near(f.Target(TuneEffect.SurgeToPitch, 1), 0.7 * 1.15, 1e-9), "TargetsFor_KeepsSideTargets");
            st.SetTarget(TuneEffect.SurgeToPitch, st.Targets.PerUnit[TuneEffect.SurgeToPitch] * 2);
            Check(Near(st.Targets.Target(TuneEffect.SurgeToPitch, 1), 1.4, 1e-9), "SetTarget_ScalesSideTargets");
            st.RegisterReference("GT", "lotus", new Dictionary<TuneEffect, double> { { TuneEffect.SurgeToPitch, 1.2 } }, new Dictionary<string, double>());
            Check(!st.Targets.HasSides(TuneEffect.SurgeToPitch) && Near(st.Targets.Target(TuneEffect.SurgeToPitch, 1), 1.2, 1e-9), "RegisterReference_WithoutSides_ClearsOldSides");
        }
    }
}
