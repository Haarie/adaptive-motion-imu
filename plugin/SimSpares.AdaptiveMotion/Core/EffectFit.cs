using System;

namespace SimSpares.AdaptiveMotion.Core
{
    public sealed class FitResult { public double Slope; public double R2; public int N; public double LagSec; }

    /// <summary>
    /// Response of one motion effect: seat response y against game input x, y delayed by the rig (lagSec).
    /// Least-squares slope through the origin over the samples whose |y| lies in [yMin, yMax]
    /// (below: noise; above: soft limiter / closed-loop knee bend the curve).
    /// </summary>
    public static class EffectFit
    {
        public static FitResult Fit(double[] x, double[] y, double[] t, double lagSec, double yMin, double yMax, int minN = 300, int xSign = 0)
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
                if ((xSign > 0 && !(xi > 0)) || (xSign < 0 && !(xi < 0))) continue;   // one side only (acceleration / braking)
                sxy += xi * yi; sxx += xi * xi; sy += yi; syy += yi * yi; m++;
            }
            if (m < minN || sxx <= 0) return null;
            double slope = sxy / sxx;
            double ssRes = syy - 2 * slope * sxy + slope * slope * sxx;
            double ssTot = syy - sy * sy / m;
            double r2 = ssTot > 0 ? 1 - ssRes / ssTot : 0;
            if (r2 < 0.5) return null;
            return new FitResult { Slope = slope, R2 = r2, N = m, LagSec = lagSec };
        }

        /// <summary>
        /// Fit with the delay searched between lagMin and lagMax (20 ms steps): SimHub's effect smoothing adds a delay
        /// that depends on the setting, so the best-correlated delay is used instead of a fixed one.
        /// </summary>
        public static FitResult FitBestLag(double[] x, double[] y, double[] t, double lagMin, double lagMax, double yMin, double yMax, int minN = 300, int xSign = 0)
        {
            FitResult best = null;
            for (double lag = lagMin; lag <= lagMax + 1e-9; lag += 0.02)
            {
                var f = Fit(x, y, t, lag, yMin, yMax, minN, xSign);
                if (f != null && (best == null || f.R2 > best.R2)) best = f;
            }
            return best;
        }
    
        /// <summary>
        /// One input side (xSign -1 / +1), fitted through the mean seat response per input bin (12 bins up to the 99th percentile
        /// of |x|, at least 50 samples each) instead of through the samples: braking moments are short and scattered around
        /// a straight average, which sinks a per-sample R2. Bins whose mean |y| exceeds yMax (ceiling) are left out.
        /// Needs 3 bins and a weighted R2 of 0.8 over the bin means; the delay is searched as in FitBestLag.
        /// </summary>
        public static FitResult FitBinnedBestLag(double[] x, double[] y, double[] t, double lagMin, double lagMax, double yMax, int xSign, int bins = 12, int minPerBin = 50)
        {
            if (x == null || y == null || t == null || xSign == 0) return null;
            int n = Math.Min(x.Length, Math.Min(y.Length, t.Length));
            if (n < 2) return null;
            var side = new System.Collections.Generic.List<double>();
            for (int i = 0; i < n; i++) if (!double.IsNaN(x[i]) && Math.Sign(x[i]) == xSign) side.Add(Math.Abs(x[i]));
            if (side.Count < bins * minPerBin / 2) return null;
            side.Sort();
            double hi = side[(int)(0.99 * (side.Count - 1))];
            if (!(hi > 0)) return null;
            double step = hi / bins;
            double dt = (t[n - 1] - t[0]) / (n - 1);
            // delay: highest sample correlation on this side (scatter lowers it at every delay alike, a wrong delay flattens the means)
            double bestLag = lagMin, bestR = double.NegativeInfinity;
            for (double lag = lagMin; lag <= lagMax + 1e-9; lag += 0.02)
            {
                int k = dt > 0 ? (int)Math.Round(lag / dt) : 0;
                double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0; int c = 0;
                for (int i = k; i < n; i++)
                {
                    double xi = x[i - k], yi = y[i];
                    if (double.IsNaN(xi) || double.IsNaN(yi) || Math.Sign(xi) != xSign || Math.Abs(xi) < step / 2) continue;
                    sx += xi; sy += yi; sxx += xi * xi; syy += yi * yi; sxy += xi * yi; c++;
                }
                if (c < bins * minPerBin / 2) continue;
                double vx = sxx - sx * sx / c, vy = syy - sy * sy / c, cv = sxy - sx * sy / c;
                double r = vx > 0 && vy > 0 ? Math.Abs(cv) / Math.Sqrt(vx * vy) : 0;
                if (r > bestR) { bestR = r; bestLag = lag; }
            }
            if (double.IsNegativeInfinity(bestR)) return null;
            FitResult best = null;
            for (double lag = bestLag; lag <= bestLag + 1e-9; lag += 0.02)
            {
                int k = dt > 0 ? (int)Math.Round(lag / dt) : 0;
                double[] sum = new double[bins + 1], sumx = new double[bins + 1]; var cnt = new int[bins + 1];
                for (int i = k; i < n; i++)
                {
                    double xi = x[i - k], yi = y[i];
                    if (double.IsNaN(xi) || double.IsNaN(yi) || Math.Sign(xi) != xSign) continue;
                    int b = (int)Math.Round(Math.Abs(xi) / step);
                    if (b < 1 || b > bins) continue;   // bin 0 is the noise around zero input
                    sum[b] += yi; sumx[b] += xi; cnt[b]++;
                }
                double sxy = 0, sxx = 0, sw = 0, swx = 0, swy = 0, swyy = 0; int used = 0, m = 0;
                for (int b = 1; b <= bins; b++)
                {
                    if (cnt[b] < minPerBin) continue;
                    double xb = sumx[b] / cnt[b], yb = sum[b] / cnt[b], w = cnt[b];
                    if (Math.Abs(yb) > yMax) continue;
                    sxy += w * xb * yb; sxx += w * xb * xb; sw += w; swx += w * xb; swy += w * yb; swyy += w * yb * yb; used++; m += cnt[b];
                }
                if (used < 3 || sxx <= 0) continue;
                // straight line with an offset: the seat is rarely exactly level at zero input (and lags around zero crossings),
                // and through the origin that offset would tilt one side's slope
                double mx = swx / sw, my = swy / sw;
                double cxx = sxx - sw * mx * mx, cxy = sxy - sw * mx * my;
                if (cxx <= 0) continue;
                double slope = cxy / cxx, c0 = my - slope * mx;
                double ssTot = swyy - swy * swy / sw;
                double ssRes = ssTot - slope * cxy;
                double r2 = ssTot > 0 ? 1 - ssRes / ssTot : 0;
                if (r2 < 0.8) continue;
                if (best == null || r2 > best.R2) best = new FitResult { Slope = slope, R2 = r2, N = m, LagSec = lag };
            }
            return best;
        }
    }
}
