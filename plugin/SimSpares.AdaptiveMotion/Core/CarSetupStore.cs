using System;
using System.Collections.Generic;
using System.Linq;

namespace SimSpares.AdaptiveMotion.Core
{
    /// <summary>The tuned SimHub motion strengths for one car. Keys are "Effect name|Range id".</summary>
    public sealed class CarSetup
    {
        public string Car, Track;
        public DateTime When;
        public Dictionary<string, double> IntensityByEffectName = new Dictionary<string, double>();
        public double PeakDemand;
    }

    /// <summary>Per-car tune results plus the profile's own strengths (used for untuned cars) and the shared targets.</summary>
    public sealed class CarSetupStore
    {
        public Dictionary<string, CarSetup> Cars = new Dictionary<string, CarSetup>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> BaseIntensities = new Dictionary<string, double>();
        public TargetTable Targets = TargetTable.Defaults();

        public static string Key(string effect, string range) => effect + "|" + range;

        /// <summary>Tuned car → its strengths; otherwise the base (profile) strengths. Returns a copy.</summary>
        public Dictionary<string, double> IntensitiesFor(string car)
        {
            var src = !string.IsNullOrEmpty(car) && Cars.TryGetValue(car, out var cs) && cs.IntensityByEffectName != null && cs.IntensityByEffectName.Count > 0
                ? cs.IntensityByEffectName : BaseIntensities;
            return new Dictionary<string, double>(src);
        }

        /// <summary>Scale every car's strengths and the targets by f (the "one cue per g" scale); the base stays SimHub's.</summary>
        public void ScaleAll(double f)
        {
            Targets.Scale(f);
            foreach (var c in Cars.Values)
                foreach (var k in c.IntensityByEffectName.Keys.ToList()) c.IntensityByEffectName[k] *= f;
        }

        /// <summary>
        /// New target for one effect: every tuned car's strengths for that effect scale with it (SimHub's strength is
        /// close to linear), so tuned cars follow the table without a re-tune.
        /// </summary>
        public void SetTarget(TuneEffect e, double value)
        {
            if (!(value > 0)) return;
            double old = Targets.PerUnit.TryGetValue(e, out var o) ? o : double.NaN;
            Targets.PerUnit[e] = value;
            if (!(old > 0)) return;
            string prefix = TuneEffects.SimHubName(e) + "|";
            foreach (var c in Cars.Values)
                foreach (var k in c.IntensityByEffectName.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    c.IntensityByEffectName[k] *= value / old;
        }

        public static Dictionary<string, double> FromSnapshot(ProfileSnapshot snap)
        {
            var d = new Dictionary<string, double>();
            foreach (var e in snap.Effects)
                foreach (var r in e.Ranges) d[Key(e.Name, r.Id)] = r.Pct;
            return d;
        }
    }
}
