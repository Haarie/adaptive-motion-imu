using System;
using System.Collections.Generic;
using System.Linq;

namespace SimSpares.AdaptiveMotion.Core
{
    /// <summary>What the tune needs from SimHub's Motion API. Implementations throw on failure.</summary>
    public interface IMotionProfileApi
    {
        ProfileSnapshot Read();
        void SetIsolated(string effectId, bool on);
        void DisableAllIsolations();
        void SetIntensity(string effectId, string rangeId, double pct);
    }

    /// <summary>One scaling range of an effect (most have one; Surge to pitch has acceleration and deceleration).</summary>
    public sealed class RangeState
    {
        public string Id;
        public double Pct, MinPct = 1, MaxPct = 400;   // SimHub's "motion strength" (Easy mode %, 100 = SimHub default)
        /// <summary>Game input at which this range reaches its travel limit, in the tune's units (g or °); 0 = unknown.</summary>
        public double InputLimit;
        /// <summary>The range's travel limit (° or mm).</summary>
        public double OutputLimit;
    }

    public sealed class EffectState
    {
        public string Name, EffectId;
        public bool Enabled, Isolated;
        public List<RangeState> Ranges = new List<RangeState>();
        /// <summary>The first range's strength: what the reports show.</summary>
        public double IntensityPct => Ranges.Count > 0 ? Ranges[0].Pct : double.NaN;
        public EffectState Clone() => new EffectState { Name = Name, EffectId = EffectId, Enabled = Enabled, Isolated = Isolated,
            Ranges = Ranges.Select(r => new RangeState { Id = r.Id, Pct = r.Pct, MinPct = r.MinPct, MaxPct = r.MaxPct, InputLimit = r.InputLimit, OutputLimit = r.OutputLimit }).ToList() };
    }

    public sealed class ProfileSnapshot
    {
        public string Name;
        public List<EffectState> Effects = new List<EffectState>();
        public EffectState Find(string name) => Effects?.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>One sample while tuning: the caller picks the input and seat value for the current effect.</summary>
    public sealed class TuneSample
    {
        public double T, InputX, SeatY, SeatLimit;
        public int Laps;
        public string Car;
        public bool OnLimiter;   // rev limiter: the cut-and-fire pulses are not a normal response, not measured
    }

    public enum TunePhase { Idle, Measuring, Confirming, Checking, Done, Aborted }

    public sealed class EffectResult
    {
        public TuneEffect Effect;
        public double? SlopeBefore, SlopeAfter, IntensityBefore, IntensityAfter;
        public string Note;
        /// <summary>Effects with separate acceleration / braking ranges: response per input side (-1 = x &lt; 0, +1 = x &gt; 0).</summary>
        public Dictionary<int, double> SideBefore = new Dictionary<int, double>(), SideAfter = new Dictionary<int, double>();
        /// <summary>Strength per side for those effects (-1 / +1); After is empty while the effect is back at its saved strength.</summary>
        public Dictionary<int, double> SideIntensityBefore = new Dictionary<int, double>(), SideIntensityAfter = new Dictionary<int, double>();
        internal double SlopeAfterPending;   // slope seen in a confirmation that led to a correction
    }

    public static class TuneRecovery
    {
        /// <summary>Isolation off and every effect back to its saved intensity. Throws if SimHub does not answer.</summary>
        public static void Restore(IMotionProfileApi api, ProfileSnapshot backup)
        {
            api.DisableAllIsolations();
            if (backup?.Effects == null) return;
            foreach (var e in backup.Effects)
                if (!string.IsNullOrEmpty(e.EffectId))
                    foreach (var r in e.Ranges)
                        api.SetIntensity(e.EffectId, r.Id, r.Pct);
        }
    }

    /// <summary>
    /// Auto-tune of one car: per platform effect isolate it, measure the seat response against the game input
    /// for 2 laps, set the intensity to the target, confirm for 1 lap (one correction if &gt; 5 % off), next effect.
    /// Finally one lap with all effects on to measure the car's peak demand. Any problem: abort and restore.
    /// </summary>
    public sealed class TuneSession
    {
        readonly IMotionProfileApi _api;
        readonly string _car;
        readonly double _lag, _timeout;
        public readonly TargetTable Targets;

        public TunePhase Phase { get; private set; } = TunePhase.Idle;
        public TuneEffect Current => _index < TuneEffects.Order.Length ? TuneEffects.Order[_index] : TuneEffects.Order[TuneEffects.Order.Length - 1];
        public List<EffectResult> Results { get; } = new List<EffectResult>();
        public ProfileSnapshot Backup { get; private set; }
        public string AbortReason { get; private set; }
        public double PeakDemand { get; private set; }
        public bool RestoreFailed { get; private set; }

        public const int MeasureLaps = 2, ConfirmLaps = 1, CheckLaps = 1;
        public const double ConfirmTolerance = 0.05;
        /// <summary>Largest increase per step (x2): SimHub's strength is not linear near the travel limit.</summary>
        public const double MaxStep = 2.0;
        /// <summary>After a change the slope must reach this share of what the change should give, else the effect is at its ceiling.</summary>
        public const double MinLinearity = 0.7;
        /// <summary>The effect's limit input stays at least p98(|input|) / Knee: the car's normal inputs stay below the soft limit.</summary>
        public const double Knee = 0.85;
        /// <summary>Traction loss needs slides; the AI hardly slides, so it is only tuned when asked (own laps).</summary>
        public bool IncludeTractionLoss;
        /// <summary>Reference run: measure every effect as it is, change nothing (the results become the targets).</summary>
        public bool MeasureOnly;

        int _index;
        EffectResult _cur;
        EffectState _eff;
        bool _corrected;
        double _expected = double.NaN;   // slope the last change should give
        double _segT0 = double.NaN; int _segLaps0;
        readonly List<double> _x = new List<double>(), _y = new List<double>(), _t = new List<double>();
        double _limit = 7;

        public TuneSession(IMotionProfileApi api, TargetTable targets, string car, double lagSec, double lapTimeoutSec = 180)
        {
            _api = api; Targets = targets; _car = car; _lag = lagSec; _timeout = lapTimeoutSec;
        }

        /// <summary>Seconds and laps into the current segment, and what the segment needs.</summary>
        public string Progress
        {
            get
            {
                if (Phase == TunePhase.Done || Phase == TunePhase.Aborted || Phase == TunePhase.Idle) return Phase.ToString();
                string what = Phase == TunePhase.Checking ? "check lap, all effects" : TuneEffects.SimHubName(Current) + (Phase == TunePhase.Confirming ? ", confirming" : ", measuring");
                return string.Format("{0}/{1} · {2} samples", _index + 1, TuneEffects.Order.Length, _x.Count) + " · " + what;
            }
        }

        public void Start()
        {
            try { Backup = _api.Read(); }
            catch (Exception e) { Abort("SimHub Motion API: " + e.Message, restore: false); return; }
            _index = -1;
            NextEffect();
        }

        public void Stop(string reason) { if (Phase == TunePhase.Measuring || Phase == TunePhase.Confirming || Phase == TunePhase.Checking) Abort(reason, restore: true); }

        internal int SegmentSamples => _x.Count;

        public void Add(TuneSample s)
        {
            if (Phase != TunePhase.Measuring && Phase != TunePhase.Confirming && Phase != TunePhase.Checking) return;
            if (!string.Equals(s.Car, _car, StringComparison.Ordinal)) { Abort("car changed (" + s.Car + ")", restore: true); return; }
            if (double.IsNaN(_segT0)) { _segT0 = s.T; _segLaps0 = s.Laps; }
            if (Phase == TunePhase.Checking)
            {
                if (s.SeatLimit > 0) PeakDemand = Math.Max(PeakDemand, Math.Abs(s.SeatY) / s.SeatLimit);
            }
            else if (!double.IsNaN(s.InputX) && !double.IsNaN(s.SeatY) && !s.OnLimiter)
            {
                _x.Add(s.InputX); _y.Add(s.SeatY); _t.Add(s.T); _limit = s.SeatLimit;
            }
            int needLaps = Phase == TunePhase.Measuring ? MeasureLaps : Phase == TunePhase.Confirming ? ConfirmLaps : CheckLaps;
            double timeout = Phase == TunePhase.Measuring ? _timeout : _timeout / 2;
            if (s.Laps - _segLaps0 >= needLaps || s.T - _segT0 >= timeout) EndSegment();
        }

        void EndSegment()
        {
            try
            {
                if (Phase == TunePhase.Checking) { Phase = TunePhase.Done; return; }
                if (_split) { EndSegmentSplit(); return; }
                double target = Targets.PerUnit[Current];
                // delay searched from the rig delay up to 0.6 s (effect smoothing); small signals count down to 2 % of the limit
                var fit = EffectFit.FitBestLag(_x.ToArray(), _y.ToArray(), _t.ToArray(), Math.Min(_lag, 0.6), 0.6, 0.02 * _limit, 0.80 * _limit);
                // Game and IMU sign conventions differ per effect (and SimHub may be set to invert one on purpose):
                // the tune sets the size of the response and leaves its direction to SimHub.
                double slope = fit == null ? double.NaN : Math.Abs(fit.Slope);
                if (Phase == TunePhase.Measuring)
                {
                    if (fit == null) { _cur.Note = "no input (too little signal to measure): kept"; NextEffect(); return; }
                    _cur.SlopeBefore = slope;
                    if (MeasureOnly) { _cur.Note = "measured (reference)"; NextEffect(); return; }
                    var f0 = Factor(slope, target, out bool clamped);
                    if (f0 == null) { _cur.Note = "no response: kept"; NextEffect(); return; }
                    ScaleRanges(f0.Value, clamped);
                    Begin(TunePhase.Confirming);
                    return;
                }
                // Confirming
                if (fit == null) { _cur.Note = Join(_cur.Note, "confirmation inconclusive"); NextEffect(); return; }
                if (_expected > 0 && slope / _expected < MinLinearity)
                {
                    // the change did not give what it should: the effect runs into its travel limit / soft limiter
                    PutBack();
                    _cur.SlopeAfter = null;
                    _cur.Note = Join(_cur.Note, string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "response flattens (effect at its ceiling, got {0:F0} % of the expected change): kept as it was; raise its Travel limit in SimHub for more", 100 * slope / _expected));
                    NextEffect();
                    return;
                }
                double ratio = slope / target;
                if (Math.Abs(ratio - 1) > ConfirmTolerance && !_corrected)
                {
                    _cur.SlopeAfterPending = slope;
                    var f1 = Factor(slope, target, out bool clamped);
                    if (f1 != null)
                    {
                        _corrected = true; _cur.Note = Join(_cur.Note, "corrected once");
                        ScaleRanges(f1.Value, clamped);
                        Begin(TunePhase.Confirming);
                        return;
                    }
                }
                _cur.SlopeAfter = slope;
                NextEffect();
            }
            catch (Exception e) { Abort("SimHub Motion API: " + e.Message, restore: true); }
        }

        /// <summary>
        /// One factor for all ranges of the effect (keeps SimHub's asymmetry, e.g. acceleration vs deceleration),
        /// limited so no range leaves its editable bounds.
        /// </summary>
        double? Factor(double slope, double target, out bool clamped)
        {
            clamped = false;
            if (!(slope > 0) || !(target > 0)) return null;
            double f = target / slope;
            f = Math.Min(MaxStep, f);   // up at most x2 per step; down is always safe (less motion)
            // ceiling: after the change each range's limit input (InputLimit / f) must stay above the car's normal inputs
            double cap = double.PositiveInfinity;
            foreach (var r in _eff.Ranges)
            {
                if (!(r.InputLimit > 0)) continue;
                double p98 = P98(r.Id);
                if (p98 > 0) cap = Math.Min(cap, r.InputLimit * Knee / p98);
            }
            if (f > cap) { double nf = Math.Max(cap, Math.Min(1, f)); if (nf < f) _capped = true; f = nf; }
            // SimHub's editable bounds only ever limit the factor
            foreach (var r in _eff.Ranges)
            {
                if (!(r.Pct > 0)) continue;
                if (r.Pct * f > r.MaxPct) { f = r.MaxPct / r.Pct; clamped = true; }
                if (r.Pct * f < r.MinPct) { f = r.MinPct / r.Pct; clamped = true; }
            }
            return f;
        }

        bool _capped;

        // ---- effects with separate acceleration / braking ranges (Surge to pitch): each side measured and tuned on its own ----
        bool _split;
        readonly Dictionary<int, double> _sideExpected = new Dictionary<int, double>();
        readonly HashSet<int> _sideDone = new HashSet<int>();

        static int Side(string rangeId)
        {
            if (rangeId == null) return 0;
            if (rangeId.IndexOf("Negative", StringComparison.OrdinalIgnoreCase) >= 0) return -1;
            if (rangeId.IndexOf("Positive", StringComparison.OrdinalIgnoreCase) >= 0) return 1;
            return 0;
        }

        void CaptureSideIntensities()
        {
            _cur.SideIntensityAfter.Clear();
            foreach (var r in _eff.Ranges) { int sg = Side(r.Id); if (sg != 0) _cur.SideIntensityAfter[sg] = r.Pct; }
        }

        public static string SideName(TuneEffect e, int sign) => e == TuneEffect.SurgeToPitch ? (sign < 0 ? "acceleration" : "braking") : (sign < 0 ? "negative" : "positive");

        string SidesText(Dictionary<int, double> d) => string.Join(", ", d.OrderBy(k => k.Key).Select(k =>
            SideName(Current, k.Key) + " " + k.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)));

        void EndSegmentSplit()
        {
            double[] X = _x.ToArray(), Y = _y.ToArray(), T = _t.ToArray();
            var fits = new Dictionary<int, double>();
            foreach (int sgn in new[] { -1, 1 })
            {
                var f = EffectFit.FitBinnedBestLag(X, Y, T, Math.Min(_lag, 0.6), 0.6, 0.80 * _limit, sgn);
                if (f != null) fits[sgn] = Math.Abs(f.Slope);
            }
            if (Phase == TunePhase.Measuring)
            {
                if (fits.Count == 0) { _cur.Note = "no input (too little signal to measure): kept"; NextEffect(); return; }
                foreach (var kv in fits) _cur.SideBefore[kv.Key] = kv.Value;
                _cur.SlopeBefore = fits.Values.Average();
                if (MeasureOnly) { _cur.Note = "measured (reference): " + SidesText(fits); NextEffect(); return; }
                if (!ApplySides(fits)) { _cur.Note = "no response: kept"; NextEffect(); return; }
                Begin(TunePhase.Confirming);
                return;
            }
            // Confirming
            if (fits.Count == 0) { _cur.Note = Join(_cur.Note, "confirmation inconclusive"); NextEffect(); return; }
            foreach (var kv in fits.ToList())
            {
                if (_sideExpected.TryGetValue(kv.Key, out var ex) && ex > 0 && kv.Value / ex < MinLinearity && !_sideDone.Contains(kv.Key))
                {
                    PutBackSide(kv.Key);
                    _sideDone.Add(kv.Key);
                    _cur.Note = Join(_cur.Note, SideName(Current, kv.Key) + " flattens (at its ceiling): kept as it was");
                }
            }
            var off = fits.Where(kv => !_sideDone.Contains(kv.Key) && Math.Abs(kv.Value / Targets.Target(Current, kv.Key) - 1) > ConfirmTolerance)
                          .ToDictionary(kv => kv.Key, kv => kv.Value);
            if (off.Count > 0 && !_corrected && ApplySides(off))
            {
                _corrected = true; _cur.Note = Join(_cur.Note, "corrected once");
                Begin(TunePhase.Confirming);
                return;
            }
            foreach (var kv in fits) _cur.SideAfter[kv.Key] = kv.Value;
            _cur.SlopeAfter = fits.Values.Average();
            _cur.Note = Join(_cur.Note, "now " + SidesText(fits));
            NextEffect();
        }

        /// <summary>Set each side's range to its own target (step limit, ceiling and SimHub bounds as for one range). True if any range was set.</summary>
        bool ApplySides(Dictionary<int, double> slopes)
        {
            bool any = false, capped = false, clamped = false;
            foreach (var r in _eff.Ranges)
            {
                int sgn = Side(r.Id);
                if (sgn == 0 || _sideDone.Contains(sgn) || !slopes.TryGetValue(sgn, out var slope) || !(slope > 0) || !(r.Pct > 0)) continue;
                double target = Targets.Target(Current, sgn);
                if (!(target > 0)) continue;
                double f = Math.Min(MaxStep, target / slope);
                if (r.InputLimit > 0)
                {
                    double p98 = P98(r.Id);
                    if (p98 > 0)
                    {
                        double cap = r.InputLimit * Knee / p98;
                        if (f > cap) { double nf = Math.Max(cap, Math.Min(1, f)); if (nf < f) capped = true; f = nf; }
                    }
                }
                if (r.Pct * f > r.MaxPct) { f = r.MaxPct / r.Pct; clamped = true; }
                if (r.Pct * f < r.MinPct) { f = r.MinPct / r.Pct; clamped = true; }
                double v = r.Pct * f;
                _api.SetIntensity(_eff.EffectId, r.Id, v);
                r.Pct = v;
                if (r.InputLimit > 0) r.InputLimit /= f;
                _sideExpected[sgn] = slope * f;
                any = true;
            }
            _cur.IntensityAfter = _eff.IntensityPct;
            CaptureSideIntensities();
            if (clamped) _cur.Note = Join(_cur.Note, "limited by SimHub's range");
            if (capped && (_cur.Note == null || !_cur.Note.Contains("travel limit")))
                _cur.Note = Join(_cur.Note, "limited by its travel limit (target not reached; raise Travel limit in SimHub for more)");
            return any;
        }

        void PutBackSide(int sgn)
        {
            var b = Backup.Find(_eff.Name);
            if (b == null) return;
            foreach (var r in _eff.Ranges.Where(x => Side(x.Id) == sgn))
            {
                var o = b.Ranges.FirstOrDefault(q => q.Id == r.Id);
                if (o == null) continue;
                _api.SetIntensity(_eff.EffectId, r.Id, o.Pct);
                r.InputLimit = o.InputLimit; r.Pct = o.Pct;
            }
            _cur.IntensityAfter = _eff.IntensityPct;
            CaptureSideIntensities();
        }

        /// <summary>98th percentile of |input| on the side a range serves (Negative / Positive ranges, else both).</summary>
        double P98(string rangeId)
        {
            bool neg = rangeId != null && rangeId.IndexOf("Negative", StringComparison.OrdinalIgnoreCase) >= 0;
            bool pos = rangeId != null && rangeId.IndexOf("Positive", StringComparison.OrdinalIgnoreCase) >= 0;
            var a = _x.Where(v => !double.IsNaN(v) && (!neg || v < 0) && (!pos || v > 0)).Select(Math.Abs).OrderBy(v => v).ToList();
            if (a.Count < 50) return 0;
            return a[(int)Math.Min(a.Count - 1, Math.Round(0.98 * (a.Count - 1)))];
        }

        void PutBack()
        {
            var b = Backup.Find(_eff.Name);
            if (b == null) return;
            foreach (var r in _eff.Ranges)
            {
                var o = b.Ranges.FirstOrDefault(q => q.Id == r.Id);
                if (o == null) continue;
                _api.SetIntensity(_eff.EffectId, r.Id, o.Pct);
                r.InputLimit = o.InputLimit; r.Pct = o.Pct;
            }
            _cur.IntensityAfter = null;
            _cur.SideIntensityAfter.Clear();
        }

        void ScaleRanges(double f, bool clamped)
        {
            _expected = (_cur.SlopeAfterPending > 0 ? _cur.SlopeAfterPending : _cur.SlopeBefore.GetValueOrDefault()) * f;
            foreach (var r in _eff.Ranges)
            {
                double v = r.Pct * f;
                _api.SetIntensity(_eff.EffectId, r.Id, v);
                r.Pct = v;
                if (r.InputLimit > 0) r.InputLimit /= f;
            }
            _cur.IntensityAfter = _eff.IntensityPct;
            CaptureSideIntensities();
            if (clamped) _cur.Note = Join(_cur.Note, "limited by SimHub's range");
            if (_capped && (_cur.Note == null || !_cur.Note.Contains("travel limit")))
                _cur.Note = Join(_cur.Note, "limited by its travel limit (target not reached; raise Travel limit in SimHub for more)");
            _capped = false;
        }

        void NextEffect()
        {
            try
            {
                while (true)
                {
                    _index++;
                    if (_index >= TuneEffects.Order.Length)
                    {
                        _api.DisableAllIsolations();
                        Begin(TunePhase.Checking);
                        return;
                    }
                    var e = TuneEffects.Order[_index];
                    var st = Backup.Find(TuneEffects.SimHubName(e));
                    _cur = new EffectResult { Effect = e };
                    Results.Add(_cur);
                    _expected = double.NaN; _capped = false;
                    if (e == TuneEffect.TractionLossToRoll && !IncludeTractionLoss) { _cur.Note = "not tuned in AI laps (the AI hardly slides): kept"; continue; }
                    if (st == null || string.IsNullOrEmpty(st.EffectId) || st.Ranges.Count == 0) { _cur.Note = "not in the SimHub profile: skipped"; continue; }
                    _eff = st.Clone();
                    _cur.IntensityBefore = st.IntensityPct;
                    foreach (var r in st.Ranges) { int sg = Side(r.Id); if (sg != 0) _cur.SideIntensityBefore[sg] = r.Pct; }
                    // per side only where both sides have a range, and the targets have sides (or when measuring a reference)
                    _split = _eff.Ranges.Any(x => Side(x.Id) < 0) && _eff.Ranges.Any(x => Side(x.Id) > 0) && (MeasureOnly || Targets.HasSides(e));
                    _sideExpected.Clear(); _sideDone.Clear();
                    _corrected = false;
                    _api.DisableAllIsolations();
                    _api.SetIsolated(st.EffectId, true);
                    Begin(TunePhase.Measuring);
                    return;
                }
            }
            catch (Exception e) { Abort("SimHub Motion API: " + e.Message, restore: true); }
        }

        void Begin(TunePhase p)
        {
            Phase = p; _segT0 = double.NaN;
            _x.Clear(); _y.Clear(); _t.Clear();
        }

        void Abort(string reason, bool restore)
        {
            Phase = TunePhase.Aborted; AbortReason = reason;
            if (!restore) return;
            try { TuneRecovery.Restore(_api, Backup); }
            catch { RestoreFailed = true; }   // the plugin retries from its saved backup
        }

        static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : a + "; " + b;
    }
}
