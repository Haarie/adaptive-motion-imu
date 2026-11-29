// Simulated tune: TuneSession + the real SimHubMotionApi client against fake_simhub.py.
// A synthetic car drives sine inputs; the "seat" answers with (strength/100) × response-per-unit × input, for the isolated effect only.
using System; using System.Linq; using SimSpares.AdaptiveMotion.Core; using SimSpares.AdaptiveMotion.IO;
class SimTune
{
    static double RespPerUnit(TuneEffect e) => e == TuneEffect.Heave ? 0.5 : e == TuneEffect.TractionLossToRoll ? 0.2 : e == TuneEffect.SurgeToPitch ? 9 : 5;
    static double Amp(TuneEffect e, double target) => e == TuneEffect.Heave ? 1.6 : 5.0 / target;
    static int Run(SimHubMotionApi api, string car, Func<double, string> carAt, double stopAt)
    {
        var targets = TargetTable.Defaults();
        var ts = new TuneSession(api, targets, car, 0.07);
        ts.Start();
        double t = 0; ProfileSnapshot snap = api.Read(); double nextRead = 0;
        while ((ts.Phase == TunePhase.Measuring || ts.Phase == TunePhase.Confirming || ts.Phase == TunePhase.Checking) && t < 5000)
        {
            if (t >= nextRead) { snap = api.Read(); nextRead = t + 1; }
            if (t >= stopAt) { ts.Stop("stopped by you"); break; }
            var e = ts.Current;
            double x = Amp(e, targets.PerUnit[e]) * Math.Sin(2 * Math.PI * 0.2 * t);
            var st = snap.Find(TuneEffects.SimHubName(e));
            double pct = st.Ranges.Count == 2 ? (x < 0 ? st.Ranges[0].Pct : st.Ranges[1].Pct) : st.IntensityPct;
            double xd = Amp(e, targets.PerUnit[e]) * Math.Sin(2 * Math.PI * 0.2 * (t - 0.07));
            double y = ts.Phase == TunePhase.Checking ? 4.2 * Math.Sin(t) : -RespPerUnit(e) * pct / 100 * xd;   // opposite sign convention on purpose
            ts.Add(new TuneSample { T = t, InputX = x, SeatY = y, SeatLimit = TuneEffects.IsHeave(e) && ts.Phase != TunePhase.Checking ? 0.6 : 7, Laps = (int)(t / 60), Car = carAt(t) });
            t += 0.02;
        }
        Console.WriteLine($"{car}: {ts.Phase} {ts.AbortReason}  peak {ts.PeakDemand:F2}");
        foreach (var r in ts.Results) Console.WriteLine($"  {TuneEffects.SimHubName(r.Effect),-28} {r.IntensityBefore,6:F1} -> {r.IntensityAfter,6:F1}  slope {r.SlopeBefore:F3} -> {r.SlopeAfter:F3}  {r.Note}");
        return ts.Phase == TunePhase.Done ? 0 : 1;
    }
    static void Main(string[] a)
    {
        var api = new SimHubMotionApi("http://127.0.0.1:" + a[0] + "/api/Motion/");
        Console.WriteLine("== 1. full run (all six effects)");
        Run(api, "lotus", t => "lotus", 1e9);
        var after = api.Read();
        bool iso = after.Effects.Any(e => e.Isolated);
        Console.WriteLine("isolation left on: " + iso);
        Console.WriteLine("== 2. abort mid-run (car change) -> restores");
        var snap2 = api.Read();
        Run(api, "lotus", t => t < 150 ? "lotus" : "e30", 1e9);
        var after2 = api.Read();
        bool same = snap2.Effects.All(e => e.Ranges.All(r => Math.Abs(after2.Find(e.Name).Ranges.First(q => q.Id == r.Id).Pct - r.Pct) < 0.01)) && !after2.Effects.Any(e => e.Isolated);
        Console.WriteLine("restored after abort: " + same);
        Console.WriteLine("== 3. recovery from an interrupted tune (SimHub closed mid-run)");
        var backup = api.Read();
        api.SetIsolated(backup.Find("Heave").EffectId, true); api.SetIntensity(backup.Find("Pitch").EffectId, "ScalingRange", 12);
        TuneRecovery.Restore(api, backup);
        var after3 = api.Read();
        Console.WriteLine("recovered: " + (Math.Abs(after3.Find("Pitch").IntensityPct - backup.Find("Pitch").IntensityPct) < 0.01 && !after3.Effects.Any(e => e.Isolated)));
    }
}
