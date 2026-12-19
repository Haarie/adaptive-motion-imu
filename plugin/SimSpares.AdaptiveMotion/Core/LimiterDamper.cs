using System;
using System.Collections.Generic;

namespace SimSpares.AdaptiveMotion.Core
{
    /// <summary>
    /// Rev limiter damper. On the limiter the engine cuts and fires: the game's surge drops from full acceleration to about
    /// zero within ~0.15 s and then pulses, so Surge to pitch drops the nose ~1 deg at once and rocks it. While the car is on
    /// the limiter, the pitch mode is blended towards a slowed-down (low-pass) copy of itself (1.5.5: no level reduction, so engaging never steps), and
    /// blended back after it. StrengthPct sets both (0 = off).
    ///
    /// The limiter rpm is learned per car: the rpm has to sit within 3.5 % of its session maximum at full throttle for
    /// 0.3 s and saw (drop back at least twice), which a plain climb through the revs or a top-speed plateau does not.
    /// Update runs on the game thread, ShapePitch on the proxy thread.
    /// </summary>
    public sealed class LimiterDamper
    {
        public double StrengthPct = 60;     // 0 = off
        public double MarginPct = 2.0;      // engaged from this far below the learned limiter rpm
        public event Action<string, double> Learned;

        const double AttackSec = 0.05, HoldSec = 0.15, ReleaseSec = 0.4;
        const double LearnBand = 0.035, LearnDwellSec = 0.3, SawDrop = 0.004;

        readonly Dictionary<string, double> _learned;   // car -> limiter rpm (persisted by the caller)
        readonly object _lock = new object();
        string _car = "";
        double _sessionMax, _dwell, _peak, _lastT = double.NaN, _lastOnT = double.NegativeInfinity;
        int _saws;
        volatile bool _raw;
        double _amount;                     // 0..1, written on the game thread
        double _lp = double.NaN, _shapeT = double.NaN;
        double _accelT = double.NegativeInfinity, _downT = double.NegativeInfinity;
        int _gearNum = int.MinValue;
        bool _engagedRun;   // engaged within the current stay in the band

        const double AccelMs2 = -0.5;          // game surge below this = driving forward (braking is positive)
        const double AccelRecentSec = 0.3, AfterDownshiftSec = 0.5;

        public LimiterDamper(Dictionary<string, double> learned) { _learned = learned ?? new Dictionary<string, double>(); }

        /// <summary>Within the margin of the limiter right now, or still fading out.</summary>
        public bool Engaged => _raw || Amount > 0;
        public double Amount { get { lock (_lock) return _amount; } }

        public double LimiterRpm(string car)
        {
            lock (_lock) return car != null && _learned.TryGetValue(car, out var v) ? v : double.NaN;
        }

        public void Forget(string car) { lock (_lock) { if (car != null) _learned.Remove(car); if (car == _car) _sessionMax = 0; } }

        public void Update(string car, double rpm, double throttle01, double speedKmh, double now, double surgeMs2 = double.NaN, string gear = null)
        {
            string learnedCar = null; double learnedRpm = 0;
            lock (_lock)
            {
                car = car ?? "";
                if (car != _car) { _car = car; _sessionMax = 0; _dwell = 0; _saws = 0; _peak = 0; }
                double dt = double.IsNaN(_lastT) ? 0 : Math.Max(0, Math.Min(0.1, now - _lastT));
                _lastT = now;
                if (double.IsNaN(throttle01)) throttle01 = 1;
                bool valid = !double.IsNaN(rpm) && rpm > 500;

                // learn
                if (valid)
                {
                    if (rpm > _sessionMax * (1 + LearnBand)) { _dwell = 0; _saws = 0; _peak = rpm; }
                    if (rpm > _sessionMax) _sessionMax = rpm;
                    if (throttle01 >= 0.9 && rpm >= _sessionMax * (1 - LearnBand))
                    {
                        _dwell += dt;
                        if (rpm > _peak) _peak = rpm;
                        else if (rpm < _peak * (1 - SawDrop)) { _saws++; _peak = rpm; }
                        if (_dwell >= LearnDwellSec && _saws >= 2)
                        {
                            _learned.TryGetValue(car, out var old);
                            if (_sessionMax > old * 1.005) { _learned[car] = _sessionMax; learnedCar = car; learnedRpm = _sessionMax; }   // only ever raised (Forget resets)
                        }
                    }
                    else { _dwell = 0; _saws = 0; _peak = rpm; }
                }

                // what the car is doing: the limiter only comes while driving forward; a downshift blip under braking
                // reaches the same rpm but is not the limiter (1.5.4 engaged on it and kicked the seat)
                if (!double.IsNaN(surgeMs2) && surgeMs2 <= AccelMs2) _accelT = now;
                int gn;
                if (gear != null && int.TryParse(gear, out gn))
                {
                    if (_gearNum != int.MinValue && gn > 0 && gn < _gearNum) _downT = now;
                    _gearNum = gn;
                }
                bool accelOk = double.IsNaN(surgeMs2) || now - _accelT <= AccelRecentSec;   // no surge data: as before
                bool afterDown = now - _downT < AfterDownshiftSec;

                // engage: starting needs the car driving forward just before; once on, it stays on while in the band
                // (the cut itself collapses the acceleration)
                bool inBand = false;
                if (valid && _learned.TryGetValue(car, out var lim) && lim > 0)
                    inBand = rpm >= lim * (1 - MarginPct / 100) && throttle01 >= 0.5 && !(speedKmh < 5);
                bool on = inBand && !afterDown && (_engagedRun || accelOk);
                if (!inBand && now - _lastOnT >= HoldSec) _engagedRun = false;
                if (on) _engagedRun = true;
                _raw = on;
                if (on) _lastOnT = now;
                bool want = on || now - _lastOnT < HoldSec;
                if (want) _amount = dt <= 0 ? 1 : Math.Min(1, _amount + dt / AttackSec);
                else _amount = Math.Max(0, _amount - dt / ReleaseSec);
            }
            if (learnedCar != null) Learned?.Invoke(learnedCar, learnedRpm);
        }

        /// <summary>Pitch mode (deviation from neutral) in, shaped pitch mode out. Untouched while not engaged.</summary>
        public double ShapePitch(double mode, double now)
        {
            double a, s = Math.Max(0, Math.Min(1, StrengthPct / 100));
            lock (_lock) a = _amount;
            double dt = double.IsNaN(_shapeT) ? 0 : Math.Max(0, Math.Min(0.1, now - _shapeT));
            _shapeT = now;
            double tau = 0.05 + 0.45 * s;
            if (double.IsNaN(_lp) || dt <= 0 && double.IsNaN(_lp)) _lp = mode;
            else _lp += (mode - _lp) * (1 - Math.Exp(-dt / tau));
            if (a <= 0 || s <= 0) return mode;
            // smoothing only: the low-pass equals the input when it is steady, so engaging or releasing makes no step
            return mode + a * (_lp - mode);
        }
    }
}
