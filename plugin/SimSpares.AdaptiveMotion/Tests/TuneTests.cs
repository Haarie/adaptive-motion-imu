using System;
using System.Collections.Generic;
using System.Linq;
using SimSpares.AdaptiveMotion.Core;

static partial class CoreTests
{
    static void TuneTests()
    {
        FitTests();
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
