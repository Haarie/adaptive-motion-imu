using System;

namespace SimSpares.AdaptiveMotion.Core
{
    public sealed class FitResult { public double Slope; public double R2; public int N; }

    /// <summary>
    /// Response of one motion effect: seat response y against game input x, y delayed by the rig (lagSec).
    /// Least-squares slope through the origin over the samples whose |y| lies in [yMin, yMax]
    /// (below: noise; above: soft limiter / closed-loop knee bend the curve).
    /// </summary>
    public static class EffectFit
    {
        public static FitResult Fit(double[] x, double[] y, double[] t, double lagSec, double yMin, double yMax, int minN = 300)
        {
            if (x == null || y == null || t == null) return null;
            int n = Math.Min(x.Length, Math.Min(y.Length, t.Length));
            if (n < 2) return null;
            double dt = (t[n - 1] - t[0]) / (n - 1);
            int k = dt > 0 ? (int)Math.Round(lagSec / dt) : 0;
            double sxy = 0, sxx = 0, sy = 0, syy = 0; int m = 0;
            for (int i = k; i < n; i++)
            {
                double yi = y[i], xi = x[i - k];
                double a = Math.Abs(yi);
                if (a < yMin || a > yMax || double.IsNaN(xi) || double.IsNaN(yi)) continue;
                sxy += xi * yi; sxx += xi * xi; sy += yi; syy += yi * yi; m++;
            }
            if (m < minN || sxx <= 0) return null;
            double slope = sxy / sxx;
            double ssRes = syy - 2 * slope * sxy + slope * slope * sxx;
            double ssTot = syy - sy * sy / m;
            double r2 = ssTot > 0 ? 1 - ssRes / ssTot : 0;
            if (r2 < 0.5) return null;
            return new FitResult { Slope = slope, R2 = r2, N = m };
        }
    }
}
