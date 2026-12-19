using System;
using System.Collections.Generic;
using System.Linq;
using SimSpares.AdaptiveMotion.Core;

static partial class CoreTests
{
    // AC-like limiter: rpm saws between ~7020 and ~7190 at full throttle
    static double SawRpm(double t) => 7105 + 85 * Math.Sign(Math.Sin(2 * Math.PI * 9 * t));

    static void LimiterTests()
    {
        // 1. climbing through the revs once (no limiter) learns nothing and never engages
        {
            var lim = new LimiterDamper(new Dictionary<string, double>());
            bool any = false;
            for (double t = 0; t < 3; t += 0.016) { lim.Update("e30", 3000 + 1300 * t, 1, 150, t); any |= lim.Engaged; }
            Check(!any && double.IsNaN(lim.LimiterRpm("e30")), "Limiter_Climb_NoLearn");
        }
        // 2. a steady top-speed plateau at full throttle (no saw) is not taken for the limiter
        {
            var lim = new LimiterDamper(new Dictionary<string, double>());
            for (double t = 0; t < 5; t += 0.016) lim.Update("e30", Math.Min(6900, 5000 + 2000 * t) + 3 * Math.Sin(t * 7), 1, 250, t);
            Check(double.IsNaN(lim.LimiterRpm("e30")), "Limiter_Plateau_NoLearn");
        }
        // 3. a real limiter hit is learned within half a second and engages; a shift releases it
        {
            var learned = new Dictionary<string, double>();
            var lim = new LimiterDamper(learned); double t = 0; bool engagedLate = false;
            for (; t < 1.0; t += 0.016) { lim.Update("lotus", SawRpm(t), 1, 140, t); if (t > 0.6) engagedLate |= lim.Engaged; }
            double l = lim.LimiterRpm("lotus");
            Check(engagedLate && learned.ContainsKey("lotus") && Near(l, 7190, 15), "Limiter_Learned (" + l.ToString("F0") + ")");
            for (; t < 2.0; t += 0.016) lim.Update("lotus", 5600, 1, 145, t);
            Check(!lim.Engaged && lim.Amount == 0, "Limiter_ReleasedAfterShift");
        }
        // 4. a known limiter (from settings) engages at once; partial throttle or standing still does not
        {
            var lim = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7190 } });
            lim.Update("lotus", 7120, 1, 140, 0); lim.Update("lotus", 7120, 1, 140, 0.016);
            bool on = lim.Engaged;
            var lim2 = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7190 } });
            lim2.Update("lotus", 7120, 0.2, 140, 0); lim2.Update("lotus", 7120, 0.2, 140, 0.016);
            var lim3 = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7190 } });
            lim3.Update("lotus", 7120, 1, 0, 0); lim3.Update("lotus", 7120, 1, 0, 0.016);
            Check(on && !lim2.Engaged && !lim3.Engaged, "Limiter_Known_EngagesOnlyAtThrottleAndSpeed");
        }
        // 5. shaping: not engaged = untouched; engaged = the 1 deg drop is slowed and reduced; 0 % = off
        {
            var lim = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7190 } }) { StrengthPct = 60 };
            bool untouched = true;
            for (double t = 0; t < 1; t += 0.004) untouched &= Math.Abs(lim.ShapePitch(0.5 * Math.Sin(t * 9), t) - 0.5 * Math.Sin(t * 9)) < 1e-12;
            Check(untouched, "Limiter_Shape_OffWhenNotEngaged");

            double off = LimiterDropRun(0), on60 = LimiterDropRun(60), on100 = LimiterDropRun(100);
            Check(Near(off, 0, 1e-9) && on60 > 0.3 && on100 > 0.3, "Limiter_Shape_SlowsTheDrop (0%: " + off.ToString("F2") + ", 60%: " + on60.ToString("F2") + ", 100%: " + on100.ToString("F2") + ")");
        }
        // 7. the scaler applies the shaper to the pitch mode only
        {
            var s4 = new ActuatorModalScaler(ActuatorLayout.FourCorner);
            var pitchOnly = new double[] { 100, 100, -100, -100 };
            s4.Apply(pitchOnly, 4, GainSnapshot.Unity, m => m * 0.5);
            var rollOnly = new double[] { 80, -80, 80, -80 };
            s4.Apply(rollOnly, 4, GainSnapshot.Unity, m => m * 0.5);
            Check(Near(pitchOnly[0], 50, 1e-9) && Near(pitchOnly[2], -50, 1e-9) && Near(rollOnly[0], 80, 1e-9) && Near(rollOnly[1], -80, 1e-9), "Limiter_Shaper_PitchModeOnly");
        }
        // 8. 1.5.5: a downshift blip under braking reaches the limiter rpm but is not the limiter
        {
            var lim = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7200 } });
            bool any = false; string gear = "5";
            for (double t = 0; t < 2; t += 0.016)
            {
                if (t > 0.5) gear = "4"; if (t > 1.1) gear = "3";
                double rpm = (t > 0.5 && t < 0.8) || (t > 1.1 && t < 1.4) ? 7180 : 6500;   // blips to the limiter
                lim.Update("lotus", rpm, 1, 160, t, 12.0, gear);                           // braking 1.2 g
                any |= lim.Engaged;
            }
            Check(!any, "Limiter_DownshiftBlipUnderBraking_NotEngaged");
        }
        // 9. 1.5.5: accelerating into the limiter engages, and stays on while the accel collapses on the cut
        {
            var lim = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7200 } });
            bool on = false;
            for (double t = 0; t < 1.5; t += 0.016)
            {
                double rpm = t < 0.5 ? 6000 + 2300 * t : 7120 + 60 * Math.Sign(Math.Sin(t * 50));
                double surge = t < 0.55 ? -5.0 : 0.3 * Math.Sin(t * 60);                  // accelerating, then the cut
                lim.Update("lotus", rpm, 1, 140, t, surge, "3");
                if (t > 1.0) on = lim.Engaged;
            }
            Check(on, "Limiter_AcceleratingIntoLimiter_Engaged");
        }
        // 10. 1.5.5: engaging or releasing never makes a step in the pitch (smoothing only, no level change)
        {
            var lim = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7200 } }) { StrengthPct = 100 };
            double maxStep = 0, prev = double.NaN, gt = 0;
            for (double t = 0; t < 2.0; t += 0.004)
            {
                if (t >= gt) { bool onLim = t > 0.5 && t < 1.2; lim.Update("lotus", onLim ? 7150 : 6000, 1, 140, t, onLim ? 0 : -5, "3"); gt += 0.016; }
                double o = lim.ShapePitch(-1.5, t);                                          // a steady 1.5 deg pitch
                if (!double.IsNaN(prev)) maxStep = Math.Max(maxStep, Math.Abs(o - prev));
                prev = o;
            }
            Check(maxStep < 1e-6, "Limiter_NoStepOnEngageOrRelease (" + maxStep.ToString("F4") + ")");
        }
        // 11. 1.5.5: a learned limiter is never lowered by a lower saw (wheelspin, traction control); Forget resets it
        {
            var learned = new Dictionary<string, double> { { "lotus", 7235 } };
            var lim = new LimiterDamper(learned);
            for (double t = 0; t < 1.5; t += 0.016) lim.Update("lotus", 6300 + 80 * Math.Sign(Math.Sin(t * 50)), 1, 60, t, -5, "1");
            Check(Near(learned["lotus"], 7235, 0.5), "Limiter_LearnedNeverLowered (" + learned["lotus"].ToString("F0") + ")");
        }
        // 6. tune samples on the limiter are not measured
        {
            var api = new FakeApi(); var ts = new TuneSession(api, TargetTable.Defaults(), "lotus", 0.07); ts.Start();
            for (double t = 0; t < 5; t += 0.01) ts.Add(new TuneSample { T = t, InputX = 1, SeatY = 1, SeatLimit = 7, Car = "lotus", OnLimiter = true });
            Check(ts.SegmentSamples == 0, "Tune_SkipsLimiterSamples");
        }
    }

        static double LimiterDropRun(double pct)
    {
        var l = new LimiterDamper(new Dictionary<string, double> { { "lotus", 7190 } }) { StrengthPct = pct };
        double gt = 0, outAt = double.NaN;
        for (double t = 0; t < 1.5; t += 0.004)
        {
            if (t >= gt) { l.Update("lotus", t < 0.5 ? 6800 : 7150, 1, 140, t); gt += 0.016; }
            double input = t < 0.55 ? 1.0 : 0.0;           // the nose drops 1 deg when the cut starts
            double o = l.ShapePitch(input, t);
            if (Math.Abs(t - 0.65) < 0.002) outAt = o;      // 0.1 s after the drop
        }
        return outAt;
    }
}
