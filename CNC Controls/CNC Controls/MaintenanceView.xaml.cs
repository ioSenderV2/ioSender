/*
 * MaintenanceView.xaml.cs - part of CNC Controls library
 *
 * Machine-maintenance motion programs, Calibration tab sibling (2026-12-01): a grease-spread run
 * (sweep each selected axis over its full travel to distribute fresh grease on the ball screws and
 * bearing blocks) and a stress test (squares centred on the table, growing 50 mm per pass and
 * speeding up from a start feed to a top feed, ending with full-envelope laps).
 *
 * Generate-first tool like its Calibration siblings: no button of its own - it registers
 * MacroProcessor.ActiveGenerate/ActiveRun while active and the shared Run bar drives it
 * (StepperCalibrationScratchWizard is the reference implementation this mirrors).
 *
 * Both programs are pure machine-coordinate motion (G53 on every move): no work offset is read,
 * set or assumed, no Z motion unless Z is explicitly included, no spindle, no tool change. The
 * envelope comes from GrblInfo.ReachableLimit - travel less the homing pull-off, NaN when either
 * cannot be read, and NaN REFUSES generation rather than inventing a bound.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using CNC.Core;

namespace CNC.Controls
{
    public partial class MaintenanceView : ConfigPanel<MaintenanceParams>, IGrblConfigTab
    {
        private GrblViewModel model = null;
        private string program = string.Empty;
        private bool isActiveTab = false;
        private bool subscribed = false;

        public static MaintenanceParams SectionConfig { get; set; }

        public MaintenanceView()
        {
            InitializeComponent();
            model = DataContext as GrblViewModel;
        }

        #region Methods required by GrblConfigTab interface

        public GrblConfigType GrblConfigType { get { return GrblConfigType.Maintenance; } }

        public void Activate(bool activate)
        {
            isActiveTab = activate;
            if (model == null)
                model = DataContext as GrblViewModel;

            if (activate)
            {
                if (!subscribed && model != null)
                {
                    model.PropertyChanged += Model_PropertyChanged;
                    subscribed = true;
                }

                MacroProcessor.ActiveRun = Run;
                MacroProcessor.SupportsGenerateMode = true;
                MacroProcessor.ActiveGenerate = Generate;
                MacroProcessor.DiscardGenerated = DiscardProgram;
                MacroProcessor.IsProgramGenerated = !string.IsNullOrEmpty(program);
                RefreshStressPlan();
                RefreshGenerateReady();
            }
            // Our OWN handoff switching away to the Job tab keeps the run bar and the program - the
            // teardown then belongs to the run's terminal (see the scratch wizard's identical branch).
            else if (!MacroProcessor.IsHandingOffFrom(ViewType.Calibration))
            {
                MacroProcessor.ActiveRun = null;
                MacroProcessor.SupportsGenerateMode = false;
                MacroProcessor.ActiveGenerate = null;
                MacroProcessor.DiscardGenerated = null;
                program = string.Empty;
                MacroProcessor.ReleaseHandoff(model);   // a program generated and never run gives the previous job back
            }

            if (model != null)
                model.Poller.SetState(activate ? AppConfig.Settings.Base.PollInterval : 0);
        }

        #endregion

        // The run bar is ours while this tab is focused OR while our Generate has handed the program to
        // the Job tab - same reasoning as the scratch wizard's OwnsRunBar.
        private bool OwnsRunBar { get { return isActiveTab || MacroProcessor.HoldsHandoffFrom(ViewType.Calibration); } }

        // Program identity: the handoff record and its watcher test the loaded job against this name.
        private string ProgramName { get { return StressSelected ? "Stress test" : "Grease spread"; } }

        // The handoff ended with this tab off-screen (aborted run): give the shared run bar back so the
        // operator's next Cycle Start over their own file cannot run THIS program. Program kept.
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

        private void Model_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (!isActiveTab)
                return;
            if (e.PropertyName == nameof(GrblViewModel.HomedState)
             || e.PropertyName == nameof(GrblViewModel.GrblState))
            {
                RefreshStressPlan();
                RefreshGenerateReady();
            }
        }

        private void DiscardProgram()
        {
            program = string.Empty;
            MacroProcessor.ReleaseHandoff(model);
            if (OwnsRunBar)
                MacroProcessor.IsProgramGenerated = false;
        }

        private void Program_Checked(object sender, RoutedEventArgs e)
        {
            // rbGrease's IsChecked="True" raises this DURING InitializeComponent, before rbStress exists -
            // nothing is selected "against" anything yet, so there is nothing to record or discard.
            if (rbStress == null || rbGrease == null)
                return;
            // rbStress drives the persisted flag; rbGrease arrives here too and writes the same truth.
            StressSelected = rbStress.IsChecked == true;
            DiscardProgram();   // the generated program is the OTHER program now - never offer it as Run
            RefreshGenerateReady();
        }

        #region Dependency properties (persisted)

        private static readonly PropertyChangedCallback OnParam = (d, e) =>
        {
            var v = (MaintenanceView)d;
            v.DiscardProgram();   // any edited number invalidates a generated program
            v.RefreshStressPlan();
            v.RefreshGenerateReady();
        };

        private static DependencyProperty RegD(string name, double def)
        {
            return DependencyProperty.Register(name, typeof(double), typeof(MaintenanceView), new PropertyMetadata(def, OnParam));
        }
        private static DependencyProperty RegB(string name, bool def)
        {
            return DependencyProperty.Register(name, typeof(bool), typeof(MaintenanceView), new PropertyMetadata(def, OnParam));
        }

        public static readonly DependencyProperty StressSelectedProperty = RegB(nameof(StressSelected), false);
        public bool StressSelected
        {
            get { return (bool)GetValue(StressSelectedProperty); }
            set { SetValue(StressSelectedProperty, value); }
        }

        public static readonly DependencyProperty GreaseXProperty = RegB(nameof(GreaseX), true);
        public bool GreaseX { get { return (bool)GetValue(GreaseXProperty); } set { SetValue(GreaseXProperty, value); } }

        public static readonly DependencyProperty GreaseYProperty = RegB(nameof(GreaseY), true);
        public bool GreaseY { get { return (bool)GetValue(GreaseYProperty); } set { SetValue(GreaseYProperty, value); } }

        public static readonly DependencyProperty GreaseZProperty = RegB(nameof(GreaseZ), false);
        public bool GreaseZ { get { return (bool)GetValue(GreaseZProperty); } set { SetValue(GreaseZProperty, value); } }

        public static readonly DependencyProperty GreaseFeedProperty = RegD(nameof(GreaseFeed), 4500d);
        public double GreaseFeed { get { return (double)GetValue(GreaseFeedProperty); } set { SetValue(GreaseFeedProperty, value); } }

        public static readonly DependencyProperty GreasePassesProperty = RegD(nameof(GreasePasses), 6d);
        public double GreasePasses { get { return (double)GetValue(GreasePassesProperty); } set { SetValue(GreasePassesProperty, value); } }

        public static readonly DependencyProperty StressStartFeedProperty = RegD(nameof(StressStartFeed), 4500d);
        public double StressStartFeed { get { return (double)GetValue(StressStartFeedProperty); } set { SetValue(StressStartFeedProperty, value); } }

        // 7600 by default: the top speed the CNCBuild commissioning sessions proved out on the machine
        // this tool was built for - deliberately NOT seeded from $110/$111, whose value is the setting
        // under test. Editable like everything else.
        public static readonly DependencyProperty StressTopFeedProperty = RegD(nameof(StressTopFeed), 7600d);
        public double StressTopFeed { get { return (double)GetValue(StressTopFeedProperty); } set { SetValue(StressTopFeedProperty, value); } }

        public static readonly DependencyProperty StressPlanTextProperty =
            DependencyProperty.Register(nameof(StressPlanText), typeof(string), typeof(MaintenanceView), new PropertyMetadata(string.Empty));
        public string StressPlanText
        {
            get { return (string)GetValue(StressPlanTextProperty); }
            set { SetValue(StressPlanTextProperty, value); }
        }

        #endregion

        #region ConfigPanel plumbing

        protected override MaintenanceParams Config { get { return SectionConfig; } set { SectionConfig = value; } }

        protected override void ApplyConfig(MaintenanceParams config)
        {
            StressSelected = config.StressSelected;
            GreaseX = config.GreaseX;
            GreaseY = config.GreaseY;
            GreaseZ = config.GreaseZ;
            GreaseFeed = config.GreaseFeed;
            GreasePasses = config.GreasePasses;
            StressStartFeed = config.StressStartFeed;
            StressTopFeed = config.StressTopFeed;
            if (rbStress != null)
                (StressSelected ? rbStress : rbGrease).IsChecked = true;
        }

        protected override MaintenanceParams CaptureConfig()
        {
            return new MaintenanceParams
            {
                StressSelected = StressSelected,
                GreaseX = GreaseX,
                GreaseY = GreaseY,
                GreaseZ = GreaseZ,
                GreaseFeed = GreaseFeed,
                GreasePasses = GreasePasses,
                StressStartFeed = StressStartFeed,
                StressTopFeed = StressTopFeed
            };
        }

        protected override DependencyProperty[] PersistedProperties
        {
            get
            {
                return new[] { StressSelectedProperty, GreaseXProperty, GreaseYProperty, GreaseZProperty,
                               GreaseFeedProperty, GreasePassesProperty, StressStartFeedProperty, StressTopFeedProperty };
            }
        }

        #endregion

        #region Envelope / readiness

        // One axis' usable machine-coordinate range: both ends from GrblInfo.ReachableLimit (travel less
        // homing pull-off, force-set-origin aware). False - with no numbers invented - when either end
        // cannot be read; the caller refuses rather than guessing.
        private static bool AxisRange(int axis, out double lo, out double hi)
        {
            double home = GrblInfo.ReachableLimit(axis, true);
            double far = GrblInfo.ReachableLimit(axis, false);
            lo = Math.Min(home, far);
            hi = Math.Max(home, far);
            return !(double.IsNaN(home) || double.IsNaN(far)) && hi - lo >= 1d;
        }

        // The axis is POSITIVELY known unhomed: $#'s [HOME:...] mask was read and this bit is clear.
        // -1 (not fetched / older firmware) stays unknown and does not refuse here - the program's own
        // (PREREQ, homed) still gates the run on the machine reporting itself homed.
        private static bool KnownUnhomed(int axis)
        {
            int mask = GrblWorkParameters.HomedMask;
            return mask >= 0 && (mask & (1 << axis)) == 0;
        }

        private List<int> GreaseAxes()
        {
            var axes = new List<int>();
            if (GreaseX) axes.Add(0);
            if (GreaseY) axes.Add(1);
            if (GreaseZ) axes.Add(2);
            return axes;
        }

        // Why Generate would refuse right now - null when it would not. Doubles as the Run bar's
        // blocked-reason text.
        private string CheckReady()
        {
            if (model == null || !Comms.com.IsOpen)
                return "Not connected.";
            if (model.HomedState != HomedState.Homed)
                return "Home the machine first - these programs run in machine coordinates.";

            if (StressSelected)
            {
                if (StressStartFeed <= 0d || StressTopFeed <= 0d)
                    return "Speeds must be positive.";
                if (StressTopFeed < StressStartFeed)
                    return "Top speed is below the start speed.";
                foreach (int axis in new[] { 0, 1 })
                {
                    if (KnownUnhomed(axis))
                        return GrblInfo.AxisIndexToLetter(axis) + " is not homed.";
                    double lo, hi;
                    if (!AxisRange(axis, out lo, out hi))
                        return GrblInfo.AxisIndexToLetter(axis) + "'s travel or homing pull-off could not be read from the controller.";
                }
                double loX, hiX, loY, hiY;
                AxisRange(0, out loX, out hiX);
                AxisRange(1, out loY, out hiY);
                if (Math.Min(hiX - loX, hiY - loY) < 50d)
                    return "The machine envelope is smaller than the 50 mm starting square.";
                return null;
            }

            var axes = GreaseAxes();
            if (axes.Count == 0)
                return "Select at least one axis.";
            if (GreaseFeed <= 0d)
                return "Speed must be positive.";
            if (GreasePasses < 1d)
                return "At least one pass.";
            foreach (int axis in axes)
            {
                if (KnownUnhomed(axis))
                    return GrblInfo.AxisIndexToLetter(axis) + " is not homed - uncheck it or home it first.";
                double lo, hi;
                if (!AxisRange(axis, out lo, out hi))
                    return GrblInfo.AxisIndexToLetter(axis) + "'s travel or homing pull-off could not be read from the controller.";
            }
            return null;
        }

        private void RefreshGenerateReady()
        {
            if (!isActiveTab)
                return;

            string why = CheckReady();
            MacroProcessor.IsGenerateReady = why == null;
            if (why != null)
                MacroProcessor.GenerateBlockedReason = why;
        }

        // "19 squares, 50-950 mm, then 2 full-envelope laps - 4500 to 7600 mm/min" - or why it can't run.
        private void RefreshStressPlan()
        {
            double loX, hiX, loY, hiY;
            if (!AxisRange(0, out loX, out hiX) || !AxisRange(1, out loY, out hiY))
            {
                StressPlanText = "Machine envelope not known yet.";
                return;
            }
            var sizes = StressSizes(hiX - loX, hiY - loY);
            StressPlanText = sizes.Count == 0
                ? "The machine envelope is smaller than the 50 mm starting square."
                : string.Format("{0} squares, {1:0}-{2:0} mm, then {3} full-envelope laps - {4:0} to {5:0} mm/min.",
                                sizes.Count, sizes.First(), sizes.Last(), FinalLaps, StressStartFeed, StressTopFeed);
        }

        #endregion

        #region Program generation

        private const int FinalLaps = 2;

        private static string F(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string Feed(double value)
        {
            return ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        }

        private static List<double> StressSizes(double width, double height)
        {
            var sizes = new List<double>();
            double max = Math.Min(width, height);
            for (double s = 50d; s <= max; s += 50d)
                sizes.Add(s);
            return sizes;
        }

        private List<string> BuildGrease()
        {
            var lines = new List<string>();
            var axes = GreaseAxes();
            int passes = (int)Math.Round(GreasePasses);

            // ALL selected axes sweep TOGETHER - one diagonal leg moves every axis home-end to far-end
            // simultaneously (they arrive together; a shorter-travel axis just moves slower), halving the
            // runtime of the original one-axis-at-a-time version. F applies to the PATH, so the commanded
            // feed is scaled up so the LONGEST-travel axis runs at the speed the operator set - the
            // number in the box stays "how fast an axis sweeps", not "how fast the diagonal is". The
            // controller still caps each axis at its own $11x maximum.
            double pathLen = 0d, maxSpan = 0d;
            var home = new double[axes.Count];
            var far = new double[axes.Count];
            for (int i = 0; i < axes.Count; i++)
            {
                home[i] = GrblInfo.ReachableLimit(axes[i], true);
                far[i] = GrblInfo.ReachableLimit(axes[i], false);
                double span = Math.Abs(far[i] - home[i]);
                pathLen += span * span;
                maxSpan = Math.Max(maxSpan, span);
            }
            pathLen = Math.Sqrt(pathLen);
            double feed = maxSpan > 0d ? GreaseFeed * pathLen / maxSpan : GreaseFeed;

            string letters = string.Join(" ", axes.Select(a => GrblInfo.AxisIndexToLetter(a)));
            string homeWords = string.Join(" ", axes.Select((a, i) => GrblInfo.AxisIndexToLetter(a) + F(home[i])));
            string farWords = string.Join(" ", axes.Select((a, i) => GrblInfo.AxisIndexToLetter(a) + F(far[i])));

            MacroProcessor.EmitProgramHeader(lines.Add, "connected, homed, noalarm",
                "(ioSender maintenance - grease spread run)",
                string.Format("({0} together - {1} round trips, full travel, machine coordinates)", letters, passes),
                string.Format("(F{0} along the path = F{1} on the longest axis)", Feed(feed), Feed(GreaseFeed)));
            MacroProcessor.EmitModalDefaults(lines.Add);

            lines.Add("G53 G0 " + homeWords);
            for (int pass = 1; pass <= passes; pass++)
            {
                lines.Add(string.Format("G53 G1 {0} F{1}", farWords, Feed(feed)));
                lines.Add("G53 G1 " + homeWords);
            }

            lines.Add("M30");   // the line before this is motion - see MacroProcessor.EmitProgramFooter's ordering note
            return lines;
        }

        private List<string> BuildStress()
        {
            var lines = new List<string>();
            double loX, hiX, loY, hiY;
            AxisRange(0, out loX, out hiX);
            AxisRange(1, out loY, out hiY);
            double cx = (loX + hiX) / 2d, cy = (loY + hiY) / 2d;
            var sizes = StressSizes(hiX - loX, hiY - loY);

            // One feed per pass, linear from start to top; the final full-envelope laps are the last
            // pass and so run at the top speed exactly.
            int passes = sizes.Count + 1;
            Func<int, double> feedAt = i => passes < 2
                ? StressTopFeed
                : StressStartFeed + (StressTopFeed - StressStartFeed) * i / (passes - 1);

            MacroProcessor.EmitProgramHeader(lines.Add, "connected, homed, noalarm",
                "(ioSender maintenance - XY stress test)",
                string.Format("({0} squares centred on the table, 50 mm steps, F{1} ramping to F{2}, then {3} full-envelope laps)",
                              sizes.Count, Feed(StressStartFeed), Feed(StressTopFeed), FinalLaps));
            MacroProcessor.EmitModalDefaults(lines.Add);

            for (int i = 0; i < sizes.Count; i++)
            {
                double s = sizes[i], f = feedAt(i);
                double x0 = cx - s / 2d, x1 = cx + s / 2d, y0 = cy - s / 2d, y1 = cy + s / 2d;

                lines.Add(string.Format("({0} mm square at F{1})", F(s), Feed(f)));
                lines.Add(string.Format("G53 G0 X{0} Y{1}", F(x0), F(y0)));
                lines.Add(string.Format("G53 G1 X{0} F{1}", F(x1), Feed(f)));
                lines.Add(string.Format("G53 G1 Y{0}", F(y1)));
                lines.Add(string.Format("G53 G1 X{0}", F(x0)));
                lines.Add(string.Format("G53 G1 Y{0}", F(y0)));
            }

            lines.Add(string.Format("(full envelope - {0} laps at F{1})", FinalLaps, Feed(StressTopFeed)));
            lines.Add(string.Format("G53 G0 X{0} Y{1}", F(loX), F(loY)));
            for (int lap = 0; lap < FinalLaps; lap++)
            {
                lines.Add(string.Format("G53 G1 X{0} F{1}", F(hiX), Feed(StressTopFeed)));
                lines.Add(string.Format("G53 G1 Y{0}", F(hiY)));
                lines.Add(string.Format("G53 G1 X{0}", F(loX)));
                lines.Add(string.Format("G53 G1 Y{0}", F(loY)));
            }

            lines.Add("M30");   // ends in motion, same reasoning as BuildGrease
            return lines;
        }

        #endregion

        #region Generate / Run (shared Run bar)

        private void Generate()
        {
            if (model == null)
                return;

            NumericField.CommitPendingEdits(this);   // the Run bar button raises no LostFocus on these fields

            string why = CheckReady();
            if (why != null)
            {
                AppDialogs.Show(why, "Maintenance", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            program = string.Join("\r\n", StressSelected ? BuildStress() : BuildGrease());
            MacroProcessor.HandOffToJobTab(model, ProgramName, program, ViewType.Calibration, onHandoffEnd: EndHandoff);
            // OwnsRunBar, not isActiveTab: the handoff's tab switch has already deactivated this tab.
            if (OwnsRunBar)
                MacroProcessor.IsProgramGenerated = true;
        }

        private void Run()
        {
            if (model == null)
                return;
            if (string.IsNullOrWhiteSpace(program))
                Generate();
            if (string.IsNullOrWhiteSpace(program))
                return;

            // Ends its own program via onDone rather than trusting the run watcher's JobFinished - the
            // scratch wizard's Run documents why (acks outrun the machine). Regeneration is instant, so
            // discarding unconditionally is the safe default.
            MacroProcessor.Run(model, ProgramName, program, true,
                               onDone: _ => DiscardProgram());
        }

        #endregion
    }

    public class MaintenanceParams
    {
        public bool StressSelected = false;
        public bool GreaseX = true, GreaseY = true, GreaseZ = false;
        public double GreaseFeed = 4500d, GreasePasses = 6d;
        // 7600: the CNCBuild machine's commissioned top speed - see StressTopFeedProperty's comment.
        public double StressStartFeed = 4500d, StressTopFeed = 7600d;
    }
}
