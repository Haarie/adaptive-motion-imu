using System;
using System.Collections.Generic;
using System.Linq;

namespace SimSpares.AdaptiveMotion.Core
{
    /// <summary>The six SimHub "Main platform" effects the auto-tune sets.</summary>
    public enum TuneEffect { Pitch, Roll, SurgeToPitch, SwayToRoll, Heave, TractionLossToRoll }

    public static class TuneEffects
    {
        public static readonly TuneEffect[] Order =
            { TuneEffect.SurgeToPitch, TuneEffect.SwayToRoll, TuneEffect.Pitch, TuneEffect.Roll, TuneEffect.Heave, TuneEffect.TractionLossToRoll };

        public static string SimHubName(TuneEffect e)
        {
            switch (e)
            {
                case TuneEffect.Pitch: return "Pitch";
                case TuneEffect.Roll: return "Roll";
                case TuneEffect.SurgeToPitch: return "Surge to pitch";
                case TuneEffect.SwayToRoll: return "Sway to roll";
                case TuneEffect.Heave: return "Heave";
                default: return "Rear Traction loss to roll";
            }
        }

        /// <summary>Seat response is roll (else pitch, or heave for Heave).</summary>
        public static bool IsRoll(TuneEffect e) => e == TuneEffect.Roll || e == TuneEffect.SwayToRoll || e == TuneEffect.TractionLossToRoll;
        public static bool IsHeave(TuneEffect e) => e == TuneEffect.Heave;

        public static string Unit(TuneEffect e)
        {
            switch (e)
            {
                case TuneEffect.SurgeToPitch: case TuneEffect.SwayToRoll: return "°/g";
                case TuneEffect.Pitch: case TuneEffect.Roll: return "°/°";
                case TuneEffect.Heave: return "g/g";
                default: return "°/(°/s)";
            }
        }
    }

    /// <summary>Shared targets: seat response per unit of game input, the same for every car.</summary>
    public sealed class TargetTable
    {
        public Dictionary<TuneEffect, double> PerUnit = new Dictionary<TuneEffect, double>();

        public static TargetTable Defaults() => new TargetTable
        {
            PerUnit = new Dictionary<TuneEffect, double>
            {
                // From the logged laps (E30 + Lotus at Zolder/Spa, AC): the most demanding 99th percentile was surge 1.79 g and
                // sway 1.63 g; these put it at 85 % of a 7° limit. Pitch/roll/heave/traction loss: no game channel in those logs.
                [TuneEffect.SurgeToPitch] = 3.3, [TuneEffect.SwayToRoll] = 3.6,
                [TuneEffect.Pitch] = 1.0, [TuneEffect.Roll] = 1.0,
                [TuneEffect.Heave] = 0.25, [TuneEffect.TractionLossToRoll] = 0.10,
            }
        };

        /// <summary>Per input side for effects with separate ranges (Surge: -1 = acceleration, +1 = braking). Key "Effect|sign".</summary>
        public Dictionary<string, double> SideTargets = new Dictionary<string, double>();

        public static string SideKey(TuneEffect e, int sign) => e + "|" + (sign < 0 ? "-1" : "1");

        /// <summary>Target for one side; falls back to the effect's single target.</summary>
        public double Target(TuneEffect e, int sign)
        {
            if (sign != 0 && SideTargets != null && SideTargets.TryGetValue(SideKey(e, sign), out var v) && v > 0) return v;
            return PerUnit.TryGetValue(e, out var p) ? p : double.NaN;
        }

        public bool HasSides(TuneEffect e) => SideTargets != null && SideTargets.ContainsKey(SideKey(e, -1)) && SideTargets.ContainsKey(SideKey(e, 1));

        public void Scale(double f)
        {
            foreach (var k in PerUnit.Keys.ToList()) PerUnit[k] *= f;
            foreach (var k in SideTargets.Keys.ToList()) SideTargets[k] *= f;
        }

        /// <summary>Reference car: its measured response per effect becomes the target; effects not measured keep theirs. Returns how many were taken.</summary>
        public int TakeFrom(IEnumerable<EffectResult> results)
        {
            int n = 0;
            foreach (var r in results)
            {
                if (r.SideBefore != null && r.SideBefore.Count > 0)
                {
                    foreach (var kv in r.SideBefore) SideTargets[SideKey(r.Effect, kv.Key)] = kv.Value;
                    PerUnit[r.Effect] = r.SideBefore.Values.Average();
                    n++;
                }
                else if (r.SlopeBefore.HasValue && r.SlopeBefore.Value > 0) { PerUnit[r.Effect] = r.SlopeBefore.Value; n++; }
            }
            return n;
        }
    }

    public static class TuneMath
    {
        /// <summary>
        /// Intensity that turns the measured response into the target (SimHub's intensity is close to linear).
        /// Null when the measured slope is not positive (effect inverted or no response): leave it alone.
        /// </summary>
        public static double? NewIntensity(double currentPct, double measuredSlope, double target, double minPct, double maxPct, out bool clamped)
        {
            clamped = false;
            if (!(measuredSlope > 0) || !(currentPct > 0) || !(target > 0)) return null;
            double v = currentPct * target / measuredSlope;
            if (v > maxPct) { v = maxPct; clamped = true; }
            if (v < minPct) { v = minPct; clamped = true; }
            return v;
        }

        /// <summary>Factor for the whole target table so the most demanding car peaks at the knee.</summary>
        public static double ScaleFactorFor(double peakDemandFraction, double knee = 0.85)
            => peakDemandFraction > knee ? knee / peakDemandFraction : 1.0;
    }
}
