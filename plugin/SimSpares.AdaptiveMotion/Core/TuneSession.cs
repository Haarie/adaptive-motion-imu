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
    }

    public sealed class EffectState
    {
        public string Name, EffectId;
        public bool Enabled, Isolated;
        public List<RangeState> Ranges = new List<RangeState>();
        /// <summary>The first range's strength: what the reports show.</summary>
        public double IntensityPct => Ranges.Count > 0 ? Ranges[0].Pct : double.NaN;
        public EffectState Clone() => new EffectState { Name = Name, EffectId = EffectId, Enabled = Enabled, Isolated = Isolated,
            Ranges = Ranges.Select(r => new RangeState { Id = r.Id, Pct = r.Pct, MinPct = r.MinPct, MaxPct = r.MaxPct }).ToList() };
    }

    public sealed class ProfileSnapshot
    {
        public List<EffectState> Effects = new List<EffectState>();
        public EffectState Find(string name) => Effects?.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>One sample while tuning: the caller picks the input and seat value for the current effect.</summary>
    public sealed class TuneSample
    {
        public double T, InputX, SeatY, SeatLimit;
        public int Laps;
        public string Car;
    }

    public enum TunePhase { Idle, Measuring, Confirming, Checking, Done, Aborted }

    public sealed class EffectResult
    {
        public TuneEffect Effect;
        public double? SlopeBefore, SlopeAfter, IntensityBefore, IntensityAfter;
        public string Note;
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

        int _index;
        EffectResult _cur;
        EffectState _eff;
        bool _corrected;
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

        public void Add(TuneSample s)
        {
            if (Phase != TunePhase.Measuring && Phase != TunePhase.Confirming && Phase != TunePhase.Checking) return;
            if (!string.Equals(s.Car, _car, StringComparison.Ordinal)) { Abort("car changed (" + s.Car + ")", restore: true); return; }
            if (double.IsNaN(_segT0)) { _segT0 = s.T; _segLaps0 = s.Laps; }
            if (Phase == TunePhase.Checking)
            {
                if (s.SeatLimit > 0) PeakDemand = Math.Max(PeakDemand, Math.Abs(s.SeatY) / s.SeatLimit);
            }
            else if (!double.IsNaN(s.InputX) && !double.IsNaN(s.SeatY))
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
                double target = Targets.PerUnit[Current];
                var fit = EffectFit.Fit(_x.ToArray(), _y.ToArray(), _t.ToArray(), _lag, 0.10 * _limit, 0.80 * _limit);   // from 0.7° (at 7°): body pitch/roll is small
                // Game and IMU sign conventions differ per effect (and SimHub may be set to invert one on purpose):
                // the tune sets the size of the response and leaves its direction to SimHub.
                double slope = fit == null ? double.NaN : Math.Abs(fit.Slope);
                if (Phase == TunePhase.Measuring)
                {
                    if (fit == null) { _cur.Note = "no input (too little signal to measure): kept"; NextEffect(); return; }
                    _cur.SlopeBefore = slope;
                    var f0 = Factor(slope, target, out bool clamped);
                    if (f0 == null) { _cur.Note = "no response: kept"; NextEffect(); return; }
                    ScaleRanges(f0.Value, clamped);
                    Begin(TunePhase.Confirming);
                    return;
                }
                // Confirming
                if (fit == null) { _cur.Note = Join(_cur.Note, "confirmation inconclusive"); NextEffect(); return; }
                double ratio = slope / target;
                if (Math.Abs(ratio - 1) > ConfirmTolerance && !_corrected)
                {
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
            foreach (var r in _eff.Ranges)
            {
                if (!(r.Pct > 0)) continue;
                var v = TuneMath.NewIntensity(r.Pct, slope, target, r.MinPct, r.MaxPct, out bool c);
                if (v == null) return null;
                if (c) { clamped = true; f = f > 1 ? Math.Min(f, v.Value / r.Pct) : Math.Max(f, v.Value / r.Pct); }
            }
            return f;
        }

        void ScaleRanges(double f, bool clamped)
        {
            foreach (var r in _eff.Ranges)
            {
                double v = r.Pct * f;
                _api.SetIntensity(_eff.EffectId, r.Id, v);
                r.Pct = v;
            }
            _cur.IntensityAfter = _eff.IntensityPct;
            if (clamped) _cur.Note = Join(_cur.Note, "limited by SimHub's range");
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
                    if (st == null || string.IsNullOrEmpty(st.EffectId) || st.Ranges.Count == 0) { _cur.Note = "not in the SimHub profile: skipped"; continue; }
                    _eff = st.Clone();
                    _cur.IntensityBefore = st.IntensityPct;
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
