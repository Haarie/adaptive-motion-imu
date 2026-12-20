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
    /// <summary>
    /// Tune tab, in cards: profile, car (type, actions, progress), results, targets and car types, tuned cars.
    /// Sim-Spares colours: ground #0A0C0B, card #171B19, line #262B27, text #F3F5F1, accent #A6FF4D.
    /// </summary>
    public partial class SettingsControl
    {
        // ---- palette and small builders --------------------------------------------------------------------------
        private static SolidColorBrush TB(byte r, byte g, byte b) => new SolidColorBrush(Color.FromRgb(r, g, b));
        private static readonly Brush TCard = TB(0x17, 0x1B, 0x19), TLine = TB(0x26, 0x2B, 0x27), TText = TB(0xF3, 0xF5, 0xF1),
            TMuted = TB(0x9A, 0xA3, 0x9C), TAccent = TB(0xA6, 0xFF, 0x4D), TRowAlt = TB(0x1C, 0x21, 0x1E), THighlight = TB(0x22, 0x2C, 0x1C);

        private static Border TCardBox(string title, UIElement content, UIElement right = null)
        {
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            if (right != null) { DockPanel.SetDock(right, Dock.Right); head.Children.Add(right); }
            head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 13, Foreground = TAccent, VerticalAlignment = VerticalAlignment.Center });
            var body = new StackPanel();
            body.Children.Add(head);
            body.Children.Add(content);
            return new Border { Child = body, Background = TCard, BorderBrush = TLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 0, 0, 10) };
        }

        private static TextBlock TLabel(string t, Brush fg = null, double size = 12, bool bold = false) =>
            new TextBlock { Text = t, Foreground = fg ?? TText, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

        private static Border TPill(TextBlock text) => new Border { Child = text, CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 2, 9, 2),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

        private static void TSetPill(Border pill, string text, Brush color)
        {
            var t = (TextBlock)pill.Child;
            if (t.Text != text) t.Text = text;
            t.Foreground = color; pill.BorderBrush = color;
            pill.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static void TCell(Grid g, UIElement e, int row, int col, int span = 1)
        {
            Grid.SetRow(e, row); Grid.SetColumn(e, col); if (span > 1) Grid.SetColumnSpan(e, span);
            g.Children.Add(e);
        }

        private static Grid TGrid(params double[] widths)
        {
            var g = new Grid();
            foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w > 0 ? new GridLength(w) : new GridLength(1, GridUnitType.Star) });
            return g;
        }

        private static void TRow(Grid g, double height = 0) => g.RowDefinitions.Add(new RowDefinition { Height = height > 0 ? new GridLength(height) : GridLength.Auto });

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

        // ---- controls refreshed every tick ---------------------------------------------------------------------------
        private TextBlock _tProfileName, _tActiveProfile, _tCarName, _tCarSub, _tStatus, _tBlockers, _tScaleText, _tRefText, _tSideText;
        private Border _tProfilePill, _tCarPill;
        private ComboBox _tType;
        private bool _tTypeSync;
        private Button _tStart, _tStop, _tScaleApply, _tRef;
        private StackPanel _tResults, _tCarSetup, _tCars;
        private string _tResultsKey, _tSetupKey, _tCarsKey;
        private readonly Dictionary<TuneEffect, TextBox> _tTargetBoxes = new Dictionary<TuneEffect, TextBox>();
        private readonly Dictionary<string, TextBox> _tTypeBoxes = new Dictionary<string, TextBox>();
        private readonly Dictionary<string, TextBlock> _tTypeSource = new Dictionary<string, TextBlock>();
        private readonly Dictionary<string, Border> _tTypeRows = new Dictionary<string, Border>();

        private FrameworkElement BuildTuneTab()
        {
            var s = _p.Settings;
            var root = new StackPanel { Margin = new Thickness(10) };

            // ---- header ------------------------------------------------------------------------------------------
            var intro = new StackPanel();
            intro.Children.Add(TLabel("Same motion cue per g for every car: measure your hand-set reference car once, then tune every other car to it, per car type.", TText));
            var how = new Expander { Header = TLabel("How it works", TMuted), Margin = new Thickness(0, 6, 0, 0), Foreground = TMuted };
            how.Content = TLabel(
                "1. In SimHub, clone your profile, select the clone and press Use active SimHub profile: the plugin never changes another profile.\n" +
                "2. Set up one car by hand, put it on track in AI mode and press MEASURE REFERENCE CAR (changes nothing, only measures).\n" +
                "3. Load another car, check its type and press START TUNE. Each effect is isolated in turn, the seat is measured for two laps and the " +
                "strength set to the car type's target, never past the effect's Travel limit; one check lap follows. About 30 minutes.\n" +
                "Stop, closing the game or a car change puts SimHub's effects back. Strengths you change by hand in SimHub are kept for the loaded car.", TMuted);
            intro.Children.Add(how);
            root.Children.Add(TCardBox("MOTION AUTO-TUNE", intro));

            // ---- profile ------------------------------------------------------------------------------------------
            var pg = TGrid(170, 0);
            TRow(pg, 24); TRow(pg, 24);
            TCell(pg, TLabel("Auto-tune profile", TMuted), 0, 0);
            _tProfileName = TLabel(""); TCell(pg, _tProfileName, 0, 1);
            TCell(pg, TLabel("Active in SimHub", TMuted), 1, 0);
            var act = new StackPanel { Orientation = Orientation.Horizontal };
            _tActiveProfile = TLabel(""); act.Children.Add(_tActiveProfile);
            _tProfilePill = TPill(TLabel("", null, 11, true)); act.Children.Add(_tProfilePill);
            TCell(pg, act, 1, 1);
            var bind = Btn("Use active SimHub profile", () => _p.BindTuneProfile());
            root.Children.Add(TCardBox("SIMHUB PROFILE", pg, bind));

            // ---- car ----------------------------------------------------------------------------------------------
            var car = new StackPanel();
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
            _tCarName = TLabel("", TText, 17, true); nameRow.Children.Add(_tCarName);
            _tCarPill = TPill(TLabel("", null, 11, true)); nameRow.Children.Add(_tCarPill);
            car.Children.Add(nameRow);
            _tCarSub = TLabel("", TMuted); _tCarSub.Margin = new Thickness(0, 2, 0, 8); car.Children.Add(_tCarSub);

            var cg = TGrid(170, 200, 0);
            TRow(cg, 30); TRow(cg, 26);
            TCell(cg, TLabel("Car type", TMuted), 0, 0);
            _tType = new ComboBox { Width = 190, Height = 24, ItemsSource = CarTypes.All, HorizontalAlignment = HorizontalAlignment.Left };
            _tType.SelectionChanged += (o, e) =>
            {
                if (_tTypeSync) return;
                var v = _tType.SelectedItem as string;
                if (v != null) _p.SetCarType(v);
            };
            TCell(cg, _tType, 0, 1);
            TCell(cg, TLabel("Guessed from the game and the car name the first time; your choice is kept for this car.", TMuted, 11), 0, 2);
            TCell(cg, TLabel("Options", TMuted), 1, 0);
            var tl = Check(s.TuneIncludeTractionLoss, v => { s.TuneIncludeTractionLoss = v; _p.SaveSettings(); });
            tl.Content = "Include Rear traction loss (only when you drive the laps yourself: the AI hardly slides)";
            tl.Foreground = TText; tl.VerticalAlignment = VerticalAlignment.Center;
            TCell(cg, tl, 1, 1, 2);
            car.Children.Add(cg);

            _tRef = SsDialog.MakeButton("MEASURE REFERENCE CAR", false);
            _tRef.ToolTip = "Measures this car as you set it up in SimHub, changes nothing, and makes it the reference for its car type.";
            _tRef.Click += (o, e) => StartFromTab(true);
            _tStart = SsDialog.MakeButton("START TUNE", true);
            _tStart.Click += (o, e) => StartFromTab(false);
            _tStop = SsDialog.MakeButton("STOP (RESTORE EFFECTS)", false);
            _tStop.Click += (o, e) => _p.StopTune("stopped by you");
            var bp = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var b in new[] { _tRef, _tStart, _tStop }) { b.Margin = new Thickness(0, 0, 10, 0); bp.Children.Add(b); }
            car.Children.Add(bp);
            _tStatus = TLabel("", TAccent); _tStatus.FontFamily = new FontFamily("Consolas"); _tStatus.Margin = new Thickness(0, 8, 0, 0); car.Children.Add(_tStatus);
            _tBlockers = TLabel("", TodoBrush); _tBlockers.Margin = new Thickness(0, 6, 0, 0); car.Children.Add(_tBlockers);
            root.Children.Add(TCardBox("CAR", car));

            // ---- results ------------------------------------------------------------------------------------------
            var res = new StackPanel();
            _tResults = new StackPanel(); res.Children.Add(_tResults);
            _tScaleText = TLabel("", TodoBrush); _tScaleText.Margin = new Thickness(0, 8, 0, 0); res.Children.Add(_tScaleText);
            _tScaleApply = Btn("Apply scale to all cars", () => { double f = _p.TuneScaleProposal; if (f < 1) _p.ScaleAllCars(f); });
            res.Children.Add(Buttons(_tScaleApply));
            res.Children.Add(TLabel("Strengths stored for this car (SimHub motion strength)", TMuted));
            _tCarSetup = new StackPanel { Margin = new Thickness(0, 4, 0, 0) }; res.Children.Add(_tCarSetup);
            root.Children.Add(TCardBox("LAST TUNE AND THIS CAR'S SETUP", res));

            // ---- targets and car types ------------------------------------------------------------------------------
            var tt = new StackPanel();
            _tRefText = TLabel("", TMuted); _tRefText.Margin = new Thickness(0, 0, 0, 8); tt.Children.Add(_tRefText);
            const double first = 170, col = 74;
            var hg = TGrid(first, col, col, col, col, col, col, 0);
            TRow(hg, 22);
            TCell(hg, TLabel("", TMuted), 0, 0);
            int c = 1;
            foreach (var e in TuneEffects.Order) TCell(hg, TLabel(ShortName(e), TMuted, 11, true), 0, c++);
            TCell(hg, TLabel("Source", TMuted, 11, true), 0, c);
            tt.Children.Add(hg);

            var rg = TGrid(first, col, col, col, col, col, col, 0);
            TRow(rg, 30);
            TCell(rg, TLabel("Reference targets", TText, 12, true), 0, 0);
            c = 1;
            foreach (var e in TuneEffects.Order)
            {
                var eff = e;
                var tb = Num(Math.Round(s.Tune.Targets.PerUnit[e], 3), v => { if (v > 0 && Math.Abs(v - s.Tune.Targets.PerUnit[eff]) > 1e-9) _p.SetTuneTarget(eff, v); });
                tb.Width = col - 8; tb.HorizontalAlignment = HorizontalAlignment.Left; tb.ToolTip = TuneEffects.SimHubName(e) + " target, " + TuneEffects.Unit(e);
                _tTargetBoxes[e] = tb;
                TCell(rg, tb, 0, c++);
            }
            TCell(rg, TLabel("per g or per °, measured on the reference car", TMuted, 11), 0, c);
            tt.Children.Add(new Border { Child = rg, Padding = new Thickness(6, 2, 6, 2), Background = TRowAlt, Margin = new Thickness(-6, 0, -6, 6) });
            _tSideText = TLabel("", TMuted, 11); _tSideText.Margin = new Thickness(0, 0, 0, 8); tt.Children.Add(_tSideText);

            tt.Children.Add(TLabel("Car types: percentage of the reference per effect", TMuted, 11, true));
            foreach (var type in CarTypes.All)
            {
                var g = TGrid(first, col, col, col, col, col, col, 0);
                TRow(g, 28);
                TCell(g, TLabel(type), 0, 0);
                c = 1;
                foreach (var e in TuneEffects.Order)
                {
                    string ty = type; var eff = e;
                    var tb = new TextBox { Width = col - 8, Height = 22, HorizontalAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center };
                    tb.LostFocus += (o, a) =>
                    {
                        if (tb.IsReadOnly) return;
                        if (double.TryParse(tb.Text.Replace("%", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 && v <= 400)
                            _p.SetTypeFactor(ty, eff, v / 100);
                        tb.Text = "";   // refreshed from the settings on the next tick
                    };
                    _tTypeBoxes[type + "|" + e] = tb;
                    TCell(g, tb, 0, c++);
                }
                var src = TLabel("", TMuted, 11);
                _tTypeSource[type] = src;
                TCell(g, src, 0, c);
                var row = new Border { Child = g, Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(-6, 0, -6, 0), BorderThickness = new Thickness(3, 0, 0, 0) };
                _tTypeRows[type] = row;
                tt.Children.Add(row);
            }
            tt.Children.Add(TLabel("Heave and Traction loss, which the tune cannot measure, take the percentage of the reference car's strength. " +
                                   "A type gets its own reference when you measure a car of that type; a percentage change applies to the tuned cars of that type.", TMuted, 11));
            root.Children.Add(TCardBox("TARGETS AND CAR TYPES", tt));

            // ---- tuned cars ---------------------------------------------------------------------------------------
            _tCars = new StackPanel();
            root.Children.Add(TCardBox("TUNED CARS", _tCars));

            return new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private void StartFromTab(bool reference)
        {
            var pre = _p.TuneBlockers();
            string what = reference ? "measurement" : "tune";
            if (pre.Count > 0) { SsDialog.Show(this, "NOT READY", "The " + what + " cannot start yet:", pre, SsDialog.Kind.Info); return; }
            if (!_p.StartTune(reference, out var why))
                SsDialog.Show(this, "DID NOT START", "The " + what + " did not start:", why.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries), SsDialog.Kind.Warning);
        }

        private void RefreshTuneTab()
        {
            if (_tCarName == null) return;
            var s = _p.Settings;
            bool tuning = _p.Tuning;

            // profile
            string pn = string.IsNullOrEmpty(_p.TuneProfile) ? "not chosen yet" : _p.TuneProfile;
            if (_tProfileName.Text != pn) _tProfileName.Text = pn;
            string ap = _p.ActiveProfile ?? "unknown (SimHub Motion API not answering)";
            if (_tActiveProfile.Text != ap) _tActiveProfile.Text = ap;
            if (string.IsNullOrEmpty(_p.TuneProfile)) TSetPill(_tProfilePill, "CHOOSE", TodoBrush);
            else TSetPill(_tProfilePill, _p.TuneProfileActive ? "OK" : "OTHER PROFILE: NOTHING IS TUNED OR APPLIED", _p.TuneProfileActive ? OkBrush : TodoBrush);

            // car
            string car = _p.LastCar;
            bool live = _p.GameRunning && !string.IsNullOrEmpty(_p.CarName);
            string cn = string.IsNullOrEmpty(car) ? "No car yet" : car;
            if (_tCarName.Text != cn) _tCarName.Text = cn;
            string sub = !_p.GameRunning ? (string.IsNullOrEmpty(car) ? "Start the game with a car on track." : "Last car (no game running): you can set its type now.")
                       : string.IsNullOrEmpty(_p.CarName) ? "Game running, car not known yet." : (string.IsNullOrEmpty(_p.TrackName) ? "On track" : "On track at " + _p.TrackName);
            if (_tCarSub.Text != sub) _tCarSub.Text = sub;
            bool isRef = s.Tune.Types.Values.Any(t => string.Equals(t.ReferenceCar, car, StringComparison.OrdinalIgnoreCase));
            bool tuned = !string.IsNullOrEmpty(car) && s.Tune.Cars.ContainsKey(car);
            if (string.IsNullOrEmpty(car)) TSetPill(_tCarPill, "", TMuted);
            else TSetPill(_tCarPill, isRef ? "REFERENCE " + _p.TypeOfCar(car).ToUpperInvariant() : tuned ? "TUNED" : "NOT TUNED", isRef ? TAccent : tuned ? OkBrush : TodoBrush);

            _tTypeSync = true;
            string ct = _p.CarType;
            if (!Equals(_tType.SelectedItem, ct)) _tType.SelectedItem = ct;
            _tType.IsEnabled = !string.IsNullOrEmpty(car) && !tuning;
            _tTypeSync = false;

            _tStart.IsEnabled = !tuning && live;
            _tRef.IsEnabled = !tuning && live;
            _tStop.IsEnabled = tuning;

            var ts = _p.Tune;
            string st = ts == null ? "" : tuning ? "RUNNING  " + ts.Progress
                : ts.Phase == TunePhase.Aborted ? "STOPPED  " + ts.AbortReason + (ts.RestoreFailed ? " (effects restored at next start)" : "")
                : ts.Phase == TunePhase.Done ? (ts.MeasureOnly ? "REFERENCE MEASURED" : "DONE") : "";
            if (_tStatus.Text != st) _tStatus.Text = st;
            _tStatus.Visibility = st.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var bl = tuning ? new List<string>() : _p.TuneBlockers();
            string bt = bl.Count == 0 ? "" : "Before it can start: " + string.Join("; ", bl) + ".";
            if (_tBlockers.Text != bt) _tBlockers.Text = bt;
            _tBlockers.Visibility = bt.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            // last tune
            if (ts != null)
            {
                var results = ts.Results.ToList();
                string key = string.Join(";", results.Select(r => r.Effect + "" + r.IntensityAfter + r.SlopeAfter + r.Note)) + ts.Phase;
                if (key != _tResultsKey)
                {
                    _tResultsKey = key;
                    _tResults.Children.Clear();
                    var g = TGrid(190, 90, 90, 90, 90, 0);
                    TRow(g, 22);
                    string[] h = { "Effect", "Before", "After", "Response", "After", "Note" };
                    for (int i = 0; i < h.Length; i++) TCell(g, TLabel(h[i], TMuted, 11, true), 0, i);
                    int row = 1;
                    foreach (var r in results)
                    {
                        if (r.SideIntensityBefore.Count > 1)
                        {
                            // separate acceleration / braking ranges: one row per side, the note on the first
                            bool first = true;
                            foreach (int sg in r.SideIntensityBefore.Keys.OrderBy(k => k))
                            {
                                double? ib = r.SideIntensityBefore[sg];
                                double? ia = r.IntensityAfter.HasValue && r.SideIntensityAfter.TryGetValue(sg, out var a) ? a : (double?)null;
                                double? sb = r.SideBefore.TryGetValue(sg, out var b) ? b : (double?)null;
                                double? sa = r.SideAfter.TryGetValue(sg, out var c) ? c : (double?)null;
                                TRow(g, 22);
                                TCell(g, TLabel(TuneEffects.SimHubName(r.Effect) + ", " + TuneSession.SideName(r.Effect, sg)), row, 0);
                                TCell(g, TLabel(P(ib, "F0", " %")), row, 1);
                                TCell(g, TLabel(P(ia, "F0", " %"), ia.HasValue ? TAccent : TText), row, 2);
                                TCell(g, TLabel(P(sb, "F2", "")), row, 3);
                                TCell(g, TLabel(P(sa, "F2", "")), row, 4);
                                TCell(g, TLabel(first ? r.Note ?? "" : "", TMuted, 11), row, 5);
                                first = false;
                                row++;
                            }
                            continue;
                        }
                        TRow(g, 22);
                        TCell(g, TLabel(TuneEffects.SimHubName(r.Effect)), row, 0);
                        TCell(g, TLabel(P(r.IntensityBefore, "F0", " %")), row, 1);
                        TCell(g, TLabel(P(r.IntensityAfter, "F0", " %"), r.IntensityAfter.HasValue ? TAccent : TText), row, 2);
                        TCell(g, TLabel(P(r.SlopeBefore, "F2", "")), row, 3);
                        TCell(g, TLabel(P(r.SlopeAfter, "F2", "")), row, 4);
                        TCell(g, TLabel(r.Note ?? "", TMuted, 11), row, 5);
                        row++;
                    }
                    _tResults.Children.Add(g);
                    if (ts.Phase == TunePhase.Done)
                        _tResults.Children.Add(TLabel(string.Format(CultureInfo.InvariantCulture, "Check lap: peak {0:F0} % of the rig's travel", ts.PeakDemand * 100), TMuted));
                }
            }
            else if (_tResultsKey != "none")
            {
                _tResultsKey = "none";
                _tResults.Children.Clear();
                _tResults.Children.Add(TLabel("No tune in this session yet.", TMuted));
            }

            double f = _p.TuneScaleProposal;
            string sc = f < 1 ? string.Format(CultureInfo.InvariantCulture, "The check lap needed more travel than the rig has: scale all cars and targets to {0:F0} %?", f * 100) : "";
            if (_tScaleText.Text != sc) _tScaleText.Text = sc;
            _tScaleText.Visibility = _tScaleApply.Visibility = f < 1 ? Visibility.Visible : Visibility.Collapsed;

            // this car's stored strengths, one row per effect
            var d = string.IsNullOrEmpty(car) ? new Dictionary<string, double>() : s.Tune.IntensitiesFor(car);
            string skey = car + "|" + string.Join(";", d.OrderBy(k => k.Key).Select(k => k.Key + Math.Round(k.Value)));
            if (skey != _tSetupKey)
            {
                _tSetupKey = skey;
                _tCarSetup.Children.Clear();
                if (d.Count == 0) _tCarSetup.Children.Add(TLabel("Nothing stored yet (SimHub's profile is used).", TMuted));
                else
                {
                    if (!tuned) _tCarSetup.Children.Add(TLabel("Not tuned: the profile's own values", TMuted, 11));
                    var g = TGrid(190, 0);
                    int row = 0;
                    foreach (var grp in d.GroupBy(k => k.Key.Split('|')[0]).OrderBy(x => Array.IndexOf(TuneEffects.Order, TuneEffects.Order.FirstOrDefault(e => TuneEffects.SimHubName(e) == x.Key))))
                    {
                        TRow(g, 22);
                        TCell(g, TLabel(grp.Key), row, 0);
                        string v = string.Join("   ", grp.Select(k =>
                        {
                            string id = k.Key.Split('|')[1];
                            string lbl = id.EndsWith("Negative") ? "acceleration " : id.EndsWith("Positive") ? "deceleration " : "";
                            return lbl + k.Value.ToString("F0", CultureInfo.InvariantCulture) + " %";
                        }));
                        TCell(g, TLabel(v), row, 1);
                        row++;
                    }
                    _tCarSetup.Children.Add(g);
                }
            }

            // targets and car types
            string rtt = string.IsNullOrEmpty(s.Tune.ReferenceCar)
                ? "No reference car yet: set up one car by hand and press MEASURE REFERENCE CAR. Until then default targets are used."
                : "Reference car: " + s.Tune.ReferenceCar + " (" + s.Tune.ReferenceType + "). Its measured response is the target; the other types use their percentage of it.";
            if (_tRefText.Text != rtt) _tRefText.Text = rtt;
            var tg = s.Tune.Targets;
            string stt = tg.HasSides(TuneEffect.SurgeToPitch)
                ? "Surge to pitch is tuned per side: acceleration " + Math.Round(tg.Target(TuneEffect.SurgeToPitch, -1), 3).ToString(CultureInfo.InvariantCulture)
                  + ", braking " + Math.Round(tg.Target(TuneEffect.SurgeToPitch, 1), 3).ToString(CultureInfo.InvariantCulture)
                  + " °/g. The Surge box shows their average; changing it scales both."
                : "Surge to pitch uses one target for acceleration and braking. Measure the reference car again to get a target per side.";
            if (_tSideText.Text != stt) _tSideText.Text = stt;
            foreach (var kv in _tTargetBoxes)
            {
                if (kv.Value.IsKeyboardFocusWithin) continue;
                string v = Math.Round(s.Tune.Targets.PerUnit[kv.Key], 3).ToString(CultureInfo.InvariantCulture);
                if (kv.Value.Text != v) kv.Value.Text = v;
            }
            string refType = s.Tune.ReferenceType;
            foreach (var type in CarTypes.All)
            {
                if (!s.Tune.Types.TryGetValue(type, out var ts0)) continue;
                bool isRefType = string.Equals(type, refType, StringComparison.OrdinalIgnoreCase);
                bool isCarType = !string.IsNullOrEmpty(car) && string.Equals(type, ct, StringComparison.OrdinalIgnoreCase);
                foreach (var e in TuneEffects.Order)
                {
                    var tb = _tTypeBoxes[type + "|" + e];
                    tb.IsReadOnly = isRefType;
                    tb.Opacity = isRefType ? 0.6 : 1;
                    if (tb.IsKeyboardFocusWithin) continue;
                    string v = (ts0.Factor.TryGetValue(e, out var pf) ? pf * 100 : 100).ToString("0", CultureInfo.InvariantCulture);
                    if (tb.Text != v) tb.Text = v;
                }
                string src = ts0.HasOwnReference ? "reference: " + ts0.ReferenceCar : "preset";
                if (isRefType) src += "  (main reference, fixed at 100)";
                if (isCarType) src += "  ◀ " + car;
                if (_tTypeSource[type].Text != src) _tTypeSource[type].Text = src;
                var rowB = _tTypeRows[type];
                rowB.Background = isCarType ? THighlight : Brushes.Transparent;
                rowB.BorderBrush = isCarType ? TAccent : Brushes.Transparent;
            }

            // tuned cars
            string ckey = string.Join(";", s.Tune.Cars.Values.Select(c0 => c0.Car + c0.When.Ticks + s.Tune.TypeOf(c0.Car))) + "|" + s.Tune.ReferenceCar;
            if (ckey != _tCarsKey)
            {
                _tCarsKey = ckey;
                _tCars.Children.Clear();
                if (s.Tune.Cars.Count == 0) { _tCars.Children.Add(TLabel("None yet.", TMuted)); return; }
                var g = TGrid(240, 150, 150, 100, 110, 0);
                TRow(g, 22);
                string[] h = { "Car", "Type", "Track", "Date", "Peak travel", "" };
                for (int i = 0; i < h.Length; i++) TCell(g, TLabel(h[i], TMuted, 11, true), 0, i);
                int row = 1;
                foreach (var cs in s.Tune.Cars.Values.OrderBy(x => x.Car).ToList())
                {
                    string name = cs.Car;
                    TRow(g, 30);
                    bool r0 = s.Tune.Types.Values.Any(t => string.Equals(t.ReferenceCar, name, StringComparison.OrdinalIgnoreCase));
                    TCell(g, TLabel(name + (r0 ? "  (reference)" : ""), r0 ? TAccent : TText), row, 0);
                    var cb = new ComboBox { Width = 130, Height = 22, ItemsSource = CarTypes.All, SelectedItem = s.Tune.TypeOf(name), HorizontalAlignment = HorizontalAlignment.Left };
                    cb.SelectionChanged += (o, e) => { var v = cb.SelectedItem as string; if (v != null) _p.SetCarType(name, v); };
                    cb.IsEnabled = !tuning;
                    TCell(g, cb, row, 1);
                    TCell(g, TLabel(cs.Track ?? "", TMuted), row, 2);
                    TCell(g, TLabel(cs.When.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TMuted), row, 3);
                    TCell(g, TLabel(string.Format(CultureInfo.InvariantCulture, "{0:F0} %", cs.PeakDemand * 100), TMuted), row, 4);
                    var del = Btn("Delete", () =>
                    {
                        if (MessageBox.Show("Forget the tune for " + name + "?", "Adaptive Motion IMU", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _p.DeleteCar(name);
                    });
                    del.ToolTip = "To re-tune: load this car and press START TUNE again (the new result replaces the old one).";
                    del.HorizontalAlignment = HorizontalAlignment.Left;
                    TCell(g, del, row, 5);
                    row++;
                }
                _tCars.Children.Add(g);
            }
        }

        private static string P(double? v, string fmt, string unit) => v.HasValue ? v.Value.ToString(fmt, CultureInfo.InvariantCulture) + unit : "-";
    }
}
