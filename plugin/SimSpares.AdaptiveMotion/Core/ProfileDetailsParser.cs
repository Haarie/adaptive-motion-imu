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
                            });
                        }
                    if (!string.IsNullOrEmpty(st.Name)) snap.Effects.Add(st);
                }
            }
            return snap;
        }
    }
}
