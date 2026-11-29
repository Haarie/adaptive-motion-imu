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
                                 Func<TuneEffect, bool> noInput = null, Func<double, string> carAt = null, double ampScale = 1)
    {
        double t = 0; var X = new Func<double, double>(s => Math.Sin(2 * Math.PI * 0.11 * s) + 0.4 * Math.Sin(2 * Math.PI * 0.37 * s + 1));
        var hist = new Queue<double>();
        while (t < maxSec && (ts.Phase == TunePhase.Measuring || ts.Phase == TunePhase.Confirming || ts.Phase == TunePhase.Checking))
        {
            var e = ts.Current;
            double amp = ampScale * (TuneEffects.IsHeave(e) ? 1.6 : 5.0 / ts.Targets.PerUnit[e]);   // input that gives ~5° (heave 0.4 g) at the target
            double x = (noInput != null && noInput(e) && ts.Phase != TunePhase.Checking) ? 0.05 * X(t) : amp * X(t);
            hist.Enqueue(x); double xd = hist.Count > 7 ? hist.Dequeue() : 0;   // 70 ms rig delay
            double y = ts.Phase == TunePhase.Checking ? 4.0 * X(t) : respPerUnit[e] * api.Intensity(e) / 100.0 * xd;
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

        var api = new FakeApi(); var ts = new TuneSession(api, targets, "lotus", 0.07);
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
}
