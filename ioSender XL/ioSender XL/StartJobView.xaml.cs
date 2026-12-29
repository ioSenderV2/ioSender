/*
 * StartJobView.xaml.cs - part of ioSender XL
 *
 * "Load stock" top-level tab. Pick a probe definition + the stock corner the probe is parked over +
 * the approximate stock size, then Generate an inline grblHAL NGC probe program (shown locally) and
 * Run it through the macro path (MacroProcessor.Run) - which streams NGC expressions, #params
 * and O-words through to the controller and never touches the loaded job. The program sets the work
 * origin at the corner and (optionally) probes the far faces to measure the stock size, printing the
 * result back over the console where this tab captures it.
 *
 * NOTE: the generated NGC is a first cut and MUST be validated on the machine before it is trusted.
 *       It assumes grblHAL with NGC expressions enabled (GrblInfo.ExpressionsSupported).
 *
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Serialization;
using CNC.Core;
using CNC.Controls;
using CNC.Controls.Probing;
using CNC.GCode;

namespace GCode_Sender
{
    public partial class StartJobView : UserControl, ICNCView
    {
        // The four stock corners the probe can be parked over. Sign factors below turn FL geometry into
        // any corner: probe +X for left corners / -X for right; probe +Y for front / -Y for back.
        public enum Corner { FrontLeft, FrontRight, BackLeft, BackRight }

        // Dynamic mode (the "Dynamic"/G28Fixture entry) probe-point pick - derived from the Geometry panel's
        // External/Internal radio + Is Circle checkbox + (when not Circle) the embedded edge/corner picker
        // grid's ProbeEdge selection (geometryVm, reusing the real Probing-tab picker - see
        // UpdateDynamicSelectionFromGeometry). Index meaning: OutsideCorner/InsideCorner: 0=FL,1=FR,2=BL,3=BR
        // (same as Corner above). OutsideEdge/InsideEdge: 0=front,1=right,2=back,3=left. Center: index unused.
        public enum ProbePoint { OutsideCorner, OutsideEdge, InsideCorner, InsideEdge, Center }
        private ProbePoint dynamicProbePoint = ProbePoint.OutsideCorner;
        private int dynamicIndex = 0;
        // Lightweight ProbingViewModel instance used ONLY to drive the embedded edge/corner picker grids'
        // ProbeEdge selection (their real Content-bound RadioButtons need a ProbingViewModel DataContext) -
        // not used for any actual probing (BuildDynamicProbeProgram generates its own NGC text separately).
        private ProbingViewModel geometryVm;
        // Saved ProbeEdge (see StartJobSettings.GeomProbeEdge), applied once geometryVm is created - LoadInputs
        // runs before any fixture is selected, so geometryVm doesn't exist yet at that point.
        private string pendingGeomProbeEdge;

        private GrblViewModel model = null;
        private bool subscribed = false;
        private bool loaded = false;
        private static readonly Regex rxResult = new Regex(@"LS_([XY])\s*=\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        // pcorner.macro prints one of these per probed corner: "PC OUT c=<1-4> x=.. y=.. z=..".
        private static readonly Regex rxCorner = new Regex(
            @"PC\s+OUT\s+c=(\d+)(?:\.\d+)?\s+x=(-?\d+(?:\.\d+)?)\s+y=(-?\d+(?:\.\d+)?)\s+z=(-?\d+(?:\.\d+)?)",
            RegexOptions.IgnoreCase);
        // corner-1 DISCOVER pass prints the spoilboard reference Z: "PC z_spoil=..". Thickness = top - spoilboard.
        private static readonly Regex rxSpoil = new Regex(@"PC\s+z_spoil\s*=\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        // BuildViseProgram's corner 1/3 Z probes (jaw-covered edge, Y-face blocked): "LS_VISE_ZC1=.." / "LS_VISE_ZC3=..".
        private static readonly Regex rxViseCornerZ = new Regex(@"LS_VISE_ZC([13])\s*=\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        // BuildViseProgram's corner 1/3 left-edge X-face probes: "LS_VISE_CX1=.." / "LS_VISE_CX3=..".
        private static readonly Regex rxViseCornerX = new Regex(@"LS_VISE_CX([13])\s*=\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        // BuildViseProgram's left-edge skew (corner 1 vs corner 3 X, over the entered height): "LS_VISE_SKEW=..".
        private static readonly Regex rxViseSkew = new Regex(@"LS_VISE_SKEW\s*=\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        // BuildViseProgram's centre-footprint stock-top Z probe: "LS_VISE_Z=..".
        private static readonly Regex rxViseCenterZ = new Regex(@"LS_VISE_Z\s*=\s*(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        private double? measuredX = null, measuredY = null, spoilZ = null, viseLeftEdgeSkewDeg = null, viseCenterZ = null;
        // One-shot per run: suppresses the calibration-suggestion dialog (ShowResult) from firing again on
        // every later PRINT line once all 4 corners have already arrived once this run.
        private bool sizeWarningShown = false;
        // Per-corner probed machine coords, indexed by the macro's corner id 1..4 = FL,FR,BL,BR.
        private readonly double?[] cornerX = new double?[5], cornerY = new double?[5], cornerZ = new double?[5];
        private bool measureRun = false;
        // Set by Run_Click when "Probe height map" is checked; consumed by Model_PropertyChanged once the
        // Start Job run's IsJobRunning transitions back to false (its own terminal state), then runs the
        // Height Map pass as a continuation. See RunHeightMapPass.
        // Guards Model_PropertyChanged's PRINT-line parsing (corners/measured size/etc.) to whichever
        // StartJobView instance most recently triggered a run. Subscribe() deliberately never unsubscribes on
        // deactivate (see its own comment - a run started here must still get its results parsed even after
        // the tab is left). This dates from when 2 separate StartJobView instances were alive at once (the
        // real Start Job tab AND Odd Jobs' own constrained Setup, both reading/writing the SAME shared
        // GrblViewModel.Message) - without it, BOTH stayed permanently subscribed to every PRINT line either
        // one ever triggered, the moment each had been activated once. Confirmed on real hardware: running
        // Setup's probe popped its OWN correct "measured size differs" warning AND the OTHER (dormant, stale
        // entered width/height from an earlier, unrelated job) instance's - same messages, same regexes, 2
        // independent instances each reacting to the one physical probe run. There's only one StartJobView
        // instance at all now (job-flow unification, 2026-07-31 - Odd Jobs no longer has its own Setup), so
        // this can never trigger again in practice, but the guard is harmless to keep (trivially always true
        // for a lone instance) and cheaper than re-verifying that removing it changes nothing.
        //
        // A simple "am I waiting" bool - set before Run(), cleared after it returns - does NOT work: Run()'s
        // FINAL burst is always fire-and-forget (see MacroProcessor.Run's own comment on Flush's 'wait'
        // parameter - "so a Run click doesn't block until the physical job completes"), so Run() returns
        // almost immediately once that trailing burst is just QUEUED, well before the actual corner probes
        // (which live in that same trailing burst) have even started - tried that, it cut parsing off after
        // just the first corner. Watching StreamingState return to Idle doesn't work either: Run() flushes
        // EARLIER content (anything before an (MBOX)/(WAITIDLE)) as its own separate, individually-awaited
        // burst, and StreamingState bounces back to Idle between THOSE too, not just once at the very end.
        //
        // Instead: a static pointer to whichever instance's Run_Click most recently fired - set right before
        // calling MacroProcessor.Run, persists for however many bursts/however long that run actually takes
        // (no timing assumption needed at all), and is naturally superseded the next time EITHER instance
        // starts a new run. MacroProcessor's own single-streamer design already assumes only one run is ever
        // truly in flight at a time (see StreamProgram's "shares one RunControl.Source field" comment), so
        // this matches the app's existing one-active-run-ever model.
        private static StartJobView _activeRunner;

        // Whether Width/Height/Thickness have been explicitly set THIS session - either hand-edited, or (once
        // that exists) auto-filled from a loaded program's stock size. LoadInputs restores last session's
        // saved numbers silently on tab activation; those are leftovers, not necessarily right for THIS stock -
        // Generate warns if none of the three were touched (see Generate_Click).
        private bool sizeFieldsTouched = false;
        private bool loadingInputs = false;   // true only while LoadInputs is assigning - suppresses the touched flag

        // True only between Activate(true) and Activate(false). Model_PropertyChanged stays subscribed even
        // while deactivated (see Activate's own comment - it keeps parsing result messages after the tab is
        // left mid-run), so anything it triggers that writes a MacroProcessor Generate-mode static (which is
        // GLOBAL, shared with whichever tab is now actually focused) must be gated on this - otherwise a stale
        // GrblState/Message event on this tab after leaving it could stomp the NEW active tab's IsGenerateReady.
        private bool isActiveTab = false;

        // Unit toggle for the Stock size fields, via the Stock panel's right-click header menu
        // (UnitToggleMenu, wired in WireInputs). NumericField.Value is ALWAYS canonical mm now
        // (NumericField/NumericTextBox's own mm<->in conversion, driven by the inherited
        // NumericField.IsImperial attached property set on grpStock) - every consumer (BuildProgram,
        // persistence, CheckStockAgainstProgram) reads/writes fldWidth.Value etc. directly, no ToMm/FromMm
        // wrapping needed there anymore. isImperial + ToMm/FromMm are kept ONLY for the free-standing
        // mm-in/text-out formatting helpers below (AddDimLabel, FormatLen) that format an arbitrary mm
        // value for display without going through a NumericField at all.
        private bool isImperial = false;
        private double ToMm(double displayValue) { return isImperial ? displayValue * 25.4d : displayValue; }
        private double FromMm(double mm) { return isImperial ? mm / 25.4d : mm; }

        // Probe type is a ComboBox now (cbxProbeType: index 0 = 3D Probe, 1 = Touch Plate), not a radio pair -
        // this is the single read/write point every other call site goes through instead of touching
        // SelectedIndex directly.
        private bool IsTouchPlate
        {
            get { return cbxProbeType.SelectedIndex == 1; }
            set { cbxProbeType.SelectedIndex = value ? 1 : 0; }
        }

        // Conductive is now a property of the selected Material (Aluminum/Brass/Steel), not a manual checkbox -
        // a touch plate probes by electrical continuity, so it only closes the circuit directly against
        // conductive stock. Non-conductive stock needs a separate metal plate (PlateThickness/LipWidth offsets).
        private bool StockConductive
        {
            get
            {
                string material = cbxMaterial.SelectedItem as string;
                return material != null && CNC.Core.FeedsSpeedsAdvisor.MaterialRefs.TryGetValue(material, out var mr) && mr.Conductive;
            }
        }

        // cbxWcs's 7th entry (index 6, after G54-G59) - see the "Set origin or offset" plan section.
        private bool IsG92 { get { return cbxWcs.SelectedIndex == 6; } }

        // Rotation and Verify skew only make sense against a persistent WCS origin (G10 L2) - G92 is a
        // temporary offset with no rotation concept, and there is no WCS for Verify skew to re-activate.
        // chkRotate.IsEnabled is normally XAML-bound to chkMeasure.IsChecked (see the XAML) - SetCurrentValue
        // overrides the effective value without tearing out that binding, so un-checking G92 later just lets
        // the binding resume driving it again (UpdateFixtureWarning below re-asserts Visibility, not this).
        private void UpdateOriginModeGating()
        {
            if (chkRotate == null || btnVerify == null)
                return;
            if (IsG92)
            {
                chkRotate.SetCurrentValue(CheckBox.IsEnabledProperty, false);
                btnVerify.IsEnabled = false;
            }
            else
            {
                chkRotate.InvalidateProperty(CheckBox.IsEnabledProperty);   // let the chkMeasure binding drive it again
                ShowResult();   // restores btnVerify's normal Has(1..4)-based gating
            }
        }

        // Start Job's OWN program view (the ProgramView refactor): created lazily, titled "Setup", connected
        // to the streamer stack so the overlay hosts it and the run marks it - independent of the Job-tab view.
        private CNC.Controls.ProgramView programView;
        private void EnsureProgramView()
        {
            if (programView == null)
                programView = new CNC.Controls.ProgramView { Title = "Setup" };
        }
        private string program = string.Empty;   // last generated probe program (run via the macro path)

        // --- Generate-time handoff to the Job tab (2026-08-12, Work Order's shape) ---------------------
        // Generate makes the program the loaded job and takes the operator to the Job tab to look at it
        // BEFORE anything moves; Run (the run bar, still Setup's - see below) then streams it. This
        // replaces switching tabs at the moment motion starts, which the operator described as the
        // rougher half of the two.
        //
        // Where this DIFFERS from Work Order: Work Order hands off completely - its program is the loaded
        // job and the Job tab's ordinary Cycle Start runs it. Setup cannot do that, because everything
        // that makes its probe program safe to stream lives in MacroProcessor.Run (the EXPR refusal, the
        // comment sanitizing, the macro-arm that skips the dry-run Z-shift preamble, the borrow/pop
        // watcher, DiscardGenerated, and the onDone continuation that runs the height map). So Setup stays
        // the ACTIVE PROGRAM owner across its own deactivation: the run bar keeps reading "Run", and
        // pressing it still lands in Run_Click -> MacroProcessor.Run exactly as before.
        //
        // handedToJobTab: this tab is off-screen but still owns the run bar (set by Generate, cleared when
        // the operator comes back or the program is dropped). It is what tells Activate(false) that this
        // particular deactivation is OUR handoff and not a real tab-leave.
        private bool handedToJobTab;
        // The pushed-aside-previous-job bookkeeping that used to live here (programBorrowed /
        // loadedProgramName) is MacroProcessor's shared handoff record now - see IsHandedOff. It was one of
        // three private copies of the same pair; one record is what makes "exactly one push outstanding"
        // checkable rather than a property each copy has to maintain.
        // The run bar is ours while the tab is focused OR while we've handed off to the Job tab. Every
        // write to the shared MacroProcessor statics is gated on this rather than isActiveTab alone -
        // otherwise a discard after the handoff (the run finishing, an input edit) would leave the bar
        // reading "Run" with no program behind it.
        private bool OwnsRunBar { get { return isActiveTab || handedToJobTab; } }

        // This is now THE Setup screen - one instance, one shared config section (StartJobConfig.Section) -
        // there is no more separate Odd Jobs "Setup" sub-tab instance to distinguish from (job-flow
        // unification, 2026-07-31: Setup is one shared, persistent fact regardless of what program you're
        // about to run). WCS-rotation safety for Work Orders now lives in WorkOrderRules.Validate (checks the
        // active WCS's own rotation at Generate time), not as a per-instance UI restriction here - a Work
        // Order is exactly as free to use a rotated WCS as anything else is, it just gets warned about it at
        // the one moment that actually matters.
        private CNC.Controls.StartJobSettings Section
        {
            get { return CNC.Controls.StartJobConfig.Section; }
            set { CNC.Controls.StartJobConfig.Section = value; }
        }

        public StartJobView()
        {
            InitializeComponent();
            DataContextChanged += (s, e) => { if (e.NewValue is GrblViewModel m) model = m; };
            WireInputs();

            // Perimeter keep-out (typically clamps/screws around the stock's edge) - shown on the drawing for
            // both tabs, and read by the Odd Jobs job wizards' own toolpaths via the shared StartJobConfig.
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField))
                .AddValueChanged(fldKeepOutInset, (s, e) => InputChanged());

            // Material feeds the job wizards' Feeds and Speeds recommendation (FeedsSpeedsAdvisor) - shown for
            // both tabs now (it's a Setup-level fact - "what am I cutting" - same as stock location, not
            // specific to how the resulting program gets composed).
            foreach (var material in CNC.Core.FeedsSpeedsAdvisor.MaterialRefs.Keys.OrderBy(m => m))
                cbxMaterial.Items.Add(material);
        }

        // Any input edit redraws the stock outline AND invalidates a previously generated program (so Run is
        // disabled until Generate is pressed again - the program would otherwise be stale).
        private void WireInputs()
        {
            cbxWcs.SelectionChanged += (s, e) => { UpdateOriginModeGating(); InputChanged(); };
            rbGeomExternal.Checked += (s, e) => { UpdateGeometryPanel(); InputChanged(); };
            rbGeomInternal.Checked += (s, e) => { UpdateGeometryPanel(); InputChanged(); };
            chkIsCircle.Checked += (s, e) => { UpdateGeometryPanel(); InputChanged(); };
            chkIsCircle.Unchecked += (s, e) => { UpdateGeometryPanel(); InputChanged(); };
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldCenterPasses, (s, e) => InputChanged());
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldHeightMapGridX, (s, e) => InputChanged());
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldHeightMapGridY, (s, e) => InputChanged());
            chkHeightMap.Checked += (s, e) => InputChanged();
            chkHeightMap.Unchecked += (s, e) => InputChanged();
            chkSetOrigin.Checked += (s, e) => InputChanged();
            chkSetOrigin.Unchecked += (s, e) => InputChanged();
            chkMeasure.Checked += (s, e) => { UpdateSizeHint(); InputChanged(); };
            chkMeasure.Unchecked += (s, e) => { UpdateSizeHint(); InputChanged(); };
            chkExactSize.Checked += (s, e) => { UpdateSizeHint(); InputChanged(); };
            chkExactSize.Unchecked += (s, e) => { UpdateSizeHint(); InputChanged(); };
            chkRotate.Checked += (s, e) => InputChanged();
            chkRotate.Unchecked += (s, e) => InputChanged();
            // The V-bit picker is fly-over only, so its enabled state follows this box - without these it would
            // stay greyed out (or live) until something else happened to refresh the panel.
            chkVerifyTouch.Checked += (s, e) => RefreshVerifyTouchAvailability();
            chkVerifyTouch.Unchecked += (s, e) => RefreshVerifyTouchAvailability();
            chkSetTloRef.Checked += (s, e) => InputChanged();
            chkSetTloRef.Unchecked += (s, e) => InputChanged();
            // Switching probe type changes which ProbeDefinition Generate needs (and whether it's defined) -
            // re-gate immediately rather than waiting for the next Activate/capability refresh.
            cbxProbeType.SelectionChanged += (s, e) => { UpdateProbeWarning(); UpdateGeometryPanel(); InputChanged(); };
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldWidth, (s, e) => { MarkSizeFieldsTouched(); CheckStockAgainstProgram(); InputChanged(); });
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldHeight, (s, e) => { MarkSizeFieldsTouched(); CheckStockAgainstProgram(); InputChanged(); });
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldThickness, (s, e) => { MarkSizeFieldsTouched(); CheckStockAgainstProgram(); UpdateThicknessWarning(); InputChanged(); });
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField)).AddValueChanged(fldSpacer, (s, e) => InputChanged());

            // Stock panel's right-click header menu (UnitToggleMenu) replaces the old rbUnitsMm/rbUnitsIn
            // radio pair - it sets NumericField.IsImperial on grpStock directly. Mirror that back into the
            // local isImperial field (used by ToMm/FromMm's free-standing formatting helpers below, which
            // don't go through a NumericField) whenever it changes, same as Units_Checked used to.
            CNC.Controls.UnitToggleMenu.Attach(grpStock);
            DependencyPropertyDescriptor.FromProperty(NumericField.IsImperialProperty, typeof(NumericField)).AddValueChanged(grpStock, (s, e) =>
            {
                if (loadingInputs)
                    return;

                bool newImperial = NumericField.GetIsImperial(grpStock);
                if (newImperial == isImperial)
                    return;

                isImperial = newImperial;
                UpdateThicknessWarning();
                ShowResult();   // re-format the bottom-left readout (X=/Y=/etc, FormatLen) too, not just the drawing - it was left stale on a unit toggle
            });
        }

        private void cbxMaterial_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateGeometryPanel();
            UpdateMeasureAvailability();
            InputChanged();
        }

        private void MarkSizeFieldsTouched()
        {
            if (loadingInputs)
                return;

            sizeFieldsTouched = true;
            DiscardRestoredMeasurement();
        }

        // A measurement describes ONE piece of stock. Saying the stock is a different size is saying the
        // measurement is of something else - so editing Width/Height/Thickness BY HAND drops a measurement
        // carried over from a previous session.
        //
        // Restored ones only, deliberately. A measurement taken THIS session was taken with the operator
        // standing at the machine, and a nominal figure corrected afterwards - a typo, a unit toggle, a
        // second look at the calipers - must not throw away minutes of probing. A carried-over measurement
        // has no such witness, and it is the one that actually bites: a frame probed days ago, against stock
        // that has since been unclamped, still arming Verify skew and Scribe square and still able to write
        // an origin. The date on the readout (#363) was a half-measure against exactly this - it TELLS you
        // the frame is old, and then lets you use it anyway.
        //
        // savedMeasuredResult is cleared WITH it, and that is load-bearing: ResetResults alone would not
        // stick, because SerializeMeasured hands the loaded string back verbatim whenever this session has
        // no complete measurement of its own - so the discarded frame would simply be restored again on the
        // next launch. That verbatim hand-back exists so a READER can never destroy what it could not read;
        // this is the one path where the erasure is the operator's own instruction rather than a side
        // effect, which is why it is safe here and nowhere else.
        private void DiscardRestoredMeasurement()
        {
            if (!measuredRestoredUtc.HasValue)
                return;

            // Captured before ResetResults clears the marker.
            string was = measuredRestoredUtc.Value.ToLocalTime().ToString("ddd d MMM HH:mm");

            savedMeasuredResult = string.Empty;
            ResetResults();

            // Said out loud rather than silently: Verify skew and Scribe square are about to grey out, and
            // an operator who is not told why will reasonably read that as the buttons being broken.
            model?.SetErrorMessage(string.Format(
                "Stock size changed - the measurement restored from {0} has been discarded. Re-measure before using Verify skew or Scribe square.", was));
            DebugLog.Write("startjob", "Stock size edited by hand - discarded the measurement restored from " + was);
        }

        // Width/Height/Thickness are the operator's own entered numbers for THIS stock - Start Job must never
        // silently overwrite them from whatever program happens to be loaded (confirmed unwanted: a job loaded
        // for an unrelated reason, or loaded AFTER the fields were already set for the stock on the machine,
        // was clobbering the just-entered values). Instead: if the loaded job's own (STOCK X=.. Y=.. Z=..)
        // comment (the Fusion ioSenderBatchPost add-in's format, via ProgramView.LoadedJob.DeclaredStock -
        // computed fresh from GCode.File.Data each time, not cached) differs from what's currently entered,
        // reveal btnCopyFromStock instead of applying anything - the operator decides. No declared comment,
        // or it matches what's already entered (within rounding), and the button just stays hidden.
        private const double StockMatchToleranceMm = 0.05d;

        // Width/Height/Thickness can now be written from OUTSIDE this tab - the Work Order tab's "Apply to
        // Setup", which hands over the blank a work order was authored for. That needs the same re-read
        // Material already gets a few lines up in Activate, and for the same reason: LoadInputs runs ONCE
        // per session and SaveInputs rebuilds Section wholesale from these controls on the way out, so a
        // field still holding last session's number would write itself straight back over the applied size.
        //
        // Marked touched, because that is exactly what these are: an explicit size for THIS stock, chosen by
        // the operator clicking Apply. Same reasoning as CopyFromStock_Click, which sets it for the same
        // reason. A no-op when the values already agree, so merely visiting the tab never sets the flag.
        private void ReloadStockSizeFromSection()
        {
            var s = Section;
            if (s == null || s.Width <= 0d || s.Height <= 0d)
                return;

            if (Math.Abs(fldWidth.Value - s.Width) < StockMatchToleranceMm &&
                Math.Abs(fldHeight.Value - s.Height) < StockMatchToleranceMm &&
                Math.Abs(fldThickness.Value - s.Thickness) < StockMatchToleranceMm)
                return;

            loadingInputs = true;
            try
            {
                fldWidth.Value = s.Width;
                fldHeight.Value = s.Height;
                fldThickness.Value = s.Thickness;
                UpdateThicknessWarning();
            }
            finally
            {
                loadingInputs = false;
            }
            sizeFieldsTouched = true;
        }

        private void CheckStockAgainstProgram()
        {
            if (btnCopyFromStock == null)
                return;

            var stock = CNC.Controls.ProgramView.LoadedJob?.DeclaredStock;
            if (stock == null)
            {
                btnCopyFromStock.Visibility = Visibility.Collapsed;
                return;
            }

            bool matches = Math.Abs(fldWidth.Value - stock.Value.X) < StockMatchToleranceMm &&
                           Math.Abs(fldHeight.Value - stock.Value.Y) < StockMatchToleranceMm &&
                           Math.Abs(fldThickness.Value - stock.Value.Z) < StockMatchToleranceMm;
            btnCopyFromStock.Visibility = matches ? Visibility.Collapsed : Visibility.Visible;
        }

        private void CopyFromStock_Click(object sender, RoutedEventArgs e)
        {
            var stock = CNC.Controls.ProgramView.LoadedJob?.DeclaredStock;
            if (stock == null)
                return;

            loadingInputs = true;   // these three ARE explicit values (from the program), not a silent restore -
            try                     // suppress MarkSizeFieldsTouched's per-field firing so we can set it once below
            {
                fldWidth.Value = stock.Value.X;
                fldHeight.Value = stock.Value.Y;
                fldThickness.Value = stock.Value.Z;
                UpdateThicknessWarning();
            }
            finally
            {
                loadingInputs = false;
            }
            sizeFieldsTouched = true;
            btnCopyFromStock.Visibility = Visibility.Collapsed;
            if (model != null)
                model.Message = "Stock size copied from the program's (STOCK) comment.";
        }

        // The pcorner probe macro assumes stock <= 1 in (25.4 mm) to start its top probe
        // just above a 1 in top for speed - taller stock would be missed. Flag it when the Z estimate exceeds that.
        private const double MaxStockThicknessMm = 25.4d;

        // How far below the operator's G28 park a Dynamic Rectangle pick may seek for the stock top. Same
        // 12 mm Fixture Test position uses, and for the same reason: a dead or mis-wired probe alarms after
        // a few millimetres instead of driving to a deep machine target. See the Rectangle branch in
        // BuildDynamicProbeProgram.
        private const double DynamicSearchDepthMm = 12d;

        // How far in from a corner reference the stock top is probed. A 3D probe has to keep its body off the
        // corner. A touch plate has no body, but the touch must land on the plate: 15 mm is the middle of a
        // plate that covers 30 mm of stock, so a size estimate may be off by nearly that much either way.
        private static double TopProbeInset(ProbeDefinition p, bool touchPlate)
        {
            return touchPlate ? 15d : p.MinStandoff + 9d;
        }

        private void UpdateThicknessWarning()
        {
            if (txtThickWarn != null)
                txtThickWarn.Visibility = fldThickness.Value > MaxStockThicknessMm ? Visibility.Visible : Visibility.Collapsed;
        }

        // The width/height fields are the actual size when not measuring; when Measure is on they are only a
        // conservative estimate pcorner uses to place the far-corner probes (must be a few mm oversize).
        // Exception: the Machinist Vise's entered sizes are ALWAYS exact (precision machinist stock, not an
        // estimate to buffer against - see BuildViseProgram's own comment on this), regardless of Measure.
        private void UpdateSizeHint()
        {
            if (txtSizeHint == null)
                return;

            bool isVise = SelectedFixture != null && SelectedFixture.Kind == FixtureKind.MachinistVise;
            // "Stock size is exact" (chkExactSize) only means anything, and is only shown, while Measure is also checked
            // (see its XAML Visibility binding) - same "the entered numbers ARE the true size, not a
            // conservative buffer" case the vise is always in, just opt-in per run instead of per fixture kind.
            bool isExact = !isVise && chkMeasure.IsChecked == true && chkExactSize.IsChecked == true;

            if (isVise)
            {
                fldWidth.Label = "Exact width (X):";
                fldHeight.Label = "Exact height (Y):";
                fldThickness.Label = "Exact thickness (Z):";
                txtSizeHint.Text = "Sizes should be exact.";
            }
            else if (isExact)
            {
                fldWidth.Label = "Width (X):";
                fldHeight.Label = "Height (Y):";
                fldThickness.Label = "Thickness (Z):";
                txtSizeHint.Text = "Exact size - corners 2-4 probe close to their computed true position instead of a conservative estimate. Only enable if you trust these numbers; a wrong size can miss the stock.";
            }
            else
            {
                // Without Measure nothing is estimated: these numbers are the stock.
                bool estimate = chkMeasure.IsChecked == true;
                fldWidth.Label = estimate ? "Est. width (X):" : "Width (X):";
                fldHeight.Label = estimate ? "Est. height (Y):" : "Height (Y):";
                fldThickness.Label = estimate ? "Est. thickness (Z):" : "Thickness (Z):";
                txtSizeHint.Text = chkMeasure.IsChecked == true
                    ? "Estimate only - make it a few mm larger than actual so the far-corner probes land just outside the stock. Probing measures the true size."
                    : "Actual stock size.";
            }
        }

        // The configured 3D probe supplies the tip radius and the search/latch feeds the program needs.
        // Null when none is defined.
        private ProbeDefinition ThreeDProbe()
        {
            return ProbeDefinitions.Items.FirstOrDefault(p => p.ProbeType == ProbeType.ThreeDProbe);
        }

        // Touch plate: probes by electrical continuity (same physical probe input as the 3D probe - see
        // pcorner.macro's _ls_mode). ProbeDiameter here is the "fallback diameter" field (whatever bit/dowel
        // is actually in the collet for THIS Start Job run) - unlike the general Probing tab, Start Job does
        // not read the loaded program's own (TOOL T=n D=..) comment, since Start Job typically runs before a
        // job is loaded. Null when none is defined.
        // CORNER-capable only. Everything Setup does with a plate registers it against the stock's corner,
        // and a flat Z-only plate has no edges to register with - offering one here would send the macro
        // down the side of the stock waiting for a touch that cannot happen. See ProbeDefinition.CanProbeCorner.
        private ProbeDefinition TouchPlateProbe()
        {
            return ProbeDefinitions.Items.FirstOrDefault(p => p.ProbeType == ProbeType.TouchPlate && p.CanProbeCorner);
        }

        // Any touch plate at all, corner-capable or not - so a refusal can tell "you have no plate" from
        // "the plate you have only does Z", which are different problems with different answers.
        private ProbeDefinition AnyTouchPlate()
        {
            return ProbeDefinitions.Items.FirstOrDefault(p => p.ProbeType == ProbeType.TouchPlate);
        }

        // Touch plate diameter: prefer the loaded program's own (TOOL T=n D=...) comment for the CURRENTLY
        // loaded tool (GCodeProgramComments.DiameterFor, same source ProbingViewModel.SelectedProbe already
        // uses for the general Probing tab) over the probe definition's fallback field. There's no firmware
        // tool table here (N_TOOLS=0), so the program's own comments are the only live source of "what's
        // actually in the collet"; falls back when no program is loaded yet or its comments don't mention
        // this tool number.
        private double ActiveOrFallbackProbeDiameter(ProbeDefinition p)
        {
            if (model != null && model.Tool != GrblConstants.NO_TOOL && int.TryParse(model.Tool, out int currentTool))
            {
                double? live = GCodeProgramComments.DiameterFor(currentTool);
                if (live.HasValue)
                    return live.Value;
            }
            return p.ProbeDiameter;
        }

        // The probe definition Generate should actually use, per the Probe: radio selection.
        private ProbeDefinition ActiveProbe()
        {
            return IsTouchPlate ? TouchPlateProbe() : ThreeDProbe();
        }

        // Touch Plate is only selectable when a touch-plate probe is actually defined (same rule the 3D probe
        // already follows) - fall back to 3D Probe if the definition disappears (library edited) while it was
        // selected, rather than leave a disabled-but-selected combo item. Enable Generate only when the
        // CURRENTLY SELECTED probe type is defined; otherwise show the "define a probe" hint.
        private void UpdateProbeWarning()
        {
            bool touchAvailable = TouchPlateProbe() != null;
            cbiProbeTouch.IsEnabled = touchAvailable;
            if (!touchAvailable && IsTouchPlate)
                IsTouchPlate = false;

            bool ok = ActiveProbe() != null;
            if (isActiveTab)
            {
                MacroProcessor.IsGenerateReady = ok;
                // After the gate, never before: setting it ready clears the reason (see MacroProcessor).
                // Same text txtNoProbe carries, so the button and the panel cannot say different things.
                if (!ok)
                    MacroProcessor.GenerateBlockedReason = IsTouchPlate
                        ? (AnyTouchPlate() != null
                            // Naming the real obstacle. "No touch plate is defined" in front of an operator
                            // looking at their touch plate in the list reads as a bug in the app.
                            ? "Your touch plate is set to Z only, and Setup has to find a corner - use a plate with two lips, or correct its type in Machine Setup > Probe definitions."
                            : "No touch plate is defined - add one in Machine Setup > Probe definitions.")
                        : "No 3D probe is defined - add one in Machine Setup > Probe definitions.";
            }
            txtNoProbe.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;

            UpdateMeasureAvailability();
        }

        // A separate touch plate against non-conductive stock only closes the circuit at the plate itself, in
        // theory - the stock's own edges never trigger it, so the edge probing Measure depends on shouldn't
        // work. Left EXPOSED rather than disabled/forced off (2026-07-27, user request) to actually try it on
        // real hardware and see how it behaves, rather than assume the theoretical limitation in software.
        private void UpdateMeasureAvailability()
        {
            bool touchNonConductive = IsTouchPlate && !StockConductive;
            chkMeasure.ToolTip = touchNonConductive
                ? "Touch Plate probing on non-conductive stock: in theory the plate closes the circuit itself, so the stock's edges may never trigger it - try it and see. Switch to 3D Probe, or pick a conductive Material (Aluminum/Brass/Steel) if the stock is touched directly, if it doesn't work."
                : "Probe all four corners to measure the true stock size and skew. When off, the width/height above are used as-is and only the front-left origin (and optional TLO reference) is set.";
        }

        // (Re)load the fixture library into the dropdown, preserving the current selection by name - falling
        // back to the persisted selection (StartJobConfig, see LoadInputs/SaveInputs) when nothing is
        // currently selected, i.e. on the very first activation each session. Fixtures are DEFINED (including
        // their position) in Machine Setup > Fixture definitions - Start Job only selects one, and only lists
        // ones with a VALIDATED position: "Test position" (FixtureEditDialog) has actually run the real
        // spoilboard probe search and the controller didn't alarm. A merely-captured-but-untested position is
        // exactly what caused an Alarm:5 probe fail mid-Start-Job (the 12 mm search cap missed because the
        // saved Z was too far above the spoilboard) - offering it here just invites repeating that instead of
        // validating it in Machine Setup first.
        // Synthetic "fixture" for the raw firmware G28 stored position - never added to Fixtures.Items/App.config,
        // just an always-available dropdown entry that recreates the ORIGINAL pre-Fixture-library Start Job
        // behavior: a loose DISCOVER-mode probe of corner 1 anchored at G28 (read live from the controller at
        // run-time - #5161/#5162/#5163 - never known to ioSender at generate-time, unlike a real Fixture's cached
        // Coords/CornerOffsetX/Y/SpoilboardZ), then everything downstream (corners 2-4, Measure, rotation, TLO
        // ref, origin) runs exactly like a real Corner Fence fixture - it only ever consumes corner 1's OUTPUT
        // (c1x/c1y/c1z), not how it was obtained. Identified by REFERENCE equality (IsG28), not a name/Kind
        // match, so a user-named fixture happening to also be called "G28" can never collide with this.
        // PositionValidated=true so it clears Generate_Click's own "fx.PositionValidated" gate below - it's not
        // a REAL validated position (there is none to validate - see the class comment), just enough to make
        // this synthetic entry behave like a normal selectable fixture. Whether G28 itself is actually set is
        // checked separately, explicitly, in Generate_Click (jog-and-confirm dialog), not via this flag.
        private static readonly Fixture G28Fixture = new Fixture { Name = "Dynamic", Kind = FixtureKind.CornerFence, PositionValidated = true };
        private static bool IsG28(Fixture fx) { return ReferenceEquals(fx, G28Fixture); }

        private void RefreshFixtures()
        {
            string current = SelectedFixture?.Name;
            if (string.IsNullOrEmpty(current))
                current = Section?.Fixture;
            var items = Fixtures.Items.Where(f => f.PositionValidated).ToList();
            items.Add(G28Fixture);   // always available - synthetic, not a saved/validated fixture (see its own comment)
            cbxFixture.ItemsSource = items;
            if (!string.IsNullOrEmpty(current))
                cbxFixture.SelectedItem = items.FirstOrDefault(f => f.Name == current);
        }

        private Fixture SelectedFixture { get { return cbxFixture.SelectedItem as Fixture; } }

        // Gate Generate on a fixture being selected, its kind having a working macro, AND the controller not
        // being in Alarm (a leftover alarm from a prior failed probe silently swallows the G30 park move -
        // MBOX prompts show regardless of controller state, so that looked like "prompts but doesn't move").
        // Also hides Measure/Rotate for a kind that doesn't probe edges (nothing to measure - see the
        // Machinist Vise design note in BuildProgram). The dropdown only lists validated fixtures
        // (RefreshFixtures), so there is no separate "no position" case to gate on here.
        private void UpdateFixtureWarning()
        {
            var fx = SelectedFixture;
            bool noFixtures = (cbxFixture.ItemsSource as List<Fixture>)?.Count == 0;
            bool implemented = fx != null && fx.Implemented;
            bool notAlarmed = model != null && model.GrblState.State != GrblStates.Alarm;
            bool ok = fx != null && implemented && notAlarmed;

            txtNoFixture.Visibility = noFixtures ? Visibility.Visible : Visibility.Collapsed;
            txtFixtureWarning.Visibility = (fx != null && !implemented) ? Visibility.Visible : Visibility.Collapsed;
            if (isActiveTab)
            {
                MacroProcessor.IsGenerateReady = ok && ActiveProbe() != null;
                // After the gate, never before: setting it ready clears the reason (see MacroProcessor).
                // Ordered by what the operator has to go and do first, most specific complaint winning.
                if (!MacroProcessor.IsGenerateReady)
                    MacroProcessor.GenerateBlockedReason =
                          noFixtures ? "No fixtures are defined - add one in Machine Setup > Fixture definitions."
                        : fx == null ? "Select a fixture to hold the stock."
                        : !implemented ? "This fixture kind is not supported for probing yet - choose another."
                        : !notAlarmed ? "The controller is in alarm - unlock or home it before generating."
                        : "No probe is defined - add one in Machine Setup > Probe definitions.";
            }

            bool showMeasure = fx == null || FixtureKinds.CanMeasure(fx.Kind);
            chkMeasure.Visibility = showMeasure ? Visibility.Visible : Visibility.Collapsed;
            // Rotation (skew correction) needs a REAL 4th corner to check the stock is actually square - a
            // vise's partial measure never gets one (corner 1's Y is an estimate, never face-probed - see
            // BuildViseProgram's measure block), so rotate stays gated on the full-4-corner kinds only.
            bool showRotate = (fx == null || FixtureKinds.ProbesEdges(fx.Kind)) && GrblInfo.RotationSupported;
            chkRotate.Visibility = showRotate ? Visibility.Visible : Visibility.Collapsed;

            // Every field below (size, units, probe type, set-origin WCS, measure/rotate/exact-size/TLO-ref,
            // Safe Z delta) describes something meaningless before a fixture is even chosen - its saved
            // reference is what the generated program probes from. Gated as ONE block per panel
            // (pnlSetupGated/pnlStock/pnlActions, see the XAML - split across the Setup/Stock/Actions
            // groupboxes now, so the 3 panel roots are set together here instead of 1) rather than
            // field-by-field: individually gating only size/units/spacer used to leave the rest (Probe type,
            // Set origin, Measure, Rotate, TLO ref, Safe Z delta) fully interactive with no fixture selected -
            // confusing (some fields greyed, some not, for no visible reason) and easy to forget when adding
            // a new field. A disabled ancestor overrides each control's own IsEnabled/binding (e.g. Rotate's
            // own chkMeasure-driven binding), so this doesn't fight them.
            bool fixtureChosen = fx != null;
            pnlSetupGated.IsEnabled = pnlStock.IsEnabled = pnlActions.IsEnabled = fixtureChosen;
            fldSpacer.Visibility = fixtureChosen ? Visibility.Visible : Visibility.Collapsed;

            // The Geometry panel (External/Internal + Is Circle + the embedded edge/corner picker) only makes
            // sense for the synthetic "Dynamic" fixture - real fixtures have a saved, validated position and
            // always probe their own fixed corner.
            grpGeometry.Visibility = IsG28(fx) ? Visibility.Visible : Visibility.Collapsed;
            if (IsG28(fx))
            {
                EnsureGeometryVm();
                UpdateGeometryPanel();
            }
            else
            {
                dynamicProbePoint = ProbePoint.OutsideCorner;
                dynamicIndex = 0;
            }

            UpdateDrawing();   // origin-corner marker (+ jaws for a vise) tracks the selected fixture's kind
        }

        private static readonly string[] CornerNames = { "front-left", "front-right", "back-left", "back-right" };
        private static readonly string[] EdgeNames = { "front", "right", "back", "left" };

        // Lazily create the ProbingViewModel that drives the embedded picker grids' ProbeEdge selection (see
        // geometryVm's own comment) - needs the live GrblViewModel, which isn't set until Activate/DataContext.
        private void EnsureGeometryVm()
        {
            if (geometryVm == null && model != null)
            {
                geometryVm = new ProbingViewModel(model);
                pnlEdgePickerExt.DataContext = pnlEdgePickerInt.DataContext = geometryVm;
                if (pendingGeomProbeEdge != null)
                {
                    Edge edge;
                    if (Enum.TryParse(pendingGeomProbeEdge, out edge))
                        geometryVm.ProbeEdge = edge;
                    pendingGeomProbeEdge = null;
                }
            }
        }

        // Shows the right picker (External/Internal edge-corner grid, or the Is-Circle center preview) and
        // recomputes dynamicProbePoint/dynamicIndex from the current External/Internal/Is-Circle/ProbeEdge
        // state. Called whenever any of those change, and once more from Generate_Click right before building
        // the program (so a picker-grid click that never fired a redraw still counts).
        private void UpdateGeometryPanel()
        {
            bool isCircle = chkIsCircle.IsChecked == true;
            bool internalMode = rbGeomInternal.IsChecked == true;

            // Touch Plate probing of internal (hole) geometry, or an external circle, normally needs conductive
            // stock touched directly - a standard flat plate can't reach inside a hole or wrap a curved surface.
            // Warning only (not a hard block, 2026-07-31 user decision): a custom plate shaped to reach the
            // probe point can still make it work on non-conductive stock.
            txtGeomConductiveWarn.Visibility = IsTouchPlate && !StockConductive && (internalMode || isCircle)
                ? Visibility.Visible : Visibility.Collapsed;

            pnlEdgePickerExt.Visibility = !isCircle && !internalMode ? Visibility.Visible : Visibility.Collapsed;
            pnlEdgePickerInt.Visibility = !isCircle && internalMode ? Visibility.Visible : Visibility.Collapsed;
            pnlCenterPreview.Visibility = isCircle ? Visibility.Visible : Visibility.Collapsed;
            imgCenterPreview.Visibility = isCircle ? Visibility.Visible : Visibility.Collapsed;
            xmarkCenter.Visibility = imgCenterPreview.Visibility;
            // Hidden (not Collapsed) when off - keeps its row's space reserved so the panel's total height
            // never changes when Is Circle is toggled, matching the picker frame's own now-constant size.
            fldCenterPasses.Visibility = isCircle ? Visibility.Visible : Visibility.Hidden;
            if (isCircle)
                imgCenterPreview.Source = new BitmapImage(new Uri(
                    "pack://application:,,,/CNC.Controls.Probing;component/Resources/" + (internalMode ? "centerI.png" : "CenterO.png")));

            UpdateDynamicSelectionFromGeometry();
        }

        // Derives dynamicProbePoint/dynamicIndex from the Geometry panel: Is Circle picks Center outright
        // (External/Internal alone says solid-boss vs hole - see BuildDynamicProbeProgram); otherwise the
        // embedded picker grid's ProbeEdge value says which corner/edge, and External/Internal says
        // outside-vs-inside. Letter mapping matches the reused images (EdgeFinderControl.xaml.cs's own
        // diagram comment): FL=A, FR=B, BL=D, BR=C; edges AB=front, BC=right, CD=back, AD=left. ProbeEdge
        // defaulting to None (nothing clicked yet) falls back to the FL corner - the same default the
        // classic (non-Dynamic-pick) Start Job flow already assumes.
        private void UpdateDynamicSelectionFromGeometry()
        {
            bool internalMode = rbGeomInternal.IsChecked == true;
            if (chkIsCircle.IsChecked == true)
            {
                dynamicProbePoint = ProbePoint.Center;
                dynamicIndex = 0;
                return;
            }

            var edge = geometryVm?.ProbeEdge ?? Edge.None;
            int idx; bool isCorner;
            switch (edge)
            {
                case Edge.A: idx = 0; isCorner = true; break;
                case Edge.B: idx = 1; isCorner = true; break;
                case Edge.D: idx = 2; isCorner = true; break;
                case Edge.C: idx = 3; isCorner = true; break;
                case Edge.AB: idx = 0; isCorner = false; break;
                case Edge.CB: idx = 1; isCorner = false; break;
                case Edge.CD: idx = 2; isCorner = false; break;
                case Edge.AD: idx = 3; isCorner = false; break;
                default: idx = 0; isCorner = true; break;
            }
            dynamicProbePoint = isCorner
                ? (internalMode ? ProbePoint.InsideCorner : ProbePoint.OutsideCorner)
                : (internalMode ? ProbePoint.InsideEdge : ProbePoint.OutsideEdge);
            dynamicIndex = idx;
        }

        private void cbxFixture_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateFixtureWarning();
            UpdateSizeHint();   // vise sizes are exact, unlike every other fixture kind - see UpdateSizeHint
            InputChanged();
        }

        private void InputChanged()
        {
            InvalidateProgram();
            UpdateDrawing();
        }

        // Drop the generated program; Cycle Start (which runs the active program) rebuilds it via Run_Click.
        // Also registered as MacroProcessor.DiscardGenerated (see Activate) - called there too, right after a
        // clean run finishes, so the Run bar reverts to "Generate" for the next job rather than re-running
        // a stale program. Only touch the shared static while the run bar is actually OURS (see OwnsRunBar -
        // focused, or handed off to the Job tab at Generate) - an input change firing after the tab was left
        // for good, or a discard call that raced a tab switch, must not stomp whichever OTHER
        // Generate-capable tab is now active.
        private void InvalidateProgram()
        {
            program = string.Empty;
            ReleaseBorrowedProgram();
            if (OwnsRunBar)
                MacroProcessor.IsProgramGenerated = false;
            // The Run bar reverting to "Generate" (above) isn't enough on its own - the overlay's own
            // ProgramView was still showing the now-stale g-code text (Activate(false), leaving the tab
            // entirely, was the only path that ever disconnected it). Confirmed on real hardware: editing an
            // input after Generate correctly flipped the button back, but the displayed program never changed.
            programView?.Disconnect();
        }

        // Generate's tail: make the program the loaded job and take the operator to the Job tab to look at
        // it, with the run bar still pointing back here. Called AFTER the MacroProcessor registration in
        // Generate_Click - the tab switch runs Activate(false) synchronously (WPF tab selection is not
        // deferred), so anything written after it would be writing to a tab that has already deactivated.
        private void HandOffToJobTab(string name)
        {
            // No tab seam wired (headless/degenerate host): stay exactly as before - the program lives in
            // this tab's own preview and Run does the switching, if anything switches at all.
            if (model == null || string.IsNullOrWhiteSpace(program) || MacroProcessor.SwitchToTab == null)
                return;

            // Set FIRST, before the shared helper's tab switch: Activate(false) fires synchronously inside
            // it and reads this to know the deactivation is OUR handoff and not a real tab-leave.
            handedToJobTab = true;

            // The capture-before-the-switch, the guarded push, the load, the dry-run re-arm and the terminal
            // watcher are all MacroProcessor.HandOffToJobTab now, shared with the other four Generate-first
            // tabs. The one thing that stays here is the sentence above: this tab is the only one that keeps
            // owning the run bar across its own deactivation.
            MacroProcessor.HandOffToJobTab(model, name, program, ViewType.StartJob, onHandoffEnd: EndHandoff);
        }

        // Hand the previous job back. Everything that DROPS the generated program without running it - an
        // input edit, leaving this tab for somewhere other than the Job tab - has to do this, or the pushed
        // snapshot is stranded and the Job tab keeps showing a program nothing will ever run.
        //
        // The body is MacroProcessor.ReleaseHandoff now - this method is its call site, kept because the
        // name says what dropping the program MEANS here. Its guards came from this copy: the loaded job is
        // the test rather than the flag (the run watcher may have popped already), and a run in flight owns
        // the pop outright. (One case is still not covered, the same one Work Order accepts: generate, then
        // wander off to a third tab from the Job tab. This view's Activate(false) already ran, so nothing
        // here fires and the slot is left unconsumed. The alternative - popping a program out from under a
        // run someone may be about to start - is worse.)
        private void ReleaseBorrowedProgram()
        {
            MacroProcessor.ReleaseHandoff(model);
        }

        // The handoff is over (the run reached its terminal, finished or stopped): stop owning the run bar
        // so the Job tab goes back to being about the Job tab's own program. This is the teardown
        // Activate(false) deliberately skipped - deferring it to here is the entire point of OwnsRunBar.
        private void EndHandoff()
        {
            if (!handedToJobTab)
                return;
            handedToJobTab = false;
            if (!isActiveTab)
                // keepProgram: a CLEAN finish has already dropped it (the watcher calls DiscardGenerated
                // before this), so the only program still standing here is one whose run was stopped,
                // halted or alarmed - and MacroProcessor.Run's deliberate polarity is that those stay, so
                // the operator can come back to Setup and re-run the same program rather than rebuild it.
                ReleaseRunBar(keepProgram: true);
        }

        // The shared MacroProcessor registration this tab holds while it owns the run bar. Factored out of
        // Activate(false) because the handoff defers it (see EndHandoff) rather than skipping it forever.
        private void ReleaseRunBar(bool keepProgram = false)
        {
            MacroProcessor.ActiveRun = null;
            MacroProcessor.SupportsGenerateMode = false;
            MacroProcessor.ActiveGenerate = null;
            MacroProcessor.DiscardGenerated = null;
            MacroProcessor.SupportsGenerateAndRun = false;
            MacroProcessor.ActiveGenerateAndRun = null;
            // Discard the generated program on tab-leave too (not just after a run finishes - see
            // InvalidateProgram's own comment) - so the tab is always back at "Generate" next time it's
            // focused. Not routed through InvalidateProgram() itself: its OwnsRunBar guard would block the
            // MacroProcessor.IsProgramGenerated write, since ownership has just been given up - but this IS
            // the moment that write belongs.
            MacroProcessor.IsProgramGenerated = false;
            if (!keepProgram)
                program = string.Empty;
            ReleaseBorrowedProgram();
            programView?.Disconnect();                     // active program follows the focused tab
        }

        private void DrawingHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateDrawing();
        }

        #region ICNCView

        public ViewType ViewType { get { return ViewType.StartJob; } }
        public bool CanEnable { get { return true; } }

        public void Activate(bool activate, ViewType chgMode)
        {
            isActiveTab = activate;
            if (activate)
            {
                // Back in front - the run bar is ours the ordinary way again, so the deferred teardown
                // (EndHandoff) has nothing left to defer. Any program handed to the Job tab stays loaded
                // there; only dropping it releases it (ReleaseBorrowedProgram).
                handedToJobTab = false;
                if (model == null)
                    model = DataContext as GrblViewModel;
                if (!loaded) { LoadInputs(); loaded = true; }   // restore the last estimate/options
                // Material is now editable on the Work Order tab too (one shared value, two editors). This
                // tab loads its inputs ONCE and then rebuilds StartJobConfig.Section wholesale from its own
                // controls in SaveInputs on the way out - so without re-reading it here, merely visiting and
                // leaving Setup would write the stale combo value back over an edit made in Work Order.
                cbxMaterial.SelectedItem = cbxMaterial.Items.Cast<string>().FirstOrDefault(m => m == (Section?.Material ?? string.Empty));
                ReloadStockSizeFromSection();
                CheckStockAgainstProgram();
                RefreshFixtures();
                UpdateSizeHint();
                Subscribe(true);
                RefreshCapabilities();   // EXPR / probe / rotation / ATC gating - refreshed again on connect (see Model_PropertyChanged)
                UpdateDrawing();
                // Deferred so the tab actually finishes rendering before a popup can appear on top of it -
                // see CheckReadiness's own comment for what this covers and why it lives here, not the
                // startup gate.
                Dispatcher.BeginInvoke((System.Action)CheckReadiness, System.Windows.Threading.DispatcherPriority.Background);
                if (!string.IsNullOrEmpty(program))
                {
                    EnsureProgramView();
                    programView.SetProgramText(program);
                    programView.Connect();     // Load Stock's OWN view (titled "Load Stock") shows in the overlay
                }
                MacroProcessor.ActiveRun = () => Run_Click(null, null);            // Cycle Start runs it

                // Generate-mode registration (see MacroProcessor's own comments): the Run bar itself reads
                // "Generate" until this tab has built its program, then "Run" - no standalone Generate button
                // of this tab's own any more. IsProgramGenerated picks up whatever 'program' already holds
                // (e.g. reactivating this tab after a run elsewhere without an intervening input change).
                MacroProcessor.SupportsGenerateMode = true;
                MacroProcessor.ActiveGenerate = () => Generate_Click(null, null);
                MacroProcessor.DiscardGenerated = InvalidateProgram;
                MacroProcessor.IsProgramGenerated = !string.IsNullOrEmpty(program);
                // "Generate and Run" mode-dropdown entry (see MacroProcessor's own comment) - Start Job's own
                // routine confirms (the "carried over" size dialog) plus the generated program's (MBOX)
                // probe-install prompts otherwise add up to 3 clicks every single run.
                MacroProcessor.SupportsGenerateAndRun = true;
                MacroProcessor.ActiveGenerateAndRun = GenerateAndRun;
                UpdateFixtureWarning();   // also (re)establishes MacroProcessor.IsGenerateReady for the bar
            }
            else
            {
                SaveInputs();
                if (handedToJobTab)
                {
                    // This deactivation is OUR OWN handoff (Generate just moved the operator to the Job tab
                    // to look at the program it loaded there), not a real tab-leave. Releasing the run bar
                    // here would land them on the Job tab holding a Setup program with no way to start it
                    // as a Setup run - no confirm, no EXPR gate, no macro-arm, no height-map continuation.
                    // The teardown below is deferred to the run's terminal instead (EndHandoff).
                    // The preview overlay still goes: the Job tab's own docked list is the display now.
                    programView?.Disconnect();
                    DebugLog.Write("run", "StartJobView: deactivating for the Generate handoff - keeping the run bar");
                }
                else
                    ReleaseRunBar();
                // Stay subscribed when deactivated: keep parsing the (PRINT PC OUT / LS_X/Y) result messages so
                // the corners populate and the results popup is raised even if the tab is left mid-run. The
                // handler only reacts to our own messages, so it's a no-op otherwise.
            }
        }

        public void CloseFile() { }

        public void Setup(UIViewModel model, AppConfig profile) { }

        #endregion

        private void Subscribe(bool on)
        {
            if (model == null || on == subscribed)
                return;
            if (on)
                model.PropertyChanged += Model_PropertyChanged;
            else
                model.PropertyChanged -= Model_PropertyChanged;
            subscribed = on;
        }

        // Phase C: pull our (PRINT, LS_X=.. / LS_Y=..) lines out of the controller's console messages and
        // surface the measured size in the tab. Controller print/debug comments arrive as Message updates.
        private void Model_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Re-gate Generate live: entering/leaving Alarm should enable/disable it without waiting for the
            // fixture selection to change (see UpdateFixtureWarning).
            //
            // RefreshCapabilities, not UpdateFixtureWarning alone: the capability warnings depend on $I, which
            // is parsed AFTER connect, so they have to be recomputed when the controller answers. That is what
            // RefreshCapabilities' own comment has always said happens "on connect (see Model_PropertyChanged)"
            // - but this handler only ever refreshed the fixture warning, so it never did. The EXPR warning was
            // therefore computed once on Activate and frozen: a controller connected later, or reconnected
            // after a handshake that missed $I, kept being told its firmware lacks expression support while the
            // tab happily generated and ran the program. Observed 2026-08-12 - the warning outlived the
            // reconnect that fixed it. A comment describing a refresh is not a refresh.
            if (e.PropertyName == nameof(GrblViewModel.GrblState))
                RefreshCapabilities();

            if (e.PropertyName != nameof(GrblViewModel.Message))
                return;

            if (!ReferenceEquals(_activeRunner, this))
                return;

            string msg = model.Message;
            if (string.IsNullOrEmpty(msg))
                return;

            bool hit = false;
            foreach (Match m in rxResult.Matches(msg))
            {
                if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    if (m.Groups[1].Value.ToUpperInvariant() == "X")
                        measuredX = v;
                    else
                        measuredY = v;
                    hit = true;
                }
            }

            foreach (Match m in rxCorner.Matches(msg))
            {
                int c = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (c >= 1 && c <= 4 &&
                    double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                    double.TryParse(m.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                {
                    cornerX[c] = x; cornerY[c] = y; cornerZ[c] = z;
                    hit = true;
                }
            }

            var ms = rxSpoil.Match(msg);
            if (ms.Success && double.TryParse(ms.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zs))
            {
                spoilZ = zs;
                hit = true;
            }

            foreach (Match m in rxViseCornerZ.Matches(msg))
            {
                int c = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                {
                    cornerZ[c] = z;
                    hit = true;
                }
            }

            // X only (never Y) for corners 1/3 - Has(c) still requires both, so this never fools the
            // full-quad gates (measured/skew/diagonal) that assume Corner Fence's 4-point geometry.
            foreach (Match m in rxViseCornerX.Matches(msg))
            {
                int c = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x))
                {
                    cornerX[c] = x;
                    hit = true;
                }
            }

            var msk = rxViseSkew.Match(msg);
            if (msk.Success && double.TryParse(msk.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double skew))
            {
                viseLeftEdgeSkewDeg = skew;
                hit = true;
            }

            var mcz = rxViseCenterZ.Match(msg);
            if (mcz.Success && double.TryParse(mcz.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vcz))
            {
                viseCenterZ = vcz;
                hit = true;
            }

            if (hit)
                Dispatcher.BeginInvoke(new System.Action(ShowResult));
        }

        // Clear measured size + per-corner data for a fresh run, then refresh the readout.
        private void ResetResults()
        {
            measuredX = measuredY = spoilZ = viseLeftEdgeSkewDeg = viseCenterZ = null;
            for (int i = 0; i < cornerX.Length; i++)
                cornerX[i] = cornerY[i] = cornerZ[i] = null;
            measuredRestoredUtc = null;   // whatever lands next is this session's, not a restored one
            sizeWarningShown = false;
            ShowResult();
        }

        // -1 is a real answer ("use whatever is in the spindle"), so "never chosen" needs a value of its own -
        // otherwise the sharpest-V-bit default would fight the operator every time they picked (none).
        private const int VerifyToolNone = -1;
        private const int VerifyToolUnset = int.MinValue;

        // ComboBox items. CustomTool's Id/Name are FIELDS and WPF binds PROPERTIES, so the list has to be
        // projected onto something with real properties or every row renders blank - see the note where it is
        // built. Label carries the angle because the tool names do not reliably match the angle recorded.
        private class VerifyToolItem
        {
            public int Id { get; set; }
            public string Label { get; set; }
            public double AngleDeg { get; set; }
        }

        // Set by LoadInputs, consumed by the first RefreshVerifyTouchAvailability that builds the combo.
        private int? pendingVerifyToolId;

        private void VerifyTool_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!loadingInputs)
                SaveInputs();
        }

        // The V-bit the fly-over should change to, or null for "(none)" / a stale id whose tool has since been
        // deleted from the table. Resolved through CustomTools.Find rather than trusting the combo's own item,
        // so a tool edited while the panel was open cannot emit an M6 for something that no longer exists.
        private CustomTool VerifyFlyoverTool()
        {
            int id = (cbxVerifyTool?.SelectedValue as int?) ?? VerifyToolNone;
            return id < 0 ? null : CustomTools.Find(id);
        }

        // When the restored measurement was taken, or null if this session measured it (or never has). Drives
        // the "from <date>" line on the readout - see BuildResultText.
        private DateTime? measuredRestoredUtc;

        // Whatever MeasuredResult held when this session loaded, kept verbatim - INCLUDING a string that failed
        // to parse. It is what SerializeMeasured hands back when this session has no complete measurement of its
        // own, and without it a save is destructive:
        //
        //   a restore that fails -> no corners in this session -> SaveInputs serialises "nothing" -> the stored
        //   measurement is overwritten with empty, and the data the restore failed to read is now GONE.
        //
        // Which is exactly what happened on 2026-09-16: an off-by-one in the parser cost the measurement itself,
        // so the fixed build had nothing left to load and looked like it had failed too. A reader must never be
        // able to destroy what it could not read. The same applies with no bug at all - any session that simply
        // has not measured yet would otherwise wipe the last one on exit.
        private string savedMeasuredResult = string.Empty;

        // Machine coordinates, invariant culture, round-tripped as-is. See StartJobSettings.MeasuredResult for
        // the format. A partial measure is not a frame, so it is not saved - but neither does it erase one.
        private string SerializeMeasured()
        {
            if (!(Has(1) && Has(2) && Has(3) && Has(4)))
                return savedMeasuredResult;

            Func<double?, string> f = v => v.HasValue
                ? v.Value.ToString("0.#####", CultureInfo.InvariantCulture) : string.Empty;

            var sb = new StringBuilder();
            sb.Append("v1|")
              .Append((measuredRestoredUtc ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture)).Append('|')
              .Append((cbxWcs.SelectedIndex + 1).ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(f(measuredX)).Append('|').Append(f(measuredY)).Append('|').Append(f(spoilZ));
            for (int c = 1; c <= 4; c++)
                sb.Append('|').Append(f(cornerX[c])).Append(',').Append(f(cornerY[c])).Append(',').Append(f(cornerZ[c]));
            savedMeasuredResult = sb.ToString();   // this IS the stored measurement now - keep the two in step
            return savedMeasuredResult;
        }

        // Restore a saved measurement. Anything unexpected restores NOTHING rather than a partial frame: these
        // corners are what Verify skew writes a WCS origin and rotation from, so half of them is worse than none.
        private void RestoreMeasured(string saved)
        {
            measuredRestoredUtc = null;
            savedMeasuredResult = saved ?? string.Empty;   // keep it whatever happens below - see the field's note
            if (string.IsNullOrEmpty(saved))
                return;

            try
            {
                // v1 | utc | wcs | measuredX | measuredY | spoilZ | c1 | c2 | c3 | c4  ->  6 header + 4 corners.
                // Derived from the two constants rather than written out, because the literal 11 that used to
                // be here was one too many AND the corner index below was one too high - a saved measurement
                // never restored, and the length check made sure nobody saw the IndexOutOfRange that would
                // have said so.
                const int headerFields = 6, cornerCount = 4;
                var parts = saved.Split('|');
                if (parts.Length != headerFields + cornerCount || parts[0] != "v1")
                {
                    // Say WHY. This returned silently through two builds while the readout just showed "X = -",
                    // which is indistinguishable from "never measured" - so the bug looked like a missing
                    // feature rather than a broken parse, twice.
                    DebugLog.Write("startjob", string.Format(CultureInfo.InvariantCulture,
                        "RestoreMeasured: REJECTED - {0} fields (want {1}), tag '{2}' - [{3}]",
                        parts.Length, headerFields + cornerCount, parts.Length > 0 ? parts[0] : "", saved));
                    return;
                }

                Func<string, double?> p = t => string.IsNullOrEmpty(t) ? (double?)null
                    : double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : (double?)null;

                var cx = new double?[5]; var cy = new double?[5]; var cz = new double?[5];
                for (int c = 1; c <= cornerCount; c++)
                {
                    var xyz = parts[headerFields + c - 1].Split(',');
                    if (xyz.Length != 3)
                        return;
                    cx[c] = p(xyz[0]); cy[c] = p(xyz[1]); cz[c] = p(xyz[2]);
                    if (!cx[c].HasValue || !cy[c].HasValue)     // Z may legitimately be absent; XY may not
                        return;
                }

                for (int c = 1; c <= 4; c++)
                {
                    cornerX[c] = cx[c]; cornerY[c] = cy[c]; cornerZ[c] = cz[c];
                }
                measuredX = p(parts[3]); measuredY = p(parts[4]); spoilZ = p(parts[5]);

                // RoundtripKind ALONE. Combined with AdjustToUniversal (as it was) TryParse does not return
                // false, it THROWS ArgumentException - "RoundtripKind cannot be used with AssumeLocal,
                // AssumeUniversal or AdjustToUniversal" - and it threw here after the corners had already been
                // assigned, so the catch below wiped a measurement that had parsed perfectly well. The "o"
                // format ends in Z, so RoundtripKind already yields Kind=Utc and ToUniversalTime is a no-op;
                // it is kept so a value stored by some other writer cannot come back as local time.
                //
                // In its OWN try: this is a caption. A date we cannot read is worth losing; the four corners
                // the WCS origin and rotation come from are not, and must not ride on it.
                try
                {
                    if (DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime when))
                        measuredRestoredUtc = when.ToUniversalTime();
                }
                catch (Exception dex)
                {
                    DebugLog.Write("startjob", "RestoreMeasured: timestamp unreadable (corners kept) - " + dex.Message);
                }

                DebugLog.Write("startjob", string.Format(CultureInfo.InvariantCulture,
                    "RestoreMeasured: OK - X={0:0.###} Y={1:0.###} corners c1 {2:0.###},{3:0.###} c4 {4:0.###},{5:0.###} measured {6}",
                    measuredX ?? double.NaN, measuredY ?? double.NaN,
                    cornerX[1] ?? double.NaN, cornerY[1] ?? double.NaN,
                    cornerX[4] ?? double.NaN, cornerY[4] ?? double.NaN,
                    measuredRestoredUtc.HasValue ? measuredRestoredUtc.Value.ToString("o") : "unknown"));

                // The saved WCS is deliberately NOT applied over cbxWcs - the operator may have changed it on
                // purpose since. It is carried so a later version can warn when the two disagree, which is the
                // case where Verify skew would write an origin into a coordinate system nobody measured.
            }
            catch (Exception ex)
            {
                for (int c = 1; c <= 4; c++) { cornerX[c] = cornerY[c] = cornerZ[c] = null; }
                measuredX = measuredY = spoilZ = null;
                measuredRestoredUtc = null;
                // savedMeasuredResult is deliberately left alone - a parse we could not finish must not be
                // grounds for deleting the operator's measurement on the next save.
                DebugLog.Write("startjob", "RestoreMeasured: THREW - " + ex.Message + " - [" + saved + "]");
            }
        }

        // "Touch corners" can only mean anything when there is a 3D probe to touch WITH - the six G38.3 moves
        // probe the stock's top face, which a touch plate cannot do (it needs the plate physically under the
        // tool at each point) and a tool setter certainly cannot. So the checkbox follows the probe library
        // rather than sitting at a hopeful default: with no 3D probe defined it is cleared and disabled, and
        // Verify skew does the fly-over, which needs no probe at all.
        //
        // Shipped default-ticked, which on a library of tool-setter + touch-plate only - a perfectly normal
        // setup, and the one this was first run on - meant the button's ONLY reachable behaviour was a dialog
        // saying "select a probe definition first". The no-probe mode existed and could not be got at without
        // knowing to untick a box whose label says nothing about probes. Reported 2026-09-16.
        //
        // Only forced when unavailable: once a 3D probe exists the operator's own choice is left alone.
        private void RefreshVerifyTouchAvailability()
        {
            if (chkVerifyTouch == null)
                return;

            // The tooltip stays in XAML (one localised string, covering both states) with
            // ToolTipService.ShowOnDisabled - a disabled control shows no tooltip by default in WPF, which
            // would have hidden the explanation exactly when it is needed.
            bool has3D = ThreeDProbe() != null;
            chkVerifyTouch.IsEnabled = has3D;
            if (!has3D)
                chkVerifyTouch.IsChecked = false;

            if (cbxVerifyTool == null)
                return;

            // Fly-over V-bit list. Rebuilt here rather than bound once, because the tool table is editable while
            // the app runs. V-bits only: a round tool has to be inset by its radius or it covers the corner (see
            // the inset note in BuildVerifyProgram), and a point needs no inset at all - restricting the list is
            // what lets the program centre the tool on the corner without asking which kind it got.
            //
            // A saved id from LoadInputs wins once, then the live selection does: the list does not exist yet
            // when the settings are read, so the value has to wait here for it. An id whose tool has since been
            // deleted falls back to "(none)" rather than selecting nothing and silently meaning it.
            int keepTool = pendingVerifyToolId ?? (cbxVerifyTool.SelectedValue as int?) ?? VerifyToolNone;
            pendingVerifyToolId = null;

            // Projected onto VerifyToolItem, NOT bound to CustomTool directly. CustomTool exposes Id, Name and
            // Kind as public FIELDS, and WPF's DisplayMemberPath/SelectedValuePath resolve PROPERTIES only - a
            // field silently resolves to nothing, so the list rendered a row per tool with no text in any of
            // them and SelectedValue never matched. It looked like an empty dropdown; it was a full one, blank.
            //
            // Sharpest first, angle in the label: the names in the table do not reliably agree with the angle
            // recorded against them (one called "45 deg V-bit (chamfer)" carries IncludedAngleDeg 90), so the
            // number shown here is the one the sort and the default actually use.
            var vbits = new List<VerifyToolItem> { new VerifyToolItem { Id = VerifyToolNone, Label = "(none)", AngleDeg = double.MaxValue } };
            if (CustomTools.SectionConfig?.Entries != null)
                vbits.AddRange(CustomTools.SectionConfig.Entries
                                          .Where(t => t.Kind == CustomToolKind.VBitOrChamfer)
                                          .OrderBy(t => t.IncludedAngleDeg)
                                          .Select(t => new VerifyToolItem
                                          {
                                              Id = t.Id,
                                              AngleDeg = t.IncludedAngleDeg,
                                              Label = string.Format(CultureInfo.CurrentCulture, "{0}° - {1}", t.IncludedAngleDeg, t.Name)
                                          }));

            // Never chosen -> the SHARPEST, which is what this check wants: the finer the point, the less there
            // is between it and the corner. An explicit "(none)" is a choice and survives, which is why unset
            // needs its own sentinel rather than reusing -1.
            if (keepTool == VerifyToolUnset)
                keepTool = vbits.FirstOrDefault(t => t.Id != VerifyToolNone)?.Id ?? VerifyToolNone;

            bool wasLoading = loadingInputs;
            loadingInputs = true;          // rebuilding the list fires SelectionChanged; that is not an edit
            try
            {
                cbxVerifyTool.ItemsSource = vbits;
                cbxVerifyTool.SelectedValue = vbits.Any(t => t.Id == keepTool) ? keepTool : VerifyToolNone;
            }
            finally { loadingInputs = wasLoading; }

            // Only the fly-over uses it - the touching form goes down on the 3D probe, not on a V-bit.
            cbxVerifyTool.IsEnabled = chkVerifyTouch.IsChecked != true;

            // Scribing needs the same four corners Verify skew does, plus an actual V-bit to cut with - there
            // is no "use whatever is in the spindle" here, because the program has to know the tool to pick a
            // speed and feed for it and to re-reference its length.
            if (btnScribe != null)
                btnScribe.IsEnabled = btnVerify.IsEnabled && VerifyFlyoverTool() != null;
        }

        private void ShowResult()
        {
            int probed = 0;
            for (int i = 1; i <= 4; i++) if (cornerZ[i].HasValue) probed++;

            txtResult.Text = BuildResultText(probed);
            UpdateDrawing();   // the right-panel drawing is the live result view (no separate popup)
            btnCopySize.IsEnabled = measuredX.HasValue && measuredY.HasValue;
            // Verify skew needs all four corners (a full measure run) and a controller that applies WCS rotation.
            btnVerify.IsEnabled = GrblInfo.RotationSupported && Has(1) && Has(2) && Has(3) && Has(4);
            RefreshVerifyTouchAvailability();

            CheckSizeAgainstEntered(probed);
        }

        // "Stock size is exact" means the operator is claiming Width/Height ARE the true size (not a
        // conservative over-estimate) - so once all 4 corners are in, a real mismatch against the measured
        // size isn't probe noise, it's the machine not moving the commanded distance. Confirmed on real
        // hardware: a 429mm (per a Woodpeckers precision ruler) MDF panel measured 427.787 x 427.464mm - a
        // ~1.2-1.5mm error over 429mm (~0.3%) is exactly the size/shape of a steps-per-mm calibration error,
        // not measurement noise, and it's what caused corners 2-4's face probes to nearly miss the stock
        // (their reference point is derived from the ENTERED exact size, so this class of error compounds
        // there too). One-shot per run (sizeWarningShown) - only checked once all 4 corners have arrived,
        // not re-shown as later PRINT lines (spoilZ, skew, ...) keep calling ShowResult.
        // 1.0 mm, not 0.5: at half a millimetre this fired on stock that was simply cut a little off, and a
        // warning that cries wolf on good material teaches the operator to click through the one that
        // matters. The error it is really looking for is proportional - the 429 mm panel above was out by
        // 1.2-1.5 mm - so a millimetre still catches it while leaving ordinary stock alone. User's call from
        // the machine, 2026-09-18.
        private const double SizeMismatchWarnMm = 1.0d;
        private void CheckSizeAgainstEntered(int probed)
        {
            if (sizeWarningShown || probed < 4 || chkExactSize.IsChecked != true || !measuredX.HasValue || !measuredY.HasValue)
                return;

            double dx = Math.Abs(measuredX.Value - fldWidth.Value);
            double dy = Math.Abs(measuredY.Value - fldHeight.Value);
            if (dx <= SizeMismatchWarnMm && dy <= SizeMismatchWarnMm)
                return;

            sizeWarningShown = true;

            // HELD until the whole run is over - see ShowPendingSizeWarning. This fires on the fourth
            // corner's PRINT, which arrives with the program still streaming, and a modal dialog there
            // stops the operator's own sequence dead: the height map pass that should follow waits behind
            // a message box nobody asked for mid-run. It also held the UI thread across the program's end
            // and cost the run its JobFinished notification (2026-09-18).
            pendingSizeWarning = string.Format(
                "Measured size ({0} x {1}) differs from the entered exact size ({2} x {3}) by more than {4} - " +
                "X off by {5}, Y off by {6}. That's larger than normal probe noise for stock claimed to be exact; " +
                "it looks like the machine isn't moving the commanded distance. Consider running Stepper calibration " +
                "(Tools > Calibration) to check steps/mm on each axis.",
                FormatLen(measuredX.Value), FormatLen(measuredY.Value), FormatLen(fldWidth.Value), FormatLen(fldHeight.Value),
                FormatLen(SizeMismatchWarnMm), FormatLen(dx), FormatLen(dy));
        }

        // The size-mismatch warning, raised once everything the run was going to do has been done. It is
        // advice about calibration, not about this job - nothing waits on the answer, so it has no business
        // interrupting a program that is still running or a height map that is still probing.
        private string pendingSizeWarning;

        private void ShowPendingSizeWarning()
        {
            if (string.IsNullOrEmpty(pendingSizeWarning))
                return;
            string text = pendingSizeWarning;
            pendingSizeWarning = null;
            // Titled for what it IS. "Setup" says only which tab raised it, which is the one thing already
            // obvious; this box is advice about steps/mm calibration and the title should survive being read
            // on its own in a taskbar button.
            AppDialogs.Show(text, "Setup - Calibration Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Copy the measured stock size to the clipboard as "X Y [Z]" (mm) for pasting into the Fusion
        // ioSenderBatchPost add-in's "measured stock" field. X/Y are the footprint; Z (mean probed corner top
        // minus the spoilboard Z) is appended when available, else X/Y only.
        private void CopySize_Click(object sender, RoutedEventArgs e)
        {
            if (!(measuredX.HasValue && measuredY.HasValue))
                return;
            try
            {
                double? z = StockZ();
                string text = z.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###}", measuredX.Value, measuredY.Value, z.Value)
                    : string.Format(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###}", measuredX.Value, measuredY.Value);
                Clipboard.SetText(text);
            }
            catch { /* clipboard busy - ignore */ }
        }

        // Rebuild the inline stock drawing to the current host size.
        private void UpdateDrawing()
        {
            if (drawingHost == null)
                return;
            double w = drawingHost.ActualWidth, h = drawingHost.ActualHeight;
            if (w < 20d || h < 20d)
            {
                drawingHost.Child = null;
                return;
            }
            drawingHost.Child = BuildStockDrawing(w, h);
        }

        // The inline stock outline: before a measuring run, a rectangle from the approximate width/height with
        // the chosen origin corner marked and the X/Y dimensions; after all four corners are probed, the true
        // probed quad with the measured X/Y spans and each corner's interior angle (off-square corners in red).
        private UIElement BuildStockDrawing(double W, double H)
        {
            var canvas = new Canvas { Width = W, Height = H, Background = Brushes.White };
            const double margin = 60d;

            // Only a vise has a fixed physical origin corner independent of where the stock happens to sit -
            // its jaw is at the BACK of the setup (see FixtureEditDialog's schematic), so the reference/origin
            // is back-left, not the front-left every edge-probing kind (Corner Fence etc.) always uses.
            bool isVise = SelectedFixture != null && SelectedFixture.Kind == FixtureKind.MachinistVise;

            bool measured = Has(1) && Has(2) && Has(3) && Has(4);

            double[] mx = new double[5], my = new double[5];   // 1..4 = FL,FR,BL,BR
            // Vise jaw geometry, in the SAME local mm space as mx/my - the fixed jaw's own front-left corner
            // (the probed reference, where the origin dot goes) is exactly BL = (0, eh), so the jaw rectangle
            // below starts there with NO overhang; JawWidth/MaxOpening (0 = not set) come from the fixture.
            double jawWidthMm = 0d, openingMm = 0d;
            if (measured)
            {
                for (int c = 1; c <= 4; c++) { mx[c] = cornerX[c].Value; my[c] = cornerY[c].Value; }
            }
            else
            {
                double ew = Math.Max(fldWidth.Value, 1d), eh = Math.Max(fldHeight.Value, 1d);
                mx[1] = 0d;  my[1] = 0d;     // FL
                mx[2] = ew;  my[2] = 0d;     // FR
                mx[3] = 0d;  my[3] = eh;     // BL
                mx[4] = ew;  my[4] = eh;     // BR

                if (isVise)
                {
                    jawWidthMm = SelectedFixture.JawWidth > 0d ? SelectedFixture.JawWidth : ew + 20d;
                    openingMm = SelectedFixture.MaxOpening > 0d ? SelectedFixture.MaxOpening : eh;
                }
            }

            double minX = Math.Min(Math.Min(mx[1], mx[2]), Math.Min(mx[3], mx[4]));
            double maxX = Math.Max(Math.Max(mx[1], mx[2]), Math.Max(mx[3], mx[4]));
            double minY = Math.Min(Math.Min(my[1], my[2]), Math.Min(my[3], my[4]));
            double maxY = Math.Max(Math.Max(my[1], my[2]), Math.Max(my[3], my[4]));
            // The STOCK's own bounding box, captured before the vise-jaw-footprint widening just below -
            // the keep-out inset is relative to the stock's edges, never the jaw's.
            double stockMinX = minX, stockMaxX = maxX, stockMinY = minY, stockMaxY = maxY;
            if (isVise)
            {
                // Widen the bounding box to the jaw's own footprint too - it can extend past the stock in X
                // (jawWidthMm > ew) or in Y (the moving jaw at MaxOpening can sit past the stock's front edge),
                // and everything must still fit the canvas.
                maxX = Math.Max(maxX, jawWidthMm);
                minY = Math.Min(minY, maxY - openingMm);
            }
            double spanX = Math.Max(maxX - minX, 1e-6), spanY = Math.Max(maxY - minY, 1e-6);
            double scale = Math.Min((W - 2d * margin) / spanX, (H - 2d * margin) / spanY);
            if (scale <= 0d || double.IsInfinity(scale) || double.IsNaN(scale))
                return canvas;
            double offX = (W - spanX * scale) / 2d, offY = (H - spanY * scale) / 2d;

            // machine X right / Y up (back) -> screen X right / Y down (flip Y)
            System.Func<double, double, Point> P2 = (x, y) => new Point(
                offX + (x - minX) * scale,
                H - offY - (y - minY) * scale);
            System.Func<int, Point> P = c => P2(mx[c], my[c]);

            var poly = new System.Windows.Shapes.Polygon
            {
                Stroke = Brushes.SteelBlue,
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(40, 70, 130, 180))
            };
            foreach (int c in new[] { 1, 2, 4, 3 })
                poly.Points.Add(P(c));
            canvas.Children.Add(poly);

            // Keep-out inset: a dotted red rectangle inset from the STOCK's own bounding box on all 4 sides -
            // an axis-aligned approximation even against a measured/skewed quad (an exact inward offset of an
            // arbitrary quadrilateral isn't worth the complexity here - this is a visual clamp/screw-clearance
            // reference, not a toolpath boundary on this tab).
            double keepOut = fldKeepOutInset.Value;
            if (keepOut > 0d && stockMaxX - stockMinX > 2d * keepOut && stockMaxY - stockMinY > 2d * keepOut)
            {
                Point k0 = P2(stockMinX + keepOut, stockMinY + keepOut), k1 = P2(stockMaxX - keepOut, stockMaxY - keepOut);
                var keepOutRect = new System.Windows.Shapes.Rectangle
                {
                    Width = Math.Abs(k1.X - k0.X), Height = Math.Abs(k1.Y - k0.Y),
                    Stroke = Brushes.Red, StrokeThickness = 1.5, StrokeDashArray = { 1, 2 }, StrokeDashCap = PenLineCap.Round
                };
                Canvas.SetLeft(keepOutRect, Math.Min(k0.X, k1.X));
                Canvas.SetTop(keepOutRect, Math.Min(k0.Y, k1.Y));
                canvas.Children.Add(keepOutRect);
            }

            // dimensions: X along the front edge (FL->FR), Y along the left edge (FL->BL)
            double dimX = measured && measuredX.HasValue ? measuredX.Value : Math.Max(fldWidth.Value, 0d);
            double dimY = measured && measuredY.HasValue ? measuredY.Value : Math.Max(fldHeight.Value, 0d);
            AddDimLabel(canvas, P(1), P(2), dimX);
            AddDimLabel(canvas, P(1), P(3), dimY);

            Point ctr = new Point((P(1).X + P(2).X + P(3).X + P(4).X) / 4d, (P(1).Y + P(2).Y + P(3).Y + P(4).Y) / 4d);

            // Vise: fixed jaw at the probed corner (BL = local (0, eh)); moving jaw drawn adjacent to the
            // stock's front edge - where it actually clamps THIS stock, not the theoretical max-open position.
            // Both bars start EXACTLY at local X=0 (no overhang), so the fixed jaw's own corner lands precisely
            // on the origin dot below instead of being inset from it. A separate dashed line marks where the
            // moving jaw would sit fully open (MaxOpening) - red if the entered stock height won't fit inside it.
            if (isVise)
            {
                const double jawBar = 14d;   // fixed visual depth (px) - not a tracked dimension
                var jawFill = new SolidColorBrush(Color.FromRgb(0x9A, 0xA7, 0xB4));
                var jawStroke = new SolidColorBrush(Color.FromRgb(0x4A, 0x60, 0x70));
                double eh = my[3];   // BL.y - the fixed jaw's clamping face, in local mm

                Point fixedFace0 = P2(0d, eh), fixedFace1 = P2(jawWidthMm, eh);
                var fixedJaw = new System.Windows.Shapes.Rectangle { Width = Math.Abs(fixedFace1.X - fixedFace0.X), Height = jawBar, Fill = jawFill, Stroke = jawStroke, StrokeThickness = 1.5 };
                Canvas.SetLeft(fixedJaw, Math.Min(fixedFace0.X, fixedFace1.X));
                Canvas.SetTop(fixedJaw, fixedFace0.Y - jawBar);
                canvas.Children.Add(fixedJaw);

                Point movFace0 = P2(0d, 0d), movFace1 = P2(jawWidthMm, 0d);
                var movingJaw = new System.Windows.Shapes.Rectangle { Width = Math.Abs(movFace1.X - movFace0.X), Height = jawBar, Fill = jawFill, Stroke = jawStroke, StrokeThickness = 1.5 };
                Canvas.SetLeft(movingJaw, Math.Min(movFace0.X, movFace1.X));
                Canvas.SetTop(movingJaw, movFace0.Y);
                canvas.Children.Add(movingJaw);

                if (SelectedFixture.MaxOpening > 0d)
                {
                    bool tooTall = eh > openingMm;
                    var openBrush = tooTall ? Brushes.Red : Brushes.DimGray;
                    Point openL = P2(0d, eh - openingMm), openR = P2(jawWidthMm, eh - openingMm);
                    var openLine = new System.Windows.Shapes.Line
                    {
                        X1 = openL.X, Y1 = openL.Y, X2 = openR.X, Y2 = openR.Y,
                        Stroke = openBrush,
                        StrokeThickness = tooTall ? 2d : 1.5d,
                        StrokeDashArray = new DoubleCollection(new[] { 4d, 3d })
                    };
                    canvas.Children.Add(openLine);

                    var openLbl = new TextBlock
                    {
                        Text = string.Format(CultureInfo.InvariantCulture, "max opening {0:0.#} mm", openingMm),
                        FontSize = 11d, Foreground = openBrush, Background = Brushes.White, Padding = new Thickness(2d, 0d, 2d, 0d)
                    };
                    openLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Canvas.SetLeft(openLbl, Math.Min(openL.X, openR.X));
                    Canvas.SetTop(openLbl, openL.Y - openLbl.DesiredSize.Height - 2d);
                    canvas.Children.Add(openLbl);
                }
            }

            // origin corner marker: red dot only. Every edge-probing kind (Corner Fence etc.) always
            // references front-left; a vise's origin is the jaw's own front-left corner instead - which in
            // this drawing's overall stock-relative frame is back-left (see isVise above).
            int oc = isVise ? CornerId(Corner.BackLeft) : CornerId(SelectedCorner);
            Point op = P(oc);
            var dot = new System.Windows.Shapes.Ellipse { Width = 11d, Height = 11d, Fill = Brushes.OrangeRed };
            Canvas.SetLeft(dot, op.X - 5.5);
            Canvas.SetTop(dot, op.Y - 5.5);
            canvas.Children.Add(dot);

            // Per-corner labels (measuring run only): interior angle (red if off-square) INSIDE the box -
            // it's a property of the drawn shape itself - and stock thickness/Z (a reading ABOUT the
            // material at that point, not the shape) OUTSIDE the corner, as two separate labels.
            if (measured)
            {
                const double labelOffset = 30d;   // px from the corner, in/out along the corner-to-centre direction
                for (int c = 1; c <= 4; c++)
                {
                    Point pt = P(c);
                    double ang = AngleAt(c);
                    var dir = new Vector(pt.X - ctr.X, pt.Y - ctr.Y);
                    if (dir.Length > 1e-6) dir.Normalize();

                    var angLbl = new TextBlock
                    {
                        Text = string.Format(CultureInfo.InvariantCulture, "{0:0.0}°", ang),
                        FontSize = 22d,
                        TextAlignment = TextAlignment.Center,
                        Background = Brushes.White,
                        Padding = new Thickness(2d, 0d, 2d, 0d),
                        Foreground = Math.Abs(ang - 90.0) > 0.5 ? Brushes.Firebrick : Brushes.Black
                    };
                    angLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Canvas.SetLeft(angLbl, pt.X - dir.X * labelOffset - angLbl.DesiredSize.Width / 2d);
                    Canvas.SetTop(angLbl, pt.Y - dir.Y * labelOffset - angLbl.DesiredSize.Height / 2d);
                    canvas.Children.Add(angLbl);

                    string zText = null;
                    if (spoilZ.HasValue && cornerZ[c].HasValue)
                        zText = "t=" + FormatLen(cornerZ[c].Value - spoilZ.Value);
                    else if (cornerZ[c].HasValue)
                        // Touch plate: no spoilboard reference (continuity probing can't detect a
                        // non-conductive spoilboard), so there's no real thickness to compute - show each
                        // corner's own absolute measured top Z instead. Still a genuine reading (useful for
                        // spotting unevenness across corners), just not labelled as "thickness".
                        zText = "z=" + FormatLen(cornerZ[c].Value);

                    if (zText != null)
                    {
                        var zLbl = new TextBlock
                        {
                            Text = zText,
                            FontSize = 22d,
                            TextAlignment = TextAlignment.Center,
                            Background = Brushes.White,
                            Padding = new Thickness(2d, 0d, 2d, 0d),
                            Foreground = Brushes.Black
                        };
                        zLbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Canvas.SetLeft(zLbl, pt.X + dir.X * labelOffset - zLbl.DesiredSize.Width / 2d);
                        Canvas.SetTop(zLbl, pt.Y + dir.Y * labelOffset - zLbl.DesiredSize.Height / 2d);
                        canvas.Children.Add(zLbl);
                    }
                }
            }
            else if (isVise)
            {
                // The vise's partial Measure never has all 4 corners' XY (1/3 are Z-only - the jaw blocks
                // face-probing there, see BuildViseProgram), so `measured` above is never true here even
                // though up to 4 Z readings may be in cornerZ[]. There's also no spoilboard reference to
                // subtract (pcorner.macro's z_spoil is only printed by its DISCOVER pass, and every vise
                // corner call runs in REUSE mode - see EmitPcornerCall's startz="0" - so spoilZ is always
                // null for a vise run). Show each probed corner - and the centre-footprint probe - relative
                // to the fixture's own jaw origin instead: SelectedFixture.Coords is stored corner_z + 8mm
                // (FixtureKinds.VisePositionMarginMm, see RunViseCornerProbe/BuildViseProgram's jawTopZ), so
                // back that out to the true bare-jaw-top Z first, matching the descent math Start Job used.
                double? jawTopZ = null;
                if (SelectedFixture != null && SelectedFixture.HasPosition)
                    jawTopZ = new Position(SelectedFixture.Coords).Z - FixtureKinds.VisePositionMarginMm;

                if (jawTopZ.HasValue)
                {
                    for (int c = 1; c <= 4; c++)
                    {
                        if (!cornerZ[c].HasValue)
                            continue;

                        Point pt = P(c);
                        string text = string.Format(CultureInfo.InvariantCulture, "z+{0:0.0}", cornerZ[c].Value - jawTopZ.Value);
                        var lbl = new TextBlock
                        {
                            Text = text,
                            FontSize = 11d,
                            TextAlignment = TextAlignment.Center,
                            Background = Brushes.White,
                            Padding = new Thickness(2d, 0d, 2d, 0d),
                            Foreground = Brushes.Black
                        };
                        lbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        var dir = new Vector(pt.X - ctr.X, pt.Y - ctr.Y);
                        if (dir.Length > 1e-6) dir.Normalize();
                        Canvas.SetLeft(lbl, pt.X + dir.X * 22d - lbl.DesiredSize.Width / 2d);
                        Canvas.SetTop(lbl, pt.Y + dir.Y * 22d - lbl.DesiredSize.Height / 2d);
                        canvas.Children.Add(lbl);
                    }

                    if (viseCenterZ.HasValue)
                    {
                        string ctext = string.Format(CultureInfo.InvariantCulture, "centre z+{0:0.0}", viseCenterZ.Value - jawTopZ.Value);
                        var clbl = new TextBlock
                        {
                            Text = ctext,
                            FontSize = 11d,
                            TextAlignment = TextAlignment.Center,
                            Background = Brushes.White,
                            Padding = new Thickness(2d, 0d, 2d, 0d),
                            Foreground = Brushes.DimGray
                        };
                        clbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Canvas.SetLeft(clbl, ctr.X - clbl.DesiredSize.Width / 2d);
                        Canvas.SetTop(clbl, ctr.Y - clbl.DesiredSize.Height / 2d);
                        canvas.Children.Add(clbl);
                    }
                }
            }

            return canvas;
        }

        // A dimension label (mm in, display units out) centred on the edge a->b, on a white pad so it reads
        // over the outline.
        private void AddDimLabel(Canvas canvas, Point a, Point b, double mm)
        {
            var lbl = new TextBlock
            {
                Text = FromMm(mm).ToString("0.#", CultureInfo.InvariantCulture) + (isImperial ? " in" : " mm"),
                FontSize = 24d,
                Foreground = Brushes.DimGray,
                Background = Brushes.White,
                Padding = new Thickness(2d, 0d, 2d, 0d)
            };
            lbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(lbl, (a.X + b.X) / 2d - lbl.DesiredSize.Width / 2d);
            Canvas.SetTop(lbl, (a.Y + b.Y) / 2d - lbl.DesiredSize.Height / 2d);
            canvas.Children.Add(lbl);
        }

        // Interior angle (degrees) of the FL-FR-BR-BL quad at corner c, from its two neighbouring edges.
        private double AngleAt(int c)
        {
            int a, b;
            switch (c)
            {
                case 1: a = 2; b = 3; break;   // FL: FR, BL
                case 2: a = 1; b = 4; break;   // FR: FL, BR
                case 3: a = 4; b = 1; break;   // BL: BR, FL
                default: a = 2; b = 3; break;  // BR: FR, BL
            }
            double ax = cornerX[a].Value - cornerX[c].Value, ay = cornerY[a].Value - cornerY[c].Value;
            double bx = cornerX[b].Value - cornerX[c].Value, by = cornerY[b].Value - cornerY[c].Value;
            double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
            if (la < 1e-6 || lb < 1e-6)
                return 90.0;
            double cos = Math.Max(-1.0, Math.Min(1.0, (ax * bx + ay * by) / (la * lb)));
            return Math.Acos(cos) * 180.0 / Math.PI;
        }

        // All internal state (measuredX/Y, corner*, spoilZ) is mm - format through this so the readout follows
        // whichever unit is currently selected (the Stock panel's right-click toggle), same as the input fields.
        private string FormatLen(double mm)
        {
            return FromMm(mm).ToString("0.###", CultureInfo.InvariantCulture) + (isImperial ? " in" : " mm");
        }

        // Live readout: size, plus flatness and squareness once enough corners are probed.
        private string BuildResultText(int probed)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("Measured stock:  X = {0}   Y = {1}",
                measuredX.HasValue ? FormatLen(measuredX.Value) : "-",
                measuredY.HasValue ? FormatLen(measuredY.Value) : "-");

            double? flat = Flatness();
            if (flat.HasValue)
                sb.AppendFormat("\nFlatness (Z range): {0}", FormatLen(flat.Value));

            // TWO DIFFERENT QUANTITIES, on two lines, because they were one line reading as a number and its
            // restatement - "Squareness: skew -0.009° (diagonal Δ 0.361)" - and an operator cannot tell from
            // that which one to believe when they disagree. Reported 2026-10-28 on stock measured 319.743 x
            // 199.518, where the two were ALSO bit-identical to the Flatness Z range above, so it read like
            // the parenthetical was printing the wrong variable.
            //
            // It was not. Recomputed from that run's own stored corners (App.config's v1| measurement string):
            // flatness 0.3610, skew -0.00948°, diagonal delta 0.3612 - every reported figure reproduces, and
            // the match with flatness is a coincidence at three decimals, from unrelated arithmetic.
            //
            // They disagree because they measure different things. Skew is the angle at the FL corner, from
            // corners 1/2/3 - what Verify skew writes as the WCS rotation. The diagonal delta needs all four
            // and catches the whole quad's departure from a rectangle, which on that board was its back edge
            // running 0.346 mm longer than its front: a skew of -0.009° on its own predicts a delta of 0.056,
            // not 0.361. So the edge lengths go out too - they are free, they are what makes a nonzero delta
            // mean something, and without them the number is unactionable.
            double? skew = SkewDegrees(), diag = DiagonalDelta();
            if (skew.HasValue)
                sb.AppendFormat("\nSquareness: corner skew {0}°", skew.Value.ToString("0.###", CultureInfo.InvariantCulture));

            // Gated on its own, not on skew: the delta needs corner 4, the angle does not.
            if (diag.HasValue)
            {
                sb.AppendFormat("\nDiagonals differ: {0}", FormatLen(diag.Value));
                sb.AppendFormat("   (front {0} / back {1}, left {2} / right {3})",
                    FormatLen(cornerX[2].Value - cornerX[1].Value),
                    FormatLen(cornerX[4].Value - cornerX[3].Value),
                    FormatLen(cornerY[3].Value - cornerY[1].Value),
                    FormatLen(cornerY[4].Value - cornerY[2].Value));
            }

            // Vise-only: SkewDegrees()/DiagonalDelta() need a full 4-corner XY quad, which the vise never has
            // (corners 1/3 are Y-face-blocked - see BuildViseProgram). This is its own left-edge-vs-jaw-Y-face
            // check, from corners 1/3's probed X alone (see rxViseSkew/LS_VISE_SKEW).
            if (viseLeftEdgeSkewDeg.HasValue)
                sb.AppendFormat("\nVise left-edge skew: {0}°", viseLeftEdgeSkewDeg.Value.ToString("0.###", CultureInfo.InvariantCulture));

            if (measureRun && probed < 4)
                sb.AppendFormat("\n(probing... {0}/4 corners)", probed);

            // Say so, and say when. These numbers describe stock that may have been moved, re-clamped or
            // replaced since - and Verify skew writes a WCS origin and rotation from them. Restoring them
            // silently would make a measurement from days ago look like one taken just now.
            if (measuredRestoredUtc.HasValue)
                sb.AppendFormat("\nRestored from the measure of {0} - re-measure if the stock has moved.",
                    measuredRestoredUtc.Value.ToLocalTime().ToString("ddd d MMM HH:mm"));

            return sb.ToString();
        }

        // Stock THICKNESS (Z, mm) for the Fusion stock box = mean probed stock-top Z minus the spoilboard Z
        // (both machine coords; corner-1 DISCOVER probes the spoilboard -> "PC z_spoil="). Null if the
        // spoilboard wasn't probed - then Copy size emits X Y only and you enter thickness in Fusion.
        private double? StockZ()
        {
            if (!spoilZ.HasValue)
                return null;
            double sum = 0d;
            int n = 0;
            for (int i = 1; i <= 4; i++)
                if (cornerZ[i].HasValue)
                {
                    sum += cornerZ[i].Value;
                    n++;
                }
            return n > 0 ? (double?)(sum / n - spoilZ.Value) : null;
        }

        // Flatness = spread of the per-corner stock-top Z values (needs at least two corners).
        private double? Flatness()
        {
            double min = double.MaxValue, max = double.MinValue;
            int n = 0;
            for (int i = 1; i <= 4; i++)
                if (cornerZ[i].HasValue)
                {
                    double z = cornerZ[i].Value;
                    if (z < min) min = z;
                    if (z > max) max = z;
                    n++;
                }
            return n >= 2 ? (double?)(max - min) : null;
        }

        // Skew = deviation from 90 deg between the front edge (FL->FR) and left edge (FL->BL).
        // 0 = perfectly square; the sign shows the direction of the skew. Needs FL, FR, BL (1,2,3).
        private double? SkewDegrees()
        {
            if (!(Has(1) && Has(2) && Has(3)))
                return null;

            double ax = cornerX[2].Value - cornerX[1].Value, ay = cornerY[2].Value - cornerY[1].Value;  // FL->FR
            double bx = cornerX[3].Value - cornerX[1].Value, by = cornerY[3].Value - cornerY[1].Value;  // FL->BL
            double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
            if (la < 1e-6 || lb < 1e-6)
                return null;

            double cos = Math.Max(-1.0, Math.Min(1.0, (ax * bx + ay * by) / (la * lb)));
            return Math.Acos(cos) * 180.0 / Math.PI - 90.0;
        }

        // |diagonal FL-BR| - |diagonal FR-BL|; 0 for a true rectangle. Needs all four corners.
        private double? DiagonalDelta()
        {
            if (!(Has(1) && Has(2) && Has(3) && Has(4)))
                return null;
            return Dist(1, 4) - Dist(2, 3);
        }

        private bool Has(int c) { return cornerX[c].HasValue && cornerY[c].HasValue; }

        private double Dist(int a, int b)
        {
            double dx = cornerX[a].Value - cornerX[b].Value, dy = cornerY[a].Value - cornerY[b].Value;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private void UpdateExpressionWarning()
        {
            txtExprWarn.Visibility = GrblInfo.ExpressionsSupported ? Visibility.Collapsed : Visibility.Visible;
        }

        // Capability-driven UI. Depends on the controller's $I (EXPR / WCSROT / ATC), which is only parsed after
        // connect - so this must run both on Activate AND when the controller info arrives (GrblState change),
        // otherwise the tab (now shown first, before connect) would be stuck showing the disconnected state.
        // The rotation/TLO checkboxes are only shown when supported; the actual emission is gated again at
        // Generate time, so a hidden-but-checked box can never emit an R word or M6 T8 the firmware rejects.
        private void RefreshCapabilities()
        {
            UpdateProbeWarning();
            UpdateFixtureWarning();   // also drives chkRotate visibility (gated on RotationSupported AND the fixture type probing edges)
            UpdateExpressionWarning();
            // Also here, not just in ShowResult: the probe library can be edited while the app runs, and the tab
            // is entered long before any measure has produced a result to show.
            RefreshVerifyTouchAvailability();
            chkSetTloRef.Visibility = GrblInfo.HasATC ? Visibility.Visible : Visibility.Collapsed;
        }

        // The soft-gate replacement for the old hard Machine Setup stop (see MainWindow.ForceMachineSetupIfNeeded's
        // own comment) - probe definitions and ATC macros no longer force every startup to a halt, but this tab is
        // exactly where they actually matter, so it's the right place to surface what's still outstanding instead
        // of silently letting Generate fail later with a less helpful message. Purely informational: Yes jumps to
        // Machine Setup, No just dismisses and lets the operator keep going - nothing here blocks anything. Runs
        // every time this tab activates, but naturally stops appearing once every item is actually resolved.
        private void CheckReadiness()
        {
            if (model == null)
                return;

            // Not while a program is in flight. This is purely informational and runs on every activation, so
            // skipping one costs nothing - but it queries the controller filesystem (AtcMacros.GetStatus), and
            // that traffic shares the wire with the g-code being streamed. On real hardware 2026-08-04 this
            // fired during a Setup macro's own (WAITIDLE) pause and killed the run at N600 with error:9, before
            // it could write the probed work origin. GrblSDCard.Load now refuses as well; this stops the app
            // asking in the first place, and stops a readiness dialog popping over a running job.
            if (model.IsJobRunning || (model.StreamingState != StreamingState.Idle &&
                                       model.StreamingState != StreamingState.NoFile &&
                                       model.StreamingState != StreamingState.JobFinished))
                return;

            bool macrosBad = false;
            if (GrblInfo.AtcMacrosRequired || GrblInfo.HasATC)
            {
                var bad = AtcMacros.Problems(model);
                macrosBad = bad.Count > 0;
                AtcMacros.Declined = AtcMacros.Describe(bad);      // told here; no need to be told after connecting too
            }
            bool probesUnreviewed = !AppConfig.Settings.Base.ProbeDefinitionsReviewed;
            bool noFixtures = Fixtures.Items.Count == 0;
            bool noTloRef = AppConfig.Settings.Base.TloRefBaseline == 0d;

            if (!macrosBad && !probesUnreviewed && !noFixtures && !noTloRef)
                return;

            var msg = new System.Text.StringBuilder();
            msg.AppendLine("A few things aren't set up yet:");
            msg.AppendLine();
            int jumpStep = 0;   // Machine Setup step to land on - Probes=5, Fixtures=6, Macros=7 (see MachineSetupWizard)
            if (macrosBad)
            {
                msg.AppendLine("- ATC macros are out of date. This needs updating before you can go any further with tool changes or probing.");
                jumpStep = 7;
            }
            if (probesUnreviewed)
            {
                msg.AppendLine("- A typical 3D probe and touch plate come preinstalled, but haven't been reviewed yet. They can't really be trusted until you've checked the numbers against your own hardware and either accepted or changed them.");
                if (jumpStep == 0)
                    jumpStep = 5;
            }
            if (noTloRef)
            {
                msg.AppendLine("- Tool-length reference hasn't been set yet. Every job needs this to trust Z regardless of which tool is mounted - it's a single 'Reference TLO' button on the Probe definitions step.");
                if (jumpStep == 0)
                    jumpStep = 5;
            }
            if (noFixtures)
            {
                msg.AppendLine("- No fixtures defined yet. Until one is, only the free-form Dynamic fixture is available - jogging to each corner by hand every run. A defined fixture eliminates that manual jogging.");
                if (jumpStep == 0)
                    jumpStep = 6;
            }
            msg.AppendLine();
            msg.AppendLine("Open Machine Setup now?");

            bool goSetup = AppDialogs.Show(msg.ToString(), "Setup check", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes;
            // Told once either way - don't re-nag on every tab activation for something already explained.
            // Actually changing the probes/reviewing them for real still happens in Machine Setup, not here.
            AppConfig.Settings.Base.ProbeDefinitionsReviewed = true;
            AppConfig.Settings.Save();
            if (goSetup)
                GCode_Sender.MainWindow.ui?.GoToMachineSetupStep(jumpStep);
        }

        // Start Job always references the front-left (TFL) corner.
        private Corner SelectedCorner { get { return Corner.FrontLeft; } }

        private void Generate_Click(object sender, RoutedEventArgs e)
        {
            // Entry and every refusal are logged: Generate returning without a program is what makes a
            // Generate-and-Run end in silence, and from the outside that is indistinguishable from a
            // button that did nothing.
            DebugLog.Write("run", string.Format("Generate_Click: enter - unattended={0}", unattended));

            var p = ActiveProbe();
            if (p == null)
            {
                DebugLog.Write("run", "Generate_Click: STOPPED - no active probe selected");
                AppDialogs.Show(CNC.Controls.LibStrings.FindResource("HmSelectProbe"),
                    "Setup", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            bool touchPlate = IsTouchPlate;
            bool stockConductive = StockConductive;

            var fx = SelectedFixture;
            if (fx == null || !fx.Implemented || !fx.PositionValidated)
            {
                DebugLog.Write("run", string.Format("Generate_Click: STOPPED - fixture unusable (selected={0} implemented={1} validated={2})",
                    fx?.Name ?? "(none)", fx?.Implemented, fx?.PositionValidated));
                AppDialogs.Show("Select a fixture with a supported type and a validated position first (Machine Setup > Fixture definitions > Test position).",
                    "Setup", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            // G28 has no per-fixture saved position to validate (see G28Fixture's own comment) - instead check
            // the controller's ACTUAL G28 directly, and if it was never set, offer to set it right here rather
            // than a generic PREREQ failure: the operator still needs to jog somewhere first regardless, so
            // asking them to do that AND set G28 in one step is more useful than a bare "G28 is not set" refusal
            // that leaves them to go do it some other way. Cancel aborts Generate entirely, same as everywhere
            // else a prerequisite isn't met.
            if (IsG28(fx))
            {
                GrblWorkParameters.Get(model);   // fresh $# read - a stale cached value could misreport "set"
                if (!MacroProcessor.CoordinateSystemDefined("G28"))
                {
                    if (AppDialogs.Show("G28 is not set. Jog to the position you want to probe the spoilboard Z from - clear of the stock in X/Y, within ~10mm above the spoilboard in Z - then click OK to set G28 there. Cancel aborts.",
                            "Setup", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                    {
                        DebugLog.Write("run", "Generate_Click: STOPPED - operator cancelled the G28 prompt");
                        return;
                    }
                    // Step 7: Run is asynchronous now (the old engine's deferred start meant the $# re-read
                    // below happened to slip out BEFORE the stream; an immediate start would collide it
                    // mid-stream instead - the fs-listing/error:9 class of trap). So set G28, then re-enter
                    // Generate from the run's terminal: the fresh $# read at the top of this block then sees
                    // the new G28, this branch is skipped, and the flow continues exactly where it left off.
                    // Everything above this point is side-effect-free validation, safe to re-run.
                    MacroProcessor.Run(model, "Set G28", "G28.1\nM2", false,
                        onDone: jobFinished =>
                        {
                            if (jobFinished)
                                Dispatcher.BeginInvoke(new System.Action(() => Generate_Click(sender, e)));
                        });
                    // Deliberately returns with NO program: Generate re-enters from that run's terminal.
                    // Harmless alone, but a Generate-and-Run caller sees only "no program" and stops - one
                    // of the ways this whole flow can end without a word.
                    DebugLog.Write("run", "Generate_Click: DEFERRED - setting G28 first, re-entering Generate when that run ends");
                    return;
                }

                // Being set is only half of it: the program rapids to G28 ("G53 G0 X#5161 Y#5162"), so it
                // also has to be somewhere soft limits will allow. Same check the (PREREQ ... G30) path
                // applies to G30 - a stored position outside the envelope alarms mid-run, not at Generate.
                string unreachable = MacroProcessor.StoredPositionUnreachable("G28");
                if (unreachable != null)
                {
                    DebugLog.Write("run", "Generate_Click: STOPPED - G28 unreachable: " + unreachable);
                    AppDialogs.Show(unreachable, "Setup", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                    return;
                }
            }

            // Corner 1's probe points straight at Fixture.CornerOffsetX/Y instead of locating the corner
            // fresh (see BuildProgram), so it must not run against offsets that were never measured - a
            // fixture saved before that feature shipped, or one whose position has been re-set since.
            // Fixture.CornerLocated says whether the measurement happened. It used to be inferred from
            // "either offset is exactly 0", on the premise that Coords is always jogged clear of the
            // corner - FALSE, and it blocked a legitimately probed fence on real hardware 2026-08-15
            // (Test position parks AT the corner, so a 0.000 offset is a normal result). See
            // Fixture.CornerOffsetX's comment for the full account.
            if (!IsG28(fx) && FixtureKinds.ProbesEdges(fx.Kind) && fx.Implemented && !fx.CornerLocated)
            {
                AppDialogs.Show("This fixture's corner position hasn't been located yet - run Test position again in Machine Setup > Fixture definitions.",
                    "Setup", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            // Width/Height/Thickness are silently restored from LAST session's saved values on tab activation
            // (LoadInputs) - fine as a starting point, but not necessarily right for THIS stock. Confirm before
            // generating from numbers nobody has actually looked at for this job (TryAutoFillStockFromProgram
            // already marks this touched when the loaded program declares its own STOCK size).
            if (!sizeFieldsTouched)
            {
                // "Generate and Run" (unattended) skips this one - it's routine (re-running with the same
                // carried-over size is the normal case), not a safety gate like the ones below it that still
                // prompt even here (out-of-travel size, low Safe Z delta).
                if (!unattended && AppDialogs.Show("Est. width/height/thickness haven't been set for this job - they're carried over from last time. Generate anyway?",
                        "Setup", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                sizeFieldsTouched = true;   // confirmed once - don't nag again this session unless the fields change
            }

            // Sanity-cap against this program's effective stock size: its own declared (STOCK) size if it has
            // one, else the machine's full work envelope (ProgramView.Stock - computed fresh, never a stale
            // cached value). Typed dimensions bigger than that bound are certainly wrong, regardless of who set them.
            var bound = CNC.Controls.ProgramView.LoadedJob?.Stock;
            double widthMm = fldWidth.Value, heightMm = fldHeight.Value, thicknessMm = fldThickness.Value;
            if (bound != null && bound.Value.X > 0d && bound.Value.Y > 0d &&
                (widthMm > bound.Value.X || heightMm > bound.Value.Y || (bound.Value.Z > 0d && thicknessMm > bound.Value.Z)))
            {
                bool declared = CNC.Controls.ProgramView.LoadedJob.DeclaredStock != null;
                if (AppDialogs.Show(string.Format("Est. width/height/thickness ({0} x {1} x {2} mm) exceeds {3} ({4} x {5} x {6} mm) - that can't be right. Generate anyway?",
                        N(widthMm), N(heightMm), N(thicknessMm),
                        declared ? "the loaded program's declared stock size" : "this machine's travel",
                        N(bound.Value.X), N(bound.Value.Y), N(bound.Value.Z)),
                        "Setup", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }

            if (fx.Kind == FixtureKind.MachinistVise)
                CheckViseKeepOut();

            // Gate the capability-dependent options on what the controller actually supports, regardless of the
            // checkbox state - a hidden-but-checked box must never emit a G10 L2 R (errors:20 without WCSROT) or
            // an M6 T8 puck reference (no toolsetter without ATC). A kind that doesn't probe edges has nothing
            // to measure via the full-4-corner path (see the Machinist Vise design note in BuildProgram); the
            // vise gets its OWN partial measure instead (BuildViseProgram's measure block - corners 2/4 only).
            bool measure = FixtureKinds.ProbesEdges(fx.Kind) && chkMeasure.IsChecked == true;
            bool measureVise = fx.Kind == FixtureKind.MachinistVise && chkMeasure.IsChecked == true;
            bool applyRotation = measure && chkRotate.IsChecked == true && GrblInfo.RotationSupported;
            bool setTloRef = chkSetTloRef.IsChecked == true && GrblInfo.HasATC;
            bool exactSize = measure && chkExactSize.IsChecked == true;
            bool setOrigin = chkSetOrigin.IsChecked == true;

            // Safe Z delta only matters once corners 2-4 are actually crossed (measure) - it's the height ABOVE
            // corner 1's own measured top that corner-to-corner travel and each corner's pre-top-probe descent
            // trusts as clear, instead of retracting fully to machine top every time (see pcorner.macro's
            // #<_ls_maxz>). Too small and that crossing height can clip the stock/fixture on the way to a
            // corner whose own top sits higher than corner 1's (flatness/spacer variance) - confirmed on real
            // hardware: 5mm was not enough and broke a probe tip. 10mm is the field's own default; warn (not
            // block) below that so an operator who knows their setup can still go tighter deliberately.
            const double minSafeZDeltaMm = 10d;
            double safeZDeltaMm = fldCornerMargin.Value;
            if (measure && safeZDeltaMm < minSafeZDeltaMm)
            {
                if (AppDialogs.Show(string.Format("Safe Z delta is {0} mm - less than the recommended {1} mm minimum. Too little clearance here can clip the stock/fixture crossing between corners. Generate anyway?",
                        N(safeZDeltaMm), N(minSafeZDeltaMm)),
                        "Setup", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }

            // Dynamic mode: EVERY probe-point pick goes through BuildDynamicProbeProgram - a one-shot single
            // probe, not the 4-corner measure system.
            // Front-left/outside-corner used to be special-cased into BuildProgram to "reproduce the exact
            // original G28/Dynamic behavior". That made one of four identical-looking corner buttons generate
            // a materially different program from its three siblings - TLO reference, rotation and the
            // 4-corner Measure on FL, a single probe on the rest - with nothing in the UI to say so. Removed
            // 2026-08-06 at the user's request: same fixture, same geometry settings, same builder.
            // What FL gives up, stated plainly because none of it is visible from the tab: EmitTloReference,
            // WCS rotation, the corner 2/3/4 Measure sequence, and with them the OriginZ frame correction
            // (a1b5d6b), which is gated on a TLO reference actually having been taken this run.
            if (IsG28(fx))
                UpdateDynamicSelectionFromGeometry();   // pick up the Geometry panel's current state, belt-and-suspenders
            if (IsG28(fx))
            {
                program = BuildDynamicProbeProgram(p, widthMm, heightMm, cbxWcs.SelectedIndex + 1, IsG92, setOrigin, setTloRef, touchPlate, stockConductive, thicknessMm);
            }
            else
            {
                program = FixtureKinds.ProbesEdges(fx.Kind)
                    ? BuildProgram(p, fx, SelectedCorner, widthMm, heightMm,
                                   cbxWcs.SelectedIndex + 1, measure, applyRotation, setTloRef, fldSpacer.Value, thicknessMm, touchPlate, stockConductive, fldCornerMargin.Value, exactSize, setOrigin, model.IsTloReferenceSet, IsG92)
                    : BuildViseProgram(p, fx, widthMm, heightMm, thicknessMm, cbxWcs.SelectedIndex + 1, setTloRef, touchPlate, stockConductive, measureVise, ActiveOrFallbackProbeDiameter(p), setOrigin, model.IsTloReferenceSet, IsG92);
            }
            ResetResults();
            SaveInputs();

            // Re-arm as the active program: a previous run tears this down (handing the source back to the job),
            // so Generate must re-establish it so Cycle Start runs Start Job again without leaving the tab.
            MacroProcessor.ActiveProgramName = "Setup";
            MacroProcessor.ActiveRun = () => Run_Click(null, null);
            // Flips the Run bar from "Generate" to "Run" (see OwnsRunBar's own comment on why this is gated).
            if (OwnsRunBar)
                MacroProcessor.IsProgramGenerated = true;

            // ...and hand it to the Job tab to be looked at. LAST, because the tab switch inside deactivates
            // this view synchronously - every line above would otherwise be running against a tab that has
            // already been told it is no longer showing.
            //
            // The PublishGenerated call that used to sit here is gone: it stamped the diagnostic copy and
            // bumped the program version (HandOffToJobTab does both now) and then connected this tab's own
            // preview ProgramView - which the very next line disconnected again on its way to the Job tab.
            // A preview that exists for one frame is not a preview.
            HandOffToJobTab("Setup " + fx.Name);
        }

        // Persisted as the "StartJob" section of App.config (folded in from StartJob.xml); the DTO + holder
        // live in CNC.Controls (StartJobConfig) so AppConfig can register the section.
        private void LoadInputs()
        {
            loadingInputs = true;
            try
            {
                var s = Section;
                if (s == null)
                    return;
                isImperial = s.IsImperial;
                NumericField.SetIsImperial(grpStock, isImperial);
                fldWidth.Value = s.Width;
                fldHeight.Value = s.Height;
                fldThickness.Value = s.Thickness;
                fldSpacer.Value = s.SpacerThickness;
                fldCornerMargin.Value = s.CornerTravelMarginMm;
                fldKeepOutInset.Value = s.KeepOutInset;
                cbxWcs.SelectedIndex = Math.Max(0, Math.Min(5, s.Wcs - 1));
                chkSetOrigin.IsChecked = s.SetOrigin;
                chkMeasure.IsChecked = s.Measure;
                chkRotate.IsChecked = s.ApplyRotation;
                chkExactSize.IsChecked = s.ExactSize;
                chkSetTloRef.IsChecked = s.SetTloRef;
                cbxMaterial.SelectedItem = cbxMaterial.Items.Cast<string>().FirstOrDefault(m => m == s.Material);
                RestoreMeasured(s.MeasuredResult);
                pendingVerifyToolId = s.VerifyFlyoverToolId;   // applied by RefreshVerifyTouchAvailability, which builds the list
                IsTouchPlate = s.Probe == "TouchPlate";
                UpdateProbeWarning();   // may fall back to 3D Probe if the touch-plate definition no longer exists
                // Corner is always front-left now; the probe comes from the selected probe definition - both dropped.
                UpdateThicknessWarning();

                // Geometry panel (Dynamic fixture only) + height map options. ProbeEdge itself can't be applied
                // yet - geometryVm doesn't exist until the Dynamic fixture is actually selected (EnsureGeometryVm) -
                // so stash it and apply once that vm is created.
                rbGeomInternal.IsChecked = s.GeomInternal;
                rbGeomExternal.IsChecked = !s.GeomInternal;
                chkIsCircle.IsChecked = s.GeomIsCircle;
                fldCenterPasses.Value = s.GeomCenterPasses;
                pendingGeomProbeEdge = s.GeomProbeEdge;
                chkHeightMap.IsChecked = s.HeightMap;
                fldHeightMapGridX.Value = s.HeightMapGridX;
                fldHeightMapGridY.Value = s.HeightMapGridY;
                UpdateGeometryPanel();   // re-check the conductive-stock warning against the just-loaded Material/Probe
            }
            catch { /* start with defaults */ }
            finally
            {
                loadingInputs = false;
                sizeFieldsTouched = false;   // these are last session's leftovers, not yet confirmed for THIS job
                // Paint the restored measurement and re-enable Copy size / Verify skew. Inside finally so a
                // partial load still leaves the readout agreeing with whatever actually made it into the fields,
                // rather than showing "X = -" over a set of corners that are sitting right there.
                ShowResult();
            }
        }

        private void SaveInputs()
        {
            try
            {
                Section = new StartJobSettings
                {
                    Width = fldWidth.Value,
                    Height = fldHeight.Value,
                    Thickness = fldThickness.Value,
                    SpacerThickness = fldSpacer.Value,
                    CornerTravelMarginMm = fldCornerMargin.Value,
                    KeepOutInset = fldKeepOutInset.Value,
                    IsImperial = isImperial,
                    Corner = SelectedCorner.ToString(),
                    Wcs = cbxWcs.SelectedIndex + 1,
                    SetOrigin = chkSetOrigin.IsChecked == true,
                    Measure = chkMeasure.IsChecked == true,
                    ApplyRotation = chkRotate.IsChecked == true,
                    ExactSize = chkExactSize.IsChecked == true,
                    SetTloRef = chkSetTloRef.IsChecked == true,
                    Probe = IsTouchPlate ? "TouchPlate" : "ThreeDProbe",
                    Fixture = SelectedFixture?.Name ?? string.Empty,
                    GeomInternal = rbGeomInternal.IsChecked == true,
                    GeomIsCircle = chkIsCircle.IsChecked == true,
                    GeomProbeEdge = (geometryVm?.ProbeEdge ?? Edge.None).ToString(),
                    GeomCenterPasses = Math.Max(1, (int)fldCenterPasses.Value),
                    HeightMap = chkHeightMap.IsChecked == true,
                    HeightMapGridX = fldHeightMapGridX.Value,
                    HeightMapGridY = fldHeightMapGridY.Value,
                    Material = cbxMaterial.SelectedItem as string ?? string.Empty,
                    MeasuredResult = SerializeMeasured(),
                    VerifyFlyoverToolId = (cbxVerifyTool?.SelectedValue as int?) ?? VerifyToolNone,
                    SafeZ = 20d
                };
                AppConfig.Settings.Save();
            }
            catch { }
        }

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            DebugLog.Write("run", string.Format("Run_Click: enter - unattended={0} program={1} chars",
                unattended, program?.Length ?? 0));

            if (model == null)
            {
                DebugLog.Write("run", "Run_Click: STOPPED - no model (view not bound)");
                return;
            }

            // Generating from inside Run is one continuous action, and it hands off to the Job tab on its
            // way through (HandOffToJobTab) - so this run arrives there in the same breath as the operator
            // does, and still owes them the look-before-it-moves beat. Same for "Generate and Run".
            bool generatedInThisRun = false;
            if (string.IsNullOrWhiteSpace(program))
            {
                Generate_Click(sender, e);
                generatedInThisRun = true;
            }
            if (string.IsNullOrWhiteSpace(program))
            {
                DebugLog.Write("run", "Run_Click: STOPPED - still no program after Generate");
                if (string.IsNullOrEmpty(model.Message))
                    model.Message = "Setup has no program to run - Generate first.";
                return;
            }

            // Asked even for an unattended run: it is about the plate in the operator's hand, not a routine
            // confirmation, and it has its own switch in App settings.
            if (!TouchPlateCheckDialog.Confirm(model, Window.GetWindow(this) ?? Application.Current.MainWindow, IsTouchPlate))
                return;

            measureRun = chkMeasure.IsChecked == true;
            ResetResults();

            // "Probe height map" needs the origin Start Job is about to set (and, for the default Dynamic
            // corner-fence run, the measured size) - run it from the terminal callback below. Step 7: this
            // used to be a pendingHeightMap flag consumed by an IsJobRunning->false watch, which under the
            // old multi-burst engine could fire at a burst boundary and also fired after a CANCELLED run;
            // onDone's jobFinished is the genuine program end, so a Stop/cancel no longer height-maps.
            bool wantHeightMap = chkHeightMap.IsChecked == true && chkHeightMap.IsEnabled;

            // Run control (status, feed hold, override, MDI) is fixed at the main-window bottom and always
            // visible (Phase 2c), so the run can be driven without leaving this tab - no floating panel needed.

            // Macro path: NGC-safe, shows the (MBOX,...) confirmation. confirm:true gives the operator a
            // final "run?" before any motion (skipped when unattended - see GenerateAndRun). Claim
            // result-parsing rights for THIS instance before kicking it off - see _activeRunner's own field
            // comment for why this can't just be a start/stop bool around the call.
            _activeRunner = this;

            // Capture EVERYTHING this run needs before the tab switch below. Switching away calls
            // Activate(false) on this view SYNCHRONOUSLY, and that used to clear `program` - reading it
            // after the switch handed the runner an empty string, and Run's own "nothing to do" early-out
            // then reported SUCCESS while loading nothing at all: the Job tab came up empty with no error
            // anywhere (2026-08-11, 0c457451). The handoff (handedToJobTab) now keeps the field alive
            // across our own switch, so this is belt-and-braces rather than load-bearing - but the field
            // is still cleared on a genuine tab-leave, and reading state back across a synchronous
            // deactivation is the habit that caused it. Capture first, read the locals.
            string toRun = program;
            string runName = "Setup " + (SelectedFixture?.Name ?? string.Empty);

            // Normally the operator is already ON the Job tab looking at this program: Generate put it
            // there and took them with it (HandOffToJobTab), which is the smoother half of the two - the
            // program is on screen before anything moves, and Run is pressed against what they can see.
            // The switch here is now only for the paths that skipped that handoff: Run pressed after
            // coming back to this tab, or a host with no tab seam. Ownership is taken the same way either
            // way, so the run bar keeps pointing here until the run's terminal (EndHandoff).
            bool switchedHere = false;
            if (!handedToJobTab && MacroProcessor.SwitchToTab != null)
            {
                handedToJobTab = true;
                MacroProcessor.SwitchToTab(ViewType.GRBL);
                switchedHere = true;
            }

            // Three seconds between arriving on the Job tab and the first motion: enough to refocus on the
            // view you were just moved to, and to see the toolpath before a probe cycle begins. Zero when
            // Generate did the handoff earlier and the operator has been looking at the program since -
            // they pressed Run against what is on screen, and a countdown there is just a delay.
            int startDelay = switchedHere || generatedInThisRun || unattended ? 3000 : 0;

            // Read AFTER any switch above (which can release the borrow): whether OUR program is still the
            // loaded job is what decides if Run pushes another slot. MacroProcessor.Run re-checks the same
            // thing rather than taking this on trust - IsHandedOff IS that check, so this is now the same
            // question asked of the same record rather than of a private flag that had to be kept in step.
            bool alreadyLoaded = MacroProcessor.IsHandedOff(model, runName);

            // The return value was discarded here, so a refused run - a gate, a cancelled confirmation,
            // prerequisites unmet - left the operator on the Job tab watching nothing happen with no
            // explanation offered. Reported below.
            bool runStarted = MacroProcessor.Run(model, runName, toRun, true, unattended,
                onDone: jobFinished =>
                {
                    // EndHandoff is the handoff's own onHandoffEnd now (it runs just before this, for every
                    // Generate-first tab), so it is no longer called from here - it was the prototype the
                    // shared callback was generalised from.
                    // The height map pass first (it is the rest of what the operator asked for), THEN any
                    // held-back advice. RunHeightMapPass blocks until the grid is probed, so the warning
                    // lands after it rather than on top of it.
                    DebugLog.Write("heightmap", string.Format(
                        "run finished: jobFinished={0} wantHeightMap={1} - height map pass {2}",
                        jobFinished, wantHeightMap, jobFinished && wantHeightMap ? "WILL RUN" : "SKIPPED"));
                    Dispatcher.BeginInvoke(new System.Action(() =>
                    {
                        if (jobFinished && wantHeightMap)
                            RunHeightMapPass();
                        ShowPendingSizeWarning();
                    }));
                },
                startDelayMs: startDelay,
                alreadyPushed: alreadyLoaded);

            if (!runStarted)
            {
                DebugLog.Write("run", "StartJobView: MacroProcessor.Run returned false - the run was refused");
                // The refusing gate has usually shown its own dialog (prerequisites, busy, EXPR). This is
                // the backstop for the ones that decline quietly, so the Job tab never just sits there.
                if (string.IsNullOrEmpty(model.Message))
                    model.Message = "Setup did not start - see the status log for the reason.";
            }
        }

        // Backs the "Generate and Run" mode-dropdown entry (see MacroProcessor.SupportsGenerateAndRun) -
        // build the program and stream it in one step, skipping Generate_Click's own routine "carried over"
        // confirmation and MacroProcessor.Run's routine run-confirmation/(MBOX) prompts. Genuine safety gates
        // (out-of-travel size, low Safe Z delta, G28 not set) are NOT gated on 'unattended' at their own call
        // sites and still prompt even here.
        private bool unattended = false;
        private void GenerateAndRun()
        {
            unattended = true;
            try
            {
                DebugLog.Write("run", "GenerateAndRun: generating...");
                Generate_Click(null, null);

                if (string.IsNullOrWhiteSpace(program))
                {
                    // Generate produced nothing, so there is nothing to run. Whatever refused inside
                    // Generate_Click has usually said so - but this path used to end here in silence,
                    // which from the operator's side is a Run button that did nothing at all.
                    DebugLog.Write("run", "GenerateAndRun: STOPPED - Generate produced no program, Run not attempted");
                    if (model != null && string.IsNullOrEmpty(model.Message))
                        model.Message = "Setup did not generate a program - nothing to run.";
                    return;
                }

                DebugLog.Write("run", string.Format("GenerateAndRun: generated {0} chars, running", program.Length));
                Run_Click(null, null);
            }
            finally
            {
                unattended = false;
            }
        }

        // Continuation after a Setup run whose "Probe height map" checkbox was on: open the Height Map
        // view, filled in for the stock just measured, and leave the operator to press Start.
        //
        // An extra STEP, not a hidden one. Setup used to drive an unshown HeightMapView's probing engine
        // from here; it failed silently twice on real hardware, because an unrealized view has no probe
        // selected and the refusal is a message box behind a window. The operator's instruction after the
        // second failure was to make it a visible step in the tab that owns this job, which is also the one
        // place the whole thing is already explained on screen.
        private void RunHeightMapPass()
        {
            double w = measuredX ?? fldWidth.Value, h = measuredY ?? fldHeight.Value;
            DebugLog.Write("heightmap", string.Format(
                "RunHeightMapPass: handing over to the Height Map tab - area {0:0.###} x {1:0.###}, grid {2:0.##} x {3:0.##}",
                w, h, fldHeightMapGridX.Value, fldHeightMapGridY.Value));

            if (w <= 0d || h <= 0d)
            {
                DebugLog.Write("heightmap", "RunHeightMapPass: ABANDONED - the stock area is zero");
                return;
            }

            var main = Application.Current.MainWindow as MainWindow;
            var view = main?.OpenViewWindow(ViewType.HeightMap) as HeightMapView;
            if (view == null)
            {
                DebugLog.Write("heightmap", "RunHeightMapPass: the Height Map view is not available in this build");
                AppDialogs.Show("Setup is done, but the Height Map view could not be opened - open it from Tools when you are ready to probe.",
                    "Probe height map", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            view.PrepareForSetup(model, w, h, fldHeightMapGridX.Value, fldHeightMapGridY.Value);
        }

        // Verify skew: after a measure run, re-establish the WCS (origin + measured rotation) from the retained
        // probed corners and visit each corner of the ideal rectangle in the rotated work frame. If the rotation
        // is right (and the stock square) every point lines up with its corner; one that sits off, or touches
        // low, reveals a bad rotation or an out-of-square (parallelogram) stock. A separate, re-runnable check
        // that reuses the last measurement - it does not disturb the measure program/results.
        //
        // "Touch corners" unticked makes this a FLY-OVER at machine top, which needs no probe at all - see
        // BuildVerifyProgram. Only the touching form needs a 3D probe, so only it is gated on one existing.
        private void VerifySkew_Click(object sender, RoutedEventArgs e)
        {
            if (model == null)
                return;
            bool touch = chkVerifyTouch.IsChecked == true;
            var p = ThreeDProbe();
            if (p == null && touch)
            {
                // NOT the shared HmSelectProbe string. That says "select a probe definition first" - which names
                // no particular probe, and on a library that already HAS two (tool setter, touch plate) reads as
                // nonsense. Say which kind is missing, and say that the check can run without one, because it
                // can: untick "Touch corners" and it flies over the same six points at machine top.
                AppDialogs.Show("Touching the corners needs a 3D probe, and none is defined - a touch plate or tool setter cannot probe the stock's top face at each corner.\n\n" +
                                "Untick \"Touch corners\" to run the check as a fly-over instead: the machine visits the same six points at machine top so you can sight the tool tip against each corner. Nothing descends and no probe is needed.\n\n" +
                                "To probe instead, add a 3D probe under Machine Setup > Probe definitions.",
                    "Verify skew", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            if (!(Has(1) && Has(2) && Has(3) && Has(4)))
            {
                AppDialogs.Show("Measure the stock first - all four corners must be probed before the skew can be verified.",
                    "Verify skew", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            string verify = BuildVerifyProgram(p, cbxWcs.SelectedIndex + 1, touch);
            EnsureProgramView();
            programView.SetProgramText(verify);
            programView.Connect();
            MacroProcessor.Run(model, "Verify skew", verify, true);
        }

        // touch == false turns this into a FLY-OVER: the six frame points are visited at machine top and nothing
        // descends, so no probe is needed, nothing can reach the stock, and no tool-length offset is involved.
        // You sight the tip against each corner instead of feeling for it. Worth having because the touching
        // form's resolution is set by the probe tip radius anyway (3+ mm on a touch-plate-sized tip), so a
        // frame that is rotated or displaced wrong shows up to the eye about as well as it does to the probe.
        // Scribe square: cut a shallow rectangle inset 10 mm from the measured frame, with the selected V-bit.
        //
        // Every other check in this panel judges a POINT, and a point can only be judged by eye. A scribed line
        // turns an angular error into a TAPER measured with calipers, over the full length of the stock: if the
        // rotation is right the gap from the scribed line to the front edge is a constant 10 mm end to end, and
        // a sign error would show as that gap tapering by 2 * length * sin(angle) - 2.6 mm on this stock, which
        // no eyeball check at a corner could ever have resolved. That is how the original sign error survived.
        private void ScribeSquare_Click(object sender, RoutedEventArgs e)
        {
            if (model == null)
                return;
            var vbit = VerifyFlyoverTool();
            if (vbit == null)
            {
                AppDialogs.Show("Select a V-bit first - the scribe needs to know which tool it is cutting with, both to re-reference its length and to pick a speed and feed for it.",
                    "Scribe square", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            if (!(Has(1) && Has(2) && Has(3) && Has(4)))
            {
                AppDialogs.Show("Measure the stock first - all four corners must be probed before a square can be scribed against them.",
                    "Scribe square", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            string scribe = BuildScribeProgram(vbit, cbxWcs.SelectedIndex + 1);
            EnsureProgramView();
            programView.SetProgramText(scribe);
            programView.Connect();
            MacroProcessor.Run(model, "Scribe square", scribe, true);
        }

        private string BuildScribeProgram(CustomTool vbit, int wcsP)
        {
            const double inset = 10d;        // from every edge of the measured frame
            const double depth = 0.25d;      // below the probed surface - a line to read, not a cut
            const double clearZ = 5d;        // above the surface between the plunge and the retract

            // Same frame Verify skew builds: FL is the origin, the front edge is work +X.
            double rot = Math.Atan2(cornerY[2].Value - cornerY[1].Value, cornerX[2].Value - cornerX[1].Value);
            double rotDeg = rot * 180d / Math.PI;
            double cos = Math.Cos(rot), sin = Math.Sin(rot);
            double WXc(int c) { double dx = cornerX[c].Value - cornerX[1].Value, dy = cornerY[c].Value - cornerY[1].Value; return dx * cos + dy * sin; }
            double WYc(int c) { double dx = cornerX[c].Value - cornerX[1].Value, dy = cornerY[c].Value - cornerY[1].Value; return -dx * sin + dy * cos; }

            // The PROBED frame, not the measured means. measuredX/Y average the two opposite spans, so a
            // rectangle built from them sits at 10 mm from nothing in particular; built from the frame being
            // verified, "the gap to the front edge is exactly 10 mm" becomes an exact prediction to check.
            double fx = WXc(2), ly = WYc(3);

            // Inset TOWARD the interior, and the interior's Y direction depends on the machine's handedness -
            // WY(3) is signed for exactly that reason, and assuming +Y is what once drove a probe off the table
            // into Alarm:2. With a negative ly the whole rectangle lives in negative work Y, so both insets flip
            // with it. fx is a length and always positive.
            double yDir = ly < 0d ? -1d : 1d;
            double x0 = inset, x1 = fx - inset;
            double y0 = inset * yDir, y1 = ly - inset * yDir;

            // Work Z at a point, from a BILINEAR interpolation of the four probed corner tops. The stock is not
            // flat - this one spans 0.3 mm - so a single datum would scribe deep at one corner and miss at
            // another. Work Z0 is corner 1's top, hence the subtraction.
            //
            // Along each side of the rectangle one parameter is constant, so bilinear collapses to LINEAR: a
            // single G1 carrying X, Y and Z is exact over that side and no segmentation is needed.
            double z1 = cornerZ[1] ?? 0d, z2 = cornerZ[2] ?? z1, z3 = cornerZ[3] ?? z1, z4 = cornerZ[4] ?? z1;
            double SurfZ(double x, double y)
            {
                double u = fx > 1e-6 ? x / fx : 0d, v = Math.Abs(ly) > 1e-6 ? y / ly : 0d;
                double z = (1d - u) * (1d - v) * z1 + u * (1d - v) * z2 + (1d - u) * v * z3 + u * v * z4;
                return z - z1;                                  // machine -> work Z
            }
            double CutZ(double x, double y) { return SurfZ(x, y) - depth; }

            // Speeds and feeds from the same advisor the Odd Jobs dialog uses, for THIS tool in THIS material -
            // a V-bit and a chamfer bit share the advisor's conical path ("chamfer"). Recommended values can be
            // absent (an unknown material), so each falls back to something conservative rather than to zero,
            // which would be a feed of nothing and a spindle that never starts.
            var rec = FeedsSpeedsAdvisor.Evaluate(new FeedsSpeedsOperation
            {
                Id = "scribe",
                Strategy = "adaptive",
                Tool = new FeedsSpeedsTool { Name = vbit.Name, Type = "chamfer", DiameterMm = vbit.DiameterMm, Flutes = vbit.Flutes },
                Current = new FeedsSpeedsCurrent { AxialStep = depth }
            }, cbxMaterial.SelectedItem as string ?? string.Empty);
            FeedsSpeedsAdvisor.ApplyMachineLimits(rec);
            double rpm = rec.Rpm.Recommended ?? (vbit.DefaultRpm > 0d ? vbit.DefaultRpm : 16000d);
            double feed = rec.CuttingFeed.Recommended ?? 1000d;
            double plunge = rec.PlungeFeed.Recommended ?? 300d;

            var b = new StringBuilder();
            void L(string s) { b.Append(MacroRunner.SanitizeParens(s)).Append('\n'); }

            L(string.Format(CultureInfo.InvariantCulture,
                "(Scribe square - a {0}mm-deep rectangle inset {1}mm from the measured frame, cut with the {2}.)", N(depth), N(inset), vbit.Name));
            L("(Measure the scribed line against each stock edge afterwards. The gap to the FRONT edge is the rotation check - it should be constant end to end.)");
            L("(The other three gaps taper by however far out of square the stock is; that is the stock, not the frame.)");
            MacroProcessor.EmitProgramHeader(L, "connected, homed, noalarm, nog92, EXPR, G30");
            MacroProcessor.EmitModalDefaults(L);

            L(WcsCode(wcsP) + "  (activate the WCS the measure set - origin)");
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R0", pCode(wcsP)));
            L("G53 G0 Z0");
            L("(WAITIDLE)");
            L(string.Format(CultureInfo.InvariantCulture,
                "(MBOX, OKCANCEL, THIS CUTS. It scribes a {0}mm-deep rectangle {1}mm inside every edge of the measured frame, {2} x {3}mm, with the {4} at {5} RPM. The mark is PERMANENT and lands on the part unless your part is inset further than {1}mm. It follows the probed surface, so the depth holds across the stock's {6}mm of flatness. Click OK to cut.)",
                N(depth), N(inset), N(x1 - x0), N(Math.Abs(y1 - y0)), vbit.Name, N(Math.Round(rpm)), N(Flatness() ?? 0d)));
            L("(WAITIDLE)");
            L("G53 G0 Z0");

            // Tool change BEFORE the rotation goes on: tc.macro does G53 moves and probes the toolsetter, and
            // the G43.1 it applies is what puts this tool's length in the frame the corners were measured in.
            L(string.Format("(--- change to {0} ---)", vbit.Name));
            L(string.Format("M6 T{0}", vbit.Id.ToString(CultureInfo.InvariantCulture)));
            L("(WAITIDLE)");
            L("G53 G0 Z0");

            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} X{1} Y{2} R{3}", pCode(wcsP),
                    N(cornerX[1].Value * cos + cornerY[1].Value * sin),
                    N(-cornerX[1].Value * sin + cornerY[1].Value * cos),
                    N(rotDeg)));

            L(string.Format("M3 S{0}", N(Math.Round(rpm))));
            L("(WAITIDLE)");
            L(string.Format("(--- scribe {0} x {1}mm, {2}mm inside the frame ---)", N(x1 - x0), N(Math.Abs(y1 - y0)), N(inset)));
            L(string.Format("G0 X{0} Y{1}", N(x0), N(y0)));
            L(string.Format("G0 Z{0}", N(SurfZ(x0, y0) + clearZ)));
            L(string.Format("G1 Z{0} F{1}", N(CutZ(x0, y0)), N(plunge)));
            // Round trip, closing on the start corner. Z on every move: bilinear is linear along a side, so the
            // controller's own interpolation follows the surface exactly between these endpoints.
            L(string.Format("G1 X{0} Y{1} Z{2} F{3}", N(x1), N(y0), N(CutZ(x1, y0)), N(feed)));
            L(string.Format("G1 X{0} Y{1} Z{2}", N(x1), N(y1), N(CutZ(x1, y1))));
            L(string.Format("G1 X{0} Y{1} Z{2}", N(x0), N(y1), N(CutZ(x0, y1))));
            L(string.Format("G1 X{0} Y{1} Z{2}", N(x0), N(y0), N(CutZ(x0, y0))));
            L(string.Format("G0 Z{0}", N(SurfZ(x0, y0) + clearZ)));
            L("M5");
            L("(WAITIDLE)");

            // Park at G30 exactly as Verify skew does - rotation cleared for the G53 moves, restored after.
            L("(--- park at G30 ---)");
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R0", pCode(wcsP)));
            L("G53 G0 Z0");
            L("G53 G0 X[#5181] Y[#5182]");
            L("G53 G0 Z[#5183]");
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R{1}", pCode(wcsP), N(rotDeg)));
            L("M2");
            return b.ToString();
        }

        private string BuildVerifyProgram(ProbeDefinition p, int wcsP, bool touch)
        {
            // Inset so the probe tip's EDGE sits on the corner. A fly-over wants the tip ON the corner - there is
            // nothing being felt for - and it must also work with no probe defined at all, hence the 0.
            // Inset so the tool's EDGE sits on the corner, in BOTH modes.
            //
            // Probing has to: the tip must be over the stock or the G38.3 finds nothing. The fly-over used to
            // inset by nothing, putting the tool CENTRE on the corner - which sounds like the honest choice and
            // is the wrong one, because a 1/4" tool centred on a corner COVERS the corner. The operator is then
            // sighting at the one thing the tool is hiding. Reported by the user after running it.
            //
            // Inset by the radius and the tool sits fully on the stock with its circumference passing through
            // the corner point: both edges stay visible running away from where the tool's edge meets them, and
            // the judgement becomes "does it just kiss the corner" instead of "what is under there".
            //
            // The fly-over's diameter is whatever is actually in the collet, not a probe's tip - there may be no
            // 3D probe defined at all on this setup. ActiveOrFallbackProbeDiameter prefers a loaded program's
            // (TOOL T=n D=..) comment and falls back to the probe definition's own fallback-diameter field,
            // which documents itself as exactly this. No probe definition at all -> no inset, rather than throw.
            // A V-BIT NEEDS NO INSET AT ALL - its tip is a point, so the point goes on the corner. That is the
            // whole reason the picker is restricted to V-bits: there is no "which kind did I get" question left
            // to answer at this line. Without one, the tool in the collet is round and must be inset.
            var flyTool = touch ? null : VerifyFlyoverTool();
            var flyProbe = touch ? p : ActiveProbe();
            double r = flyTool != null ? 0d
                     : flyProbe == null ? 0d
                     : (touch ? flyProbe.ProbeDiameter : ActiveOrFallbackProbeDiameter(flyProbe)) / 2d;
            double search = touch && p.ProbeFeedRate > 0d ? p.ProbeFeedRate : 200d;
            const double probeDepth = 3d;                            // work Z: probe to 3 below the corner's own top

            // Fly-over sight height: Safe Z delta ABOVE each corner's own measured top, in MACHINE coordinates -
            // the same field, and the same meaning, the measure uses for its corner-to-corner crossing height.
            // Machine top would need no assumption at all, but it sits ~104 mm over the work on this machine and
            // you cannot judge a corner down a sight line that long, which is the whole point of the mode.
            //
            // 2 mm, not Safe Z delta. Safe Z delta plus the plate came to 37 mm on this setup, and at 37 mm you
            // cannot see whether the tip is on the corner or 3 mm off it - which is the entire question the
            // fly-over exists to answer. A sight gap has to be small enough to read.
            //
            // 2 mm is honest here in a way it would not be anywhere else, because the height is measured from
            // cornerZ - the stock top AS THE MEASURE PROBED IT, in the tool-length frame that was active at the
            // time. Same tool still fitted, same offset, and machine Z of cornerZ + 2 puts the tip exactly 2 mm
            // over the surface. The frame is self-consistent; nothing is being estimated.
            //
            // What breaks that is a TOOL CHANGE between the measure and the check, and the restore feature makes
            // it likelier rather than less - a measurement reloaded from a previous session may have been taken
            // with something else entirely. At 2 mm there is no margin left to absorb the difference, so the
            // operator is told before the machine moves: the prompt states the gap, states the assumption, and
            // names the measure's date when the corners came out of storage rather than out of this session.
            //
            // The plate term is gone with it. 2 mm above the STOCK top is inside a touch plate still sitting on
            // the stock (cornerZ is #<_corner_z>, already plate-corrected), so the prompt says to take it off -
            // a height cannot be chosen that is both a usable sight gap and clear of an object nobody knows is
            // there. Crossing between corners is still at machine top, so only the descent is ever this low.
            const double flySightGap = 2d;

            // Corner work coords in the measure's rotated frame: transform each probed corner (machine) about the
            // FL origin by the applied rotation. FR defines +X (front edge); BL gives the Y direction whose SIGN
            // depends on the machine's handedness - never assume +Y (that sent the probe off the table -> Alarm:2).
            double rot = Math.Atan2(cornerY[2].Value - cornerY[1].Value, cornerX[2].Value - cornerX[1].Value);
            double rotDeg = rot * 180d / Math.PI;
            double cos = Math.Cos(rot), sin = Math.Sin(rot);
            double WX(int c) { double dx = cornerX[c].Value - cornerX[1].Value, dy = cornerY[c].Value - cornerY[1].Value; return dx * cos + dy * sin; }
            double WY(int c) { double dx = cornerX[c].Value - cornerX[1].Value, dy = cornerY[c].Value - cornerY[1].Value; return -dx * sin + dy * cos; }

            double fx = WX(2);                                       // FR work X (front-edge length, positive)
            double ly = WY(3);                                       // BL work Y (signed)
            var b = new StringBuilder();
            void L(string s) { b.Append(MacroRunner.SanitizeParens(s)).Append('\n'); }

            // Visit one work-coord point: inset toward the stock centre by the tip radius, cross to it at MACHINE
            // TOP, then either probe down or just pause to be looked at. Handedness-agnostic: the inset direction
            // comes from the centre, never an assumed sign.
            //
            // THE DESCENT IS ENTIRELY A PROBING MOVE, and that is the safety property, not a detail. This used to
            // rapid "G0 Z10" - a WORK Z, ten above where work Z0 was set - and then probe the last 13 mm. Work Z0
            // only means the stock top while the tool-length offset that was active during the measure is still
            // active, and this program asks you to fit a 3D probe, which is exactly a tool change. Measure with
            // the touch plate, verify with the probe, and that rapid aims at a height wrong by the difference in
            // tool length - straight into the stock at G0 if the probe is the longer of the two. A G38.3 stops on
            // contact, so with the whole descent probing, a stale offset can only make it touch high or miss.
            //
            // Each corner targets ITS OWN measured top (cornerZ, machine, relative to corner 1 which is work Z0),
            // so the stock's own flatness is followed rather than assumed away - this stock spans 0.3 mm.
            double cx = fx / 2d, cy = ly / 2d;
            // stayLow: this point and the previous one are a PAIR - the ideal rectangle corner and the corner
            // actually probed - and the whole value of the pair is seeing the gap BETWEEN them, which is often
            // well under a millimetre. Retracting 100 mm to machine top and coming back down somewhere new
            // destroys exactly that: you are comparing two positions from memory, several seconds apart, with
            // a full-height move in between, and nothing tells you which way it shifted. Crossing the gap at
            // the sight height instead makes the difference something you watch happen. Reported by the user
            // after running it, and they are right - the pair is the one place the retract costs more than it
            // buys. Fly-over only: in probing mode the tool is standing ON the surface after a G38.3, and
            // moving XY at that height would drag it across the stock.
            void Touch(double px, double py, int zc, string label, bool stayLow = false, bool holdLow = false)
            {
                double dx = cx - px, dy = cy - py, len = Math.Sqrt(dx * dx + dy * dy);
                double ix = len < 1e-6 ? px : px + r * dx / len;
                double iy = len < 1e-6 ? py : py + r * dy / len;
                L(string.Format("(--- {0} ---)", label));
                if (!stayLow)
                    L("G53 G0 Z0");                                 // machine top - clear of the stock for ANY tool
                L(string.Format("G0 X{0} Y{1}", N(ix), N(iy)));     // work XY (rotation applied)
                L("(WAITIDLE)");
                if (touch)
                {
                    // Work Z of "probeDepth below this corner's own top". Reached ONLY by probing - see above.
                    // The per-corner term falls back to 0 (corner 1's top, i.e. work Z0) if that corner's Z
                    // never arrived: Has() only proves X and Y, and a target built from a null is not a target.
                    double dz = cornerZ[zc].HasValue && cornerZ[1].HasValue ? cornerZ[zc].Value - cornerZ[1].Value : 0d;
                    double targetZ = dz - probeDepth;
                    L(string.Format("G38.3 Z{0} F{1}", N(targetZ), N(search)));   // no-error probe; stops on contact
                    L("G53 G0 Z0");                                 // retract to machine top
                }
                else
                {
                    // Descend ONLY once the tool is already over the point, and retract before the next crossing -
                    // so the low height is never held while travelling. G53 names Z alone, which holds X/Y at the
                    // parser's position; correct here because the work-XY move above just set it, and no G10 L2 R
                    // write intervenes (that is the combination EmitRotationWrite exists for).
                    if (cornerZ[zc].HasValue)
                    {
                        // Already at the sight height when stayLow - the XY move above crossed the gap at it.
                        if (!stayLow)
                            L(string.Format("G53 G0 Z{0}", N(cornerZ[zc].Value + flySightGap)));
                        L("G4 P2");                                 // hold still long enough to sight the tip
                        if (!holdLow)
                            L("G53 G0 Z0");                         // back to machine top before moving on
                    }
                    else
                        L("G4 P2");                                 // no measured top for this corner - stay high
                }
            }

            L(touch
                ? "(Verify skew - touch each corner in the rotated work frame. Each should touch the surface right at the corner.)"
                : string.Format("(Verify skew, FLY-OVER - visit each corner in the rotated work frame, crossing at machine top and dropping to {0}mm above each corner's measured top. Nothing is probed. Each point is inset by the tool RADIUS, so the tool's edge should sit on the corner - not its centre.)", N(flySightGap)));
            L("(Front-left/right define the frame (ideal == measured).)");
            L("(Back-left/right are visited twice: the ideal rectangle point, then the actual probed corner - the gap between the two is the out-of-square amount.)");
            // G53 is NonModal_AbsoluteOverride, which gcode.c's rotation block explicitly exempts, so a G53 move
            // under an active rotation is fine - confirmed by reading the firmware 2026-09-16, replacing an older
            // "never mix them" rule of thumb. What is NOT fine is a G53 move right after a G10 L2 R write on the
            // active WCS; that is what EmitRotationWrite exists to repair.
            MacroProcessor.EmitProgramHeader(L, "connected, homed, noalarm, nog92, EXPR, G30");
            MacroProcessor.EmitModalDefaults(L);
            if (touch && GrblInfo.HasToolSetter)
                L(string.Format(GrblCommand.ProbeSelect, p.ProbeType == ProbeType.ToolSetter ? 1 : 0));

            // Use the WCS the measure set (origin), rotation cleared for now - the real one goes on below, with
            // the counter-rotated origin, once the machine is parked.
            L(WcsCode(wcsP) + "  (activate the WCS the measure set - origin)");
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R0", pCode(wcsP)));

            L("G53 G0 Z0");                                         // lift to machine top
            L("(WAITIDLE)");
            L(touch
                ? "(MBOX, OKCANCEL, Install the 3D probe. This touches each corner to check the skew. Click OK to start.)"
                : string.Format("(MBOX, OKCANCEL, Fly-over check - the machine visits each corner of the measured frame, crossing at machine top and dropping to {0}mm above the measured stock top at each one. Nothing is probed. {2}{1} Take off the touch plate if one is still on the stock - {0}mm above the stock top is inside it. That gap is measured from the tops this measure probed, so it is only {0}mm if the SAME tool and tool-length offset are still in the spindle. Click OK to start.)",
                    N(flySightGap),
                    measuredRestoredUtc.HasValue
                        ? " NOTE: these corners were RESTORED from the measure of " + measuredRestoredUtc.Value.ToLocalTime().ToString("ddd d MMM HH:mm") + ", not measured this session."
                        : string.Empty,
                    flyTool != null
                        ? "It first changes to the " + flyTool.Name + ", which also re-references the tool length - look for its POINT sitting on each corner."
                        : "Each point is inset by the tool radius, so look for the EDGE of the tool on the corner, not its centre."));
            L("(WAITIDLE)");
            L("G53 G0 Z0");                                         // re-lift after the prompt (still R0)

            // Tool change BEFORE the rotation goes on and before any corner is visited. Two things ride on
            // this happening here: tc.macro does G53 moves and probes the toolsetter, which is cleanest with
            // the rotation still at R0; and the G43.1 it applies against the machine-wide baseline is what puts
            // the V-bit's tool length in the SAME frame the corners were measured in - which is what makes the
            // 2mm sight gap a real 2mm instead of an assumption about what is in the spindle.
            if (flyTool != null)
            {
                L(string.Format("(--- change to {0} - its point sights each corner, and the M6 re-references the tool length ---)", flyTool.Name));
                L(string.Format("M6 T{0}", flyTool.Id.ToString(CultureInfo.InvariantCulture)));
                L("(WAITIDLE)");
                L("G53 G0 Z0");                                     // back to machine top after the change
            }

            // Apply the measured skew rotation. From here on ONLY work-coord moves are issued (no G53), so a
            // machine-move/rotation interaction can't arise.
            //
            // The ORIGIN is restated here alongside R, counter-rotated, rather than inherited from whatever the
            // measure left in this WCS. grblHAL pivots about MACHINE zero (machine = R(rot)*(work + offset)), so
            // the offset that puts work zero on the probed corner is R(-rot)*C - and this button is enabled on
            // four probed corners alone, with no requirement that the measure applied a rotation at all. Reading
            // the origin from the WCS would therefore test a frame nobody built: a raw origin under a rotation
            // this program itself just switched on. Writing both from the retained corners makes the check
            // self-contained and identical whichever way the measure ran.
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} X{1} Y{2} R{3}", pCode(wcsP),
                    N(cornerX[1].Value * cos + cornerY[1].Value * sin),
                    N(-cornerX[1].Value * sin + cornerY[1].Value * cos),
                    N(rotDeg)));

            // Order matches the Measure / Start-Job numbering: 1=FL, 2=FR, 3=BL, 4=BR.
            // The Z argument is which corner's measured top this point sits on - the two "ideal rectangle"
            // points belong to the same physical corner as the measured one they are paired with.
            // The back corners come in PAIRS: ideal rectangle point, then the corner actually probed. In the
            // fly-over the first of each pair holds the sight height (holdLow) and the second crosses to it at
            // that height (stayLow), so the gap between them is watched rather than reconstructed from memory
            // either side of a full-height retract. Probing keeps retracting between every point - see Touch.
            bool pair = !touch;
            Touch(0d, 0d, 1, "front-left (origin)");
            Touch(fx, 0d, 2, "front-right");
            Touch(0d, ly, 3, "back-left - ideal rectangle", holdLow: pair);
            Touch(WX(3), WY(3), 3, "back-left - measured corner", stayLow: pair);
            Touch(fx, ly, 4, "back-right - ideal rectangle", holdLow: pair);
            Touch(WX(4), WY(4), 4, "back-right - measured corner", stayLow: pair);

            // Park back at G30 (where the job started). Clear the rotation for the G53 park moves, park, then
            // restore the skew rotation so the WCS is left as the measure produced it (no move follows - safe).
            L("(--- park at G30 ---)");
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R0", pCode(wcsP)));
            L("G53 G0 Z0");                                         // lift to machine top
            L("G53 G0 X[#5181] Y[#5182]");                          // traverse to G30 X/Y
            L("G53 G0 Z[#5183]");                                   // descend to G30 Z
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R{1}", pCode(wcsP), N(rotDeg)));   // restore the skew rotation
            L("M2");
            return b.ToString();
        }

        // EVERY "G10 L2 ... R..." goes through here. grblHAL corrupts the PARSER's held position whenever a
        // G10 L2 touches the rotation of the coordinate system that is CURRENTLY ACTIVE, and the very next move
        // that leaves an axis unnamed then flies to wherever the corrupted position says.
        //
        // gcode.c (NonModal_Settings, ~4259-4280) converts gc_state.position machine -> work, applies the new
        // coordinate data, then converts work -> machine. The two halves are guarded INDEPENDENTLY when they
        // have to be paired:
        //
        //     to-work   runs if OLD rotation != 0 AND old != new
        //     to-machine runs if NEW rotation != 0
        //
        // so clearing a rotation (old != 0, new == 0) converts to work and NEVER CONVERTS BACK - the parser is
        // left holding work coordinates it believes are machine coordinates. Setting one from zero has the
        // mirror-image fault, and rewriting the same non-zero rotation runs the second half alone.
        //
        // Observed 2026-09-16 and reproduced arithmetically to the millimetre, twice. Clearing a 5 deg rotation
        // on an active G55 whose origin was 129.409,-661.865, with the machine standing at 186.605,-648.070,
        // left the parser holding 0.003,-0.003 - and the next "G53 G0 Z0", a Z-ONLY line, traversed the whole
        // table to machine 0,0 at rapid before carrying on. An earlier run cleared a -0.10 deg rotation and the
        // same Z-only lift dragged X by 1.140 and Y by 0.224; the formula above predicts 1.156 and 0.226.
        //
        // The fix belongs in the firmware (pair the guards) and is tracked separately. Here we repair the damage
        // at the only place it can be caused: after the write, command an absolute move that NAMES X and Y, so
        // the parser's position is overwritten with a target rather than carried forward. Naming them from
        // #<_abs_x>/#<_abs_y> is what makes this self-correcting - those read the STEPPER position (ngc_params.c
        // _absolute_pos), not the parser's, so they are true no matter how corrupt gc_state.position is.
        //
        // The G4 P0 is load-bearing, not politeness. Those parameters are read at PARSE time, which runs ahead
        // of motion, so mid-stream they would answer with a position the machine has not reached yet and the
        // "no-op" move would drive BACKWARDS to it. mc_dwell calls protocol_buffer_synchronize unconditionally,
        // so after G4 P0 the queue is drained and parse time == real position. Z is deliberately NOT named: only
        // the plane axes are corrupted, and naming Z here would turn a repair into a plunge.
        // The three lines moved to MacroProcessor.EmitWcsWrite 2026-09-16, unchanged, when the same corruption
        // turned up through a write that carries NO R word at all - a plain "G10 L2 P1 X0 Y0 Z0" against a WCS
        // that merely HAS a rotation. Four generators were emitting that bare, and they now share this repair
        // rather than each growing a copy. Kept as a named wrapper because the rotation-write call sites read
        // better for it, and because everything above documents why it exists.
        private static void EmitRotationWrite(Action<string> L, string g10Line)
        {
            MacroProcessor.EmitWcsWrite(L, g10Line);
        }

        private static string WcsCode(int wcsP)
        {
            return "G" + (53 + Math.Min(Math.Max(wcsP, 1), 6)).ToString(CultureInfo.InvariantCulture);
        }

        // Build the NGC probe program: call the tested pcorner.macro per corner (it discovers the spoilboard /
        // stock-top Z and never rapids blind), then set the origin + compute size from the probed corners.
        // Start Job conventions: (PREREQ ...) verbatim, G30 park + install, safe-Z go-to. Origin = the selected
        // corner (probed FIRST from the fixture's saved machine position, decoupled from the firmware's
        // single-slot G28); the other three reuse that start_z and are referenced from the probed origin + the
        // (conservative) estimated size.
        //
        // NOTE on Machinist Vise (FixtureKinds.ProbesEdges == false): its origin is a KNOWN position (the
        // fixture's saved Coords ARE the precise jaw-corner origin, captured via a real probe cycle at
        // Set-time - see FixtureEditDialog.RunViseCornerProbe - not this per-job flow), so it needs zero
        // edge-probing here. That gets its own generator, BuildViseProgram (below), not this one -
        // Generate_Click branches on ProbesEdges to pick between them. BuildViseProgram has its OWN partial
        // Measure (2 of 4 corners, no skew) via the same pcorner.macro this function calls.
        private static string BuildProgram(ProbeDefinition p, Fixture fx, Corner corner, double estW, double estH, int wcsP, bool measure, bool applyRotation, bool setTloRef, double spacer, double thickness, bool touchPlate, bool stockConductive, double cornerTravelMarginMm, bool exactSize, bool setOrigin, bool tloAlreadyReferenced, bool useG92 = false)
        {
            double r = p.ProbeDiameter / 2d;                    // tip radius (3D probe) / bit radius (touch plate) -> edge comp
            // A touch plate's own geometry compensation is a property of the PLATE, not the stock - the
            // electrical circuit for a touch-plate probe closes between the BIT and the PLATE (both metal),
            // never through the stock underneath, so stock conductivity has no bearing on whether a plate was
            // physically used. Gating this on !stockConductive was wrong: it silently zeroed both offsets
            // whenever the operator probed conductive stock (e.g. aluminum) WITH a real touch plate - a real
            // workflow (thin 0.0625" aluminum sheet, too thin/unreliable for a direct stylus touch) - not just
            // a conductive-stock-touched-directly edge case. Confirmed on real hardware 2026-08-02: work-Z0
            // landed exactly PlateThickness (12mm) high and X/Y landed on the plate's own lip edge instead of
            // the stock's, both explained by these silently coming out as 0. Now driven by touchPlate alone -
            // whatever probe TYPE the operator actually selected. stockConductive still matters elsewhere
            // (the touch-plate-on-non-conductive-stock reliability warning on chkMeasure), just not here.
            double plateOffset = touchPlate ? p.PlateThickness : 0d;
            // Same reasoning as plateOffset, above - a plate that registers via a lip hooked over the corner
            // probes its OWN wall, set back from the true stock edge by the lip's depth (ProbeDefinition.
            // LipWidth), regardless of what the stock underneath is made of. See pcorner.macro's _ls_lipoffset.
            double lipOffset = touchPlate ? p.LipWidth : 0d;
            string cornerName = Name(corner);
            var fxPos = new Position(fx.Coords);
            string refX = N(fxPos.X), refY = N(fxPos.Y);        // the fixture's saved machine XY - replaces firmware G28 (#5161/#5162)

            int id1 = CornerId(corner);
            Corner xn = XNeighbor(corner), yn = YNeighbor(corner), dg = Diagonal(corner);
            int sox = (corner == Corner.FrontLeft || corner == Corner.BackLeft) ? 1 : -1;   // stock interior X direction
            int soy = (corner == Corner.FrontLeft || corner == Corner.FrontRight) ? 1 : -1; // stock interior Y direction
            string wcs = "G" + (53 + Math.Min(Math.Max(wcsP, 1), 6)).ToString(CultureInfo.InvariantCulture);

            var b = new StringBuilder();
            int lineNo = 0;
            // Number every emitted code line (N10, N20, ...) so console errors map back to a generated line.
            // Skip:
            //  - pure comments / sender directives (start with '(') - they carry no executable word; and
            //  - named O-word flow lines (O<name> CALL/...): a leading N-word breaks the controller's
            //    O-word routing (the line faults with error:1 and never runs the sub), and ioSender's
            //    unparsed-forward path keys off the line starting with 'O'. Leave these unnumbered.
            void L(string s)
            {
                s = MacroRunner.SanitizeParens(s);   // grblHAL ends a comment at the FIRST ')', so neutralise interior parens
                string t = s.TrimStart();
                bool oword = t.Length > 1 && (t[0] == 'O' || t[0] == 'o') && t[1] == '<';
                // A leading N-word on a $-command (e.g. $TLR) is invalid - $ must be the line's first character.
                bool dollar = t.Length > 0 && t[0] == '$';
                if (s.Length > 0 && s[0] != '(' && !oword && !dollar)
                    b.Append('N').Append((lineNo += 10).ToString(CultureInfo.InvariantCulture)).Append(' ');
                b.Append(s).Append('\n');
            }

            // Pass args to pcorner via GLOBALS set before a NO-ARG call: grblHAL's O-word CALL does not take
            // multiple bracketed args reliably (it parses the extra brackets as G-code -> error:1/2), so we avoid
            // call args entirely. No (WAITIDLE) between corners: the whole program is streamed as one job, so the
            // controller runs the four CALLs back-to-back under flow control (each publishes its globals before
            // the next reads them) - which keeps Feed Hold/Stop live and the UI responsive. Results still stream
            // back as (PRINT ...) messages.
            // A touch plate is a handheld continuity block: it sits on ONE corner at a time and has to be
            // carried to the next one. A 3D probe rides in the spindle and needs none of this.
            //
            // CRASHED THE PLATE 2026-09-14, and this is the second time the same omission has bitten. The
            // prompts used to be written out by hand beside corners 3 and 4, with a comment explaining that
            // corner 2 needed none because "the initial placement happens before Run is even pressed". That
            // explains why no prompt is needed BEFORE corner 1. It says nothing about after it - and after
            // corner 1 the machine travels to corner 2, where the plate is not. From the wire log: corner 1
            // went Idle at 02:01:52.672 and corner 2 was being set up 0.2s later. With no plate under it the
            // probe could not trigger, so the tool drove 36mm down into the stock to the seek floor and
            // ALARM:5'd there.
            //
            // So it is emitted HERE rather than at the call sites: every corner after the first gets its
            // pause by construction, and a corner cannot be added without one. pcorner leaves the machine
            // clear of the stock at its trusted height when it returns, so this IS the pause at safe Z.
            int cornersEmitted = 0;
            void EmitCall(int cornerId, string refx, string refy, string startz, string maxz = "0", string appz = "9999")
            {
                if (touchPlate && cornersEmitted > 0)
                {
                    // pcorner.macro corner ids: 1=FL 2=FR 3=BL 4=BR (see CornerId).
                    string to = cornerId == 1 ? "front-left" : cornerId == 2 ? "front-right"
                              : cornerId == 3 ? "back-left" : "back-right";
                    L(string.Format("(MBOX, OK, Move the touch plate to the {0} corner, then click OK.)", to));
                }
                cornersEmitted++;
                EmitPcornerCall(L, cornerId, refx, refy, startz, maxz, appz);
            }

            L(string.Format("(Start Job - probe corners via pcorner.macro, set origin{0})", measure ? " + measure size" : ""));
            // Split across short lines - grblHAL rejects a line over its receive-buffer size ("Max characters
            // per line exceeded") outright, and one long sentence with real names substituted in can exceed it.
            L(string.Format("(Probe \"{0}\": tip {1}mm body {2}mm.)", p.Name, N(p.ProbeDiameter), N(p.BodyDiameter)));
            L(string.Format("(Fixture \"{0}\" ({1}): saved position must clear both faces by ~D and be)", fx.Name, cornerName));
            L("(within 10mm above the spoilboard in Z - see Test position in Fixture definitions.)");
            L("(Estimated size MUST be conservative - a few mm larger than actual - so far refs land just outside.)");
            L("(Requires grblHAL NGC expressions + pcorner.macro on the controller. VALIDATE before trusting.)");
            // G28 (the loose-probe synthetic fixture) reads its corner-1 reference live from the controller's
            // own G28 stored position at run-time. NOT required here via a plain PREREQ condition - Generate_Click
            // handles an unset G28 explicitly (jog-and-confirm dialog, sets it itself), so by the time this
            // program ever streams, G28 is guaranteed set.
            MacroProcessor.EmitProgramHeader(L, "connected, homed, noalarm, nog92, EXPR, ATC=1, G30, G59.3");
            MacroProcessor.EmitModalDefaults(L, cancelToolOffset: true);
            // Select this program's WCS HERE, at the top, before anything else it emits. It is selected
            // again later, where the origin is written (that one stays - it is idempotent and reads as the
            // "activate it now that it means something" step), but a program must not spend its opening
            // lines in whatever frame the LAST operation happened to leave active. On 2026-10-09 an aborted
            // tlo.macro left G59.3 selected: the run itself survived (everything ahead of the late select
            // is a G53 move), but the sender emulated those opening lines in the puck's frame, which put
            // the EmitWcsWrite parser-resync line - a no-op on the controller, machine 0,0,0 to an emulator
            // that starts there - 833 mm away from every other point in the box. ProgramFitsMachine then
            // refused a 120 mm program for spanning 1546 mm. Asserting the frame first makes the opening
            // deterministic whatever Setup inherits.
            L(wcs + "  (assert this program's WCS before anything else - see comment)");
            // Save whatever #<_tlo_ref> held before this program touched it (restored near the end, on a clean
            // finish - see that comment), then load the machine-wide TLO baseline (Machine Setup's own
            // "Reference TLO" - AppConfig.Settings.Base.TloRefBaseline) as an INPUT, not a reset to 0. Every
            // job now starts from the same known reference regardless of what ran before it, and tc.macro's
            // own "first tool this session" branch (#<_tlo_ref> EQ 0) never fires again once a real baseline
            // exists - every tool change, including the very first one below, computes G43.1 relative to the
            // baseline instead of relative to whichever tool happened to run first. See the TLO-baseline
            // design conversation this came from - replaces the old #<_tlo_ref> = 0 reset entirely.
            if (setTloRef)
            {
                // #<_tlo_ref> is only ever assigned by a prior tc.macro/Setup run, so a truly first-ever
                // session (fresh NVS, or right after a firmware update) has it undefined - reading it
                // directly errors out (grblHAL error 2). Decided HERE in C# via the controller's own $TLR
                // report (tloAlreadyReferenced), NOT with an O-word IF/ELSE/ENDIF in the streamed program -
                // confirmed on real hardware 2026-08-01 that RunStreamedJobInPlace's line pipeline
                // (GCode.AddBlock, used for every streamed burst) silently drops bare O-word ELSE/ENDIF-only
                // lines, leaving the controller's o-word engine waiting for a matching ENDIF that never
                // arrives - it kept accepting/acking every subsequent line but stopped queuing any real
                // motion for the rest of the session, only clearing on a reboot. tc.macro's own o199/o200
                // IF/ELSE/ENDIF is fine since it's uploaded as a raw file (YModem), never tokenized/streamed
                // through this path - do not add O-word branching to any program built here.
                MacroProcessor.EmitTloBaseline(L, tloAlreadyReferenced, AppConfig.Settings.Base.TloRefBaseline);
            }
            // Select the probe input for the chosen probe (tool setter -> 1, else the main probe -> 0), the same
            // rule the Probing page uses (SelectControllerProbe). Guards against a stale selection from an
            // interrupted tool-setter cycle (tc.macro leaves G65 P5 Q1) sending this 3D-probe descent to the wrong
            // input and driving into the work. Only when the controller has a tool setter to select between.
            if (GrblInfo.HasToolSetter)
                L(string.Format(GrblCommand.ProbeSelect, p.ProbeType == ProbeType.ToolSetter ? 1 : 0));
            // Clear any stale WCS rotation BEFORE probing. pcorner's face probes are work-coordinate G38.2 moves, so
            // a rotation on this WCS (NVS garbage after enabling ROTATION_ENABLE, or one a previous Load Stock run
            // wrote) rotates every probe target -> shifts the measured corners -> inflates the skew, and compounds
            // run-over-run ("never touched the stock but the skew keeps growing"). Zero it so each measurement is
            // clean; the true measured skew is applied at the end. Only on firmware that reports WCSROT ($I) - the
            // R word errors:20 on plain builds.
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R0", pCode(wcsP)));
            L(string.Format("#<_ls_rad> = {0}", N(r)));   // probe tip radius (global, read by pcorner)
            // Sacrificial spacer/backer thickness under the stock (0 = none). pcorner's effective floor becomes
            // spoilboard + spacer, so a thin sheet on a backer is probed on the metal, not down in the backer.
            L(string.Format("#<_ls_spacer> = {0}", N(spacer)));
            // Estimated stock thickness - sizes the approach height, and how deep the face probes go.
            L(string.Format("#<_ls_thickness> = {0}", N(thickness)));
            L(string.Format("#<_ls_facedepth> = {0}", N(MacroProcessor.FaceProbeDepth(thickness, plateOffset))));
            // 0 = 3D probe (spoilboard-discovery DISCOVER/REUSE, unchanged). 1 = touch plate: continuity never
            // triggers on non-conductive spoilboard, so pcorner skips the spoilboard probe and anchors its
            // safety floor to the DISCOVER corner's own measured stock-top instead.
            L(string.Format("#<_ls_mode> = {0}", touchPlate ? 1 : 0));
            L(string.Format("#<_ls_plateoffset> = {0}", N(plateOffset)));
            L(string.Format("#<_ls_lipoffset> = {0}", N(lipOffset)));
            L("#<_ls_edgemargin> = 10");   // see pcorner.macro's own comment - slop against an unconfirmed edge
            // Probe-geometry offset (into the stock, from the fixture's reference) - derived from the SAME
            // probe definition doing the probing, not stored per-fixture: the fixture only captures the
            // single reference point (fx.Coords, "Set position"), which the Fixture edit dialog's schematic
            // shows as a clearance circle sized to the probe's body diameter. Spoilboard probe stays AT the
            // reference (clear air below it, per the DISCOVER precondition); top-probe clearance keeps the
            // probe BODY off the corner while it seeks down. The edge (X/Y face) probes no longer need a
            // separate offset - pcorner.macro anchors them off the top-probe's own verified XY instead.
            double topClearance = TopProbeInset(p, touchPlate);
            L(string.Format("#<_ls_topx> = {0}", N(topClearance)));
            L(string.Format("#<_ls_topy> = {0}", N(topClearance)));
            // _ls_spoilz (used only by pcorner.macro's DISCOVER-mode spoilboard probe) is not emitted. This
            // comment used to claim no call here ever took the DISCOVER branch, and it was WRONG - the G28
            // branch below emitted _ls_spoilz and called with startz 9999 right underneath it. It is true
            // now: every call in every generator supplies its own floor, so DISCOVER is unreachable.
            L(string.Format("#<_ls_searchf> = {0}", N(SearchFeed(p))));   // fast search feed (from the 3D probe definition)
            L(string.Format("#<_ls_latchf> = {0}", N(p.LatchFeedRate)));    // slow latch/re-probe feed (from the definition)
            // Machine Z soft-limit floor (machine coords): the lowest Z the macro may POSITION a probe to. The
            // face-probe start height is the stock top minus a few mm; when the stock sits low (top near the Z
            // travel bottom) that target can fall below reachable Z and a G53 move to it trips Alarm:2 (soft
            // limit). pcorner clamps start_z to this. Assumes Z homes to the top and travels negative (the usual
            // case); 1 mm above the absolute limit. -9999 (= no clamp) when travel ($132) is unknown/zero.
            L(string.Format("#<_ls_zfloor> = {0}", N(GrblInfo.MaxTravel.Z > 0d ? -(GrblInfo.MaxTravel.Z) + 10.0d : -9999d)));

            L("(park at G30 - install / confirm the probe)");
            EmitGotoG30(L);
            L("(WAITIDLE)");
            L(string.Format("(MBOX, OKCANCEL, Install probe: {0}, which uses a {1} gauge pin or dowel. It must MATCH what is in the spindle - the wrong tip silently shifts the work origin by half the diameter difference. Click OK. Cancel aborts.)", p.Name, p.TipDescription));

            // Tool-length reference (opt-in) now runs FIRST, before any stock probing - see the TLO-baseline
            // design conversation this came from. #<_probe_z> (the puck's own machine-Z touch point, always
            // safely above any stock by construction) is left readable afterward, giving corner 1's own probe
            // a fresh, tool-length-independent known-safe travel height with no cached spoilboard value
            // needed - see EmitTloReference's own comment.
            if (setTloRef)
            {
                EmitTloReference(L, p, touchPlate, wcsP);
                // Full retract before crossing to corner 1's own reference - the puck (G59.3) and corner 1's
                // saved Coords are unrelated locations, so there is no "trusted previous height" to reuse yet
                // the way corners 2-4 reuse corner 1's own #<c1_maxz> below.
                L("G53 G0 Z0");
            }

            // Corner 1 = the selected origin corner.
            L(string.Format("(--- corner 1 = {0} (origin): reference {1} ---)", cornerName, fx.Name));
            if (IsG28(fx))
            {
                // G28 (loose-probe synthetic fixture, see its own comment), anchored at the controller's own
                // G28 stored position - read live via #5161/#5162/#5163 (grblHAL's G28 named parameters),
                // never known to ioSender at generate-time unlike a real Fixture's cached Coords. topx/topy
                // use the same LOOSE topClearance corners 2-4 already fall back to - there is no tight
                // per-fixture offset to point at.
                // Bounded exactly like Fixture Test position (#<_bottom> = z - searchDepth,
                // #<_ls_maxz> = z + 2), the shape every other caller uses. This was DISCOVER (9999), which
                // sent pcorner off to PROBE THE SPOILBOARD just to derive a floor for its own top-probe
                // seek - a question the operator has already answered by parking G28 over the stock corner.
                L(string.Format("#<_bottom> = [#5163 - {0}]", N(DynamicSearchDepthMm)));
                L(string.Format("#<_ls_topx> = {0}", N(topClearance)));
                L(string.Format("#<_ls_topy> = {0}", N(topClearance)));
                // appz = 0: corner 1 is ALWAYS reached from the G30 probe-install park, which is an unrelated
                // point with nothing verified clear between it and G28's own stored XY - so the crossing has
                // to happen at machine top. See the same override on corner 1's REUSE call below.
                EmitCall(id1, "#5161", "#5162", "0", "[#5163+2]", "0");
            }
            else
            {
                // REUSE mode (NOT DISCOVER/9999) - #<_ls_maxz> below, fed from the fresh puck touch, gives
                // this call a known-safe travel height without ever probing a spoilboard at all (same "trust
                // a fresh, tool-length-safe reference" idea CornerOffsetX/Y already applies to the corner XY -
                // see the "double probe of corner 1" backlog item). topx/topy point straight at
                // CornerOffsetX/Y's tight ~5mm-inset anchor, same as before. CornerOffsetX/Y encode the true
                // corner's position under sx=sy=+1 (SelectedCorner is always FrontLeft today - see its getter)
                // plus the same 5mm interior inset the old exact-size re-probe used (topx = offset + inset
                // lands 5mm inside the true corner, same derivation as corner 2's own hand-specified anchor
                // below).
                const double cornerInsetMm = 5d;
                // #<_bottom> (the seek-depth cap for corner 1's own top probe) no longer comes from a cached
                // Fixture.SpoilboardZ - that was a raw machine-Z reading only ever valid for the exact tool
                // length that captured it, unsound the moment a different bit is in the spindle (see the
                // TLO-baseline design conversation this replaced). Falls back to the machine's own Z floor
                // instead - a wider cap than a tight cached estimate, but still a real, probe-guarded search.
                L(string.Format("#<_bottom> = {0}",
                    N(GrblInfo.MaxTravel.Z > 0d ? -(GrblInfo.MaxTravel.Z) + 10.0d : -9999d)));
                // Coords IS the probed corner now (Test position writes it there), so the anchor is
                // simply the inset - there is no separate correction left to add.
                L(string.Format("#<_ls_topx> = {0}", N(cornerInsetMm)));
                L(string.Format("#<_ls_topy> = {0}", N(cornerInsetMm)));
                // Known-safe travel height for THIS call, same #<_ls_maxz> mechanism corners 2-4 use below -
                // fed from the puck touch EmitTloReference just ran (#<_probe_z>, still readable - neither it
                // nor tc.macro's own M6 T8 path clear it afterward), not from any cached spoilboard value. The
                // puck sits above any stock by construction, so this is always safe, freshly verified THIS
                // run, with whatever tool is actually in the spindle right now. Falls back to "0" (unset,
                // pcorner uses its own #<_bottom>-derived estimate instead) when the operator skipped the TLO
                // reference this run.
                // Clamped to the top of Z travel: the puck can sit close enough to machine top that
                // probe_z + margin lands ABOVE it, and pcorner rapids to this with a bare G53 G0. That is
                // exactly what alarmed here on 2026-09-21 (puck -12.534, margin 25, asked for +12.466 on a
                // machine topping out at 0). See GrblInfo.ClampToZTop.
                string c1maxz = setTloRef
                                 ? GrblInfo.ClampToZTop(string.Format("[#<_probe_z> + {0}]", N(cornerTravelMarginMm)))
                                 : "0";
                // appz = 0 - the APPROACH crossing only. The "G53 G0 Z0" emitted above (see its comment: the
                // puck and corner 1's Coords are unrelated locations, nothing verified clear between them)
                // was being undone by the very next move: pcorner's first act is a height change to #<maxz>,
                // and only THEN does it traverse to the inset XY. Starting from Z0 that height change is a
                // DESCENT, so the whole crossing happened at puck+25 with a clamp or a vise anywhere in the
                // way. Reported on hardware 2026-10-31. maxz still governs the rest of this call's own probe
                // sequence, which stays within the footprint it was measured over - same structure as the
                // mid-run TLO detour's override on corner 2 below.
                EmitCall(id1, refX, refY, "0", c1maxz, "0");
            }
            L(string.Format("#<_ls_topx> = {0}", N(topClearance)));   // restore for corners 2-4's default (non-exact) path below
            L(string.Format("#<_ls_topy> = {0}", N(topClearance)));
            L("#<c1x> = #<_corner_x>");
            L("#<c1y> = #<_corner_y>");
            L("#<c1z> = #<_corner_z>");
            // Without a sync point here, an alarmed probe (e.g. Alarm:4, no contact) does NOT actually stop
            // the run: the whole 4-corner sequence streams as one continuous burst (see the "No (WAITIDLE)
            // between corners" note below), so the NEXT corner's g-code has typically already been pushed
            // into the controller's own receive buffer by the time this one alarms - resetting/unlocking then
            // just lets that already-queued code carry on, instead of the run actually stopping. (WAITIDLE)
            // flushes what's queued on OUR side and genuinely waits for Idle, aborting the whole macro
            // (MacroProcessor.Run's own WaitForIdle check) if the controller alarmed instead - confirmed on
            // real hardware 2026-07-27: a corner-2 Alarm:4 silently continued into corner 3 after unlock.
            L("(WAITIDLE)");

            // Known-safe travel height for corners 2-4 (see pcorner.macro's #<_ls_maxz>) - corner 1's own
            // measured stock top plus the operator-set travel margin, NOT hardcoded (adjustable in case a
            // given fence/clamp setup needs more clearance than the default). Computed as its own variable,
            // not inlined into the EmitCall args, so Br()'s "wrap in brackets if it contains a space" heuristic
            // doesn't double-bracket an already-bracketed expression - a bare variable reference has no spaces.
            // #<c1z> is #<_corner_z>, which is ALREADY plate-thickness-corrected (true stock top, not the
            // plate's own top surface - see pcorner.macro's #<_ls_plateoffset>) - so this margin must ALSO add
            // plateOffset back on top when running a touch plate, or a margin smaller than the plate's own
            // thickness would rapid the tool straight into the plate at the next corner instead of clearing it.
            L("#<c1_maxz> = " + GrblInfo.ClampToZTop(
                  string.Format("[#<c1z> + {0}]", N(cornerTravelMarginMm + plateOffset))));

            if (measure)
            {
                // The other three reuse start_z; references come from the probed origin + estimate on the spanning
                // axis and the fixture instance's saved position on the shared axis. corner 2 = X-neighbour,
                // 3 = Y-neighbour, 4 = diagonal.
                //
                // maxz = #<c1_maxz> (corner 1's own measured Zstock + the travel margin, computed above) -
                // replaces BOTH the full retract-to-machine-Z0 between corners AND the generic floor+30
                // pre-top-probe estimate with this tighter, ACTUALLY-MEASURED height, same mechanism the vise
                // path already uses for its own centre probe. Confirmed with the operator this clears the
                // fence/clamp hardware between corners on this setup before wiring it in. Used uniformly for
                // every corner including corner 2 - the G30-detour's OWN full retract is now its own explicit
                // step above (see setTloRef), not folded into a corner-2-specific maxz override.
                const string maxz = "#<c1_maxz>";

                // Corner 2's exact-mode waypoints (all three - top-probe, X-face-seek start, Y-face-seek start -
                // hand-specified, no nudges: symmetric +-5mm inset for the top-probe / +-10mm outset for each
                // face-seek's own crossing axis, minimal skew so no separate secondary-axis correction needed).
                // X and Y are NOT symmetric in which DIRECTION is "inset toward interior", despite the equal
                // magnitudes: corner 2 sits at the FAR X edge (trueX = c1x + sox*width), so inset-toward-
                // interior in X means SUBTRACTING sox*5 (back toward the origin); it sits at the SAME Y edge as
                // corner 1 (shares c1y), so inset-toward-interior in Y means ADDING soy*5 (soy is documented as
                // the stock interior direction FROM the origin - corner 2 doesn't have its own "far Y edge" to
                // subtract from the way it does in X). Confirmed on real hardware: using -soy*5 for Y sent the
                // top-probe to Corner1Y-5, which alarmed "Probe fail" - Alarm:5, dead air, not the intended
                // inset-into-material point.
                //   top-probe    = (trueX - sox*5,  trueY + soy*5)
                //   X-face start = (trueX + sox*10, trueY + soy*5)    <- same Y as top-probe (pcorner's own _topy)
                //   Y-face start = (trueX - sox*5,  trueY - soy*10)   <- same X as top-probe (pcorner's own _topx)
                // pcorner.macro ties all three to one ref/topx/topy triple (_topx = rx + topx*sx; X-face start =
                // (rx, _topy); Y-face start = (_topx, ry)) - solving for that triple against the three targets
                // above: ref = trueCorner + (sox*10, -soy*10), topx = 15, topy = 15 (both positive this time -
                // the earlier -15 came from wrongly mirroring X's sign convention onto Y, see above).
                double outset = estW + 10d;
                string refX2 = plusMinus("#<c1x>", sox, outset);
                string refY2 = plusMinus("#<c1y>", -soy, 10d);   // c1y - soy*10

                if (exactSize)
                {
                    L("(--- exact-size: corner 2's hand-specified top-probe/face-seek geometry ---)");
                    L(string.Format("#<_ls_topx> = {0}", N(15d)));
                    L(string.Format("#<_ls_topy> = {0}", N(15d)));
                }
                else
                {
                    refX2 = plusMinus("#<c1x>", sox, estW);
                    refY2 = refY;
                }

                L(string.Format("(--- corner 2 = {0} (X-neighbour) ---)", Name(xn)));
                // setTloRef: the TLO-ref detour just parked at G30 (an arbitrary, possibly-distant point
                // not verified clear - see the comment above) and retracted to Z0. maxz (#<c1_maxz>) is
                // only trusted WITHIN the fixture's footprint, so override just this call's first height
                // change to Z0 (pcorner.macro's #<_ls_appz>) - same structure as every other corner
                // (straight to the inset XY, then drop for the probe), just approaching at Z0 instead.
                EmitCall(CornerId(xn), refX2, refY2, "#<_start_z>", maxz, setTloRef ? "0" : "9999");
                L("#<c2x> = #<_corner_x>");
                L("#<c2y> = #<_corner_y>");
                L("(WAITIDLE)");   // abort the whole run on an alarmed probe here - see the same note after corner 1

                string c3refx, c3refy, c4refx, c4refy;
                if (exactSize)
                {
                    // Dropped the skew-corrected perpendicular-vector prediction (measured c1->c2 direction) -
                    // skew is minimal on this setup, and that correction was never re-derived for the new hand-
                    // specified 5mm-inset/10mm-outset pattern; combined with corner 2's topx/topy=15 (tuned for
                    // ITS OWN sign relationship to host sox/soy) it put corner 3's probe 20mm off in X on real
                    // hardware. Use corner 1's coordinates directly instead, same +-5mm/+-10mm pattern as corner
                    // 1 and 2, re-derived fresh for each corner's own pcorner sx/sy relationship to host sox/soy
                    // rather than assumed to match (that assumption is what broke corner 2, then corner 3):
                    //   corner 3 (Y-neighbour, BackLeft when origin=FrontLeft): sx=+sox (shares X with origin,
                    //     like corner 1's own axes - "interior" = +sox), sy=-soy (far Y edge, like corner 2's X -
                    //     "interior" = -soy). ref = (c1x - sox*10, c1y + soy*(height+10)).
                    //   corner 4 (diagonal): sx=-sox, sy=-soy (far edge on BOTH axes, like corner 2 on both) -
                    //     ref = (c1x + sox*(width+10), c1y + soy*(height+10)).
                    // topx/topy come out 15/15 for every corner regardless of which axis is negated - it's a
                    // magnitude relationship (outset - (-inset) = 10-(-5) = 15) independent of sign convention -
                    // so the values corner 2 already set stay correct here, nothing to re-emit.
                    c3refx = plusMinus("#<c1x>", -sox, 10d);
                    c3refy = plusMinus("#<c1y>", soy, estH + 10d);
                    c4refx = plusMinus("#<c1x>", sox, estW + 10d);
                    c4refy = plusMinus("#<c1y>", soy, estH + 10d);
                }
                else
                {
                    c3refx = refX; c3refy = plusMinus("#<c1y>", soy, estH);
                    c4refx = plusMinus("#<c1x>", sox, estW); c4refy = plusMinus("#<c1y>", soy, estH);
                }

                L(string.Format("(--- corner 3 = {0} (Y-neighbour) ---)", Name(yn)));
                EmitCall(CornerId(yn), c3refx, c3refy, "#<_start_z>", maxz);
                L("#<c3x> = #<_corner_x>");
                L("#<c3y> = #<_corner_y>");
                L("(WAITIDLE)");   // abort the whole run on an alarmed probe here - see the same note after corner 1

                L(string.Format("(--- corner 4 = {0} (diagonal) ---)", Name(dg)));
                EmitCall(CornerId(dg), c4refx, c4refy, "#<_start_z>", maxz);
                L("#<c4x> = #<_corner_x>");
                L("#<c4y> = #<_corner_y>");
                // Corner 4 too - everything below (size, origin, rotation) trusts c1..c4 being real measured
                // values, not stale/undefined ones from an alarmed call that was allowed to fall through.
                L("(WAITIDLE)");

                L("(--- size = mean of the two opposite spans ---)");
                L(string.Format("#<size_x> = [{0} * [[#<c2x> - #<c1x>] + [#<c4x> - #<c3x>]] / 2]", sox));
                L(string.Format("#<size_y> = [{0} * [[#<c3y> - #<c1y>] + [#<c4y> - #<c2y>]] / 2]", soy));
                L("(PRINT, LS_X=#<size_x>)");
                L("(PRINT, LS_Y=#<size_y>)");
            }

            // Park at G30 BEFORE setting the origin, so every G53 move in this program runs with WCO=0. Firmware
            // bug: once a non-zero WCS offset is active, G53 moves false-alarm (the offset is applied to the G53
            // machine target -> Y drops below travel -> Alarm:2). Origin-last keeps the park (and the M6 T8 TLO
            // reference emitted after corner 1) at WCO=0, where G53 behaves.
            L("(--- park at G30 (before the origin - keeps all G53 moves at WCO=0) ---)");
            EmitGotoG30(L);

            // setOrigin off: probing/measuring above still ran (and still reports/prints its numbers) - just
            // skip committing anything to the WCS. Rotation is gated on setOrigin too - writing a rotation to
            // a WCS this run never touched the origin of would be meaningless.
            if (setOrigin && useG92)
            {
                // G92 is a TEMPORARY offset layered on whatever WCS is already active, not a persistent WCS
                // origin - unlike G10 L2 it operates on the CURRENT position, not an arbitrary expression, so
                // move to the probed corner in machine coords first, then zero work coords right there. No
                // rotation (G92 has no rotation concept) and no WCS activation line (it doesn't select one).
                L(string.Format("(--- set G92 offset at the {0} corner ---)", cornerName));
                L("G53 G0 X[#<c1x>] Y[#<c1y>] Z[#<c1z>]");   // machine move - #<c1z>'s own raw frame, correct here
                L(string.Format("G92 X0 Y0 Z{0}", OriginG92Z(setTloRef)));
            }
            else if (setOrigin)
            {
                L(string.Format("(--- set work origin at the {0} corner ---)", cornerName));
                // Origin ONLY here - never the rotation R word (that goes in the separate block below). The R word
                // (incl. R0) only exists on ROTATION_ENABLE firmware; without it ANY "G10 L2 ... R..." errors:20 and
                // HALTS the program. This block stays bulletproof on every controller.
                string originZ = OriginZ(L, setTloRef, "[#<c1z>]");   // emits the conversion line first, if any
                L(string.Format("G10 L2 {0} X[#<c1x>] Y[#<c1y>] Z{1}", pCode(wcsP), originZ));
                L(wcs + "  (activate the coordinate system)");

                // Stock skew -> WCS rotation, as a SEPARATE block AFTER the origin is set and the machine has parked.
                // G10 L2 R<deg> stores the rotation in the WCS (grblHAL ROTATION_ENABLE), so every later program run in
                // this WCS - file, folder, Height Map, wizard - is cut aligned to the stock. ATAN returns degrees.
                // Emitted only when the user asked for it; positioned last so that if the firmware lacks ROTATION_ENABLE
                // (error:20) the worst case is "no rotation" - the origin is already set and the machine already parked.
                // Only emit the rotation when the controller actually supports it (reports WCSROT in $I): on firmware
                // without ROTATION_ENABLE the G10 L2 R word errors:20, so gating it here means the R line is never sent
                // to a controller that would reject it - Load Stock always completes, with rotation when available.
                if (measure && applyRotation && GrblInfo.RotationSupported)
                {
                    // The R word is +atan2(dy,dx), NOT negated, and the origin written with it is COUNTER-rotated.
                    // Both follow from what grblHAL actually does, measured on the machine 2026-09-16:
                    //
                    //     machine = R(rot) * (work + g5x_offset) + g92 + TLO       (gcode.c, ROTATION_ENABLE block)
                    //
                    // It rotates the SUM, so the pivot is MACHINE zero, not the WCS origin - G10 L2 stores the
                    // offset raw and nothing counter-rotates it. Two consequences, both of which used to be wrong:
                    //
                    //   SIGN. Work +X maps to machine direction (cos rot, sin rot), so aligning work X to a front
                    //   edge at +theta needs R = +theta. This emitted -theta, pointing the work frame 2*theta the
                    //   WRONG WAY - 1.21 mm across a 458 mm stock at theta = 0.075 deg. The old comment here
                    //   blamed the un-negated form for exactly that symptom; the test stock behind that reading
                    //   was itself 1.7 mm out of square (a real trapezoid), which is the likelier culprit.
                    //
                    //   ORIGIN. Work zero lands at R(rot)*C, not at the probed corner C. The error is |C| * rot -
                    //   and |C| is measured from MACHINE zero, so it grows with how far out the stock sits: 0.89 mm
                    //   at 674 mm out, and it does not cancel anywhere. Store R(-rot)*C so the product lands on C.
                    //
                    // Verified 2026-09-16 by setting a known origin, R5, and commanding work X0 Y0: predicted
                    // 186.602,-648.068 from the formula above, machine reported 186.605,-648.070.
                    //
                    // This block deliberately REWRITES X and Y alongside R rather than folding the counter-rotation
                    // into the origin block above. That block must stay bulletproof on firmware without
                    // ROTATION_ENABLE, where any R word (incl. R0) errors:20 and halts - it emits the raw origin,
                    // which is exactly right when there is no rotation to counter. Here, where rotation is known
                    // supported, the same origin is restated in its counter-rotated form.
                    //
                    // Every RHS is BRACKETED, and that is not style. The firmware reads an assignment's right-hand
                    // side with ngc_read_real_value (gcode.c), which accepts a number, a parameter, a unary +/- or
                    // a BRACKETED expression - and no binary operator at all. Unbracketed, "0 - ATAN[...]" took the
                    // leading 0, assigned rot = 0, and left "- ATAN[...]" to the g-code word scanner, which
                    // answered error:1 "G-code words consist of a letter and a value" against a line that looks
                    // perfectly reasonable. Reported 2026-09-15, dying right after the fourth corner probed cleanly.
                    //
                    // SIN/COS take DEGREES and ATAN returns degrees (ngc_expr.c), so no conversion is needed.
                    L("#<rot> = [ATAN[#<c2y> - #<c1y>]/[#<c2x> - #<c1x>]]");
                    L("#<rotc> = [COS[#<rot>]]");
                    L("#<rots> = [SIN[#<rot>]]");
                    // R(-rot) * (c1x, c1y): the offset that puts work zero back on the probed corner.
                    EmitRotationWrite(L, string.Format("G10 L2 {0} X[[#<c1x> * #<rotc>] + [#<c1y> * #<rots>]] Y[[#<c1y> * #<rotc>] - [#<c1x> * #<rots>]] R[#<rot>]", pCode(wcsP)));
                    L("(PRINT, LS_ROT=#<rot>)");
                }
            }
            // Restore whatever #<_tlo_ref> held before this program touched it (see the save right after the
            // PREREQ block, near the top) - same save/restore idiom pcorner.macro/tc.macro already use for the
            // caller's WCS. Guarded on setTloRef too - #<_tlo_saved> was never written when it's off, and
            // restoring from an unset named parameter would stomp whatever #<_tlo_ref> legitimately held.
            // Only covers a CLEAN finish; an aborted/alarmed run never reaches this line, so #<_tlo_ref> is
            // left at the baseline this run loaded rather than the true prior value - safe (the baseline is
            // itself a trusted reference), just not a perfect restore. Known, accepted gap.
            if (setTloRef)
            {
                // Put back the tool length offset this program measured. EmitTloReference applied it, then
                // pcorner.macro's G49 cancelled it (deliberate - its absolute G53 moves need true machine
                // coordinates) and NOTHING restored it, so Setup used to finish in G49. The origin written
                // above lives in the tool-length REFERENCE frame and is ONLY the work origin once a G43 is
                // active, so leaving G49 behind means work Z0 sits TLO_probe too deep - straight into the
                // stock. Recomputed from the same #<_tlo_ref> baseline the origin was, hence before the
                // rollback below rather than after.
                //
                // It cut a spoilboard on 2026-08-06. The first run of the day survived only by accident: its
                // job emitted an M6, and tc.macro re-probed the puck and applied a TLO of its own. The second
                // run had the same endmill already fitted, so no M6 was emitted, nothing re-applied anything,
                // and the job rapided to a work Z0 that was 15.432mm inside the material. "Same bit, same
                // spindle, nothing touched" is exactly when this fires - the offset was never stale, just
                // discarded. G43.1 sets the offset absolutely, so re-emitting it costs nothing if it somehow
                // survived.
                MacroProcessor.EmitTloRestore(L);
            }
            L("M2");

            return b.ToString();
        }

        // Corner id + faces flag for each of the 4 edge-midpoint picks (front/right/back/left, matching
        // EdgeNames) - which corner's sign convention to borrow for the one face actually probed. See
        // pcorner.macro's #<_ls_faces> (1=X only, 2=Y only) and the direction-sign derivation (o10/o11).
        private static readonly int[] EdgeCornerId = { 1, 2, 3, 1 };
        private static readonly int[] EdgeFaces = { 2, 1, 2, 1 };

        // Dynamic mode's one-shot probe - EVERY pick since 2026-08-06 (front-left/outside-corner used to be
        // special-cased onto BuildProgram's 4-corner path; see Generate_Click). Single pcorner/pcenter call,
        // then the same origin-or-offset ending BuildProgram uses. Non-static (reads dynamicProbePoint/
        // dynamicIndex and the center solid/hole radios directly) - unlike BuildProgram/BuildViseProgram,
        // which are pure functions of their arguments.
        //
        // ⚠ setTloRef IS ACCEPTED AND NEVER USED. This builder does not call EmitTloReference, so the tab's
        // "Set TLO reference" checkbox does nothing for ANY Dynamic pick - and since FL moved here, that is
        // now the whole Dynamic fixture rather than three of its four corners. It was already true for those
        // three; unifying the builders made it uniform, not new. Two honest ways out, neither taken yet
        // because both are more than a routing change: emit the reference here (and then the OriginZ frame
        // correction has a fresh #<_probe_z> to work from, which is exactly why it was scoped to BuildProgram
        // in a1b5d6b), or disable the checkbox while a Dynamic fixture is selected so the operator can see it
        // does not apply. Leaving a live-looking checkbox silently inert is the one option that is not OK.
        private string BuildDynamicProbeProgram(ProbeDefinition p, double estW, double estH, int wcsP, bool useG92, bool setOrigin, bool setTloRef, bool touchPlate, bool stockConductive, double thicknessMm)
        {
            double r = p.ProbeDiameter / 2d;
            // See BuildProgram's own comment - plate geometry compensation depends on which probe TYPE was
            // selected, not stock conductivity.
            double plateOffset = touchPlate ? p.PlateThickness : 0d;
            string wcs = "G" + (53 + Math.Min(Math.Max(wcsP, 1), 6)).ToString(CultureInfo.InvariantCulture);

            var b = new StringBuilder();
            int lineNo = 0;
            void L(string s)
            {
                s = MacroRunner.SanitizeParens(s);
                string t = s.TrimStart();
                bool oword = t.Length > 1 && (t[0] == 'O' || t[0] == 'o') && t[1] == '<';
                if (s.Length > 0 && s[0] != '(' && !oword)
                    b.Append('N').Append((lineNo += 10).ToString(CultureInfo.InvariantCulture)).Append(' ');
                b.Append(s).Append('\n');
            }

            L("(Start Job (Dynamic) - one-shot probe via pcorner/pcenter.macro.)");
            L(string.Format("(Probe \"{0}\": tip {1}mm body {2}mm.)", p.Name, N(p.ProbeDiameter), N(p.BodyDiameter)));
            L("(Jog target: the green dot picked on the Stock drawing. VALIDATE before trusting.)");
            MacroProcessor.EmitProgramHeader(L, "connected, homed, noalarm, nog92, EXPR, G30");
            MacroProcessor.EmitModalDefaults(L, cancelToolOffset: true);
            // Assert the WCS at the top - same reasoning as BuildProgram's own comment on this line.
            L(wcs + "  (assert this program's WCS before anything else - see comment)");
            if (GrblInfo.HasToolSetter)
                L(string.Format(GrblCommand.ProbeSelect, p.ProbeType == ProbeType.ToolSetter ? 1 : 0));
            L(string.Format("#<_ls_rad> = {0}", N(r)));
            L(string.Format("#<_ls_spacer> = {0}", N(0d)));
            L(string.Format("#<_ls_thickness> = {0}", N(thicknessMm)));
            L(string.Format("#<_ls_facedepth> = {0}", N(MacroProcessor.FaceProbeDepth(thicknessMm, plateOffset))));
            L(string.Format("#<_ls_mode> = {0}", touchPlate ? 1 : 0));
            L(string.Format("#<_ls_plateoffset> = {0}", N(plateOffset)));
            double topClearance = TopProbeInset(p, touchPlate);
            L(string.Format("#<_ls_topx> = {0}", N(topClearance)));
            L(string.Format("#<_ls_topy> = {0}", N(topClearance)));
            L(string.Format("#<_ls_searchf> = {0}", N(SearchFeed(p))));
            L(string.Format("#<_ls_latchf> = {0}", N(p.LatchFeedRate)));
            L(string.Format("#<_ls_zfloor> = {0}", N(GrblInfo.MaxTravel.Z > 0d ? -(GrblInfo.MaxTravel.Z) + 1.0d : -9999d)));

            L("(park at G30 - install / confirm the probe)");
            EmitGotoG30(L);
            L("(WAITIDLE)");
            L(string.Format("(MBOX, OKCANCEL, Install probe: {0}, which uses a {1} gauge pin or dowel. It must MATCH what is in the spindle - the wrong tip silently shifts the work origin by half the diameter difference. Click OK. Cancel aborts.)", p.Name, p.TipDescription));

            bool inside = dynamicProbePoint == ProbePoint.InsideCorner || dynamicProbePoint == ProbePoint.InsideEdge;
            bool isEdge = dynamicProbePoint == ProbePoint.OutsideEdge || dynamicProbePoint == ProbePoint.InsideEdge;
            bool isCenter = dynamicProbePoint == ProbePoint.Center;

            if (isCenter)
            {
                int passes = Math.Max(1, (int)fldCenterPasses.Value);
                L(string.Format("(--- center: single top-probe for Z, then pcenter.macro for XY, {0} pass{1} ---)", passes, passes == 1 ? "" : "es"));
                // Rough-edge Z discovery (see pcenter.macro's own header comment): probes straight down at the
                // live G28 XY. Fine for a solid boss (finds its top); NOT reliable centered over an open hole -
                // this prototype does not attempt to solve that.
                L("G53 G0 Z0");
                L("G53 G0 X#5161 Y#5162");
                L("G53 G1 F1000 Z[#5163 + 30]");
                L(string.Format("G38.2 Z[#5163 - 2] F{0}", N(SearchFeed(p))));
                L("G91 G1 Z2 F1000");
                L(string.Format("G38.2 Z-5 F{0}", N(p.LatchFeedRate)));
                L("#<_ctr_top> = #5063");
                L("G91 G1 Z10 F1000");
                L("G90");
                L("#<_ls_startz> = [#<_ctr_top> - 5]");
                bool insideHole = rbGeomInternal.IsChecked == true;   // External=solid boss, Internal=hole
                // Multiple passes re-center on the PREVIOUS pass's result (same idea as CenterFinderControl's
                // own pass loop) - each pass starts from a better estimate than the last, tightening accuracy.
                string refx = "#5161", refy = "#5162";
                for (int pass = 1; pass <= passes; pass++)
                {
                    if (passes > 1)
                        L(string.Format("(--- center pass {0} of {1} ---)", pass, passes));
                    EmitPcenterCall(L, refx, refy, "#<_ls_startz>", Math.Max(estW, 10d), Math.Max(estH, 10d), insideHole, p.XYClearance);
                    refx = "#<_center_x>"; refy = "#<_center_y>";
                }
                L("#<c1x> = #<_center_x>");
                L("#<c1y> = #<_center_y>");
                L(string.Format("#<c1z> = [#<_ctr_top> - {0}]", N(plateOffset)));
            }
            else
            {
                // Rectangle picks (corner or edge midpoint) used to call pcorner in DISCOVER mode
                // (startz 9999), which made the macro go and PROBE THE SPOILBOARD purely to derive a floor
                // for its own top-probe seek. Nothing wanted that measurement; it was only ever answering
                // "how far down am I allowed to look?" - a question the operator has already answered by
                // parking at G28 over the stock corner. So bound it to G28's own Z instead, exactly the
                // shape Fixture Test position uses (#<_bottom> = z - searchDepth, #<_ls_maxz> = z + 2),
                // and let pcorner's ordinary REUSE path run its own top probe as it does for every other
                // caller. No extra probing, one less way to drive at the spoilboard, and it drops the last
                // requirement that the reference sit near the board.
                // #<_ls_spacer> still applies: it is added to this floor by the caller-side emit above,
                // so a sacrificial backer is respected the same as before.
                L(string.Format("#<_bottom> = [#5163 - {0}]", N(DynamicSearchDepthMm)));
                string dynMaxZ = GrblInfo.ClampToZTop("[#5163+2]");
                // appz = 0 - the approach crossing only. The machine is sitting at the G30 probe-install park
                // (EmitGotoG30 above), which is an unrelated point to G28: nothing is verified clear between
                // them, and dynMaxZ is G28's own Z + 2, so without this pcorner would descend to a height
                // scoped to the stock and cross the table at it. maxz still governs the probe sequence once
                // it is over the work. Same override as corner 1 in BuildProgram.
                if (isEdge)
                {
                    L(string.Format("(--- {0} edge midpoint ---)", EdgeNames[dynamicIndex]));
                    EmitPcornerCall(L, EdgeCornerId[dynamicIndex], "#5161", "#5162", "0", dynMaxZ, "0", inside, EdgeFaces[dynamicIndex]);
                }
                else
                {
                    L(string.Format("(--- {0} corner ---)", CornerNames[dynamicIndex]));
                    EmitPcornerCall(L, dynamicIndex + 1, "#5161", "#5162", "0", dynMaxZ, "0", inside, 0);
                }
                L("#<c1x> = #<_corner_x>");
                L("#<c1y> = #<_corner_y>");
                L("#<c1z> = #<_corner_z>");
            }

            L("(--- park at G30 (before the origin - keeps all G53 moves at WCO=0) ---)");
            EmitGotoG30(L);

            if (setOrigin && useG92)
            {
                L("(--- set G92 offset at the probed point ---)");
                L("G53 G0 X[#<c1x>] Y[#<c1y>] Z[#<c1z>]");
                L("G92 X0 Y0 Z0");
            }
            else if (setOrigin)
            {
                L("(--- set work origin at the probed point ---)");
                // NOT frame-converted (see OriginZ). This builder never calls EmitTloReference - it takes
                // setTloRef but has no puck-touch step - so #<_probe_z> is whatever a PREVIOUS run left,
                // possibly for a different tool. Applying the conversion from a stale value could err in
                // EITHER direction, including into the stock; unconverted at least always errs high.
                // The center branch compounds it: #<_ctr_top> is read from a sender-emitted G38.2 whose
                // active frame isn't established here, unlike pcorner's documented G49. Left alone
                // deliberately - fix needs this path to measure the probe first.
                L(string.Format("G10 L2 {0} X[#<c1x>] Y[#<c1y>] Z[#<c1z>]", pCode(wcsP)));
                L(wcs + "  (activate the coordinate system)");
            }
            L("M2");

            return b.ToString();
        }

        // First-pass vise keep-out check: walks the LOADED JOB's toolpath (not the Start Job NGC above) and
        // warns if any move's swept bounding box crosses into either jaw's footprint. Works entirely in WORK
        // coordinates - BuildViseProgram sets the work origin AT fx.Coords with no rotation ("vise never
        // measures skew"), so in that frame the fixed jaw's clamping face is Y=0 (its bulk is +Y from there,
        // per BuildViseProgram's own comment) and the moving jaw's face - as clamped for THIS stock - is
        // Y=-stockH, bulk further -Y. Both jaws span X in [0, JawWidth]. Assumes the job runs unshifted in
        // that same WCS (no G92/additional offset) - reasonable for a first pass, not guaranteed.
        // Inflates the keep-out boundary by the active tool's radius, read live off Grbl's tool table
        // (GrblWorkParameters.Tools, R field) as the emulator processes T/M6 - a tool with no table entry
        // (R=0, the common case for mill setups that never populate it) is treated as zero-diameter/centerline
        // only, per design: never over-warn on an untabled tool.
        // Also exempts moves that never reach jaw height: work Z=0 is the probed stock TOP. We do NOT know
        // how far below that the jaw top actually sits - spacer+thickness only holds if the spacer rests ON
        // the jaw's probed top surface, but it may instead sit lower, on the vise's base (jaw face height
        // isn't a tracked dimension), in which case stock top can be flush with - or even below - the jaw
        // top. So the safe default is jaw top = stock top (Z=0): only moves that stay entirely ABOVE the
        // material (work Z > 0, e.g. rapid/retract clearance) are exempt from the XY check. Flags and warns;
        // never blocks Generate.
        private void CheckViseKeepOut()
        {
            var fx = SelectedFixture;
            if (fx == null || fx.Kind != FixtureKind.MachinistVise || !fx.PositionValidated || fx.JawWidth <= 0d)
                return;

            var tokens = CNC.Controls.GCode.File?.Tokens;
            if (tokens == null || tokens.Count == 0)
                return;

            double stockH = fldHeight.Value;
            if (stockH <= 0d)
                return;

            double jawX0 = 0d, jawX1 = fx.JawWidth;
            double fixedFaceY = 0d;
            double movingFaceY = -stockH;
            const double jawTopZ = 0d;   // conservative default: jaw top assumed flush with the probed stock top

            int hitCount = 0;
            uint firstHitLine = 0;

            try
            {
                var emu = new GCodeEmulator();
                foreach (var cmd in emu.Execute(tokens))
                {
                    GcodeBoundingBox box = null;
                    if (cmd.Token is GCArc)
                        box = (cmd.Token as GCArc).GetBoundingBox(emu.Plane, new double[] { cmd.Start.X, cmd.Start.Y, cmd.Start.Z }, emu.DistanceMode == DistanceMode.Incremental);
                    else if (cmd.Token is GCCubicSpline)
                        box = (cmd.Token as GCCubicSpline).GetBoundingBox(emu.Plane, new double[] { cmd.Start.X, cmd.Start.Y, cmd.Start.Z }, emu.DistanceMode == DistanceMode.Incremental);
                    else if (cmd.Token is GCQuadraticSpline)
                        box = (cmd.Token as GCQuadraticSpline).GetBoundingBox(emu.Plane, new double[] { cmd.Start.X, cmd.Start.Y, cmd.Start.Z }, emu.DistanceMode == DistanceMode.Incremental);
                    else if (cmd.Token is GCAxisCommand9)
                    {
                        box = new GcodeBoundingBox();
                        box.AddPoint(cmd.Start);
                        box.AddPoint(cmd.End);
                        box.Conclude();
                    }

                    if (box == null || box.Min[2] > jawTopZ)   // whole move stays above the jaw - can't hit it
                        continue;

                    double r = emu.SelectedTool?.R ?? 0d;
                    bool xOverlap = box.Max[0] >= jawX0 - r && box.Min[0] <= jawX1 + r;
                    if (!xOverlap)
                        continue;

                    if (box.Max[1] >= fixedFaceY - r || box.Min[1] <= movingFaceY + r)
                    {
                        hitCount++;
                        if (firstHitLine == 0)
                            firstHitLine = cmd.LineNumber;
                    }
                }
            }
            catch { return; }   // exotic/unparseable program (heavy NGC expressions etc.) - skip rather than fault Generate

            if (hitCount > 0)
            {
                AppDialogs.Show(string.Format(CultureInfo.InvariantCulture,
                    "Heads up: {0} loaded-program move(s) appear to enter the vise jaws' footprint (first at line {1}). " +
                    "This is an XY-only estimate (tool radius from the grblHAL tool table where set, otherwise centerline) " +
                    "- verify clearance before running.", hitCount, firstHitLine),
                    "Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Machinist vise: the fixture's Coords ARE the precise origin X/Y (probed once via pvisecorner.macro at
        // Set position time, FixtureEditDialog.RunViseCornerProbe) - no per-job edge probing (ProbesEdges ==
        // false), so unlike BuildProgram this never calls pcorner.macro at all. Only Z needs finding here, from
        // the ACTUAL stock. Descent height is a FIXED 10mm above the fixture's saved reference (fxPos.Z) with
        // a generous 30mm search below it - deliberately NOT derived from spacer/typed thickness (see the
        // comment on that line): three hardware attempts trying to compute an exact height from that math all
        // missed, and a live measurement (2026-07-12) showed the stock top can sit either side of the vise
        // origin depending on how tall the clamped stock is relative to the jaw, which spacer/thickness typed
        // for a different purpose don't reliably predict. This is only as good as fxPos.Z itself - a STALE
        // Set position capture is a likely root cause of the earlier misses, so re-run Set position (ideally
        // with Touch Plate, since the jaw is bare conductive metal) before trusting this on a given fixture.
        // Probes straight down at the CENTRE of the entered stock footprint, per the user's confirmed design.
        // Optional partial Measure (corners 2/4 full XY+Z, corners 1/3 Z-only, see the `measure` block below) -
        // the jaw is assumed machine-aligned (square to the axes), so skew is never computed here, only
        // width/height/flatness.
        // UNVERIFIED on hardware - this is a first cut (see the file header note).
        private static string BuildViseProgram(ProbeDefinition p, Fixture fx, double estW, double estH, double thickness, int wcsP, bool setTloRef, bool touchPlate, bool stockConductive, bool measure, double activeProbeDiameterMm, bool setOrigin, bool tloAlreadyReferenced, bool useG92 = false)
        {
            var fxPos = new Position(fx.Coords);
            // The vise's XY origin is already fixed from the fixture's Set position (never re-probed here) -
            // only the stock-top Z probe below is affected. Plate geometry compensation depends on which
            // probe TYPE was selected, not stock conductivity - see BuildProgram's own comment.
            double plateOffset = touchPlate ? p.PlateThickness : 0d;
            double lipOffset = touchPlate ? p.LipWidth : 0d;
            string wcs = "G" + (53 + Math.Min(Math.Max(wcsP, 1), 6)).ToString(CultureInfo.InvariantCulture);

            // Stock sits BETWEEN the jaws: from the jaw's probed front-left corner, it extends +X (rightward -
            // the SAME direction pvisecorner.macro's own top-probe offset uses, assuming stock butts against the
            // jaw's probed left end) and -Y (toward the operator/moving jaw - the OPPOSITE of the jaw's own bulk,
            // which is +Y from its corner; the stock is clamped IN FRONT of the jaw's face, not behind it).
            double centerX = fxPos.X + estW / 2d;
            double centerY = fxPos.Y - estH / 2d;

            var b = new StringBuilder();
            int lineNo = 0;
            void L(string s)
            {
                s = MacroRunner.SanitizeParens(s);
                string t = s.TrimStart();
                bool oword = t.Length > 1 && (t[0] == 'O' || t[0] == 'o') && t[1] == '<';
                if (s.Length > 0 && s[0] != '(' && !oword)
                    b.Append('N').Append((lineNo += 10).ToString(CultureInfo.InvariantCulture)).Append(' ');
                b.Append(s).Append('\n');
            }

            L("(Start Job - vise: origin from the probed jaw corner, Z from a stock-top probe)");
            L(string.Format("(Probe \"{0}\": tip {1}mm body {2}mm.)", p.Name, N(p.ProbeDiameter), N(p.BodyDiameter)));
            L(string.Format("(Fixture \"{0}\": jaw corner from Set position - see Fixture definitions.)", fx.Name));
            // Each L() call becomes its OWN G-code line - a comment must open and close ')' on the same
            // line (grblHAL has no multi-line comment continuation); splitting one across two calls without
            // closing the first left a dangling '(' that corrupted the parser for every line that followed
            // until a lone blank line happened to reset it (root cause of a long-chased "error:71" streak).
            L("(Z is probed at the CENTRE of the entered stock footprint - keep width/height/thickness honest)");
            L("(not oversized: thickness sets how far above the jaw this descends before it starts probing.)");
            L("(Requires grblHAL NGC expressions. First run for this fixture kind - VALIDATE before trusting.)");

            string prereq = "connected, homed, noalarm, nog92, EXPR, G30";
            if (setTloRef)
                prereq += ", ATC=1, G59.3";
            MacroProcessor.EmitProgramHeader(L, prereq);

            MacroProcessor.EmitModalDefaults(L, cancelToolOffset: true);
            // Assert the WCS at the top - same reasoning as BuildProgram's own comment on this line.
            L(wcs + "  (assert this program's WCS before anything else - see comment)");
            // Save/load the TLO baseline - same mechanism and reasoning as BuildProgram's own top-of-program
            // comment.
            if (setTloRef)
            {
                // See BuildProgram's own comment - #<_tlo_ref> can be undefined on a truly first-ever
                // session, and O-word IF/ELSE/ENDIF is unsafe in a streamed (not raw-uploaded) program;
                // decided in C# via tloAlreadyReferenced instead.
                MacroProcessor.EmitTloBaseline(L, tloAlreadyReferenced, AppConfig.Settings.Base.TloRefBaseline);
            }
            if (GrblInfo.HasToolSetter)
                L(string.Format(GrblCommand.ProbeSelect, p.ProbeType == ProbeType.ToolSetter ? 1 : 0));
            if (GrblInfo.RotationSupported)
                EmitRotationWrite(L, string.Format("G10 L2 {0} R0", pCode(wcsP)));   // clear any stale rotation - vise never measures skew

            L("(park at G30 - install / confirm the probe)");
            EmitGotoG30(L);
            L("(WAITIDLE)");
            L(string.Format("(MBOX, OKCANCEL, Install probe: {0}, which uses a {1} gauge pin or dowel. It must MATCH what is in the spindle - the wrong tip silently shifts the work origin by half the diameter difference. Click OK. Cancel aborts.)", p.Name, p.TipDescription));

            // Tool-length reference (opt-in) now runs FIRST, before the stock-top probe - same ordering and
            // reasoning as BuildProgram's own call site (see its comment). The vise's own Z-probe safety
            // doesn't depend on TLO state (expectedTopZ comes from the fixture's own validated jawTopZ, not a
            // cached spoilboard value), but the ordering stays uniform across both program types.
            if (setTloRef)
            {
                // No lift here: EmitTloReference already ends parked at G30, and the stock-top block below
                // opens with its own "G53 G0 Z0". Lifting in both places meant descending to G30 Z and
                // immediately climbing back to machine top, twice over.
                EmitTloReference(L, p, touchPlate, wcsP);
            }

            // Clear G54 so the Z probe below runs in machine coordinates (same reasoning as pcorner.macro).
            // Through EmitWcsWrite - the offset-write door onto the same parser corruption EmitRotationWrite
            // guards the rotation-write door onto. No R word is needed to trigger it; see EmitWcsWrite.
            MacroProcessor.EmitWcsWrite(L, "G10 L2 P1 X0 Y0 Z0");
            L("G90");

            L("(--- stock top Z, probed at the footprint centre ---)");
            L("G53 G0 Z0");   // rapid - Z0 is the machine top, always clear
            L(string.Format("G53 G0 X{0} Y{1}", N(centerX), N(centerY)));   // rapid - travelling AT Z0
            // Expected stock-top Z, from the vise's FIXED physical geometry (2026-07-13, user-specified;
            // supersedes the earlier flat "+10mm above the origin" guess, which drove the probe at F1000
            // straight into a thin 1/4" plate - that fudge assumed the stock top was always ~10mm above the
            // jaw origin, which isn't true for stock thinner than the frame's recess). fxPos.Z is NOT the
            // true jaw top - FixtureEditDialog.RunViseCornerProbe stores the resolved corner PLUS
            // FixtureKinds.VisePositionMarginMm (8mm) above the actual probed surface, so that has to be
            // backed out first (missed this on the previous attempt - fxPos.Z used directly landed the
            // whole estimate 8mm high). The vise then has a FIXED 1in (25.4mm) recess below the TRUE jaw
            // top: stock >= 1in thick always bottoms out ON that recess, so its top sits above the jaw top
            // by however much it's over 1in; stock < 1in thick sits on a spacer filling the rest of that
            // same recess, so its top is (approximately) flush WITH the true jaw top regardless of its
            // exact thickness. Same frameRecessMm idiom as the measure block's #<_bottom> below, solving for
            // the opposite end (the top) instead of the floor - that calculation has the same fxPos.Z vs.
            // true-jaw-top gap, harmless there since #<_bottom> is a conservative floor, not a contact point.
            const double frameRecessMm = 25.4d;   // 1 inch
            double jawTopZ = fxPos.Z - FixtureKinds.VisePositionMarginMm;
            double expectedTopZ = thickness < frameRecessMm ? jawTopZ : jawTopZ + (thickness - frameRecessMm);
            // Safe Z = expected top + 5mm (user-specified) - the controlled-feed approach stops there, THEN
            // the G38.2 search takes over for the actual contact.
            L(string.Format("#<_lv_descent> = [{0} + 5]", N(expectedTopZ)));
            L("(PRINT, LS_VISE_APPROACH descent=#<_lv_descent>)");
            L("G53 G1 F1000 Z[#<_lv_descent>]");
            L(string.Format("G38.2 Z[#<_lv_descent> - 15] F{0}", N(SearchFeed(p))));
            L("G91 G1 Z2 F1000");
            L(string.Format("G38.2 Z-5 F{0}", N(p.LatchFeedRate)));
            // Touch plate + non-conductive stock: subtract the plate's known thickness (0 for the 3D probe and
            // for touch plate run directly on conductive stock, so this is a no-op then).
            L(string.Format("#<_stock_z> = [#5063 - {0}]", N(plateOffset)));
            L("G91 G1 Z10 F1000");
            L("G90");
            L("(PRINT, LS_VISE_Z=#<_stock_z>)");
            // #<_stock_z> is now a REAL measured value (not an estimate) - everything after this point can
            // rapid to within a small, trusted margin of it instead of retracting all the way to machine top.
            L("#<_lv_safe_z> = [#<_stock_z> + 5]");

            // Partial Measure (opt-in): corners 2 (FR, diagonal) and 4 (BR, X-neighbour) are clear of the jaw
            // on both faces, so they get the full pcorner.macro face+Z probe. Corners 1 (FL) and 3 (BL) sit
            // along the jaw-covered EDGE, but the jaw's own body only blocks their Y face (it sits at the
            // BACK, at/near the origin's Y) - both are clear in X, so EmitViseCornerProbe gets each corner's
            // own Z (inset 5mm into the stock) AND its true left-edge X (backed off 15mm outward to open air,
            // then sought back in). Width/height still come from corner 2+4 against the known jaw origin (X
            // averaged since both sit on the same far edge; Y from corner 2 alone - corner 4 shares the
            // origin's Y and contributes nothing there, see the size_y comment below). Left-edge skew now
            // DOES get computed, from corner 1 vs corner 3's X over the entered (exact) height - see below.
            // Corner 3's own probed X/Z also become the WCS origin itself (see the G10 line at the end of
            // this method) instead of the fixed fxPos.X / centre-probe Z. HARDWARE-VERIFIED end-to-end
            // (2026-07-13/14: full Start Job run, corners 2/4 through park/set-origin/M2, succeeded after the
            // margin tuning above) - the corner 1/3 X-face probe and origin/skew wiring above are UNVERIFIED,
            // first cut (2026-07-15).
            if (measure)
            {
                L("(--- measure (partial): corners 2+4 face-probed via pcorner.macro ---)");
                L(string.Format("#<_ls_rad> = {0}", N(p.ProbeDiameter / 2d)));
                L(string.Format("#<_ls_mode> = {0}", touchPlate ? 1 : 0));
                L(string.Format("#<_ls_plateoffset> = {0}", N(plateOffset)));
                L(string.Format("#<_ls_lipoffset> = {0}", N(lipOffset)));
                L("#<_ls_edgemargin> = 10");   // see pcorner.macro's own comment - slop against an unconfirmed edge
                L(string.Format("#<_ls_spacer> = {0}", N(0d)));
                L(string.Format("#<_ls_thickness> = {0}", N(thickness)));
                L(string.Format("#<_ls_facedepth> = {0}", N(MacroProcessor.FaceProbeDepth(thickness, plateOffset))));
                // Entered stock sizes are EXACT for the vise (precision machinist stock, not an estimate to
                // buffer against) - refMarginMm/topClearance below exist purely so the vertical descent
                // points don't catch the physical corner/edge, sized off the ACTUAL tip radius of whatever's
                // in the collet (activeProbeDiameterMm - live from the loaded program's (TOOL T=n D=...)
                // comment when available, else the touch-plate probe definition's fallback field) rather than
                // a flat guess. refMarginMm (rx/ry, pushed OUTSIDE the exact edge) just needs to clear the tip
                // radius so the descent there doesn't overlap the corner; topClearance (topx/topy, pulled
                // INSIDE) must net out past refMarginMm PLUS its own clearance, since it's computed as an
                // offset FROM rx/ry inside pcorner.macro (see #<_ls_topx> there) - not two independent points.
                // +5d (not +2d): hardware run 2026-07-14 landed <3mm actual clearance off the +2d version -
                // the configured touch-plate fallback diameter is 1/4in (6.35mm, radius ~3.2mm), so +5d gives
                // real working room rather than a bare-minimum theoretical clearance.
                double touchTipRadius = activeProbeDiameterMm / 2d;
                double refMarginMm = touchTipRadius + 5d;
                // Touch plate has no probe body, so MinStandoff (body radius) is meaningless here. A real 3D
                // probe keeps its body-standoff-derived formula.
                double topClearance = touchPlate ? refMarginMm + 10d : p.MinStandoff + 9d;
                L(string.Format("#<_ls_topx> = {0}", N(topClearance)));
                L(string.Format("#<_ls_topy> = {0}", N(topClearance)));
                L(string.Format("#<_ls_searchf> = {0}", N(SearchFeed(p))));
                L(string.Format("#<_ls_latchf> = {0}", N(p.LatchFeedRate)));
                L(string.Format("#<_ls_zfloor> = {0}", N(GrblInfo.MaxTravel.Z > 0d ? -(GrblInfo.MaxTravel.Z) + 10.0d : -9999d)));
                // Seed the REUSE fail-fast #<_bottom> from the KNOWN stock bottom, not an arbitrary buffer -
                // this also drives the rapid approach height (_bottom+30) for corner 2/4's own top-probe, so
                // getting it too HIGH isn't just "slower fail-fast", it risks that rapid driving into the
                // stock (2026-07-13: this had the same fxPos.Z-vs-true-jaw-top gap as expectedTopZ above -
                // corner probes were starting too high and timing out for the same reason the centre probe
                // did, now fixed by reusing jawTopZ here too). The vise's frame has a fixed recess exactly
                // 1in (frameRecessMm) below the TRUE jaw top: stock >= 1in thick always bottoms out ON that
                // recess, regardless of how much thicker it is (more thickness just makes it protrude higher)
                // - bottom = jaw_top - 1in. Stock < 1in thick sits on a spacer that fills the REST of that
                // same 1in gap down to the frame, so the stock's OWN bottom (what matters here, not the
                // spacer under it) is simply jaw_top - thickness.
                double bottomDepth = Math.Min(thickness, frameRecessMm);
                L(string.Format("#<_bottom> = [{0} - {1} - 5]", N(jawTopZ), N(bottomDepth)));

                // No separate "approach" rapid needed before handing off to pcorner.macro - it retracts to
                // #<_ls_maxz> (passed below as #<_lv_safe_z>, trusted/verified by the centre probe above)
                // and moves XY to its own top-probe position itself as its very first actions, so a prior
                // move here would just be immediately-superseded, wasted motion. Never travels above Safe Z.

                // pcorner.macro's rx/ry (passed below) are its own reference for "just outside this corner's
                // face - clear air", and its face probes retract-and-rapid straight back out TO that point
                // before descending (no probe-verified clearance check there, just trust). Zero margin
                // (2026-07-13's earlier "trust the entered size" attempt) caught the stock edge on the way
                // down (Alarm:4, probe already triggered before the search even started) - the descent point
                // sat exactly ON the exact edge with no clearance for the tip's own physical footprint.
                // refMarginMm (computed above from the tip radius) fixes that without over- or under-shooting.
                double refXOut = fxPos.X + estW + refMarginMm;

                L("(--- corner 4 = back-right (X-neighbour of the jaw origin) ---)");
                EmitPcornerCall(L, 4, N(refXOut), N(fxPos.Y + refMarginMm), "0", "#<_lv_safe_z>");
                L("#<c4x> = #<_corner_x>");
                L("#<c4y> = #<_corner_y>");

                double refYOut2 = fxPos.Y - estH - refMarginMm;

                // The plate is handheld and has just been probed at the corner above - it has to be carried
                // here before this corner can trigger. Same omission that crashed the Corner Fence path on
                // 2026-09-14 (see BuildProgram's EmitCall): without it the probe cannot fire, so the tool
                // drives to the seek floor through whatever is in the way and ALARM:5s there.
                // ANY new pcorner caller that probes more than one corner needs this.
                if (touchPlate)
                    L("(MBOX, OK, Move the touch plate to the front-right corner, then click OK.)");

                L("(--- corner 2 = front-right (diagonal from the jaw origin) ---)");
                EmitPcornerCall(L, 2, N(refXOut), N(refYOut2), "0", "#<_lv_safe_z>");
                L("#<c2x> = #<_corner_x>");
                L("#<c2y> = #<_corner_y>");

                // Corners 1/3 (jaw-covered edge, Y-face only - the jaw's own body sits at the BACK, near the
                // origin's Y, so it never blocks an X-face approach at either corner): straight-down Z at a
                // point inset 5mm into the stock (clear of the unverified edge), then an X-face probe backed
                // off 15mm outward from the true corner to open air, seeking back in - see
                // EmitViseCornerProbe. Corner 3's X doubles as a real measurement of the origin corner itself
                // (used below to set the WCS origin); corner 1's X pairs with it to compute left-edge skew
                // (the Y separation between them is the entered height, trusted exact for a vise - see the
                // "Exact height" field label logic above).
                double inset = 5d;
                L("(--- corner 1 = front-left (Z + X-face probe, inset 5mm for Z / 15mm backoff for X) ---)");
                EmitViseCornerProbe(L, 1, fxPos.X + inset, fxPos.Y - estH + inset, fxPos.X, expectedTopZ, p, plateOffset, thickness, touchTipRadius, "#<c1z>", "#<c1x>");

                L("(--- corner 3 = back-left / jaw origin (Z + X-face probe) ---)");
                EmitViseCornerProbe(L, 3, fxPos.X + inset, fxPos.Y - inset, fxPos.X, expectedTopZ, p, plateOffset, thickness, touchTipRadius, "#<c3z>", "#<c3x>");

                // X: corner 2 and corner 4 BOTH sit at the far X edge (corner 4 is the X-neighbour, corner 2
                // the diagonal) - two independent measurements of the same span, so averaging is correct.
                // Y: only corner 2 (the diagonal) is offset in Y from the origin - corner 4 is the
                // X-neighbour, sharing the origin's OWN Y - so it contributes ~0, not a second measurement.
                // Averaging it in against corner 2's real span silently halved size_y (caught 2026-07-15 on a
                // 12x3in stock reading back 12 x 1.49in - corner 4's near-zero Y delta was dragging the
                // average down). Y must come from corner 2 alone.
                L("(--- size: X from corner 2/4 averaged, Y from corner 2 alone (see comment above) ---)");
                L(string.Format("#<size_x> = [[[#<c2x> - {0}] + [#<c4x> - {0}]] / 2]", N(fxPos.X)));
                L(string.Format("#<size_y> = [{0} - #<c2y>]", N(fxPos.Y)));
                L("(PRINT, LS_X=#<size_x>)");
                L("(PRINT, LS_Y=#<size_y>)");

                // Left-edge skew: corner 1 vs corner 3 X, over the KNOWN (entered, exact) Y separation - the
                // jaw's own Y-face is trusted machine-aligned (never itself re-probed), so this checks whether
                // the LEFT edge is actually parallel to it. ATAN[y]/[x] returns degrees (RS274NGC convention).
                L(string.Format("#<_vise_skew> = ATAN[#<c1x> - #<c3x>]/[{0}]", N(estH)));
                L("(PRINT, LS_VISE_SKEW=#<_vise_skew>)");
            }

            L("(--- park at G30 (before the origin - keeps all G53 moves at WCO=0) ---)");
            EmitGotoG30(L);

            // setOrigin off: the probe/measure above still ran - just skip committing it to the WCS.
            if (setOrigin)
            {
                // Origin: when Measure ran, corner 3's own probed X/Z (the jaw-origin corner itself) replace the
                // fixed fxPos.X and the centre-footprint Z probe - a real measurement of the origin instead of an
                // assumption. Without Measure, fall back to the always-available fxPos.X/_stock_z as before.
                string originX = measure ? "[#<c3x>]" : N(fxPos.X);
                string originZ = measure ? "[#<c3z>]" : "[#<_stock_z>]";
                // NOT frame-converted (see OriginZ), and deliberately so: unlike pcorner's output, BOTH Z
                // sources here are read with the TLO from EmitTloReference still ACTIVE (it runs just above,
                // and nothing cancels G43.1 before the stock-top G38.2), so #5063 - and #<_stock_z> with it -
                // is ALREADY in the reference frame. Subtracting the probe's TLO again would double-correct
                // and drive the tool INTO the stock. #<c3z> (the measure path) needs its own frame audit -
                // pvisecorner may or may not cancel the offset the way pcorner does.
                if (useG92)
                {
                    L("(--- set G92 offset: X/Y from the probed jaw corner, Z from the stock-top probe ---)");
                    L(string.Format("G53 G0 X{0} Y{1} Z{2}", originX, N(fxPos.Y), originZ));
                    L("G92 X0 Y0 Z0");
                }
                else
                {
                    L("(--- set work origin: X/Y from the probed jaw corner, Z from the stock-top probe ---)");
                    L(string.Format("G10 L2 {0} X{1} Y{2} Z{3}", pCode(wcsP), originX, N(fxPos.Y), originZ));
                    L(wcs + "  (activate the coordinate system)");
                }
            }
            // Restore the pre-job #<_tlo_ref> on a clean finish - see BuildProgram's own comment (same
            // save/restore idiom, same accepted "not on abort" gap).
            if (setTloRef)
                L("#<_tlo_ref> = #<_tlo_saved>");
            L("M2");

            return b.ToString();
        }

        private static string Name(Corner c)
        {
            return c == Corner.FrontLeft ? "front-left" : c == Corner.FrontRight ? "front-right"
                 : c == Corner.BackLeft ? "back-left" : "back-right";
        }

        // pcorner.macro corner ids: 1=FL 2=FR 3=BL 4=BR.
        private static int CornerId(Corner c)
        {
            switch (c) { case Corner.FrontLeft: return 1; case Corner.FrontRight: return 2; case Corner.BackLeft: return 3; default: return 4; }
        }

        // Neighbours of the origin: X-neighbour flips left/right, Y-neighbour flips front/back, diagonal flips both.
        private static Corner XNeighbor(Corner c)
        {
            switch (c) { case Corner.FrontLeft: return Corner.FrontRight; case Corner.FrontRight: return Corner.FrontLeft;
                         case Corner.BackLeft: return Corner.BackRight; default: return Corner.BackLeft; }
        }
        private static Corner YNeighbor(Corner c)
        {
            switch (c) { case Corner.FrontLeft: return Corner.BackLeft; case Corner.FrontRight: return Corner.BackRight;
                         case Corner.BackLeft: return Corner.FrontLeft; default: return Corner.FrontRight; }
        }
        private static Corner Diagonal(Corner c)
        {
            switch (c) { case Corner.FrontLeft: return Corner.BackRight; case Corner.FrontRight: return Corner.BackLeft;
                         case Corner.BackLeft: return Corner.FrontRight; default: return Corner.FrontLeft; }
        }

        // --- Work-origin Z frame conversion -------------------------------------------------------
        //
        // pcorner.macro/pcenter.macro run their probes under G49 (see pcorner.macro's own comment at the
        // G49/G92.1/G10 L2 P1 X0 Y0 Z0 block - deliberate, so their absolute G53 moves and probe reads are
        // in TRUE machine coordinates) and NEVER restore the tool length offset. So every Z they hand back
        // - #<_corner_z>, #<_ctr_top>, #<_stock_z> - is a raw SPINDLE-NOSE machine Z with the length of
        // whatever probe was in the spindle baked into it. It is NOT in the frame a work origin lives in.
        //
        // A work origin has to be stored in the machine-wide REFERENCE frame (#<_tlo_ref>, the puck touch
        // point of the notional reference tool), because that is the frame every later tool's G43.1 is
        // measured against - tc.macro applies TLO = its own puck touch - #<_tlo_ref>.
        //
        // Derivation (L = a tool's tip length below the nose, t = its TLO = L_tool - L_ref):
        //     work Z0  =>  MPos = W + t                     (WCO = G5x offset + G92 + TLO)
        //     tip on the surface:  MPos - L_tool = rawZ - L_probe
        //     =>  W = rawZ - (L_probe - L_ref) = rawZ - TLO_probe
        // i.e. subtract the PROBE's own TLO. Storing rawZ unconverted leaves work Z0 exactly TLO_probe too
        // HIGH, so every tool stops that far above the stock. Observed 2026-08-06: a Work Order drilled to
        // work Z-0.5 and stopped ~7mm short - TLO_probe was +6.971 (probe puck touch -65.061 against the
        // -72.032 baseline), and the origin had been written at the raw -94.068 instead of -101.039.
        // The error is invisible whenever #<_tlo_ref> happens to sit near the probe's own touch point,
        // which is why it survived so long; it always errs HIGH (away from the stock), never into it.
        //
        // Only applied when this run actually measured the probe against the puck (setTloRef): #<_probe_z>
        // is written by EmitTloReference and by tc.macro, so without a fresh measurement this run it is
        // either unset (reads 0 - the correction would silently vanish) or left over from a DIFFERENT tool
        // (the correction would be wrong by the difference). Unconverted is the long-standing behaviour and
        // errs high; a stale correction could err either way. So: correct when it can be trusted, otherwise
        // leave exactly as before.
        //
        // SCOPE - used by BuildProgram ONLY, and that is deliberate. It is correct exactly where the Z came
        // out of pcorner/pcenter (documented G49, so a raw nose Z) AND this run measured the probe:
        //   - BuildDynamicProbeProgram never calls EmitTloReference at all, so #<_probe_z> is always stale.
        //   - BuildViseProgram probes its stock top with EmitTloReference's G43.1 still active, so its Z is
        //     ALREADY reference-frame and converting would double-correct - into the stock.
        // Both carry their own comment at the origin write. Don't widen this without re-auditing the frame
        // each Z source is actually read in; the wrong direction here cuts.
        private const string ProbeTloExpr = "[#<_probe_z> - #<_tlo_ref>]";

        // Emit the conversion (when it applies) and return the expression to use as the origin's Z word.
        // 'rawZ' is a bracketed expression or a number, as the caller already builds it.
        private static string OriginZ(System.Action<string> L, bool setTloRef, string rawZ)
        {
            if (!setTloRef)
                return rawZ;

            // BOTH terms into parameters first, then print the PARAMETERS. A (PRINT, ..) substitutes on
            // # but does not evaluate brackets, so the old form logged "tlo=[-123.192 - -123.205]" - the
            // expression with its operands filled in, never the answer - and the applied offset is the
            // number that decides whether this origin is right or cuts. Same fix as tlo.macro's TLO06;
            // read its remark. Printing the parameters also means the logged terms are the ones the
            // origin was actually computed from, not a second derivation that ought to match.
            L("#<_ozraw> = " + rawZ);
            L("#<_tlo_applied> = " + ProbeTloExpr);
            L("#<_ozw> = [#<_ozraw> - #<_tlo_applied>]");
            L("(PRINT, LS_ORIGIN_Z raw=#<_ozraw> tlo=#<_tlo_applied> origin=#<_ozw>)");
            return "[#<_ozw>]";
        }

        // The G92 form of the same correction. G92 declares "the CURRENT position is work <v>", and the
        // caller has just moved the nose to rawZ in machine coords, so WCO becomes rawZ - v. We need the
        // pre-TLO term to be rawZ - TLO_probe, hence v = TLO_probe (not 0).
        private static string OriginG92Z(bool setTloRef)
        {
            return setTloRef ? ProbeTloExpr : "0";
        }

        // Safe-Z go-to G30 (probe-install / park): lift to machine top, traverse X/Y, descend - never a bare diagonal.
        // The lift is a BARE "G53 G0 Z0"; the traverse/descend name X/Y from the stored G30 (#5181/#5182/#5183) so
        // the tool arrives over the G30 spot. This comment used to claim every G53 must name X and Y - via
        // #<_abs_x>/#<_abs_y> on the lift - to dodge a firmware bug that sign-flips a homing-direction-inverted
        // ($23) axis's parser base. That bug was tested and DISPROVEN on 2026-08-11, and naming the live position
        // there caused two real failures of its own. See MacroRunner.EmitGotoG30 for the full account.
        // Bracket only multi-term expressions; a bare param/number is assigned as-is (matches the proven
        // "#<rad>=1" form). grblHAL needs brackets around an expression but not one value.
        private static string Br(string v) { return v.IndexOf(' ') >= 0 ? "[" + v + "]" : v; }

        // Call pcorner.macro for one corner - see pcorner.macro's own header for the globals/outputs contract.
        // Shared by BuildProgram (Corner Fence's own origin corner + REUSE corners) and BuildViseProgram (the
        // two vise-reachable corners, see EmitViseMeasure). maxz defaults to "0" (Corner Fence's existing,
        // more conservative behavior - full retract to machine Z0 between corners, no prior stock-top
        // knowledge); the vise passes its own already-verified safe height instead, so the macro never
        // travels any higher than necessary. Always emitted (never left to a stale value from a prior call).
        // appz: OPTIONAL machine Z override for ONLY this call's very first height change (pcorner.macro's
        // #<_ls_appz>, see its file header) - everything else this call still uses maxz. For a corner reached
        // via a detour that left the fixture's footprint entirely (the TLO-reference park at G30 below), so
        // that one return crossing happens at Z0 instead of the footprint-scoped maxz, without losing the
        // trusted height for the rest of this corner's own probe sequence. "9999" (default) = no override -
        // NOT "0": Z0 (machine top) is itself a legitimate override value, so it can't double as "unset".
        private static void EmitPcornerCall(System.Action<string> L, int cornerId, string refx, string refy, string startz, string maxz = "0", string appz = "9999", bool inside = false, int faces = 0)
        {
            L(string.Format("#<_ls_corner> = {0}", cornerId));
            L(string.Format("#<_ls_refx> = {0}", Br(refx)));
            L(string.Format("#<_ls_refy> = {0}", Br(refy)));
            L(string.Format("#<_ls_startz> = {0}", Br(startz)));
            L(string.Format("#<_ls_maxz> = {0}", Br(maxz)));
            L(string.Format("#<_ls_appz> = {0}", Br(appz)));
            L(string.Format("#<_ls_inside> = {0}", inside ? 1 : 0));
            L(string.Format("#<_ls_faces> = {0}", faces));
            L("O<pcorner> CALL [#<_ls_rad>]");   // single arg (tip radius) - grblHAL's CALL resolves with one arg
        }

        // Center probe (Dynamic mode center dot): pcenter.macro, see its own file header. mode: false = outside
        // (solid boss), true = inside (hole). wpx/wpy: estimated boss/hole size (mm) along each axis.
        private static void EmitPcenterCall(System.Action<string> L, string refx, string refy, string startz, double wpx, double wpy, bool insideHole, double clearanceMm)
        {
            L(string.Format("#<_ls_refx> = {0}", Br(refx)));
            L(string.Format("#<_ls_refy> = {0}", Br(refy)));
            L(string.Format("#<_ls_startz> = {0}", Br(startz)));
            L(string.Format("#<_ls_wpx> = {0}", N(wpx)));
            L(string.Format("#<_ls_wpy> = {0}", N(wpy)));
            L(string.Format("#<_ls_center_mode> = {0}", insideHole ? 1 : 0));
            L(string.Format("#<_ls_clear> = {0}", N(clearanceMm)));
            L("O<pcenter> CALL [#<_ls_rad>]");
        }

        // Stock-top Z + left-edge X probe for a vise's jaw-covered corners (1=FL, 3=BL/origin). The jaw only
        // blocks Y-face probing there (its own body sits at the BACK, at/near the origin's Y - see
        // BuildViseProgram's header) - both corners are clear of it in X, so unlike the Z-only-first-cut this
        // now also finds the true left edge:
        //   1) Z: straight down at (zProbeX, zProbeY) - caller insets that 5mm off the true corner (into the
        //      stock) so the tip lands on solid material, not right at the unverified edge.
        //   2) X face: back off 15mm OUTWARD (-X) from the TRUE corner (trueX, trueY) to open air, drop to
        //      this corner's own just-probed top minus half the entered thickness (material midpoint - same
        //      "always inside the material" reasoning as pcorner.macro's start_z), then seek back INWARD
        //      (+X) to find the actual face. Radius-compensated with sx=+1, the same convention pcorner.macro
        //      uses for LEFT corners (1,3).
        // outZVar/outXVar are GLOBAL named params (e.g. "#<c1z>"/"#<c1x>") so the caller can read them back for
        // size/skew/origin use, same idiom as EmitPcornerCall's #<c2x> etc.
        private static void EmitViseCornerProbe(System.Action<string> L, int cornerId, double zProbeX, double zProbeY, double trueX, double expectedTopZ, ProbeDefinition p, double plateOffset, double thickness, double tipRadius, string outZVar, string outXVar)
        {
            L("G53 G0 Z[#<_lv_safe_z>]");                                   // rapid - VERIFIED safe height (centre probe)
            L(string.Format("G53 G0 X{0} Y{1}", N(zProbeX), N(zProbeY)));   // rapid - travelling AT that height
            L(string.Format("#<_lv_descent> = [{0} + 5]", N(expectedTopZ)));
            L("G53 G1 F1000 Z[#<_lv_descent>]");
            L(string.Format("G38.2 Z[#<_lv_descent> - 15] F{0}", N(SearchFeed(p))));
            L("G91 G1 Z2 F1000");
            L(string.Format("G38.2 Z-5 F{0}", N(p.LatchFeedRate)));
            L(string.Format("{0} = [#5063 - {1}]", outZVar, N(plateOffset)));
            L("G91 G1 Z10 F1000");
            L("G90");
            L(string.Format("(PRINT, LS_VISE_ZC{0}={1})", cornerId, outZVar));

            // X face probe: same Y as the Z probe above (zProbeY, already inset 5mm off the true corner into
            // the stock) - NOT the true corner Y. At the true corner Y the vise jaw itself is right there
            // (2026-07-15 HW run: probed straight into the jaw), so the whole X-face approach needs to be off
            // that line by the same 5mm the Z probe already uses to clear it.
            L("G53 G0 Z[#<_lv_safe_z>]");
            L(string.Format("G53 G0 X{0} Y{1}", N(trueX - 15d), N(zProbeY)));
            L(string.Format("#<_vsz> = [{0} - {1}]", outZVar, N(thickness / 2d)));
            L(string.Format("G53 G0 Z[{0} + 12]", outZVar));   // rapid down to within 12mm of the KNOWN top (just probed)
            L("G53 G1 F1000 Z[#<_vsz>]");                      // controlled - final descent to the face-probe depth
            L(string.Format("G38.2 X{0} F{1}", N(trueX + 20d), N(SearchFeed(p))));   // coarse seek back toward/past the corner
            L("#<_vxc> = #5061");
            L("G1 X[#<_vxc> - 4] F1000");                      // back off so the deflecting ball releases before the slow re-probe
            L(string.Format("G38.2 X[#<_vxc> + 6] F{0}", N(p.LatchFeedRate)));   // slow re-probe
            L("#<_vxtrig> = #5061");
            L("G1 X[#<_vxtrig> - 10] F1000");
            L("G90");
            L(string.Format("{0} = [#<_vxtrig> + {1}]", outXVar, N(tipRadius)));
            L(string.Format("(PRINT, LS_VISE_CX{0}={1})", cornerId, outXVar));
        }

        private static void EmitGotoG30(System.Action<string> L) => CNC.Controls.MacroProcessor.EmitGotoG30(L);

        // Tool-length reference at the toolsetter puck - now emitted BEFORE any stock probing (see BuildProgram's
        // own call site comment), against the machine-wide baseline already loaded into #<_tlo_ref> at the top
        // of the program - NOT a fresh "first tool this session" baseline of its own. "M6 T8" is tc.macro's own
        // sentinel for this ("probe already in spindle, skip the swap prompt") but it ALSO hardcodes the MAIN
        // probe input (tc.macro:73-75) on the assumption that T8 means a self-triggering 3D mechanical probe
        // stylus is in the spindle - true for Start Job's 3D-probe path, but NOT for Touch Plate: there is no
        // self-triggering probe there, just a bare bit/tool relying on electrical continuity through the STOCK,
        // and the puck was never wired into that circuit. Confirmed on real hardware: M6 T8 in Touch Plate mode
        // drove the tool straight into the puck, fully compressing it without ever triggering - the main input
        // genuinely saw nothing. For Touch Plate, bypass tc.macro's M6 flow entirely and inline the SAME
        // probe-the-puck sequence it uses for a rigid tool (its non-T8 branch, tc.macro:76-90), explicitly
        // selecting the TOOLSETTER input instead - using the probe definition's OWN feeds rather than tc.macro's
        // hardcoded F500/F25, matching every other Start Job probe move.
        // Moved to MacroProcessor 2026-09-14 so the calibration wizards use THIS sequence rather than
        // growing a copy of it. Kept as a forwarder so this file's call sites read unchanged.
        // T8 is the 3D probe stylus; a touch plate means a rigid, non-self-triggering tool is in the
        // spindle, which is what every non-8 id means to tlo.macro. The probe INPUT choice is the macro's
        // to make - passing the tool is passing the fact, not the decision.
        // The G30 park is the shared emitter's own guarantee now, not this file's to add - see its remarks
        // for why that moved back. wcsP is this program's WCS (1..6 => G54..G59); handing it over is what
        // stops the run continuing in the puck's G59.3 if tlo.macro's own restore does not take.
        private static void EmitTloReference(System.Action<string> L, ProbeDefinition p, bool touchPlate, int wcsP)
        {
            MacroProcessor.EmitTloReference(L, touchPlate ? 1 : 8, WcsWord(wcsP));
        }

        // "G54".."G59" from the 1-based selector the rest of this file already carries.
        private static string WcsWord(int wcsP)
        {
            return "G" + (53 + Math.Min(Math.Max(wcsP, 1), 6)).ToString(CultureInfo.InvariantCulture);
        }

        private static string pCode(int wcsP) { return "P" + Math.Min(Math.Max(wcsP, 1), 6).ToString(CultureInfo.InvariantCulture); }

        private static double SearchFeed(ProbeDefinition p) { return Math.Max(p.ProbeFeedRate, 200d); }

        // "baseExpr + mag" or "baseExpr - mag" depending on dir (keeps generated expressions clean - no "- -5").
        private static string plusMinus(string baseExpr, int dir, double mag) { return baseExpr + (dir >= 0 ? " + " : " - ") + N(mag); }

        private static string N(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
    }
}
