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
        Check(tt.PerUnit.Count == 6 && Near(tt.PerUnit[TuneEffect.SurgeToPitch], 4.0, 1e-9), "TargetTable defaults: six effects");
        tt.Scale(0.5);
        Check(Near(tt.PerUnit[TuneEffect.SwayToRoll], 1.5, 1e-9), "TargetTable.Scale");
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
