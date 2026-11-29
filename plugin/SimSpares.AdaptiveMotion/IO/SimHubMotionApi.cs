using System;
using System.IO;
using System.Net;
using System.Text;
using SimSpares.AdaptiveMotion.Core;

namespace SimSpares.AdaptiveMotion.IO
{
    /// <summary>
    /// SimHub's Motion API (http://127.0.0.1:8888/api/Motion/…). Every call is a GET; the Set… calls change the active
    /// motion profile. Throws on any failure so the tune can abort and restore.
    /// </summary>
    public sealed class SimHubMotionApi : IMotionProfileApi
    {
        readonly string _base;
        public SimHubMotionApi(string baseUrl = "http://127.0.0.1:8888/api/Motion/") { _base = baseUrl.EndsWith("/") ? baseUrl : baseUrl + "/"; }

        string Get(string path)
        {
            var req = (HttpWebRequest)WebRequest.Create(_base + path);
            req.Method = "GET"; req.Timeout = 2000; req.ReadWriteTimeout = 2000; req.Proxy = null;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                if ((int)resp.StatusCode != 200) throw new Exception("SimHub answered " + (int)resp.StatusCode + " to " + path);
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd();
            }
        }

        static string E(string s) => Uri.EscapeDataString(s ?? "");
        static string P(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        public ProfileSnapshot Read() => ProfileDetailsParser.Parse(Get("ProfileDetails"));
        public void SetIsolated(string effectId, bool on) => Get("SetEffectIsolated/" + E(effectId) + "/" + (on ? "true" : "false"));
        public void DisableAllIsolations() => Get("DisableAllEffectIsolations");
        public void SetIntensity(string effectId, string rangeId, double pct) => Get("SetEffectMotionStrength/" + E(effectId) + "/" + E(rangeId) + "/" + P(pct));
        public bool Reachable() { try { Get("CurrentDeviceState"); return true; } catch { return false; } }
    }
}
