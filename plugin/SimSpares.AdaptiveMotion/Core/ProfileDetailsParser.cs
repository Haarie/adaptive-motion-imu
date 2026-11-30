using System;
using System.Collections.Generic;

namespace SimSpares.AdaptiveMotion.Core
{
    /// <summary>SimHub's /api/Motion/ProfileDetails → the effects with their scaling ranges.</summary>
    public static class ProfileDetailsParser
    {
        public static ProfileSnapshot Parse(string json)
        {
            var snap = new ProfileSnapshot();
            var root = MiniJson.Parse(json);
            snap.Name = MiniJson.Str(root, "Name");
            var cols = MiniJson.Get(root, "EffectsCollections") as List<object>;
            if (cols == null) return snap;
            foreach (var c in cols)
            {
                var effs = MiniJson.Get(c, "Effects") as List<object>;
                if (effs == null) continue;
                foreach (var e in effs)
                {
                    var st = new EffectState
                    {
                        Name = MiniJson.Str(e, "Name"),
                        EffectId = MiniJson.Str(e, "EffectInstanceId"),
                        Enabled = MiniJson.Bool(e, "IsEnabled") ?? true,
                        Isolated = MiniJson.Bool(e, "IsIsolated") ?? false,
                    };
                    if (MiniJson.Get(e, "ScalingRanges") is List<object> ranges)
                        foreach (var r in ranges)
                        {
                            if (MiniJson.Bool(r, "CanEditMotionStrength") == false) continue;
                            double pct = MiniJson.Num(r, "MotionStrength");
                            if (double.IsNaN(pct)) continue;
                            st.Ranges.Add(new RangeState
                            {
                                Id = MiniJson.Str(r, "Id"), Pct = pct,
                                MinPct = MiniJson.Num(r, "MotionStrengthMinimum", 1), MaxPct = MiniJson.Num(r, "MotionStrengthMaximum", 400),
                                InputLimit = InTuneUnits(MiniJson.Num(r, "Input", 0), MiniJson.Str(r, "InputUnit")),
                                OutputLimit = MiniJson.Num(r, "Output", 0),
                            });
                        }
                    if (!string.IsNullOrEmpty(st.Name)) snap.Effects.Add(st);
                }
            }
            return snap;
        }

        /// <summary>SimHub gives accelerations in m/s²; the tune works in g.</summary>
        static double InTuneUnits(double v, string unit)
        {
            if (double.IsNaN(v) || v <= 0) return 0;
            return unit != null && unit.Contains("m/s") ? v / 9.81 : v;
        }
    }
}
