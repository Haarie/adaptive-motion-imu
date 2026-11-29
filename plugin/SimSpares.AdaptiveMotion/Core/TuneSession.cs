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

    public sealed class EffectState
    {
        public string Name, EffectId, RangeId;
        public bool Enabled, Isolated;
        public double IntensityPct, MinPct, MaxPct;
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
                if (!string.IsNullOrEmpty(e.EffectId) && !string.IsNullOrEmpty(e.RangeId))
                    api.SetIntensity(e.EffectId, e.RangeId, e.IntensityPct);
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
                var fit = EffectFit.Fit(_x.ToArray(), _y.ToArray(), _t.ToArray(), _lag, 0.25 * _limit, 0.80 * _limit);
                if (Phase == TunePhase.Measuring)
                {
                    if (fit == null) { _cur.Note = "no input (too little signal to measure): kept"; NextEffect(); return; }
                    _cur.SlopeBefore = fit.Slope;
                    var ni = TuneMath.NewIntensity(_eff.IntensityPct, fit.Slope, target, _eff.MinPct, _eff.MaxPct, out bool clamped);
                    if (ni == null) { _cur.Note = "inverted or no response: kept"; NextEffect(); return; }
                    SetIntensity(ni.Value, clamped);
                    Begin(TunePhase.Confirming);
                    return;
                }
                // Confirming
                if (fit == null) { _cur.Note = Join(_cur.Note, "confirmation inconclusive"); NextEffect(); return; }
                double ratio = fit.Slope / target;
                if (Math.Abs(ratio - 1) > ConfirmTolerance && !_corrected)
                {
                    var ni = TuneMath.NewIntensity(_eff.IntensityPct, fit.Slope, target, _eff.MinPct, _eff.MaxPct, out bool clamped);
                    if (ni != null)
                    {
                        _corrected = true; _cur.Note = Join(_cur.Note, "corrected once");
                        SetIntensity(ni.Value, clamped);
                        Begin(TunePhase.Confirming);
                        return;
                    }
                }
                _cur.SlopeAfter = fit.Slope;
                NextEffect();
            }
            catch (Exception e) { Abort("SimHub Motion API: " + e.Message, restore: true); }
        }

        void SetIntensity(double pct, bool clamped)
        {
            _api.SetIntensity(_eff.EffectId, _eff.RangeId, pct);
            _eff.IntensityPct = pct; _cur.IntensityAfter = pct;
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
                    if (st == null || string.IsNullOrEmpty(st.EffectId) || string.IsNullOrEmpty(st.RangeId)) { _cur.Note = "not in the SimHub profile: skipped"; continue; }
                    _eff = new EffectState { Name = st.Name, EffectId = st.EffectId, RangeId = st.RangeId, Enabled = st.Enabled, IntensityPct = st.IntensityPct, MinPct = st.MinPct, MaxPct = st.MaxPct };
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
