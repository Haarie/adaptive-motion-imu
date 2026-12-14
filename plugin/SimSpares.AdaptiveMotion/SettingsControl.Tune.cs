using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SimSpares.AdaptiveMotion.Core;

namespace SimSpares.AdaptiveMotion
{
    /// <summary>Tune tab: tune SimHub's six platform effects for the loaded car while it laps in AI mode.</summary>
    public partial class SettingsControl
    {
        private TextBlock _tProfile, _tRefText;
        private ComboBox _tType;
        private bool _tTypeSync;
        private readonly Dictionary<string, TextBox> _tTypeBoxes = new Dictionary<string, TextBox>();
        private readonly Dictionary<string, TextBlock> _tTypeSource = new Dictionary<string, TextBlock>();

        private static string ShortName(TuneEffect e)
        {
            switch (e)
            {
                case TuneEffect.SurgeToPitch: return "Surge";
                case TuneEffect.SwayToRoll: return "Sway";
                case TuneEffect.TractionLossToRoll: return "Tr. loss";
                default: return TuneEffects.SimHubName(e);
            }
        }
        private readonly Dictionary<TuneEffect, TextBox> _tTargetBoxes = new Dictionary<TuneEffect, TextBox>();
        private TextBlock _tCar, _tStatus, _tBlockers, _tResults, _tCarSetup, _tScaleText;
        private Button _tStart, _tStop, _tScaleApply, _tRef;
        private StackPanel _tCars;
        private string _tCarsKey;

        private FrameworkElement BuildTuneTab()
        {
            var s = _p.Settings;
            var root = new StackPanel { Margin = new Thickness(8) };

            var intro = new StackPanel();
            intro.Children.Add(new TextBlock { Text = "MOTION AUTO-TUNE", FontWeight = FontWeights.Bold, FontSize = 15, Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xFF, 0x4D)) });
            intro.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF5, 0xF1)), Margin = new Thickness(0, 4, 0, 0),
                Text = "Work in a clone of your SimHub profile: select the clone in SimHub and press Use active SimHub profile; the plugin never changes another profile. " +
                       "Start a session with the car on track in AI mode, then press Start tune. The plugin switches SimHub's platform effects to " +
                       "isolation one at a time (Surge, Sway, Pitch, Roll, Heave, Traction loss), measures the seat for two laps and sets the effect's " +
                       "strength so every car gives the same cue per g, but never past the effect's Travel limit (raise that in SimHub for more). One check lap with all effects follows. About 30 minutes (each step ends after its laps or 3 minutes). " +
                       "You may sit in the rig as when driving; Stop (or closing the game) puts SimHub's effects back as they were." });
            root.Children.Add(new Border { Child = intro, Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(2),
                BorderThickness = new Thickness(2), BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2B, 0x27)), Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x19)) });

            _tProfile = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            root.Children.Add(_tProfile);
            root.Children.Add(Buttons(Btn("Use active SimHub profile", () => _p.BindTuneProfile())));
            var tl = Check(s.TuneIncludeTractionLoss, v => { s.TuneIncludeTractionLoss = v; _p.SaveSettings(); });
            tl.Content = "Include Rear traction loss (only when you drive the laps yourself: the AI hardly slides)";
            root.Children.Add(tl);
            _tCar = new TextBlock { FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 2) };
            root.Children.Add(_tCar);
            _tType = new ComboBox { Width = 160, ItemsSource = CarTypes.All };
            _tType.SelectionChanged += (o, e) =>
            {
                if (_tTypeSync) return;
                var v = _tType.SelectedItem as string;
                if (v != null && v != _p.CarType) _p.SetCarType(v);
            };
            root.Children.Add(Row("Car type of the loaded car (sets its targets; first guessed from game and name)", _tType));
            _tStart = SsDialog.MakeButton("START TUNE", true);
            _tStart.Margin = new Thickness(0, 4, 8, 4);
            _tStart.Click += (o, e) =>
            {
                var pre = _p.TuneBlockers();
                if (pre.Count > 0) { SsDialog.Show(this, "TUNE NOT READY", "The tune cannot start yet:", pre, SsDialog.Kind.Info); return; }
                if (!_p.StartTune(out var why))
                    SsDialog.Show(this, "TUNE DID NOT START", "The tune did not start:", why.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries), SsDialog.Kind.Warning);
            };
            _tStop = SsDialog.MakeButton("STOP (RESTORE EFFECTS)", false);
            _tStop.Margin = new Thickness(0, 4, 8, 4);
            _tStop.Click += (o, e) => _p.StopTune("stopped by you");
            _tRef = SsDialog.MakeButton("MEASURE REFERENCE CAR", false);
            _tRef.Margin = new Thickness(0, 4, 8, 4);
            _tRef.ToolTip = "Measures this car as you set it up in SimHub, changes nothing, and makes its response the target for every other car.";
            _tRef.Click += (o, e) =>
            {
                var pre = _p.TuneBlockers();
                if (pre.Count > 0) { SsDialog.Show(this, "TUNE NOT READY", "The measurement cannot start yet:", pre, SsDialog.Kind.Info); return; }
                if (!_p.StartTune(true, out var why))
                    SsDialog.Show(this, "MEASUREMENT DID NOT START", "The measurement did not start:", why.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries), SsDialog.Kind.Warning);
            };
            var bp = new WrapPanel(); bp.Children.Add(_tRef); bp.Children.Add(_tStart); bp.Children.Add(_tStop);
            root.Children.Add(bp);

            _tStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), Margin = new Thickness(0, 4, 0, 0) };
            root.Children.Add(_tStatus);
            _tBlockers = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = TodoBrush, Margin = new Thickness(0, 4, 0, 4) };
            root.Children.Add(_tBlockers);

            root.Children.Add(Header("Last tune"));
            _tResults = new TextBlock { FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap };
            root.Children.Add(_tResults);

            _tScaleText = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = TodoBrush, Margin = new Thickness(0, 6, 0, 0) };
            _tScaleApply = Btn("Apply scale to all cars", () => { double f = _p.TuneScaleProposal; if (f < 1) _p.ScaleAllCars(f); });
            root.Children.Add(_tScaleText);
            root.Children.Add(Buttons(_tScaleApply));

            root.Children.Add(Header("This car's setup (SimHub motion strength, %)"));
            _tCarSetup = new TextBlock { FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap };
            root.Children.Add(_tCarSetup);

            root.Children.Add(Header("Targets of the reference car (other types: percentages below; a change applies to the tuned cars)"));
            _tRefText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            root.Children.Add(_tRefText);
            foreach (var e in TuneEffects.Order)
            {
                var eff = e;
                var tb = Num(Math.Round(s.Tune.Targets.PerUnit[e], 3), v => { if (v > 0 && Math.Abs(v - s.Tune.Targets.PerUnit[eff]) > 1e-9) _p.SetTuneTarget(eff, v); });
                _tTargetBoxes[e] = tb;
                root.Children.Add(Row(TuneEffects.SimHubName(e) + " (" + TuneEffects.Unit(e) + ")", tb));
            }

            root.Children.Add(Header("Car types (% per effect, relative to the reference car's type)"));
            root.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4),
                Text = "A type without its own reference uses these percentages on the reference car. Measure a car of that type as reference " +
                       "(MEASURE REFERENCE CAR with that type selected) and the type follows that car instead. Heave and Traction loss, which the tune " +
                       "cannot measure, take the percentage of the reference car's strength. A change applies to the tuned cars of that type." });
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new TextBlock { Width = 90, Text = "Type", FontWeight = FontWeights.Bold });
            foreach (var e in TuneEffects.Order) head.Children.Add(new TextBlock { Width = 62, Text = ShortName(e), FontWeight = FontWeights.Bold });
            head.Children.Add(new TextBlock { Text = "Source", FontWeight = FontWeights.Bold });
            root.Children.Add(head);
            foreach (var type in CarTypes.All)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                row.Children.Add(new TextBlock { Width = 90, Text = type, VerticalAlignment = VerticalAlignment.Center });
                foreach (var e in TuneEffects.Order)
                {
                    string ty = type; var eff = e;
                    var tb = new TextBox { Width = 56, Margin = new Thickness(0, 0, 6, 0) };
                    tb.LostFocus += (o, a) =>
                    {
                        if (tb.IsReadOnly) return;
                        if (double.TryParse(tb.Text.Replace("%", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 && v <= 400)
                            _p.SetTypeFactor(ty, eff, v / 100);
                        tb.Text = "";   // refreshed from the settings on the next tick
                    };
                    _tTypeBoxes[type + "|" + e] = tb;
                    row.Children.Add(tb);
                }
                var src = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                _tTypeSource[type] = src;
                row.Children.Add(src);
                root.Children.Add(row);
            }

            root.Children.Add(Header("Tuned cars"));
            _tCars = new StackPanel();
            root.Children.Add(_tCars);
            return new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private void RefreshTuneTab()
        {
            if (_tCar == null) return;
            var s = _p.Settings;
            bool tuning = _p.Tuning;
            string car = _p.CarName;
            string ct = !_p.GameRunning ? "No game running" : string.IsNullOrEmpty(car) ? "Game running, car not known yet"
                : "Car: " + car + (string.IsNullOrEmpty(_p.TrackName) ? "" : "   Track: " + _p.TrackName) + (_p.CarTuned ? "   (tuned)" : "   (not tuned yet)");
            if (_tCar.Text != ct) _tCar.Text = ct;
            string pt = "Auto-tune profile: " + (string.IsNullOrEmpty(_p.TuneProfile) ? "not chosen" : _p.TuneProfile) +
                        "\nSimHub active profile: " + (_p.ActiveProfile ?? "unknown (Motion API not answering)") +
                        (string.IsNullOrEmpty(_p.TuneProfile) ? "" : _p.TuneProfileActive ? "   (OK)" : "   (not the auto-tune profile: nothing is tuned or applied)");
            if (_tProfile.Text != pt) _tProfile.Text = pt;
            string rt0 = string.IsNullOrEmpty(s.Tune.ReferenceCar) ? "Reference car: none yet. Set up one car the way you like it in SimHub and press MEASURE REFERENCE CAR; until then the default targets are used." : "Reference car: " + s.Tune.ReferenceCar + " (targets below are its measured response)";
            if (_tRefText.Text != rt0) _tRefText.Text = rt0;
            _tTypeSync = true;
            string ct0 = _p.CarType;
            if (!Equals(_tType.SelectedItem, ct0)) _tType.SelectedItem = ct0;
            _tType.IsEnabled = !string.IsNullOrEmpty(_p.CarName) && !tuning;
            _tTypeSync = false;
            string refType = s.Tune.ReferenceType;
            foreach (var type in CarTypes.All)
            {
                if (!s.Tune.Types.TryGetValue(type, out var ts0)) continue;
                bool isRef = string.Equals(type, refType, StringComparison.OrdinalIgnoreCase);
                foreach (var e in TuneEffects.Order)
                {
                    var tb = _tTypeBoxes[type + "|" + e];
                    tb.IsReadOnly = isRef;
                    if (tb.IsKeyboardFocusWithin) continue;
                    string v = (ts0.Factor.TryGetValue(e, out var pf) ? pf * 100 : 100).ToString("0", CultureInfo.InvariantCulture);
                    if (tb.Text != v) tb.Text = v;
                }
                string src = ts0.HasOwnReference ? "reference: " + ts0.ReferenceCar : "preset";
                if (isRef) src += " (main reference type)";
                if (_tTypeSource[type].Text != src) _tTypeSource[type].Text = src;
            }
            foreach (var kv in _tTargetBoxes)
            {
                if (kv.Value.IsKeyboardFocusWithin) continue;
                string v = Math.Round(s.Tune.Targets.PerUnit[kv.Key], 3).ToString(CultureInfo.InvariantCulture);
                if (kv.Value.Text != v) kv.Value.Text = v;
            }
            _tProfile.Foreground = _p.TuneProfileActive ? OkBrush : TodoBrush;
            _tStart.IsEnabled = !tuning;
            _tRef.IsEnabled = !tuning;
            _tStop.IsEnabled = tuning;

            var ts = _p.Tune;
            string st = ts == null ? "" : tuning ? "Running: " + ts.Progress
                : ts.Phase == TunePhase.Aborted ? "Stopped: " + ts.AbortReason + (ts.RestoreFailed ? " (effects restored at next start)" : "")
                : ts.Phase == TunePhase.Done ? "Done" : "";
            if (_tStatus.Text != st) _tStatus.Text = st;
            var bl = tuning ? new List<string>() : _p.TuneBlockers();
            string bt = bl.Count == 0 ? "" : "Before the tune can start: " + string.Join("; ", bl) + ".";
            if (_tBlockers.Text != bt) _tBlockers.Text = bt;

            if (ts != null)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var r in ts.Results.ToList())
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-28} {1,8} → {2,-8} {3,8} → {4,-8} {5}\n", TuneEffects.SimHubName(r.Effect),
                        P(r.IntensityBefore, "F0", "%"), P(r.IntensityAfter, "F0", "%"), P(r.SlopeBefore, "F2", ""), P(r.SlopeAfter, "F2", ""), r.Note ?? "");
                if (ts.Phase == TunePhase.Done) sb.AppendFormat(CultureInfo.InvariantCulture, "Check lap: peak {0:F0} % of the rig's travel", ts.PeakDemand * 100);
                string rt = sb.Length == 0 ? "" : string.Format("{0,-28} {1,8}   {2,-8} {3,8}   {4,-8}\n", "Effect", "before", "after", "slope", "after") + sb;
                if (_tResults.Text != rt) _tResults.Text = rt;
            }

            double f = _p.TuneScaleProposal;
            string sc = f < 1 ? string.Format(CultureInfo.InvariantCulture, "The check lap needed more travel than the rig has: scale all cars and targets to {0:F0} %?", f * 100) : "";
            if (_tScaleText.Text != sc) _tScaleText.Text = sc;
            _tScaleApply.Visibility = f < 1 ? Visibility.Visible : Visibility.Collapsed;

            string cs = "";
            if (!string.IsNullOrEmpty(car))
            {
                var d = s.Tune.IntensitiesFor(car);
                cs = d.Count == 0 ? "Nothing stored yet (SimHub's profile is used)." : string.Join("\n", d.OrderBy(k => k.Key).Select(k => string.Format(CultureInfo.InvariantCulture, "{0,-45} {1,6:F0} %", k.Key.Replace("|", " · "), k.Value)));
                if (!_p.CarTuned && d.Count > 0) cs = "Not tuned: SimHub's profile values\n" + cs;
            }
            if (_tCarSetup.Text != cs) _tCarSetup.Text = cs;

            string key = string.Join(";", s.Tune.Cars.Values.Select(c => c.Car + c.When.Ticks));
            if (key != _tCarsKey)
            {
                _tCarsKey = key;
                _tCars.Children.Clear();
                if (s.Tune.Cars.Count == 0) _tCars.Children.Add(new TextBlock { Text = "None yet." });
                foreach (var c in s.Tune.Cars.Values.OrderBy(c => c.Car).ToList())
                {
                    var name = c.Car;
                    var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
                    row.Children.Add(new TextBlock { Width = 320, VerticalAlignment = VerticalAlignment.Center,
                        Text = string.Format(CultureInfo.InvariantCulture, "{0}   {1:yyyy-MM-dd}   {2}   peak {3:F0} %", c.Car, c.When, c.Track, c.PeakDemand * 100) });
                    var del = Btn("Delete", () =>
                    {
                        if (MessageBox.Show("Forget the tune for " + name + "?", "Adaptive Motion IMU", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _p.DeleteCar(name);
                    });
                    del.ToolTip = "To re-tune: load this car and press Start tune again (the new result replaces the old one).";
                    row.Children.Add(del);
                    _tCars.Children.Add(row);
                }
            }
        }

        private static string P(double? v, string fmt, string unit) => v.HasValue ? v.Value.ToString(fmt, CultureInfo.InvariantCulture) + unit : "-";
    }
}
