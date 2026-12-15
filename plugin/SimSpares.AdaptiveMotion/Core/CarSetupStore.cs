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
        /// <summary>Car → type, as chosen on the Tune tab (or first guessed).</summary>
        public Dictionary<string, string> TypeByCar = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CarTypeSetup> Types = CarTypes.Defaults();

        public string TypeOf(string car, string game = "")
        {
            if (!string.IsNullOrEmpty(car) && TypeByCar.TryGetValue(car, out var chosen) && Types.ContainsKey(chosen)) return chosen;
            return CarTypes.Guess(game, car);
        }

        /// <summary>The type of the main reference car (the percentages are relative to it).</summary>
        public string ReferenceType => string.IsNullOrEmpty(ReferenceCar) ? "GT" : TypeOf(ReferenceCar);

        CarTypeSetup TypeSetup(string type) => Types.TryGetValue(type ?? "", out var t) ? t : Types.TryGetValue("GT", out var g) ? g : new CarTypeSetup { Name = type };

        double Ratio(string type, TuneEffect e)
        {
            double a = TypeSetup(type).Factor.TryGetValue(e, out var x) ? x : 1, b = TypeSetup(ReferenceType).Factor.TryGetValue(e, out var y) ? y : 1;
            return b > 0 ? a / b : a;
        }

        /// <summary>Targets for a car type: its own reference where measured, otherwise the main reference x the type's percentage.</summary>
        public TargetTable TargetsFor(string type)
        {
            var own = TypeSetup(type);
            var table = new TargetTable();
            foreach (var kv in Targets.PerUnit)
                table.PerUnit[kv.Key] = own.HasOwnReference && own.Measured.TryGetValue(kv.Key, out var m) && m > 0 ? m : kv.Value * Ratio(type, kv.Key);
            foreach (var kv in Targets.SideTargets)
            {
                var eff = (TuneEffect)Enum.Parse(typeof(TuneEffect), kv.Key.Split('|')[0]);
                table.SideTargets[kv.Key] = kv.Value * Ratio(type, eff);
            }
            if (own.HasOwnReference && own.MeasuredSides != null)
                foreach (var kv in own.MeasuredSides) table.SideTargets[kv.Key] = kv.Value;
            return table;
        }

        /// <summary>
        /// Strengths for an effect the tune cannot measure (Heave, Traction loss in AI laps): the type's own reference car,
        /// otherwise the main reference car's strength x the type's percentage. Keys "Effect|Range".
        /// </summary>
        public Dictionary<string, double> PresetStrengths(string type, TuneEffect e)
        {
            string prefix = TuneEffects.SimHubName(e) + "|";
            var own = TypeSetup(type);
            var res = new Dictionary<string, double>();
            if (own.HasOwnReference)
                foreach (var kv in own.ReferenceStrengths.Where(k => k.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) res[kv.Key] = kv.Value;
            if (res.Count > 0) return res;
            var refSet = TypeSetup(ReferenceType);
            var src = refSet.ReferenceStrengths.Count > 0 ? refSet.ReferenceStrengths
                    : !string.IsNullOrEmpty(ReferenceCar) && Cars.TryGetValue(ReferenceCar, out var rc) ? rc.IntensityByEffectName : new Dictionary<string, double>();
            foreach (var kv in src.Where(k => k.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) res[kv.Key] = kv.Value * Ratio(type, e);
            return res;
        }

        /// <summary>A measured reference car becomes the reference of its type; the first one (or one of the main type) is also the main reference.</summary>
        public void RegisterReference(string type, string car, Dictionary<TuneEffect, double> measured, Dictionary<string, double> strengths, Dictionary<string, double> sides = null)
        {
            var t = TypeSetup(type);
            t.MeasuredSides = sides != null ? new Dictionary<string, double>(sides) : new Dictionary<string, double>();
            t.ReferenceCar = car;
            t.Measured = new Dictionary<TuneEffect, double>(measured);
            t.ReferenceStrengths = new Dictionary<string, double>(strengths);
            TypeByCar[car] = t.Name ?? type;
            if (string.IsNullOrEmpty(ReferenceCar) || string.Equals(ReferenceCar, car, StringComparison.OrdinalIgnoreCase) || string.Equals(ReferenceType, type, StringComparison.OrdinalIgnoreCase))
            {
                ReferenceCar = car;
                var oldSides = new Dictionary<string, double>(Targets.SideTargets);
                var oldPerUnit = new Dictionary<TuneEffect, double>(Targets.PerUnit);
                foreach (var kv in measured)
                {
                    Targets.PerUnit[kv.Key] = kv.Value;
                    Targets.SideTargets.Remove(TargetTable.SideKey(kv.Key, -1));   // a fresh measurement replaces old side targets
                    Targets.SideTargets.Remove(TargetTable.SideKey(kv.Key, 1));
                }
                if (sides != null && sides.Count > 0)
                {
                    foreach (var eff in sides.Keys.Select(k => k.Split('|')[0]).Distinct().ToList())
                    {
                        var e = (TuneEffect)Enum.Parse(typeof(TuneEffect), eff);
                        foreach (int sgn in new[] { -1, 1 })
                        {
                            string sk = TargetTable.SideKey(e, sgn);
                            if (sides.TryGetValue(sk, out var v) && v > 0) Targets.SideTargets[sk] = v;
                            else if (oldSides.TryGetValue(sk, out var o) && o > 0) Targets.SideTargets[sk] = o;            // side not measured: keep its target
                            else if (oldPerUnit.TryGetValue(e, out var p) && p > 0) Targets.SideTargets[sk] = p;           // or the old single target
                        }
                        double a = Targets.SideTargets.TryGetValue(TargetTable.SideKey(e, -1), out var na) ? na : double.NaN;
                        double b = Targets.SideTargets.TryGetValue(TargetTable.SideKey(e, 1), out var nb) ? nb : double.NaN;
                        if (a > 0 && b > 0) Targets.PerUnit[e] = (a + b) / 2;
                    }
                }
            }
        }

        /// <summary>New percentage for a type: its tuned cars follow (only where the type has no own measured target).</summary>
        public void SetTypeFactor(string type, TuneEffect e, double factor)
        {
            if (!(factor > 0) || !Types.TryGetValue(type ?? "", out var t) || string.Equals(type, ReferenceType, StringComparison.OrdinalIgnoreCase)) return;
            double old = t.Factor.TryGetValue(e, out var o) ? o : 1;
            t.Factor[e] = factor;
            if (t.HasOwnReference && (t.Measured.ContainsKey(e) || t.ReferenceStrengths.Keys.Any(k => k.StartsWith(TuneEffects.SimHubName(e) + "|")))) return;
            string prefix = TuneEffects.SimHubName(e) + "|";
            foreach (var c in Cars.Values.Where(c => string.Equals(TypeOf(c.Car), type, StringComparison.OrdinalIgnoreCase)))
                foreach (var k in c.IntensityByEffectName.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    c.IntensityByEffectName[k] *= factor / old;
        }

        /// <summary>Upgrade from 1.4.x: the existing reference car becomes the reference of its (guessed) type.</summary>
        public void MigrateTypes(string game = "")
        {
            if (string.IsNullOrEmpty(ReferenceCar) || Types.Values.Any(t => t.HasOwnReference)) return;
            string type = TypeOf(ReferenceCar, game);
            var measured = new Dictionary<TuneEffect, double>();
            foreach (var e in new[] { TuneEffect.SurgeToPitch, TuneEffect.SwayToRoll, TuneEffect.Pitch, TuneEffect.Roll })
                if (Targets.PerUnit.TryGetValue(e, out var v)) measured[e] = v;
            var strengths = Cars.TryGetValue(ReferenceCar, out var c) ? c.IntensityByEffectName : new Dictionary<string, double>();
            var ts = TypeSetup(type);
            ts.ReferenceCar = ReferenceCar; ts.Measured = measured; ts.ReferenceStrengths = new Dictionary<string, double>(strengths);
            TypeByCar[ReferenceCar] = ts.Name ?? type;
        }

        /// <summary>Bind to a profile. A different profile starts clean (its strengths differ); returns true if it changed.</summary>
        public bool BindProfile(string name)
        {
            if (string.Equals(ProfileName, name, StringComparison.Ordinal)) return false;
            ProfileName = name;
            Cars.Clear();
            BaseIntensities.Clear();
            ReferenceCar = null; Targets = TargetTable.Defaults();
            LastApplied.Clear(); LastAppliedCar = null;
            Types = CarTypes.Defaults();   // references belong to a profile; the car -> type choices stay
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
            foreach (int sgn in new[] { -1, 1 })
            {
                string sk = TargetTable.SideKey(e, sgn);
                if (Targets.SideTargets.ContainsKey(sk)) Targets.SideTargets[sk] *= value / old;
            }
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
                foreach (var t in Types.Values.Where(t => string.Equals(t.ReferenceCar, LastAppliedCar, StringComparison.OrdinalIgnoreCase)))
                    t.ReferenceStrengths[kv.Key] = kv.Value;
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
