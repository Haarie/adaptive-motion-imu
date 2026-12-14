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
        /// <summary>The SimHub profile the tune works in; values are only tuned and applied while it is active.</summary>
        public string ProfileName;
        /// <summary>The car whose measured response is the target for all cars (empty = the default targets).</summary>
        public string ReferenceCar;
        /// <summary>The strengths the plugin last put in (or found in) SimHub, and for which car: a later difference is a hand edit.</summary>
        public Dictionary<string, double> LastApplied = new Dictionary<string, double>();
        public string LastAppliedCar;

        /// <summary>Bind to a profile. A different profile starts clean (its strengths differ); returns true if it changed.</summary>
        public bool BindProfile(string name)
        {
            if (string.Equals(ProfileName, name, StringComparison.Ordinal)) return false;
            ProfileName = name;
            Cars.Clear();
            BaseIntensities.Clear();
            ReferenceCar = null; Targets = TargetTable.Defaults();
            LastApplied.Clear(); LastAppliedCar = null;
            return true;
        }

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

        /// <summary>Remember what SimHub holds for this car now.</summary>
        public void MarkApplied(string car, Dictionary<string, double> values)
        {
            LastAppliedCar = car;
            LastApplied = new Dictionary<string, double>(values);
        }

        /// <summary>
        /// SimHub values that differ from what was last applied are hand edits: store them for that car (tuned) or as the
        /// profile's base (untuned) instead of reverting them. Returns the keys that changed.
        /// </summary>
        public List<string> AdoptManualChanges(Dictionary<string, double> current)
        {
            var changed = new List<string>();
            if (string.IsNullOrEmpty(LastAppliedCar) || LastApplied.Count == 0) return changed;
            foreach (var kv in current)
            {
                if (!LastApplied.TryGetValue(kv.Key, out double was)) continue;
                if (Math.Abs(kv.Value - was) <= 0.5) continue;
                changed.Add(kv.Key);
                LastApplied[kv.Key] = kv.Value;
                if (Cars.TryGetValue(LastAppliedCar, out var c) && c.IntensityByEffectName != null && c.IntensityByEffectName.Count > 0)
                    c.IntensityByEffectName[kv.Key] = kv.Value;
                else
                    BaseIntensities[kv.Key] = kv.Value;
            }
            return changed;
        }

        /// <summary>Upgrade from 1.4.1 (nothing recorded yet): the reference car's stored values count as last applied.</summary>
        public void MigrateLastApplied()
        {
            if (LastApplied.Count > 0 || string.IsNullOrEmpty(ReferenceCar) || !Cars.TryGetValue(ReferenceCar, out var c)) return;
            MarkApplied(ReferenceCar, c.IntensityByEffectName);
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
