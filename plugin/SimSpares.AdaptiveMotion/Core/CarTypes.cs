using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SimSpares.AdaptiveMotion.Core
{
    /// <summary>
    /// One car type (Formula, GT, Rally, ...): a percentage per effect relative to the reference car's type, or, once a car
    /// of this type is measured as reference, that car's own targets and strengths.
    /// </summary>
    public sealed class CarTypeSetup
    {
        public string Name;
        /// <summary>Factor per effect (1.0 = 100 %), relative to the type of the main reference car.</summary>
        public Dictionary<TuneEffect, double> Factor = new Dictionary<TuneEffect, double>();
        /// <summary>This type's own reference car (empty = preset).</summary>
        public string ReferenceCar;
        /// <summary>Targets measured on this type's reference car (only the effects that could be measured).</summary>
        public Dictionary<TuneEffect, double> Measured = new Dictionary<TuneEffect, double>();
        /// <summary>The reference car's SimHub strengths ("Effect|Range" → %), used for the effects the tune cannot measure.</summary>
        public Dictionary<string, double> ReferenceStrengths = new Dictionary<string, double>();
        /// <summary>Side targets measured on this type's reference car ("Effect|sign").</summary>
        public Dictionary<string, double> MeasuredSides = new Dictionary<string, double>();
        public bool HasOwnReference => !string.IsNullOrEmpty(ReferenceCar);
    }

    public static class CarTypes
    {
        public static readonly string[] All = { "Formula", "Prototype", "GT", "Touring", "Road", "Rally", "Drift" };

        /// <summary>Starting percentages (Surge, Sway, Pitch, Roll, Heave, Traction loss), agreed 14 Dec 2026; GT = the Lotus.</summary>
        public static Dictionary<string, CarTypeSetup> Defaults()
        {
            var d = new Dictionary<string, CarTypeSetup>(StringComparer.OrdinalIgnoreCase);
            Add(d, "Formula", 115, 100, 70, 60, 80, 80);
            Add(d, "Prototype", 110, 100, 75, 70, 85, 85);
            Add(d, "GT", 100, 100, 100, 100, 100, 100);
            Add(d, "Touring", 100, 100, 120, 130, 110, 100);
            Add(d, "Road", 90, 90, 130, 140, 100, 100);
            Add(d, "Rally", 90, 90, 120, 120, 150, 150);
            Add(d, "Drift", 90, 90, 100, 110, 100, 160);
            return d;
        }

        static void Add(Dictionary<string, CarTypeSetup> d, string n, double su, double sw, double pi, double ro, double hv, double tl)
        {
            d[n] = new CarTypeSetup
            {
                Name = n,
                Factor = new Dictionary<TuneEffect, double>
                {
                    [TuneEffect.SurgeToPitch] = su / 100, [TuneEffect.SwayToRoll] = sw / 100, [TuneEffect.Pitch] = pi / 100,
                    [TuneEffect.Roll] = ro / 100, [TuneEffect.Heave] = hv / 100, [TuneEffect.TractionLossToRoll] = tl / 100,
                }
            };
        }

        static bool Has(string s, string pattern) => Regex.IsMatch(s, pattern, RegexOptions.IgnoreCase);

        /// <summary>First guess from the game and car name; the person can always change it.</summary>
        public static string Guess(string game, string car)
        {
            game = game ?? ""; car = car ?? "";
            if (Has(game, "rally|wrc|dirt")) return "Rally";
            if (Has(car, "drift")) return "Drift";
            if (Has(car, @"formula|tatuus|indy|\bf[1-4]\b|super ?formula")) return "Formula";
            if (Has(car, @"\blm(p|h|dh)\w*|hypercar|prototype|group ?c\b|gr\.? ?c\b")) return "Prototype";
            if (Has(car, @"rally|\bwrc\b|\br5\b|group ?b\b|gr\.? ?b\b")) return "Rally";
            if (Has(car, @"gr\.? ?a\b|group ?a\b|\bdtm\b|btcc|wtcc|\btcr\b|touring|\bstcc\b")) return "Touring";
            if (Has(car, @"\bgt\w*|\bcup\b")) return "GT";
            return "GT";
        }
    }
}
