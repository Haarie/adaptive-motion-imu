using System;
using SimHub.Plugins;
using SimSpares.AdaptiveMotion.Core;

namespace SimSpares.AdaptiveMotion
{
    public partial class AdaptiveMotionPlugin
    {
        private LimiterDamper _limiter;

        /// <summary>Rev limiter damper: smooths the pitch kick of the limiter's cut-and-fire (Advanced tab, 0 % = off).</summary>
        public LimiterDamper Limiter
        {
            get
            {
                if (_limiter != null) return _limiter;
                if (Settings.LimiterRpmByCar == null) Settings.LimiterRpmByCar = new System.Collections.Generic.Dictionary<string, double>();
                var l = new LimiterDamper(Settings.LimiterRpmByCar) { StrengthPct = Settings.LimiterDampingPct };
                l.Learned += (car, rpm) => { LogEvent("LIMITER learned " + car + " " + rpm.ToString("F0") + " rpm"); _limiterSavePending = true; };
                return _limiter = l;
            }
        }
        private volatile bool _limiterSavePending;

        private void UpdateLimiter(double now)
        {
            var l = Limiter;
            l.StrengthPct = Math.Max(0, Math.Min(100, Settings.LimiterDampingPct));
            if (_gameRunning) l.Update(_carName, _rpm, double.IsNaN(_throttle) ? double.NaN : _throttle / 100.0, _speedKmh, now, _gSurge, _gear);
            else l.Update(_carName, double.NaN, double.NaN, double.NaN, now);
            if (_limiterSavePending) { _limiterSavePending = false; SaveSettings(); }
        }

        public double LimiterRpmForCar => Limiter.LimiterRpm(_carName);
        public string LimiterCar => _carName;
        public void ForgetLimiter() { Limiter.Forget(_carName); SaveSettings(); }

        private void AttachLimiterProperties()
        {
            this.AttachDelegate("Limiter.Engaged", () => Limiter.Engaged);
            this.AttachDelegate("Limiter.Amount", () => Math.Round(Limiter.Amount, 2));
            this.AttachDelegate("Limiter.Rpm", () => double.IsNaN(LimiterRpmForCar) ? 0 : Math.Round(LimiterRpmForCar));
        }
    }
}
