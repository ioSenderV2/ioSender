/*
 * AutoSquareWizard.xaml.cs - part of CNC Controls library
 *
 * Facilitates Phil Barrett's auto-square OFFSET method for a ganged, auto-squared gantry (typically Y).
 * It peck-drills a 3-hole "L" (a corner hole plus one hole out along each axis, at the framing-square arm
 * lengths). You drop a pin in each hole, register a framing square on the Y-leg pins, and measure the gap
 * at the X-leg pin. The tool converts that to a squaring-offset adjustment, writes the setting and re-homes.
 *
 * The firmware must already be built with the axis ganged + auto-squared - this only tunes the runtime
 * offset setting (grblHAL Setting_AxisAutoSquareOffset: X=170, Y=171, Z=172). The drilling run uses the
 * shared run-control flow (prerequisites + Z touch-off prompt + floating run-control panel).
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using CNC.Core;

namespace CNC.Controls
{
    public partial class AutoSquareWizard : ConfigPanel<AutoSquareParams>, IGrblConfigTab, IAvailabilityGated
    {
        // Kept on every build (HideWhenUnavailable == false): with the squaring-offset setting ($170-$172)
        // present it tunes that offset; without it the wizard still serves as a squareness GAUGE (drill the L,
        // measure the gap) - just with the Apply-offset step disabled. The note explains the limitation.
        public string UnavailableReason => SquaringSettingExists()
            ? null
            : "No auto-square offset setting ($170-$172) in this firmware - drill + measure only.";
        public bool HideWhenUnavailable => false;

        private GrblViewModel model = null;
        private string program = string.Empty;   // last generated program (previewed in the bottom Program View)
        private GrblSettingDetails _offset = null;   // the controller's squaring-offset setting (or null)
        private int _gangedAxis = 1;                 // 0=X, 1=Y, 2=Z (derived from the offset setting id)

        // grblHAL Setting_AxisAutoSquareOffset = AxisSettingsBase(100) + 7*INCREMENT(10): X=170, Y=171, Z=172.
        // Only a ganged + auto-squared axis exposes its setting, so a present one identifies the axis.
        private const int AutoSquareOffsetBase = 170;

        public AutoSquareWizard()
        {
            InitializeComponent();
            model = DataContext as GrblViewModel;
        }

        #region IGrblConfigTab

        public GrblConfigType GrblConfigType { get { return GrblConfigType.AutoSquare; } }

        // This tool no longer owns a ProgramView of its own. Generate hands the program to the Job tab as
        // the loaded job (MacroProcessor.HandOffToJobTab), so the display is the Job tab's docked list and
        // its jobProgramView - the same one every loaded file uses - rather than a floating overlay shown
        // over whatever tab happened to be underneath.

        public void Activate(bool activate)
        {
            isActiveTab = activate;
            if (activate)
            {
                DetectOffsetSetting();
                UpdateComputed();
                MacroProcessor.ActiveRun = Run;                                     // Cycle Start runs it

                // Generate-mode registration (see MacroProcessor's own comments / StartJobView for the
                // reference implementation): the shared Run bar reads "Generate" until this tab has built its
                // program, then "Run" - no standalone Generate button of this tab's own any more.
                MacroProcessor.SupportsGenerateMode = true;
                MacroProcessor.ActiveGenerate = Generate;
                MacroProcessor.DiscardGenerated = DiscardProgram;
                MacroProcessor.IsProgramGenerated = !string.IsNullOrEmpty(program);
                RefreshReadout();   // (re)establishes MacroProcessor.IsGenerateReady for the bar
            }
            // Our OWN handoff switching away to the Job tab, not the operator leaving: keep the run bar
            // and keep the program. Tearing down here would land them on the Job tab holding an Auto Square
            // program with no way to start it AS an Auto Square run - no confirmation, and no ReuseZ0
            // arming when it finishes. The teardown is deferred to the run's terminal, where the shared
            // watcher switches back here and Activate(true) above re-registers everything.
            else if (!MacroProcessor.IsHandingOffFrom(ViewType.Calibration))
            {
                MacroProcessor.ActiveRun = null;
                MacroProcessor.SupportsGenerateMode = false;
                MacroProcessor.ActiveGenerate = null;
                MacroProcessor.DiscardGenerated = null;
                // Discard the generated program on tab-leave too (not just after a run finishes - see
                // DiscardProgram's own comment) - so the tab is always back at "Generate" next time it's
                // focused. Not routed through DiscardProgram() itself: its isActiveTab guard would block the
                // MacroProcessor.IsProgramGenerated write here, since isActiveTab was already set false at
                // the top of this same Activate() call - but this IS the moment that write belongs.
                program = string.Empty;
                MacroProcessor.ReleaseHandoff(model);   // a program generated and never run gives the previous job back
            }

            if (model != null)
                model.Poller.SetState(activate ? AppConfig.Settings.Base.PollInterval : 0);
        }

        // True only between Activate(true)/Activate(false) - guards writes to MacroProcessor's Generate-mode
        // statics (shared across all Generate-first tabs) so a stale event firing after this tab was left
        // can't stomp whichever OTHER tab is now focused. See StartJobView.isActiveTab's own comment.
        private bool isActiveTab = false;

        // The run bar is ours while this tab is focused OR while our Generate has handed the program to the
        // Job tab - across that handoff the bar keeps pointing here, so every write to the shared
        // MacroProcessor statics has to be gated on this rather than isActiveTab alone. StartJobView's own
        // OwnsRunBar, same reasoning; it just reads the shared handoff record instead of a private flag.
        private bool OwnsRunBar { get { return isActiveTab || MacroProcessor.HoldsHandoffFrom(ViewType.Calibration); } }


        // The handoff is over - the run reached its terminal. On a CLEAN finish the shared watcher has
        // already switched back here and Activate(true) re-registered everything, so this no-ops. On an
        // ABORT it deliberately leaves the operator on the Job tab, and the run bar would go on pointing at
        // this off-screen tab: the next Cycle Start over a file of their own would run THIS program instead
        // of it. Give the bar back; the program itself is kept, so coming back here still offers Run.
        private void EndHandoff()
        {
            if (isActiveTab)
                return;
            MacroProcessor.ActiveRun = null;
            MacroProcessor.SupportsGenerateMode = false;
            MacroProcessor.ActiveGenerate = null;
            MacroProcessor.DiscardGenerated = null;
            MacroProcessor.IsProgramGenerated = false;
        }

        // The coarse live-readiness gate for the shared Run bar's "Generate" button - mirrors Generate()'s
        // own first precondition check (travel legs known).
        private void RefreshGenerateReady(bool travelSet)
        {
            if (isActiveTab)
            {
                MacroProcessor.IsGenerateReady = travelSet;
                // After the gate, never before: setting it ready clears the reason (see MacroProcessor).
                if (!travelSet)
                    MacroProcessor.GenerateBlockedReason =
                        "The axis travel legs are not known yet - enter them above before generating.";
            }
        }

        // The name this tool's program is loaded under. It is an IDENTITY, not a label: the handoff record
        // and its watcher both test the loaded job against it to decide whether a terminal is ours to pop,
        // so Generate and Run must name the program identically. They did not - Generate published
        // "Auto square X" while Run streamed "Auto square holes X" - which under the shared handoff would
        // have read as a foreign program and pushed a second slot over the first.
        private string ProgramName
        {
            get { return (DryRun ? "Auto square dry run " : "Auto square holes ") + "XYZ"[_gangedAxis]; }
        }

        // Drop the generated program; also registered as MacroProcessor.DiscardGenerated (see Activate) -
        // called right after a clean run finishes so the Run bar reverts to "Generate" for the next job.
        private void DiscardProgram()
        {
            program = string.Empty;
            MacroProcessor.ReleaseHandoff(model);   // no-op after a run: its watcher popped before calling us
            if (OwnsRunBar)
                MacroProcessor.IsProgramGenerated = false;
        }

        #endregion

        // True when the controller exposes an auto-square offset setting (the firmware is built with a ganged,
        // auto-squared axis). Used by the Tools container to hide this tab when not applicable.
        public static bool SquaringSettingExists()
        {
            return FindOffsetSetting() != null;
        }

        // Locate the squaring-offset setting by id (170-172). grblHAL only exposes it for the ganged,
        // auto-squared axis, so a present one both confirms support and identifies the axis.
        private static GrblSettingDetails FindOffsetSetting()
        {
            return GrblSettings.Settings.FirstOrDefault(s => s.Id >= AutoSquareOffsetBase && s.Id <= AutoSquareOffsetBase + 2);
        }

        private void DetectOffsetSetting()
        {
            // grblHAL REPORTS the offset for all of $170-$172 whenever any axis is squared (its availability
            // check isn't per-axis), but only the actually-ganged axis accepts a WRITE. We can't read which
            // axis that is, so the operator selects it; we target $170 + that axis.
            int id = AutoSquareOffsetBase + _gangedAxis;
            _offset = GrblSettings.Settings.FirstOrDefault(s => s.Id == id);

            if (!SquaringSettingExists())
            {
                txtAxisInfo.Text = "Measure-only: this firmware has no auto-square offset setting (not built with an auto-squared axis), so there's nothing to write. You can still drill the L and measure the gap to gauge how far out of square the gantry is - then correct it mechanically.";
                CurrentOffset = 0d;
                _offset = null;
            }
            else if (_offset == null)
            {
                txtAxisInfo.Text = string.Format("No ${0} setting for the {1} axis.", id, "XYZ"[_gangedAxis]);
                CurrentOffset = 0d;
            }
            else
            {
                CurrentOffset = ParseValue(_offset.Value);
                string unit = string.IsNullOrEmpty(_offset.Unit) ? "mm" : _offset.Unit;
                txtAxisInfo.Text = string.Format("{0} ganged auto-square  ·  setting ${1} - {2}\nCurrent squaring offset: {3} {4} (range {5}..{6})",
                    "XYZ"[_gangedAxis], _offset.Id, _offset.Name, _offset.Value, unit, F(_offset.Min), F(_offset.Max));
            }
        }

        private static double ParseValue(string s)
        {
            double v;
            return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v) ? v : 0d;
        }

        #region Per-axis travel envelope (mirrors the surfacing tool: front-left machine corner, inset)

        private static double AxisTravel(int axis)
        {
            double t = GrblSettings.GetDouble(GrblSetting.MaxTravelBase + axis);
            return double.IsNaN(t) ? 0d : Math.Abs(t);
        }

        private static double AxisDir(int axis)
        {
            if (GrblInfo.ForceSetOrigin)
                return GrblInfo.HomingDirection.HasFlag(GrblInfo.AxisIndexToFlag(axis)) ? 1d : -1d;
            return -1d;
        }

        private static double EnvMin(int axis)
        {
            return AxisDir(axis) > 0d ? 0d : -AxisTravel(axis);
        }

        private static double Inset()
        {
            double pulloff = GrblSettings.GetDouble(GrblSetting.HomingPulloff);
            if (double.IsNaN(pulloff)) pulloff = 0d;
            return Math.Max(5d, pulloff + 1d);
        }

        #endregion

        #region Dependency properties

        private static readonly PropertyChangedCallback OnParam = (d, e) => ((AutoSquareWizard)d).UpdateComputed();

        private static DependencyProperty Reg(string name, double def)
        {
            return DependencyProperty.Register(name, typeof(double), typeof(AutoSquareWizard), new PropertyMetadata(def, OnParam));
        }

        // Framing-square arm lengths: the X leg is drilled the blade length, the Y leg the tongue length
        // (clamped to what the travel allows). 24" blade / 16" tongue by default.
        public static readonly DependencyProperty BladeLengthProperty = Reg(nameof(BladeLength), 609.6d);  // actual 24" blade
        public double BladeLength { get { return (double)GetValue(BladeLengthProperty); } set { SetValue(BladeLengthProperty, value); } }

        public static readonly DependencyProperty TongueLengthProperty = Reg(nameof(TongueLength), 406.4d); // actual 16" tongue
        public double TongueLength { get { return (double)GetValue(TongueLengthProperty); } set { SetValue(TongueLengthProperty, value); } }

        // Drill the corner reference as two holes offset this far out along each leg (instead of one hole at the
        // vertex) so a framing square with a stress-relief radius at its inside corner still registers cleanly.
        // 0 = a single corner hole (a sharp square).
        public static readonly DependencyProperty CornerOffsetProperty = Reg(nameof(CornerOffset), 5d);
        public double CornerOffset { get { return (double)GetValue(CornerOffsetProperty); } set { SetValue(CornerOffsetProperty, value); } }

        public static readonly DependencyProperty BitDiameterProperty = Reg(nameof(BitDiameter), 1.5875d);   // 1/16"
        public double BitDiameter { get { return (double)GetValue(BitDiameterProperty); } set { SetValue(BitDiameterProperty, value); } }

        public static readonly DependencyProperty DrillDepthProperty = Reg(nameof(DrillDepth), 10d);
        public double DrillDepth { get { return (double)GetValue(DrillDepthProperty); } set { SetValue(DrillDepthProperty, value); } }

        public static readonly DependencyProperty PeckDepthProperty = Reg(nameof(PeckDepth), 3d);
        public double PeckDepth { get { return (double)GetValue(PeckDepthProperty); } set { SetValue(PeckDepthProperty, value); } }

        public static readonly DependencyProperty PlungeFeedProperty = Reg(nameof(PlungeFeed), 400d);
        public double PlungeFeed { get { return (double)GetValue(PlungeFeedProperty); } set { SetValue(PlungeFeedProperty, value); } }

        public static readonly DependencyProperty SpindleRPMProperty = Reg(nameof(SpindleRPM), 12000d);
        public double SpindleRPM { get { return (double)GetValue(SpindleRPMProperty); } set { SetValue(SpindleRPMProperty, value); } }

        public static readonly DependencyProperty SafeZProperty = Reg(nameof(SafeZ), 20d);
        public double SafeZ { get { return (double)GetValue(SafeZProperty); } set { SetValue(SafeZProperty, value); } }

        // Nudge the (centred) hole pattern to dodge existing dog/insert holes.
        public static readonly DependencyProperty XOffsetProperty = Reg(nameof(XOffset), 0d);
        public double XOffset { get { return (double)GetValue(XOffsetProperty); } set { SetValue(XOffsetProperty, value); } }

        public static readonly DependencyProperty YOffsetProperty = Reg(nameof(YOffset), 0d);
        public double YOffset { get { return (double)GetValue(YOffsetProperty); } set { SetValue(YOffsetProperty, value); } }

        // Transient (off each session): trace the hole positions at safe Z, no plunge, spindle off.
        public static readonly DependencyProperty DryRunProperty =
            DependencyProperty.Register(nameof(DryRun), typeof(bool), typeof(AutoSquareWizard), new PropertyMetadata(false, OnParam));
        public bool DryRun { get { return (bool)GetValue(DryRunProperty); } set { SetValue(DryRunProperty, value); } }

        // Skip the park + Z touch-off and reuse the existing work Z0. Auto-ticked after a run so a dry run can
        // be followed by the real cut at the same Z0 (XY origin is always recomputed - it needs no touch-off).
        public static readonly DependencyProperty ReuseZ0Property =
            DependencyProperty.Register(nameof(ReuseZ0), typeof(bool), typeof(AutoSquareWizard), new PropertyMetadata(false, OnParam));
        public bool ReuseZ0 { get { return (bool)GetValue(ReuseZ0Property); } set { SetValue(ReuseZ0Property, value); } }

        public static readonly DependencyProperty MeasuredGapProperty = Reg(nameof(MeasuredGap), 0d);
        public double MeasuredGap { get { return (double)GetValue(MeasuredGapProperty); } set { SetValue(MeasuredGapProperty, value); } }

        public static readonly DependencyProperty CurrentOffsetProperty =
            DependencyProperty.Register(nameof(CurrentOffset), typeof(double), typeof(AutoSquareWizard), new PropertyMetadata(0d, (d, e) => ((AutoSquareWizard)d).OnCurrentOffsetChanged()));
        public double CurrentOffset { get { return (double)GetValue(CurrentOffsetProperty); } set { SetValue(CurrentOffsetProperty, value); } }

        public static readonly DependencyProperty NewOffsetProperty =
            DependencyProperty.Register(nameof(NewOffset), typeof(double), typeof(AutoSquareWizard), new PropertyMetadata(0d, (d, e) => ((AutoSquareWizard)d).OnOffsetEdited()));
        public double NewOffset { get { return (double)GetValue(NewOffsetProperty); } set { SetValue(NewOffsetProperty, value); } }

        #endregion

        private static string F(double value)
        {
            return value.ToString("0.000", CultureInfo.InvariantCulture);
        }

        // Inputs are the framing square's ACTUAL arm lengths; the holes are drilled inset by SquareOverhang so
        // the square's edge overhangs each far hole (covers the heel / opposite-arm width plus room to sight
        // the gap). The drilled spacing is then clamped to the in-bounds travel of that axis.
        private const double SquareOverhang = 75d;

        private double XLeg()
        {
            double span = BladeLength - SquareOverhang;
            if (span <= 0d) span = BladeLength;
            double room = AxisTravel(0) - 2d * Inset();
            return room > 0d ? Math.Min(span, room) : span;
        }
        private double YLeg()
        {
            double span = TongueLength - SquareOverhang;
            if (span <= 0d) span = TongueLength;
            double room = AxisTravel(1) - 2d * Inset();
            return room > 0d ? Math.Min(span, room) : span;
        }

        // Machine-coordinate corner of the L: centred on the travel, nudged by the X/Y offset, then clamped
        // so all three holes stay inside the inset envelope.
        private double HoleOrigin(int axis, double leg)
        {
            double o = EnvMin(axis) + AxisTravel(axis) / 2d - leg / 2d + (axis == 0 ? XOffset : YOffset);
            double lo = EnvMin(axis) + Inset();
            double hi = EnvMin(axis) + AxisTravel(axis) - Inset() - leg;
            return hi > lo ? Math.Max(lo, Math.Min(hi, o)) : o;
        }

        // The ganged motors sit at the extremes of the perpendicular axis (Y-ganged -> the X rails), so the
        // squaring offset (a per-rail distance) is the measured skew angle times the full rail span.
        private double RailSpan() { return AxisTravel(_gangedAxis == 0 ? 1 : 0); }

        // The span the gap is measured over: from the near (corner-offset) X pin to the far X pin.
        private double Lever()
        {
            double l = XLeg() - (CornerOffset > 0d ? CornerOffset : 0d);
            return l > 0d ? l : XLeg();
        }

        // Convert the measured gap (between the two X pins) into a squaring-offset adjustment:
        //   skew angle = gap / span ;  offset = railSpan * angle = railSpan * gap / span.
        private double OffsetDelta()
        {
            double lever = Lever();
            if (lever <= 0d)
                return 0d;
            double railSpan = RailSpan();
            return (railSpan > 0d ? railSpan : lever) * MeasuredGap / lever;
        }

        // Above this the offset is racking the gantry a lot - on a rigid frame that binds. It means the
        // gantry is mechanically out of square (Y rails out of phase), which the offset can't substitute for.
        private const double LargeOffsetWarn = 2d;

        private bool HasRange { get { return _offset != null && _offset.Max > _offset.Min; } }

        // Guards the two-way gap<->offset sync so setting one computed field doesn't recurse into the other.
        private bool _syncing;

        // Forward: measured gap (or a geometry change) -> the new offset (absolute: the offset this gap
        // implies, railSpan/lever * gap). Then refresh the readout + diagram.
        private void UpdateComputed()
        {
            if (!_syncing)
            {
                double raw = OffsetDelta();
                _syncing = true;
                NewOffset = HasRange ? Math.Max(_offset.Min, Math.Min(_offset.Max, raw)) : raw;
                _syncing = false;
            }
            RefreshReadout();
            DrawDiagram();
        }

        // Inverse: the operator typed a target offset -> back-compute the gap that produces it
        // (gap = offset * lever / railSpan). Enter EITHER the measured gap or a desired offset; the other follows.
        private void OnOffsetEdited()
        {
            if (_syncing)
                return;
            double lever = Lever(), railSpan = RailSpan();
            _syncing = true;
            MeasuredGap = (railSpan > 0d && lever > 0d) ? NewOffset * lever / railSpan : 0d;
            _syncing = false;
            RefreshReadout();
            DrawDiagram();
        }

        // On load / axis change the current offset is (re)read; seed the gap field with the gap it implies so
        // the round trip shows New offset == Current offset and Apply stays disabled until something changes.
        private void OnCurrentOffsetChanged()
        {
            double lever = Lever(), railSpan = RailSpan();
            _syncing = true;
            MeasuredGap = (railSpan > 0d && lever > 0d) ? CurrentOffset * lever / railSpan : 0d;
            _syncing = false;
            UpdateComputed();
        }

        private void RefreshReadout()
        {
            bool measureOnly = _offset == null;
            double delta = OffsetDelta();
            double raw = CurrentOffset + delta;
            bool travelSet = XLeg() > 0d && YLeg() > 0d;

            string warn = string.Empty;
            if (!travelSet)
                warn = "Set max travel ($130-$132) first - the hole positions are referenced to the homed envelope.";
            else if (!measureOnly && HasRange && Math.Abs(raw - NewOffset) > 1e-6)
                warn = string.Format("New offset would exceed the setting range {0}..{1} mm and was clamped - check the measurement.", F(_offset.Min), F(_offset.Max));
            else if (!measureOnly && Math.Abs(NewOffset) > LargeOffsetWarn)
                warn = string.Format("Offset {0:0.0} mm is large - that much racking can bind a rigid gantry. If it binds, the gantry is mechanically out of square (Y rails out of phase) - fix that first; the squaring offset is fine-trim only.", NewOffset);

            if (txtWarnings != null)
                txtWarnings.Text = warn;

            if (btnApply != null)
                // Not gated on the value differing: that deadlocks against the commit-on-click fix in
                // Button_Click. A typed value does not reach the DependencyProperty until focus leaves the
                // field, and these buttons are Focusable="False", so the comparison uses the OLD value, sees
                // no difference and disables the button - which then never receives the click that would
                // have committed the edit. ApplyOffset decides after the commit instead. travelSet stays:
                // without max travel there is no rail span, so nothing here can compute an offset at all.
                btnApply.IsEnabled = !measureOnly && travelSet;

            RefreshGenerateReady(travelSet);

            if (txtSummary != null)
            {
                if (!travelSet)
                    txtSummary.Text = string.Empty;
                else if (measureOnly)
                    // No offset to write - report the squareness error itself (mm out of square across the rail span).
                    txtSummary.Text = string.Format("L legs +{0:0}/{1:0} mm  ·  gap {2:0.000} mm over {3:0} mm span → gantry ~{4:0.000} mm out of square across the {5:0} mm rail span. Measure-only (no offset setting) - correct mechanically.",
                        XLeg(), YLeg(), MeasuredGap, Lever(), delta, RailSpan());
                else
                    txtSummary.Text = string.Format("L legs +{0:0}/{1:0} mm  ·  gap {2:0.000} mm over {3:0} mm span → new offset {4:0.000} mm (Δ {5:+0.000;-0.000;0} from {6:0.000})  ·  rail span {7:0}",
                        XLeg(), YLeg(), MeasuredGap, Lever(), NewOffset, NewOffset - CurrentOffset, CurrentOffset, RailSpan());
            }
        }

        #region Right-panel diagram (bed + framing square + red-+ holes + gap arrows)

        private void canvasDiagram_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            DrawDiagram();
        }

        private static readonly Brush BedFill = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFA));
        private static readonly Brush BedEdge = new SolidColorBrush(Color.FromRgb(0x8C, 0x95, 0x9F));
        private static readonly Brush SquareBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x30, 0x69));
        private static readonly Brush HoleBrush = new SolidColorBrush(Color.FromRgb(0xCF, 0x22, 0x2E));
        private static readonly Brush GapBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));

        // Scale drawing of the bed, the framing square (L) over the hole pattern, red-+ holes and gap arrows.
        private void DrawDiagram()
        {
            var cv = canvasDiagram;
            if (cv == null)
                return;
            cv.Children.Clear();

            double W = cv.ActualWidth, H = cv.ActualHeight;
            if (W < 40d || H < 40d)
                return;

            const double margin = 30d;
            double bedW = AxisTravel(0), bedH = AxisTravel(1);
            if (bedW <= 0d || bedH <= 0d)
            {
                AddText(cv, "Set max travel ($130-$132) to preview the hole pattern.", margin, margin, W - 2d * margin, Brushes.Gray);
                return;
            }

            double scale = Math.Min((W - 2d * margin) / bedW, (H - 2d * margin) / bedH);
            double drawW = bedW * scale, drawH = bedH * scale;
            double bx = (W - drawW) / 2d, by = (H - drawH) / 2d;

            // machine coord -> canvas point (machine X grows right, machine Y grows up so flip vertically)
            Func<double, double, Point> M2C = (mx, my) =>
                new Point(bx + (mx - EnvMin(0)) * scale, by + drawH - (my - EnvMin(1)) * scale);

            var bed = new Rectangle { Width = drawW, Height = drawH, Stroke = BedEdge, StrokeThickness = 1d, Fill = BedFill };
            Canvas.SetLeft(bed, bx); Canvas.SetTop(bed, by);
            cv.Children.Add(bed);
            AddText(cv, "bed " + bedW.ToString("0") + " x " + bedH.ToString("0") + " mm", bx + 3d, by + 1d, drawW, Brushes.Gray);

            double xleg = XLeg(), yleg = YLeg();
            double cx = HoleOrigin(0, xleg), cy = HoleOrigin(1, yleg);
            Point corner = M2C(cx, cy), xfar = M2C(cx + xleg, cy), yfar = M2C(cx, cy + yleg);

            // framing square: the L, blade along corner->xfar, tongue along corner->yfar
            cv.Children.Add(new Polyline { Stroke = SquareBrush, StrokeThickness = 3d, StrokeLineJoin = PenLineJoin.Miter,
                Points = new PointCollection { xfar, corner, yfar } });
            AddText(cv, "blade " + BladeLength.ToString("0"), (corner.X + xfar.X) / 2d - 22d, (corner.Y + xfar.Y) / 2d + 3d, 90d, SquareBrush);
            AddText(cv, "tongue " + TongueLength.ToString("0"), yfar.X + 4d, (corner.Y + yfar.Y) / 2d - 8d, 90d, SquareBrush);

            // red-+ holes
            if (CornerOffset > 0d)
            {
                AddPlus(cv, M2C(cx + Math.Min(CornerOffset, xleg), cy));
                AddPlus(cv, M2C(cx, cy + Math.Min(CornerOffset, yleg)));
            }
            else
                AddPlus(cv, corner);
            AddPlus(cv, xfar);
            AddPlus(cv, yfar);

            // gap arrows: the two X-leg pins where the blade edge should touch - a gap there is the out-of-square.
            Point xnear = M2C(cx + (CornerOffset > 0d ? Math.Min(CornerOffset, xleg) : 0d), cy);
            AddArrow(cv, xfar, "gap?");
            AddArrow(cv, xnear, "gap?");
        }

        private static void AddPlus(Canvas cv, Point p)
        {
            const double r = 5d;
            cv.Children.Add(Seg(p.X - r, p.Y, p.X + r, p.Y, HoleBrush, 2d));
            cv.Children.Add(Seg(p.X, p.Y - r, p.X, p.Y + r, HoleBrush, 2d));
        }

        private static Line Seg(double x1, double y1, double x2, double y2, Brush b, double t)
        {
            return new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = b, StrokeThickness = t };
        }

        private static void AddArrow(Canvas cv, Point tip, string label)
        {
            Point tail = new Point(tip.X + 24d, tip.Y + 20d);
            cv.Children.Add(Seg(tail.X, tail.Y, tip.X, tip.Y, GapBrush, 1.5d));
            Vector dir = new Vector(tip.X - tail.X, tip.Y - tail.Y);
            if (dir.Length > 0d) dir.Normalize();
            Vector perp = new Vector(-dir.Y, dir.X);
            var head = new Polygon { Fill = GapBrush, Points = new PointCollection {
                tip,
                new Point(tip.X - dir.X * 8d + perp.X * 4d, tip.Y - dir.Y * 8d + perp.Y * 4d),
                new Point(tip.X - dir.X * 8d - perp.X * 4d, tip.Y - dir.Y * 8d - perp.Y * 4d) } };
            cv.Children.Add(head);
            AddText(cv, label, tail.X + 1d, tail.Y - 2d, 44d, GapBrush);
        }

        private static void AddText(Canvas cv, string s, double x, double y, double w, Brush b)
        {
            var t = new TextBlock { Text = s, Foreground = b, TextWrapping = TextWrapping.Wrap, Width = w, FontSize = 10d };
            Canvas.SetLeft(t, x); Canvas.SetTop(t, y);
            cv.Children.Add(t);
        }

        #endregion

        // Peck-drill one hole at work (x,y): plunge in PeckDepth steps to -DrillDepth, retracting above the
        // surface each peck to clear chips, then rapid back near the bottom for the next peck.
        private void Drill(List<string> lines, double x, double y, string label)
        {
            lines.Add(string.Format("({0} at X{1} Y{2})", label, F(x), F(y)));
            lines.Add(string.Format("G0 X{0} Y{1}", F(x), F(y)));   // travel over the hole with Z retracted
            lines.Add("G0 Z" + F(SafeZ));                            // drop to safe Z above this hole
            double clear = 1d, z = 0d;
            double peck = PeckDepth > 0d ? PeckDepth : DrillDepth;
            lines.Add(string.Format("G0 Z{0}", F(clear)));          // rapid down to just above the surface
            while (z > -DrillDepth + 1e-6)
            {
                double zn = Math.Max(z - peck, -DrillDepth);
                lines.Add(string.Format("G1 Z{0} F{1}", F(zn), F(PlungeFeed))); // feed-plunge this peck
                lines.Add(string.Format("G0 Z{0}", F(clear)));      // retract above the surface to clear chips
                z = zn;
                if (z > -DrillDepth + 1e-6)
                    lines.Add(string.Format("G0 Z{0}", F(z + 0.5d))); // rapid back near the bottom for the next peck
            }
            lines.Add("G0 Z" + F(SafeZ));
        }

        // Build the drilling program: park front-left, touch off Z, then peck-drill the 3-hole L (corner +
        // X-leg + Y-leg). Referenced to the homed envelope (front-left = work 0,0).
        private List<string> BuildProgram()
        {
            var lines = new List<string>();
            double inset = Inset();
            double zTop = EnvMin(2) + AxisTravel(2) - inset;
            double xleg = XLeg(), yleg = YLeg();
            // Centre the L on the travel (nudged by the X/Y offset, clamped in-bounds) so the holes land on
            // clean board in the middle of the bed - not at the rails/corner.
            double ox = HoleOrigin(0, xleg), oy = HoleOrigin(1, yleg);
            bool preview = DryRun;   // visit each hole at safe Z, no plunge, spindle off
            int rpm = (int)Math.Round(SpindleRPM);

            lines.Add(string.Format("(ioSender auto-square reference holes - centred L: +{0} mm X, +{1} mm Y, {2} mm bit, {3} mm deep{4})",
                F(xleg), F(yleg), F(BitDiameter), F(DrillDepth), preview ? ", DRY RUN" : ""));

            MacroProcessor.EmitProgramHeader(lines.Add, "connected, homed, noalarm");
            MacroProcessor.EmitModalDefaults(lines.Add);
            if (!ReuseZ0)
            {
                // Park at the first hole and touch off Z there (sets work Z0).
                lines.Add("G53 G0 Z" + F(zTop));
                lines.Add(string.Format("G53 G0 X{0} Y{1}", F(ox), F(oy)));   // first hole, near the bed centre
                lines.Add("(WAITIDLE)");
                lines.Add(string.Format("(MBOX, OKCANCEL, At the first hole [near the bed centre]. Fit the {0} mm drill bit and jog Z down until it just touches the surface, then click OK to set work Z0 here. Click Cancel to abort.)", F(BitDiameter)));
                lines.Add("(WAITIDLE)");
                lines.Add("G10 L20 P1 Z0");
            }
            // XY origin is computed (no touch-off needed), so (re)set it every time - this picks up any offset
            // / leg changes and lets ReuseZ0 reuse just the Z touch-off.
            // R0 and the resync: a rotation left on G54 by Setup would turn the holes, and writing G54 while it
            // carries one corrupts the parser position the Z-only lift below relies on. See EmitWcsWrite.
            string origin = string.Format("G10 L2 P1 X{0} Y{1}", F(ox), F(oy));
            lines.Add("G54");
            if (GrblInfo.RotationSupported)
                MacroProcessor.EmitWcsWrite(lines.Add, origin + " R0");
            else
                lines.Add(origin);
            // Retract Z to the top of travel BEFORE any XY move, so the tool travels over the bed fully
            // raised and only descends once it is above a hole (each Drill/DryHole drops to safe Z there).
            lines.Add("G53 G0 Z" + F(zTop));

            // Build the reference-hole list. Corner offset > 0 -> two corner holes (one out each leg) so a
            // framing square with an inside-corner radius still registers; the vertex itself is left undrilled.
            var holes = new List<Tuple<double, double, string>>();
            if (CornerOffset > 0d)
            {
                holes.Add(Tuple.Create(Math.Min(CornerOffset, xleg), 0d, "X-leg corner"));
                holes.Add(Tuple.Create(0d, Math.Min(CornerOffset, yleg), "Y-leg corner"));
            }
            else
                holes.Add(Tuple.Create(0d, 0d, "corner"));
            holes.Add(Tuple.Create(xleg, 0d, "X-leg far"));
            holes.Add(Tuple.Create(0d, yleg, "Y-leg far"));

            if (preview)
            {
                // Dry run: visit each hole at safe Z, spindle off, no plunge - hold at each to check clearance.
                for (int i = 0; i < holes.Count; i++)
                    DryHole(lines, holes[i].Item1, holes[i].Item2, holes[i].Item3, i + 1, holes.Count);
            }
            else
            {
                if (rpm > 0)
                    lines.Add("S" + rpm.ToString(CultureInfo.InvariantCulture) + " M3");
                foreach (var h in holes)
                    Drill(lines, h.Item1, h.Item2, h.Item3);
                if (rpm > 0)
                    lines.Add("M5");
            }

            lines.Add("G0 Z" + F(SafeZ));
            // parkAtG30: FALSE, and that is this tool's outstanding gap, not an oversight of the shared
            // footer. Every other generated program hands the machine back at G30; this one finishes at
            // safe Z over the last hole it drilled, which is exactly the post-condition class that wrecked
            // a toolsetter on 2026-09-14. Adding the park is a SAFETY CHANGE, not a tidy-up - it puts a
            // rapid into a program that has never had one, and this tool's (PREREQ) does not demand G30 be
            // set - so it is left for a deliberate decision rather than slipped in with a refactor.
            MacroProcessor.EmitProgramFooter(lines.Add, stopSpindle: false, parkAtG30: false, endWord: "M30");

            return lines;
        }

        // Dry-run "visit": rapid to the hole at safe Z and hold (spindle off, no plunge) so the operator can
        // jog down and confirm the spot clears existing dog/insert holes, then lift before the next.
        private void DryHole(List<string> lines, double x, double y, string label, int n, int total)
        {
            lines.Add(string.Format("({0} at X{1} Y{2})", label, F(x), F(y)));
            lines.Add(string.Format("G0 X{0} Y{1}", F(x), F(y)));
            lines.Add(string.Format("(MBOX, OKCANCEL, Hole {0} of {1} ({2}) - jog down to confirm it clears your dog/insert holes, then OK to continue. Cancel to stop.)", n, total, label));
            lines.Add("G0 Z" + F(SafeZ));
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            // FIRST, before reading any field. These buttons are Focusable="False" so they cannot steal
            // the jog keys, and a non-focusable button takes no focus - so a value being typed when the
            // operator clicks has never raised LostFocus, and a length-unit field commits only then.
            // Without this the handler reads the PREVIOUS value and acts on it silently: on 2026-09-16
            // a typed 0.37 was on screen while 0.450 went to the controller. See
            // NumericField.CommitPendingEdits.
            NumericField.CommitPendingEdits(this);

            switch ((string)((Button)sender).Tag)
            {
                case "apply": ApplyOffset(); break;
                case "clear": ClearOffset(); break;
                case "home": ReHome(); break;
            }
        }

        private void cbxGangedAxis_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ConfigLoaded)
                return;   // ignore the construction / pre-load selection
            _gangedAxis = Math.Max(0, Math.Min(2, cbxGangedAxis.SelectedIndex));
            DetectOffsetSetting();
            UpdateComputed();
            Persist();
        }

        private void Generate()
        {
            if (model == null)
                return;
            if (XLeg() <= 0d || YLeg() <= 0d)
            {
                AppDialogs.Show(Loc("AsNoTravel"), "Auto square", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            program = string.Join("\r\n", BuildProgram());
            // Hand it to the Job tab as the loaded job and take the operator there to look at it, run bar
            // still pointing back here - the same tail Work Order and Setup use.
            MacroProcessor.HandOffToJobTab(model, ProgramName, program, ViewType.Calibration, onHandoffEnd: EndHandoff);
            // OwnsRunBar, not isActiveTab: the handoff's tab switch has already run this tab's own
            // Activate(false) synchronously by now, so isActiveTab is false and this write - the one that
            // flips the bar from "Generate" to "Run" - would simply be skipped.
            if (OwnsRunBar)
                MacroProcessor.IsProgramGenerated = true;
        }

        private void Run()
        {
            if (model == null)
                return;
            Generate();   // always rebuild from the current settings (Dry run / Reuse Z0 / offsets)
            if (string.IsNullOrWhiteSpace(program))
                return;

            // Touch-off completed (or was already reused) -> a follow-up run can reuse this Z0. So after a dry
            // run you can untick Dry run and Run again to cut at the same Z0 without touching off again.
            // onDone, not the return value (Step 7): Run() now reports "started", asynchronously - the old
            // blocking Run's true return meant the touch-off had actually happened, so arming ReuseZ0 from
            // "started" would wrongly arm it when the operator cancels at a hold mid-run. jobFinished=true
            // is the genuine program end, which is when the touch-off is a fact.
            // ProgramName, not a second spelling of it: MacroProcessor.Run matches this against the handoff
            // record to know the program is already loaded, and a name that differs by one word reads as a
            // foreign program - a second pushed slot over the first.
            MacroProcessor.Run(model, ProgramName, program, true,
                onDone: jobFinished => { if (jobFinished) ReuseZ0 = true; });
        }

        private void ApplyOffset()
        {
            if (_offset == null)
            {
                AppDialogs.Show(Loc("AsNoOffset"), "Auto square", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            if (XLeg() <= 0d)
                return;
            // Reached only after Button_Click has committed any half-typed field, so this is the real value.
            // Said out loud rather than returning silently - the button is always live now, so a press that
            // did nothing would look like a fault.
            if (Math.Abs(NewOffset - CurrentOffset) <= 1e-6)
            {
                AppDialogs.Show(string.Format(CultureInfo.InvariantCulture,
                    "New offset is already {0:0.000###} - the same as the current one, so there is nothing to write.", NewOffset),
                    "Auto square", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            double newVal = NewOffset;   // clamped to the setting range in UpdateComputed
            string caution = Math.Abs(newVal) > LargeOffsetWarn
                ? string.Format(Loc("AsCaution"), newVal)
                : string.Empty;
            if (AppDialogs.Show(string.Format(Loc("AsChangeConfirm"),
                    _offset.Name, _offset.Id, F(CurrentOffset), F(newVal), caution),
                    "Auto square", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;

            _offset.Value = newVal.ToString(CultureInfo.InvariantCulture);
            if (GrblSettings.Save())
            {
                DetectOffsetSetting();   // re-read: CurrentOffset -> newVal, re-seeds the implied gap, disables Apply
                ReHome();
            }
            else
                AppDialogs.Show(string.Format(Loc("AsWriteFailed"), _offset.Id, "XYZ"[_gangedAxis]),
                                "Auto square", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Clear button next to Current offset: write the squaring offset = 0 and re-home (quicker than MDI $17x=0).
        private void ClearOffset()
        {
            if (_offset == null)
            {
                AppDialogs.Show(Loc("AsNoOffset"), "Auto square", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            if (Math.Abs(CurrentOffset) <= 1e-6)
                return;   // already zero
            if (AppDialogs.Show(string.Format("Reset {0} (${1}) to 0 and re-home?", _offset.Name, _offset.Id),
                    "Auto square", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;

            _offset.Value = "0";
            if (GrblSettings.Save())
            {
                DetectOffsetSetting();   // CurrentOffset -> 0, seeds gap 0, disables Apply
                ReHome();
            }
            else
                AppDialogs.Show(string.Format(Loc("AsWriteFailed"), _offset.Id, "XYZ"[_gangedAxis]),
                                "Auto square", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void ReHome()
        {
            if (model == null)
                return;
            if (AppDialogs.Show(Loc("AsHomeNow"),
                    "Auto square", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                model.ExecuteCommand("$H");
        }

        // Localized message via LibStrings, with \n expanded to real newlines.
        private static string Loc(string key) => LibStrings.FindResource(key).Replace("\\n", "\n");

        // Persisted as the "AutoSquare" section of App.config (folded in from AutoSquare.xml). ConfigPanel restores/
        // saves this via the overrides below; AppConfig reads it for the section.
        public static AutoSquareParams SectionConfig;

        #region ConfigPanel<AutoSquareParams> overrides

        protected override AutoSquareParams Config { get { return SectionConfig; } set { SectionConfig = value; } }

        // Same omission the scratch wizard had (fixed 2026-09-14): without this, editing any of the inputs
        // below left the previously generated program held and the Run bar still reading "Run", so pressing
        // it drilled the OLD pattern - blade/tongue lengths, depths and feeds all silently ignored.
        protected override void OnPersistedPropertyChanged()
        {
            Persist();
            DiscardProgram();
        }

        protected override DependencyProperty[] PersistedProperties => new[] {
            BladeLengthProperty, TongueLengthProperty, CornerOffsetProperty, BitDiameterProperty,
            DrillDepthProperty, PeckDepthProperty, PlungeFeedProperty, SpindleRPMProperty,
            SafeZProperty, XOffsetProperty, YOffsetProperty };

        protected override void ApplyConfig(AutoSquareParams p)
        {
            BladeLength = p.BladeLength; TongueLength = p.TongueLength; CornerOffset = p.CornerOffset;
            BitDiameter = p.BitDiameter; DrillDepth = p.DrillDepth; PeckDepth = p.PeckDepth;
            PlungeFeed = p.PlungeFeed; SpindleRPM = p.SpindleRPM; SafeZ = p.SafeZ;
            XOffset = p.XOffset; YOffset = p.YOffset;
            _gangedAxis = Math.Max(0, Math.Min(2, p.GangedAxis));
        }

        protected override AutoSquareParams CaptureConfig()
        {
            return new AutoSquareParams
            {
                BladeLength = BladeLength, TongueLength = TongueLength, CornerOffset = CornerOffset,
                BitDiameter = BitDiameter, DrillDepth = DrillDepth, PeckDepth = PeckDepth, PlungeFeed = PlungeFeed,
                SpindleRPM = SpindleRPM, SafeZ = SafeZ, XOffset = XOffset, YOffset = YOffset, GangedAxis = _gangedAxis
            };
        }

        // Runs after the base restores the saved params (first load) and each time the tab is re-shown.
        protected override void OnConfigReady()
        {
            if (model == null)
                model = DataContext as GrblViewModel;

            if (cbxGangedAxis != null)
                cbxGangedAxis.SelectedIndex = Math.Max(0, Math.Min(2, _gangedAxis));

            DetectOffsetSetting();
            UpdateComputed();
        }

        #endregion
    }

    // Persisted auto-square drilling parameters. Public for XmlSerializer.
    public class AutoSquareParams
    {
        public double BladeLength = 609.6d, TongueLength = 406.4d, CornerOffset = 5d, BitDiameter = 1.5875d,
                      DrillDepth = 10d, PeckDepth = 3d, PlungeFeed = 400d, SpindleRPM = 12000d, SafeZ = 20d,
                      XOffset = 0d, YOffset = 0d;
        public int GangedAxis = 1;   // 0=X, 1=Y, 2=Z
    }
}
