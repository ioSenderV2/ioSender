/*
 * MachineSetupWizard.xaml.cs - part of CNC Controls library
 *
 * Machine Setup Wizard: a single-page configuration of the machine-description grbl settings
 * (work area / travel, home corner, per-axis steps/mm, max rate, direction & limit inversion,
 * homing and soft limits). Reads firmware capabilities (NEWOPT / NumAxes / force-set-origin) to
 * gate the questions, then writes the resulting $n settings via GrblSettings.Save(). Everything is
 * visible at once - pick a machine to seed the fields, click the home corner, fill the axis table,
 * preview the pending $ writes, then Apply.
 *
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CNC.Core;

namespace CNC.Controls
{
    #region Wizard data model

    // One row per machine axis - holds the user's answers and the live limit-switch state.
    public class AxisSetup : ViewModelBase
    {
        private double _maxTravel, _maxRate, _stepsPerMm;
        private bool _homeAtMin, _invertDirection, _limitNormallyClosed, _limitActive;

        public AxisSetup(string letter, int index)
        {
            Letter = letter;
            Index = index;
        }

        public string Letter { get; private set; }
        public int Index { get; private set; }
        public int Bit { get { return 1 << Index; } }

        public double MaxTravel { get { return _maxTravel; } set { _maxTravel = value; OnPropertyChanged(); } }
        // Steps/mm ($100-$102) - deterministic from the drive; the value a machine preset is most useful for.
        public double StepsPerMm { get { return _stepsPerMm; } set { _stepsPerMm = value; OnPropertyChanged(); } }
        // Max feed rate ($110-$112), mm/min (deg/min for rotaries).
        public double MaxRate { get { return _maxRate; } set { _maxRate = value; OnPropertyChanged(); } }
        // Sensible starting rate for typical CNC steppers: slower vertical Z/W, faster horizontals, deg/min for rotaries.
        public double DefaultMaxRate { get { return (Letter == "A" || Letter == "B" || Letter == "C") ? 3600d : ((Letter == "Z" || Letter == "W") ? 500d : 2000d); } }
        // Home switch at the minimum (negative) end of travel -> machine travels positive ($23 bit set).
        public bool HomeAtMin { get { return _homeAtMin; } set { _homeAtMin = value; OnPropertyChanged(); } }
        // Z is fixed to home at the top of the gantry ($23 Z bit always clear), so its direction isn't user-editable.
        public bool HomingDirEditable { get { return Letter != "Z"; } }
        // Reverse this axis' motor direction ($3 direction-invert mask).
        public bool InvertDirection { get { return _invertDirection; } set { _invertDirection = value; OnPropertyChanged(); } }
        public bool LimitNormallyClosed { get { return _limitNormallyClosed; } set { _limitNormallyClosed = value; OnPropertyChanged(); } }
        // Live: this axis' limit input is currently asserted (updated from GrblViewModel.Signals).
        public bool LimitActive { get { return _limitActive; } set { _limitActive = value; OnPropertyChanged(); } }
    }

    public class MachineSetupModel : ViewModelBase
    {
        private bool _hasLimitSwitches = true, _hardLimits = true, _homingEnable = true, _softLimits = true;
        private bool _forceSetOrigin = true;
        private double _homingPulloff = 1d, _homingFeed = 25d, _homingSeek = 500d;
        private int _homingDebounce = 250;

        public ObservableCollection<AxisSetup> Axes { get; } = new ObservableCollection<AxisSetup>();

        public bool HasLimitSwitches { get { return _hasLimitSwitches; } set { _hasLimitSwitches = value; OnPropertyChanged(); } }
        public bool HardLimitsEnable { get { return _hardLimits; } set { _hardLimits = value; OnPropertyChanged(); } }
        public bool HomingEnable { get { return _homingEnable; } set { _homingEnable = value; OnPropertyChanged(); } }
        // $22 bit 3 (grblHAL): set machine origin to 0 at home, letting axes travel positive per $23 - required
        // for the home-corner choice to take effect and for the 3D view to orient to the real home corner.
        public bool ForceSetOrigin { get { return _forceSetOrigin; } set { _forceSetOrigin = value; OnPropertyChanged(); } }
        public bool SoftLimitsEnable { get { return _softLimits; } set { _softLimits = value; OnPropertyChanged(); } }

        public double HomingPulloff { get { return _homingPulloff; } set { _homingPulloff = value; OnPropertyChanged(); } }
        public double HomingFeed { get { return _homingFeed; } set { _homingFeed = value; OnPropertyChanged(); } }
        public double HomingSeek { get { return _homingSeek; } set { _homingSeek = value; OnPropertyChanged(); } }
        public int HomingDebounce { get { return _homingDebounce; } set { _homingDebounce = value; OnPropertyChanged(); } }
    }

    // Row status for a live-apply confirmation grid (PendingChangesDialog's optional apply mode) - a plain
    // Preview list (MachineSetupWizard's own use) leaves every row at Pending and never changes it.
    public enum SettingApplyStatus
    {
        Pending,
        NotSupported,
        Applied,
        Failed,
        RolledBack
    }

    // One pending change shown on the review page (or, in PendingChangesDialog's confirm+apply mode, one
    // row of a live restore - Status drives that row's colour as it's written).
    public class SettingChange : ViewModelBase
    {
        public string Setting { get; set; }
        public string Name { get; set; }
        public string OldValue { get; set; }
        public string NewValue { get; set; }

        private SettingApplyStatus _status = SettingApplyStatus.Pending;
        public SettingApplyStatus Status { get { return _status; } set { _status = value; OnPropertyChanged(); } }
    }

    #endregion

    public partial class MachineSetupWizard : UserControl, IGrblConfigTab, ISettingsPageProvider
    {
        private GrblViewModel model = null;
        private bool _subscribed = false;
        private bool _restoringSelection = false;   // suppress persisting while we drive the dropdowns in code

        // True while LoadCurrentSettings/BuildAxes are driving the fields from the controller, so the
        // PropertyChanged storm they cause is not mistaken for the operator typing.
        private bool _loading = false;
        // True once the operator has actually changed something on this page. The refresh below refuses to
        // discard their work, and this is the only trustworthy test for that: Changes.Count is NOT, because a
        // stale table makes Changes non-empty all by itself - which is exactly the state we need to refresh
        // out of.
        private bool _userEdited = false;
        private bool _settingsHookAttached = false;
        private bool _positionsHookAttached = false;
        private Window _fwInfoWindow = null;
        private string _lastFirmwareKey = null;   // GrblInfo.Version+"|"+DriverSha as last shown - see Model_PropertyChanged

        /// <summary>
        /// How far to one side of G59.3 the "place it beside G59.3" buttons put G30, in mm.
        ///
        /// ONE DEFINITION. This was 100 and it was restated in six places - the const, a label, two button
        /// captions and two tooltips - so changing it to 120 on 2026-10-31 meant finding all six, and
        /// missing one would have left a button promising a distance it did not move. The UI no longer
        /// says the number at all in XAML: the captions are composed from here at construction (below) and
        /// the label and tooltips were reworded to not quote it.
        ///
        /// The captions therefore leave the LocBaml CSVs, which is the deliberate trade: "120 mm −X" is a
        /// numeral and an axis letter, and a translation of it would only be a chance to disagree with the
        /// constant. The wording that DOES need translating stayed in XAML with its x:Uid.
        /// </summary>
        public const double G30ParkOffset = 120d;

        /// <summary>
        /// The X travel left either side of G59.3, as signed distances from it. Infinite when the envelope
        /// is not known: the controller's own limit then decides.
        /// </summary>
        private static void ParkRange(double g593x, out double min, out double max)
        {
            const double limitMargin = 1d;
            double endA = GrblInfo.ReachableLimit(0, true), endB = GrblInfo.ReachableLimit(0, false);
            bool known = !double.IsNaN(endA) && !double.IsNaN(endB);
            min = known ? Math.Min(endA, endB) + limitMargin - g593x : double.NegativeInfinity;
            max = known ? Math.Max(endA, endB) - limitMargin - g593x : double.PositiveInfinity;
        }

        private static double ClampPark(double g593x, double distance)
        {
            double min, max;
            ParkRange(g593x, out min, out max);
            return Math.Max(min, Math.Min(max, distance));
        }

        public MachineSetupWizard()
        {
            InitializeComponent();

            // Say the real distance, from the one place that knows it.
            btnG30Left.Content = string.Format(CultureInfo.InvariantCulture, "{0:0} mm −X", G30ParkOffset);
            btnG30Right.Content = string.Format(CultureInfo.InvariantCulture, "{0:0} mm +X", G30ParkOffset);

            // The step tabs used to be made bindable to a key here (TabKeyBinder.AttachTabBinding adds a
            // shortcut badge and a right-click bind menu to the tab header). The step tab strip no longer
            // renders - the steps are nodes in the navigation tree - so that UI was unreachable. Dropped
            // deliberately (user, 2026-08-03); AppConfig.ApplyOneTimeFixups strips shortcuts already
            // persisted against these ids. Top-level tabs, Probing and the Lathe wizards still have real
            // tab strips and keep theirs.

            model = DataContext as GrblViewModel;
            DataContextChanged += (s, e) => { if (DataContext is GrblViewModel) model = (GrblViewModel)DataContext; };

            // Recompute the pending-change set (and Apply's enabled state) whenever the model-level settings change.
            Setup.PropertyChanged += OnSetupChanged;

            // Step 5 hosts the probe library inline (live ObservableCollection - add/edit/delete in place).
            grdProbes.ItemsSource = ProbeDefinitions.Items;

            // Step 6 hosts the fixture library inline, same pattern as Probes. Starts empty (no prepopulation).
            grdFixtures.ItemsSource = Fixtures.Items;

            UpdateTloRefValueDisplay();

            fldTloApproach.Value = AppConfig.Settings.Base.TloApproachClearance;
            DependencyPropertyDescriptor.FromProperty(NumericField.ValueProperty, typeof(NumericField))
                                        .AddValueChanged(fldTloApproach, TloApproach_ValueChanged);

            // Colour the step tabs from the start - incomplete steps show red immediately, before any load.
            RefreshStepColors();
        }

        public GrblConfigType GrblConfigType { get { return GrblConfigType.MachineSetup; } }

        #region Dependency properties bound from XAML

        // Raised when the user presses Apply with a machine specified (settings written + remembered). The
        // shell uses this to leave the first-run "set up your machine" gate and return to the normal UI.
        public static event System.Action SetupApplied;

        // Lets code outside this class (e.g. a Restore from a backup file) prompt the same re-check the
        // wizard's own Apply button does, so an already-open Machine Setup reflects settings changed
        // behind its back instead of showing stale missing-parameter state.
        public static void NotifySettingsChangedExternally() => SetupApplied?.Invoke();

        public MachineSetupModel Setup { get; } = new MachineSetupModel();
        public List<MachineManufacturer> Manufacturers { get; } = MachineCatalog.Manufacturers;

        public static readonly DependencyProperty PresetNoteProperty = DependencyProperty.Register(nameof(PresetNote), typeof(string), typeof(MachineSetupWizard), new PropertyMetadata(string.Empty));
        public string PresetNote { get { return (string)GetValue(PresetNoteProperty); } set { SetValue(PresetNoteProperty, value); } }

        public static readonly DependencyProperty HomeCornerTextProperty = DependencyProperty.Register(nameof(HomeCornerText), typeof(string), typeof(MachineSetupWizard), new PropertyMetadata("No corner selected."));
        public string HomeCornerText { get { return (string)GetValue(HomeCornerTextProperty); } set { SetValue(HomeCornerTextProperty, value); } }

        public ObservableCollection<SettingChange> Changes { get; } = new ObservableCollection<SettingChange>();

        #endregion

        #region Startup setup gate

        // Per-step completeness for the startup setup gate. Returns the first step (1-6) not yet satisfied,
        // or 0 when fully set up. All checks read live controller/app state populated on connect ($$, $I).
        // hardGateOnly=true is the STARTUP gate's own check (MainWindow.ForceMachineSetupIfNeeded) - only
        // steps 1-4 (machine identity/homing/axis/limits) block the app from opening at all, since the
        // machine genuinely can't be jogged or run anything without them. Steps 5 (probe definitions, now
        // seeded with generic defaults on a fresh install - ProbeDefinitions.SetItems) and 7 (ATC macros)
        // are real requirements too, but only for probing/ATC-dependent work specifically - they're deferred
        // to a readiness check when Start Job or Odd Jobs Setup is actually opened (StartJobView's own
        // check), not forced on every startup. Every OTHER caller (tab coloring, IsSetupComplete, etc.) keeps
        // checking all steps via the false default.
        public static int FirstIncompleteStep(bool hardGateOnly = false)
        {
            // Can't judge the machine until the controller has reported version + settings ($I/$$). Returning
            // 0 (complete) here means a not-yet-ready / transient state never fires the setup gate.
            if (string.IsNullOrEmpty(GrblInfo.Version) || !GrblSettings.IsLoaded)
                return 0;

            // 1 - Machine: a machine identity has been picked (or Custom applied).
            if (string.IsNullOrEmpty(AppConfig.Settings.Base.LastMachine))
                return 1;

            // 2 - Home position: homing must be configured so a home corner is defined ($22/$23).
            if (!GrblInfo.HomingEnabled)
                return 2;

            // 3 - Axis: every axis needs steps/mm ($100-$102) and max travel ($130-$132).
            for (int i = 0; i < GrblInfo.NumAxes; i++)
                if (GrblSettings.GetDouble(GrblSetting.TravelResolutionBase + i) <= 0d ||
                    GrblSettings.GetDouble(GrblSetting.MaxTravelBase + i) <= 0d)
                    return 3;

            // 4 - Homing & limits: at least one of soft ($20) / hard ($21) limit protection enabled.
            if (GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) != 1 &&
                GrblSettings.GetInteger(GrblSetting.HardLimitsEnable) != 1)
                return 4;

            if (hardGateOnly)
                return 0;

            // 5 - Probe definitions: the SAME grading the step's own dot uses (ProbeStepStatus) - a probe
            // defined, the tool-length probe chosen, and G30/G59.3 taught. It used to be "at least one
            // defined", which a fresh install passes on its seeded generic touch plate, so Apply announced
            // setup complete and left for the Job tab with step 5 still showing red. Anything short of
            // Complete keeps you here, matching the other steps: the gate clears on green, not on amber.
            if (ProbeStepStatus() != StepState.Complete)
                return 5;

            // Step 6 (Fixture definitions) is NOT gating - fixtures aren't required for basic machine
            // operation, and plenty of machines have none. Its dot is guidance; leaving it out here is what
            // stops a red 6 becoming a wizard nobody can finish.

            // 7 - Controller macros: on an ATC-capable controller every required macro must be present and
            // current. Query the filesystem (GetStatus) rather than trusting the ATC flag - the flag won't
            // notice a macro the user deleted or edited by hand.
            if (GrblInfo.HasFS && (GrblInfo.AtcMacrosRequired || GrblInfo.HasATC))
            {
                var macros = AtcMacros.GetStatus(Grbl.GrblViewModel);
                _macroStatus = macros;   // share with the tab-color cache - see the field's comment
                var bad = macros.Where(r => r.State != AtcMacros.MacroState.Installed).ToList();
                if (bad.Count > 0)
                {
                    // TEMP DIAGNOSTIC (2026-07-19) - "all green but the gate trips anyway" investigation.
                    // Reported intermittent/random - most likely the same right-after-reset filesystem-
                    // listing race ForceMachineSetupIfNeeded's own 1200ms re-check was added for (a synchronous
                    // GetStatus filesystem listing coming back empty/stale immediately post-reset), but this
                    // logs the OFFENDING macro name+state+size+FS every time this trips, from every caller
                    // (not just the wizard's own gate), to actually pin down which macro/state it is instead
                    // of guessing. Remove once resolved.
                    ConsoleLog.Write("[MachineSetupWizard] FirstIncompleteStep: step 7 tripped - " +
                        string.Join(", ", bad.Select(r => string.Format("{0}={1}(size={2},fs={3})", r.Name, r.State, r.Size, r.FS))));
                    return 7;
                }
            }

            return 0;
        }

        public static bool IsSetupComplete { get { return FirstIncompleteStep() == 0; } }

        private static string StepName(int step)
        {
            switch (step)
            {
                case 1: return "Machine - pick your machine";
                case 2: return "Home position - set up homing";
                case 3: return "Axis information - steps/mm and travel";
                case 4: return "Homing & limits - enable limit protection";
                case 5: return "Probe definitions - define a probe";
                case 7: return "Controller macros - install ATC macros";
                default: return string.Empty;
            }
        }

        // Select the given step's tab (1-5, 7 - step 6/Fixtures is not gated, so never targeted by the setup
        // gate) and note it in the status line. Used by the startup gate.
        // Tab order is Overview(0), Machine(1), Home(2), Axis(3), Homing(4), Probes(5), Fixtures(6), Macros(7).
        public void GoToStep(int step)
        {
            if (tabSteps != null && step >= 1 && step <= 7)
                tabSteps.SelectedIndex = step;

            if (txtStatus != null)
                txtStatus.Text = step <= 0 ? "Machine setup complete." : ("Next: step " + step + " - " + StepName(step));
        }

        // Drill into a setup step from a "Tab.MachineSetup.*" keyboard shortcut (via the host's ITabBindingHost).
        // Returns false (no change) when the step tab is not present.
        // ---- navigation pages (docs/Architecture-Settings-Nav-Overhaul.md) ----------------------
        // The wizard's step tabs are nodes in the Machine Setup tree now. The wizard is NOT taken apart:
        // it stays one control with every x:Name and every selection hook intact, and ShowPage() just
        // drives the underlying TabControl - so Steps_SelectionChanged keeps firing exactly as before.
        //
        // The Calibration step and its sub-wizards left this file on 2026-09-13 - they are the top-level
        // Calibration view now (see CalibrationView), because all three are Generate-first tools and this
        // wizard opens in a window where the shared Run bar that drives them does not exist.

        // The nav key of whatever step is selected right now, so the host can mirror a selection the
        // wizard made itself (GoToStep from the startup setup gate) back into the tree.
        public string SelectedStepKey()
        {
            var tab = tabSteps?.SelectedItem as TabItem;
            if (tab == null)
                return null;
            if (tab == tabStepOverview) return "Tab.MachineSetup.Overview";
            if (tab == tabStepMachine) return "Tab.MachineSetup.Machine";
            if (tab == tabStepHome) return "Tab.MachineSetup.Home";
            if (tab == tabStepAxis) return "Tab.MachineSetup.Axis";
            if (tab == tabStepHoming) return "Tab.MachineSetup.Homing";
            if (tab == tabStepProbes) return "Tab.MachineSetup.Probes";
            if (tab == tabStepFixtures) return "Tab.MachineSetup.Fixtures";
            if (tab == tabStepMacros) return "Tab.MachineSetup.Macros";
            return null;
        }

        private static string Localized(string key, string fallback)
        {
            var s = LibStrings.FindResource(key);
            return string.IsNullOrWhiteSpace(s) ? fallback : s;
        }

        // A step header is a plain string (Overview), the numbered colour-graded TextBlock, or - for every
        // step that is bindable to a key - a TabHeaderControl WRAPPING one of those, because
        // AttachTabBinding re-parents the original header into a wrapper carrying the shortcut badge and
        // the right-click bind menu. Casting to TextBlock/string therefore came back empty for exactly the
        // bound steps, which is why only the two calibration sub-tabs (not bindable) had labels.
        // TabHeaderControl.ToString() returns its label for precisely this case.
        private static string HeaderText(TabItem tab)
        {
            if (tab == null)
                return string.Empty;

            var tb = tab.Header as TextBlock;
            if (tb != null)
                return tb.Text;

            var str = tab.Header as string;
            if (!string.IsNullOrEmpty(str))
                return str;

            return tab.Header == null ? string.Empty : tab.Header.ToString();
        }

        public IEnumerable<SettingsSubPage> GetPages()
        {
            var pages = new List<SettingsSubPage>
            {
                new SettingsSubPage("Tab.MachineSetup.Overview", HeaderText(tabStepOverview), this) { IndexRoot = tabStepOverview.Content as FrameworkElement },
                new SettingsSubPage("Tab.MachineSetup.Machine", HeaderText(tabStepMachine), this) { IndexRoot = tabStepMachine.Content as FrameworkElement, Status = () => hdrMachine.Foreground },
                new SettingsSubPage("Tab.MachineSetup.Home", HeaderText(tabStepHome), this) { IndexRoot = tabStepHome.Content as FrameworkElement, Status = () => hdrHome.Foreground },
                new SettingsSubPage("Tab.MachineSetup.Axis", HeaderText(tabStepAxis), this) { IndexRoot = tabStepAxis.Content as FrameworkElement, Status = () => hdrAxis.Foreground },
                new SettingsSubPage("Tab.MachineSetup.Homing", HeaderText(tabStepHoming), this) { IndexRoot = tabStepHoming.Content as FrameworkElement, Status = () => hdrHoming.Foreground },
                new SettingsSubPage("Tab.MachineSetup.Probes", HeaderText(tabStepProbes), this) { IndexRoot = tabStepProbes.Content as FrameworkElement, Status = () => hdrProbes.Foreground },
                new SettingsSubPage("Tab.MachineSetup.Fixtures", HeaderText(tabStepFixtures), this) { IndexRoot = tabStepFixtures.Content as FrameworkElement, Status = () => hdrFixtures.Foreground },
                new SettingsSubPage("Tab.MachineSetup.Macros", HeaderText(tabStepMacros), this) { IndexRoot = tabStepMacros.Content as FrameworkElement, Status = () => hdrMacros.Foreground }
            };
            return pages;
        }

        public void ShowPage(string key)
        {
            SelectSubTab(key);
        }

        // Raised whenever the per-step grading is recomputed, so the navigation tree can restate the
        // status dots it took over from the (no longer rendered) tab headers.
        public event EventHandler StepStatusChanged;

        public bool SelectSubTab(string id)
        {
            TabItem target;
            switch (id)
            {
                case "Tab.MachineSetup.Overview": target = tabStepOverview; break;
                case "Tab.MachineSetup.Machine": target = tabStepMachine; break;
                case "Tab.MachineSetup.Home": target = tabStepHome; break;
                case "Tab.MachineSetup.Axis": target = tabStepAxis; break;
                case "Tab.MachineSetup.Homing": target = tabStepHoming; break;
                case "Tab.MachineSetup.Probes": target = tabStepProbes; break;
                case "Tab.MachineSetup.Fixtures": target = tabStepFixtures; break;
                case "Tab.MachineSetup.Macros": target = tabStepMacros; break;
                default: target = null; break;
            }

            if (target == null || !tabSteps.Items.Contains(target))
                return false;

            tabSteps.SelectedItem = target;
            return true;
        }

        // Per-step status for tab colouring: green = complete, orange = needs attention, red = not started.
        private enum StepState { Complete, NeedsAttention, NotStarted }

        private static readonly Brush StepGreen = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
        private static readonly Brush StepOrange = new SolidColorBrush(Color.FromRgb(0xE6, 0x5A, 0x00));
        private static readonly Brush StepRed = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));

        // Last macro-status query. STATIC/shared (not per-instance): FirstIncompleteStep() below already
        // calls AtcMacros.GetStatus() to decide whether to trip the setup gate - the exact same filesystem
        // listing + checksum read the step-7 tab color needs. Sharing the result means the color is correct
        // the moment the wizard opens (e.g. forced open by the gate), not only after the user has manually
        // clicked into the Controller Macros step once. Was per-instance before, which silently discarded
        // the gate's own query and left the header uncolored until independently re-queried by tab-visit.
        private static System.Collections.Generic.List<AtcMacros.MacroStatusRow> _macroStatus;

        // Colour every graded step tab from its current state. Build simulator (8) is optional and has
        // nothing to measure, so it stays green ("passed its gate" because there IS no gate) rather than
        // left uncoloured like Overview - blank read as an unexplained inconsistency rather than as the
        // intended "this step doesn't block you".
        //
        // Fixtures (6) used to be green that way too, and probes (5) were green the moment ANY probe
        // existed - which a fresh install satisfies with its seeded touch plate. So a brand-new
        // configuration showed both steps green before the operator had defined a probe they own, chosen
        // what measures tool length, taught G30/G59.3, or described any workholding. Colour is the only
        // thing pointing at where the work is on first run, and it was pointing away from it (2026-09-21).
        //
        // Step 6 is still NOT gating - FirstIncompleteStep skips it deliberately, because fixtures are not
        // needed to run a machine. Red here is guidance, not a barrier.
        //
        // Cheap (no filesystem query) - step 7 uses the cached macro status, so this can be called freely
        // (e.g. on every Setup edit).
        private void RefreshStepColors()
        {
            SetStepColor(hdrMachine, StepStatusOf(1));
            SetStepColor(hdrHome, StepStatusOf(2));
            SetStepColor(hdrAxis, StepStatusOf(3));
            SetStepColor(hdrHoming, StepStatusOf(4));
            SetStepColor(hdrProbes, StepStatusOf(5));
            SetStepColor(hdrFixtures, StepStatusOf(6));
            SetStepColor(hdrMacros, StepStatusOf(7));

            // Keep the guided button, its next-step line and the collapse in step with the same facts the
            // dots were just painted from - this is the one place that already runs after every change.
            UpdateGuidedSetup();

            StepStatusChanged?.Invoke(this, EventArgs.Empty);
        }

        // Colour only the tab's header text (not the tab body, which would make the descriptive text
        // unreadable - and would break dark mode).
        private static void SetStepColor(TextBlock hdr, StepState st)
        {
            if (hdr != null)
                hdr.Foreground = st == StepState.Complete ? StepGreen : (st == StepState.NeedsAttention ? StepOrange : StepRed);
        }

        /// <summary>
        /// Whether a stored machine position has actually been taught.
        ///
        /// All-zero means never set: grbl has no "is defined" flag for these, so that is what untaught
        /// looks like - the same convention the 3D view's position signs and the jog pad's go-to menu both
        /// apply. NaN means the value has not been read back yet, which is also not a taught position.
        /// </summary>
        private static bool PositionTaught(string code)
        {
            var cs = GrblWorkParameters.GetCoordinateSystem(code);
            if (cs == null || cs.Values == null)
                return false;

            // Indexed rather than foreach: CoordinateValues<double> is not enumerable.
            for (int i = 0; i < cs.Values.Length; i++)
                if (!double.IsNaN(cs.Values[i]) && cs.Values[i] != 0d)
                    return true;

            return false;
        }

        /// <summary>
        /// The controller's stored positions changed underneath the page - re-read what step 5 shows and
        /// re-grade its colour. Never touches the operator's edits; these are read-only displays.
        /// </summary>
        private void OnCoordinateSystemsChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((System.Action)(() => OnCoordinateSystemsChanged(sender, e)));
                return;
            }

            UpdateReferencePositions();
            RefreshStepColors();
        }

        /// <summary>
        /// Step 5 graded on the three questions the page actually asks.
        ///
        /// STATIC and used by BOTH the tab colour and FirstIncompleteStep, because they are two callers
        /// asking the same question and they were answering it differently: the gate's test was "at least
        /// one probe defined", which a fresh install passes on its seeded generic touch plate. So Apply
        /// declared setup finished and jumped to the Job tab while step 5's own dot was still red. One
        /// definition, one answer.
        /// </summary>
        private static StepState ProbeStepStatus()
        {
            // "At least one probe exists" was the old test, and a fresh install ships a seeded generic
            // touch plate, so this step passed before the operator had answered anything on it.
            bool haveProbe = (ProbeDefinitions.Items?.Count ?? 0) > 0;

            // Question 2, asked of the STORED NAME rather than of ProbeDefinitions.TloTarget. TloTarget
            // falls back to the first toolsetter, else the first touch plate, so it answers non-null on a
            // configuration where nothing was ever chosen - the same "a default that looks like an answer"
            // that let step 1 record a machine nobody picked.
            bool tloChosen = !string.IsNullOrEmpty(AppConfig.Settings?.Base?.TloProbeName);

            // Question 3. The target surface is only asked when a PLATE does the measuring - a toolsetter
            // triggers on its own switch - so it is only required then, exactly as the page hides the row
            // (see UpdateReferencePositions).
            bool needSurface = ProbeDefinitions.TloTargetIsTouchPlate;
            bool haveSurface = !needSurface || AppConfig.Settings?.Base?.TloSurfaceZ != 0d;
            bool havePositions = PositionTaught("G59.3") && PositionTaught("G30") && haveSurface;

            if (!haveProbe)
                return StepState.NotStarted;
            if (tloChosen && havePositions)
                return StepState.Complete;
            // Nothing but the seeded probe is a step not started; anything further is in progress.
            return (tloChosen || havePositions) ? StepState.NeedsAttention : StepState.NotStarted;
        }

        private StepState StepStatusOf(int step)
        {
            // Runs at init too (before settings/AppConfig are loaded), so anything not ready yet falls through
            // to NotStarted (red) rather than throwing.
            try
            {
                switch (step)
                {
                    case 1: // Machine: a machine has been applied (LastMachine recorded)
                        return string.IsNullOrEmpty(AppConfig.Settings?.Base?.LastMachine) ? StepState.NotStarted : StepState.Complete;

                    case 2: // Home position: homing configured (the pending Setup model)
                        return Setup.HomingEnable ? StepState.Complete : StepState.NotStarted;

                    case 3: // Axis: steps/mm + travel on every axis (some-but-not-all = needs attention)
                    {
                        int set = 0, total = 0;
                        foreach (var a in Setup.Axes)
                        {
                            total++;
                            if (a.StepsPerMm > 0d && a.MaxTravel > 0d)
                                set++;
                        }
                        return set == 0 ? StepState.NotStarted : (set < total ? StepState.NeedsAttention : StepState.Complete);
                    }

                    case 4: // Homing & limits: some protection configured
                        return (Setup.SoftLimitsEnable || Setup.HasLimitSwitches || Setup.HomingEnable) ? StepState.Complete : StepState.NotStarted;

                    case 5: // Probes, the tool-length probe, and the reference positions - the page's three questions
                        return ProbeStepStatus();

                    case 6: // Fixtures: at least one with a captured position. NOT gating - see RefreshStepColors.
                    {
                        int placed = 0;
                        foreach (var fx in Fixtures.Items)
                            if (fx.HasPosition)
                                placed++;
                        if (placed > 0)
                            return StepState.Complete;
                        // Defined but never positioned is half an answer: Setup cannot probe against a
                        // fixture whose machine coordinates were never captured.
                        return Fixtures.Items.Count > 0 ? StepState.NeedsAttention : StepState.NotStarted;
                    }

                    case 7: // Controller macros: all installed = green, some outdated = orange, any missing = red
                        if (_macroStatus != null && _macroStatus.Count > 0)
                        {
                            if (_macroStatus.All(r => r.State == AtcMacros.MacroState.Installed))
                                return StepState.Complete;
                            if (_macroStatus.Any(r => r.State == AtcMacros.MacroState.Missing))
                                return StepState.NotStarted;
                            return StepState.NeedsAttention;
                        }
                        return GrblInfo.AtcMacrosRequired ? StepState.NotStarted : StepState.Complete;

                    default:
                        return StepState.NotStarted;
                }
            }
            catch
            {
                return StepState.NotStarted;
            }
        }

        #endregion

        public void Activate(bool activate)
        {
            if (model == null)
                model = DataContext as GrblViewModel;

            if (activate)
            {
                // Belt-and-suspenders re-bind (Fixtures.SetItems now mutates its collection in place rather
                // than replacing it - see Fixture.cs - so this is no longer load-bearing, but costs nothing
                // and guards against the same "bound before the data existed" class of bug for any future
                // library that doesn't get the same treatment).
                grdProbes.ItemsSource = ProbeDefinitions.Items;
                grdFixtures.ItemsSource = Fixtures.Items;

                // Step 5's three questions all read live state - the probe library, the chosen tool-length
                // probe, and the controller's own stored G30/G59.3 - so they are refreshed on activation
                // rather than bound once.
                LoadTloProbeChoices();
                UpdateReferencePositions();

                BuildAxes();
                LoadCurrentSettings();
                LoadWorkSurface();   // board extent - config, not controller settings (see WorkSurface.cs)

                // Machine choice is required input - restore the last machine the user picked (persisted across
                // runs), else default to a generic 3-axis CNC. Restoring only re-selects the dropdowns; it does
                // NOT re-seed catalog values - the fields keep the controller's actual settings (the machine's
                // real NVRAM), which LoadCurrentSettings just read. Leave an existing pick alone on re-entry.
                if (cbxManufacturer.SelectedItem == null)
                    RestoreOrDefaultMachine();

                // Same reason as Reload's: everything above drove the fields from the controller / the saved
                // machine pick, none of it is the operator editing. Clear it here so the page starts each
                // activation genuinely "unedited" and the refresh below stays armed.
                _userEdited = false;

                if (!_subscribed && model != null)
                {
                    model.PropertyChanged += Model_PropertyChanged;
                    _subscribed = true;
                }
                if (!_settingsHookAttached)
                {
                    GrblSettings.SettingsReloaded += OnSettingsReloaded;
                    _settingsHookAttached = true;
                }
                if (!_positionsHookAttached)
                {
                    // Step 5 is graded partly on whether G30 and G59.3 have been taught, and those arrive
                    // from $# - which can land AFTER this page has already coloured itself. Without this the
                    // step would sit red on a machine that has had both taught for months, because nothing
                    // else here ever asks again: correct at startup and stale for ever after.
                    //
                    // It also self-heals the values shown on step 5 itself when a position is re-taught from
                    // somewhere else while this page is open.
                    GrblWorkParameters.CoordinateSystems.CollectionChanged += OnCoordinateSystemsChanged;
                    _positionsHookAttached = true;
                }
                UpdateLimitState();
                UpdateApplyState();
                // Deferred (2026-07-19 - "Machine Setup tab permanently unresponsive" investigation): this
                // Activate(true) runs from MainWindow.TabMode_SelectionChanged, DURING the tab-switch's own
                // layout pass (the newly-selected tab's content is being measured/arranged right now).
                // AtcMacros.GetStatus pumps the dispatcher waiting for the controller's filesystem listing -
                // Steps_SelectionChanged (below) already defers the SAME call for exactly this reason ("throws
                // if run during the layout pass that generated this nested TabControl's items") - this call
                // site was calling it synchronously/undeferred instead, the one place that comment's warning
                // wasn't followed. A pumped-dispatcher wait colliding with an active layout pass here would
                // throw mid-tab-switch, after UIViewModel.CurrentView was already reassigned but before the
                // switch finished - explaining why the tab looked selected-but-frozen and never recovered on
                // its own (a mid-layout-pass exception doesn't reliably self-heal the visual tree).
                Dispatcher.BeginInvoke((System.Action)RefreshMacroStatus, System.Windows.Threading.DispatcherPriority.Background);

                // Ask the controller what it actually holds, rather than trusting the cached copy. Everything
                // else here only learns about a change ioSender itself saw go out; a setting altered by a
                // pendant, another sender, a controller-side macro, or any session not running this build
                // leaves the cache confidently wrong with nothing on the wire to say so. Opening this page is
                // the right moment to ask - it is the page whose numbers get written back to the machine, and
                // a $$ is one cheap round trip.
                //
                // Real case: $130/$131 diverged from 860/846 to 889/889 during a window with no ioSender
                // session at all, and this page went on offering 889 as a pending change afterwards.
                //
                // DEFERRED at Background priority for exactly the reason RefreshMacroStatus above is: this
                // runs during the tab-switch's own layout pass, and Load() pumps the dispatcher waiting for
                // the controller's reply - doing that mid-layout throws and leaves the tab frozen.
                Dispatcher.BeginInvoke((System.Action)ReloadSettingsFromController, System.Windows.Threading.DispatcherPriority.Background);

                RefreshFirmwareVersion();
            }
            else
            {
                if (_subscribed && model != null)
                {
                    model.PropertyChanged -= Model_PropertyChanged;
                    _subscribed = false;
                }
                if (_settingsHookAttached)
                {
                    // A static event holds a strong reference to this view - unsubscribing is what stops a
                    // menu-hosted instance being kept alive (and refreshed) after the operator has left it.
                    GrblSettings.SettingsReloaded -= OnSettingsReloaded;
                    _settingsHookAttached = false;
                }
                if (_positionsHookAttached)
                {
                    GrblWorkParameters.CoordinateSystems.CollectionChanged -= OnCoordinateSystemsChanged;
                    _positionsHookAttached = false;
                }

                fldTloApproach.CommitEdit();

                // Staged and never applied: put the object back, or numbers nobody committed go on being
                // live for the rest of the session while App.config says something else.
                RevertWorkSurface();
                if (_fwInfoWindow != null)
                    _fwInfoWindow.Close();
            }
        }

        #region Capability detection / load

        private AxisSetup GetAxis(string letter)
        {
            return Setup.Axes.FirstOrDefault(a => a.Letter == letter);
        }

        private void BuildAxes()
        {
            Setup.Axes.Clear();
            foreach (var axis in model.Axes)
            {
                var a = new AxisSetup(axis.Letter, axis.Index);
                a.PropertyChanged += OnSetupChanged;   // per-axis edits also refresh the change set / Apply state
                Setup.Axes.Add(a);
            }
        }

        // Restore the machine persisted from a previous run, else fall back to the generic default.
        /// <summary>
        /// Re-select the machine the operator picked last time, or - only when there is nothing to keep -
        /// fall back to the generic default.
        ///
        /// The fallback used to be unconditional, and it caused a real bug that reached the operator's own
        /// config. SelectDefaultMachine puts SelectedIndex 0 into all three dropdowns, so the page came up
        /// showing a machine nobody had chosen. SelectedMachineId() then answered with that auto-selection
        /// while LastMachine was still empty, MachineIdentityUnsaved() reported an uncommitted identity, and
        /// Apply was live on arrival over an empty review - tooltip reading "No changes", which is what made
        /// it look broken. One click then RECORDED that generic identity and completed step 1, closing the
        /// wizard. Found 2026-09-21 with "Generic / custom|3-axis CNC|With limit switches (homing)" - index 0
        /// of each list - sitting in a real App.config as though it had been chosen.
        ///
        /// So the fallback now happens only where it earns its place: with no settings from the controller,
        /// the catalogue is the only source for the fields below and ApplyPreset seeds from it. When the
        /// controller HAS answered, its values are already in the fields, the pick is documentation, and
        /// leaving the dropdowns empty is the honest way to ask for it - it is also what makes step 1's red
        /// dot agree with what is on screen.
        /// </summary>
        private void RestoreOrDefaultMachine()
        {
            string saved = AppConfig.Settings.Base != null ? AppConfig.Settings.Base.LastMachine : null;
            if (!string.IsNullOrEmpty(saved) && TrySelectMachine(saved))
                return;
            if (!HaveControllerSettings)
                SelectDefaultMachine();
        }

        // Select Manufacturer/Product/Model by name ("mfr|product|model"); returns false if not found.
        private bool TrySelectMachine(string path)
        {
            var parts = path.Split('|');
            if (parts.Length != 3)
                return false;
            var mfr = Manufacturers.FirstOrDefault(m => m.Name == parts[0]);
            var prod = mfr != null ? mfr.Products.FirstOrDefault(p => p.Name == parts[1]) : null;
            var mdl = prod != null ? prod.Models.FirstOrDefault(m => m.Name == parts[2]) : null;
            if (mdl == null)
                return false;

            _restoringSelection = true;
            // Populate each child's ItemsSource explicitly (don't rely on the SelectionChanged cascade, whose
            // ItemsSource/SelectedItem timing can drop the selection) then select. We do NOT seed catalog values
            // here - restoring keeps the controller's actual settings (Model_Changed skips ApplyPreset while
            // _restoringSelection is set); the catalog only seeds on a fresh user pick.
            cbxManufacturer.SelectedItem = mfr;
            cbxProduct.ItemsSource = mfr.Products;
            cbxProduct.SelectedItem = prod;
            cbxModel.ItemsSource = prod.Models;
            cbxModel.SelectedItem = mdl;
            PresetNote = mdl.Note ?? string.Empty;   // show the machine's note without overwriting field values
            _restoringSelection = false;
            return true;
        }

        // Default the cascading selectors to "Generic / custom" -> "3-axis CNC" -> "With limit switches".
        // Setting each level in order drives the SelectionChanged handlers that populate the next.
        private void SelectDefaultMachine()
        {
            if (cbxManufacturer.Items.Count == 0)
                return;
            _restoringSelection = true;
            cbxManufacturer.SelectedIndex = 0;
            if (cbxProduct.Items.Count > 0)
                cbxProduct.SelectedIndex = 0;
            if (cbxModel.Items.Count > 0)
                cbxModel.SelectedIndex = 0;
            _restoringSelection = false;
        }

        // Persist the user's machine pick so it is restored next run (only for real user selections).
        // The three dropdowns as the "Manufacturer|Product|Model" identity stored in LastMachine, or null when
        // the picture is incomplete.
        private string SelectedMachineId()
        {
            var mfr = cbxManufacturer.SelectedItem as MachineManufacturer;
            var prod = cbxProduct.SelectedItem as MachineProduct;
            var mdl = cbxModel.SelectedItem as MachineModel;
            return (mfr == null || prod == null || mdl == null) ? null : mfr.Name + "|" + prod.Name + "|" + mdl.Name;
        }

        /// <summary>
        /// A machine is picked whose identity is not what LastMachine already holds - i.e. Apply still has
        /// something to commit even if no $ setting would change.
        ///
        /// This distinction is the whole of a first-run deadlock found 2026-08-03. Apply used to be gated
        /// purely on pending SETTINGS, and Apply_Click returned early on zero changes before it reached
        /// SaveSelectedMachine - which is the only place LastMachine is ever written. On a machine whose
        /// controller is already configured correctly, picking it produces no changes at all, so Apply stayed
        /// greyed, the identity was never recorded, and the startup setup gate (which asks for exactly that
        /// identity) re-armed on every launch with no way out.
        /// </summary>
        private bool MachineIdentityUnsaved()
        {
            string id = SelectedMachineId();
            return id != null && id != (AppConfig.Settings.Base?.LastMachine ?? string.Empty);
        }

        private void SaveSelectedMachine()
        {
            string id = SelectedMachineId();
            if (id == null || AppConfig.Settings.Base == null)
                return;
            AppConfig.Settings.Base.LastMachine = id;
            AppConfig.Settings.Save();
        }

        // Set by LoadCurrentSettingsCore when any value it wanted had not arrived yet.
        private bool settingsIncomplete;

        // How many times a load may reschedule itself before giving up. Bounded so a controller that never
        // answers cannot leave a timer running for the life of the session.
        private int settingsRetries;

        private void LoadCurrentSettings()
        {
            _loading = true;
            settingsIncomplete = false;
            try { LoadCurrentSettingsCore(); }
            finally { _loading = false; _userEdited = false; }   // fields now mirror the controller again

            if (settingsIncomplete)
                ScheduleSettingsReload();
            else
                settingsRetries = 0;
        }

        /// <summary>
        /// Come back for the settings that had not arrived.
        ///
        /// The page reads GrblSettings synchronously on activation, and a $$ reply can land after that -
        /// measured at 441ms on real hardware. There is a SettingsReloaded event for exactly this, but it
        /// did not repair the case above, and a page showing invented numbers for the machine's travel is
        /// not something to leave resting on one mechanism.
        ///
        /// Gives up rather than retrying for ever, and never runs over the operator's own typing.
        /// </summary>
        private void ScheduleSettingsReload()
        {
            if (settingsRetries >= 6)
            {
                CNC.Core.DebugLog.Write("setup", "settings still incomplete after 6 attempts - giving up; fields left as they were");
                return;
            }

            settingsRetries++;

            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400d) };
            timer.Tick += (s2, e2) =>
            {
                timer.Stop();

                // Same guards the SettingsReloaded handler applies: not if the page has been left, and never
                // over edits the operator has made in the meantime.
                if (!_settingsHookAttached || _userEdited)
                    return;

                CNC.Core.DebugLog.Write("setup", string.Format("re-reading settings (attempt {0})", settingsRetries));
                BuildAxes();
                LoadCurrentSettings();
                BuildReview();
                UpdateApplyState();
                RefreshStepColors();
            };
            timer.Start();
        }

        // Re-read the controller's settings into the page when they change underneath it - the wizard used to
        // read them once per activation and then show that snapshot for as long as it stayed open, so a $130
        // written from the MDI (or by any other view) left a table claiming the old envelope. Cosmetic it is
        // not: Apply diffs the on-screen values against the LIVE settings, so the stale number comes back as a
        // pending change and gets written to the machine.
        //
        // Refuses to run over the operator's own edits - their typing is not something an event from the
        // controller may discard. In that case the page keeps what they typed and the pending-change list
        // (which compares against live values) still shows them the truth before anything is written.
        // Re-read $$ on page open (see the call site in Activate for why). Refuses in the three cases where
        // asking would cost more than the staleness it prevents:
        //
        //   - not connected: nothing to ask, and Load() would just fail.
        //   - a job is running: a $$ is ~100 lines of reply competing with the stream for the link.
        //   - unsaved setting edits exist anywhere (the grbl settings page shares this collection): a reload
        //     overwrites values from the controller, which would silently discard someone's typing on
        //     ANOTHER page. GrblConfigControl.ReloadSettings pairs Load() with ClearPendingEdits precisely
        //     because that is a deliberate, operator-initiated discard - this one is not.
        //
        // Load() raises SettingsReloaded on success, so the page refresh happens through the same path as
        // every other change; there is nothing to repopulate here.
        private void ReloadSettingsFromController()
        {
            if (!_settingsHookAttached)
                return;                                   // left the page during the deferral
            if (Comms.com == null || !Comms.com.IsOpen)
                return;
            if (model != null && model.IsJobRunning)
                return;
            if (GrblSettings.HasChanges())
                return;

            try { GrblSettings.Load(); }
            catch (Exception ex) { CNC.Core.DebugLog.Write("config", "Machine Setup: $$ refresh failed - " + ex.Message); }
        }

        private void OnSettingsReloaded(object sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((System.Action)(() => OnSettingsReloaded(sender, e)));
                return;
            }

            // _settingsHookAttached doubles as "the view is active" - it is subscribed on activate and
            // dropped on deactivate - and still matters after the CheckAccess hop, which can land after the
            // operator has left the page.
            if (!_settingsHookAttached || _userEdited)
                return;

            BuildAxes();
            LoadCurrentSettings();
            BuildReview();
            UpdateApplyState();
            RefreshStepColors();
        }

        private void LoadCurrentSettingsCore()
        {
            // The travel field shows physical travel, which is the stored soft-limit travel plus the pull-off
            // clearance reserved at each end (see BuildTargets). $22 is a bit-field on grblHAL (bit0 enable,
            // bit3 force-set-origin); test bits, don't compare to 1.
            int homingFlags = GrblSettings.GetInteger(GrblSetting.HomingEnable);
            if (homingFlags < 0) homingFlags = 0;
            Setup.HomingEnable = (homingFlags & 0x01) != 0;
            if (GrblInfo.IsGrblHAL)
                Setup.ForceSetOrigin = (homingFlags & 0x08) != 0;
            Setup.SoftLimitsEnable = GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) == 1;
            // Hard limits default ON for machines with switches (the wizard no longer asks - users tweak it in
            // Basic settings). Detect "has switches" from the controller's current homing/hard-limit state.
            Setup.HasLimitSwitches = GrblSettings.GetInteger(GrblSetting.HardLimitsEnable) == 1 || GrblInfo.HomingEnabled;
            Setup.HardLimitsEnable = true;

            double pulloff = GrblSettings.GetDouble(GrblSetting.HomingPulloff);
            if (pulloff > 0d) Setup.HomingPulloff = pulloff;
            double feed = GrblSettings.GetDouble(GrblSetting.HomingFeedRate);
            if (feed > 0d) Setup.HomingFeed = feed;
            double seek = GrblSettings.GetDouble(GrblSetting.HomingSeekRate);
            if (seek > 0d) Setup.HomingSeek = seek;
            int debounce = GrblSettings.GetInteger(GrblSetting.HomingDebounceDelay);
            if (debounce > 0) Setup.HomingDebounce = debounce;

            int dirMask = GrblSettings.GetInteger(GrblSetting.DirInvertMask);
            int limitMask = GrblSettings.GetInteger(GrblSetting.LimitPinsInvertMask);
            int homeMask = GrblSettings.GetInteger(GrblSetting.HomingDirMask);

            foreach (var axis in Setup.Axes)
            {
                // NaN means the setting has not arrived, which is NOT the same as a machine with no travel -
                // and overwriting a good value with 0 because the answer is still in flight is how this page
                // came to show a "trashed" setup while the controller was perfectly fine.
                //
                // Observed 2026-08-20: the page read $130-$132 at 00:55:46.328 and the controller's reply
                // landed at 00:55:46.769, 441ms later. The read is synchronous, the dump is not.
                //
                // So an absent value leaves the field ALONE. Whatever was there - a real value from a
                // previous load, or the untouched default - is a better answer than a fabricated zero,
                // because zero is a number the operator cannot distinguish from a measurement.
                double stored = GrblSettings.GetDouble(GrblSetting.MaxTravelBase + axis.Index);

                if (double.IsNaN(stored))
                {
                    settingsIncomplete = true;
                    CNC.Core.DebugLog.Write("setup", string.Format(
                        "axis {0} (index {1}): ${2} has not arrived yet - field left as it was, re-read scheduled",
                        axis.Letter, axis.Index, (int)(GrblSetting.MaxTravelBase + axis.Index)));
                }
                else
                    axis.MaxTravel = stored > 0d ? stored : 0d;   // table value IS $13x (max travel); no pull-off fudge

                double rate = GrblSettings.GetDouble(GrblSetting.MaxFeedRateBase + axis.Index);
                if (double.IsNaN(rate))
                    settingsIncomplete = true;
                else
                    axis.MaxRate = rate > 0d ? rate : axis.DefaultMaxRate;   // keep an existing rate, else a stepper-friendly default

                double steps = GrblSettings.GetDouble(GrblSetting.TravelResolutionBase + axis.Index);
                if (double.IsNaN(steps))
                    settingsIncomplete = true;
                else
                    axis.StepsPerMm = steps > 0d ? steps : 0d;   // 0 = unknown; a preset (or the calibration tab) can fill it
                axis.InvertDirection = (dirMask & axis.Bit) != 0;
                axis.LimitNormallyClosed = (limitMask & axis.Bit) != 0;
                axis.HomeAtMin = (homeMask & axis.Bit) != 0;
            }

            // Z homes at the top of the gantry (max end -> travels negative -> $23 bit clear).
            var z = GetAxis("Z");
            if (z != null)
                z.HomeAtMin = false;

            UpdateHomeCornerText();
        }

        // Cascading Manufacturer -> Product -> Model selector. Picking a model seeds the fields.
        private void Manufacturer_Changed(object sender, SelectionChangedEventArgs e)
        {
            var m = cbxManufacturer.SelectedItem as MachineManufacturer;
            cbxProduct.ItemsSource = m?.Products;
            cbxProduct.SelectedItem = null;
            cbxModel.ItemsSource = null;
            cbxModel.SelectedItem = null;
            PresetNote = string.Empty;
        }

        private void Product_Changed(object sender, SelectionChangedEventArgs e)
        {
            var p = cbxProduct.SelectedItem as MachineProduct;
            cbxModel.ItemsSource = p?.Models;
            cbxModel.SelectedItem = null;
        }

        private void Model_Changed(object sender, SelectionChangedEventArgs e)
        {
            // Set before the restore guard below: clearing the model (which Manufacturer_Changed and
            // Product_Changed both do) comes through here too, and the button must not stay live pointing at
            // a model that is no longer selected.
            if (btnApplyCatalog != null)
                btnApplyCatalog.IsEnabled = cbxModel.SelectedItem is MachineModel m && m.Grbl;

            // A real user pick seeds catalog starting values; a restore only re-selects the machine and keeps
            // the controller's actual settings (its real NVRAM) loaded by LoadCurrentSettings. The pick is
            // remembered (LastMachine) only once the user commits it with Apply - see Apply_Click.
            if (_restoringSelection)
                return;
            ApplyPreset(cbxModel.SelectedItem as MachineModel);

            // Refresh Apply directly rather than relying on ApplyPreset's field edits to raise
            // PropertyChanged: when the preset matches the controller exactly, NOTHING changes and no
            // notification fires - which is precisely the case where picking the machine is the only thing
            // Apply has left to commit. Without this the button stays greyed on the very machine that needs it.
            UpdateApplyState();
        }

        /// <summary>
        /// Whether the controller has actually told us its settings.
        ///
        /// Asked as "did the collection get populated", not "what is $130" - an absent setting reads back as
        /// a value rather than as an absence, and keying off one setting is how a live machine with no $20
        /// silently lost its soft-limit guard. Empty is also exactly what the $ES handshake race produced
        /// (see GrblHandshake), which is the case this is here to catch: no settings means the catalogue is
        /// the only thing we have, and seeding from it is help rather than harm.
        /// </summary>
        private static bool HaveControllerSettings { get { return GrblSettings.Settings.Count > 0; } }

        // Seed the wizard fields from a catalog model (X/Y/Z only). Everything stays editable and the user
        // still confirms each value. The travel field is PHYSICAL travel, so add back the 2x pull-off the stored
        // $130-$132 reserves; the home corner is only a suggestion (most hobby machines home front-left).
        //
        // It does NOT seed over settings read from the controller. The catalogue holds typical values for a
        // model; the controller holds what this machine is actually set to, which is the better fact by a
        // wide margin - it may have been tuned, re-geared, or had its travel trimmed round a fixture. Picking
        // your machine here is mostly documentation, and documentation should not overwrite a measurement.
        // Seeding still happens when there is nothing to overwrite, and the Apply catalogue values button
        // (force: true) is how you ask for it on purpose.
        private void ApplyPreset(MachineModel p, bool force = false)
        {
            if (p == null)
                return;
            if (!p.Grbl)   // catalogued for reference but not a grbl controller - nothing to seed
            {
                PresetNote = p.Note ?? "Not a grbl controller - this wizard configures grbl settings only.";
                return;
            }
            PresetNote = p.Note ?? string.Empty;

            if (!force && HaveControllerSettings)
                return;     // the pick is recorded and noted; the controller's own values stand

            foreach (var axis in Setup.Axes)
            {
                if (axis.Index > 2)
                    continue;   // catalog covers X/Y/Z
                int i = axis.Index;
                if (p.StepsPerMm != null && i < p.StepsPerMm.Length && p.StepsPerMm[i] > 0d) axis.StepsPerMm = p.StepsPerMm[i];
                if (p.MaxRate != null && i < p.MaxRate.Length) axis.MaxRate = p.MaxRate[i];
                if (p.Travel != null && i < p.Travel.Length) axis.MaxTravel = p.Travel[i];
            }

            if (p.Homing.HasValue)
                Setup.HomingEnable = p.Homing.Value;

            // Catalog home corner ($23) and force-set-origin ($22 bit3) - most of these machines home to a
            // fixed corner the user won't change, so seed both. Force-set-origin makes the chosen corner the
            // machine zero (needed for it to take effect on grblHAL); Carbide-style machines leave it off.
            if (p.ForceSetOrigin.HasValue)
                Setup.ForceSetOrigin = p.ForceSetOrigin.Value;

            if (p.HomingDirMask >= 0)
            {
                foreach (var axis in Setup.Axes)
                    if (axis.Index <= 2)
                        axis.HomeAtMin = (p.HomingDirMask & axis.Bit) != 0;
                var z = GetAxis("Z");
                if (z != null)
                    z.HomeAtMin = false;   // Z homes at top
                UpdateHomeCornerText();
            }
        }

        /// <summary>
        /// Put the catalogue's values into the fields on purpose, over whatever the controller reported.
        ///
        /// This is the deliberate version of what selecting a model used to do by itself: the restore case,
        /// for a machine whose settings have been lost, scrambled, or flashed back to firmware defaults. It
        /// is a button rather than a side effect of the dropdown because it overwrites measurements with
        /// typical values, and that should be something you asked for.
        ///
        /// It writes nothing to the controller - the values land as pending changes, and Apply is still what
        /// sends them, with its own count and its list of what will go.
        /// </summary>
        private void ApplyCatalogValues_Click(object sender, RoutedEventArgs e)
        {
            var model = cbxModel.SelectedItem as MachineModel;
            if (model == null)
                return;

            if (HaveControllerSettings && AppDialogs.Show(
                    "Replace the values on this page with the catalogue's typical values for "
                        + model.Name + "?" + Environment.NewLine + Environment.NewLine +
                    "The settings read from your controller are the better source unless they have been lost or reset. " +
                    "Nothing is written to the controller until you press Apply.",
                    "Apply catalogue values", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No, "machinesetup.applycatalog") != MessageBoxResult.Yes)
                return;

            ApplyPreset(model, force: true);
            UpdateApplyState();
        }

        #endregion

        #region Home corner picker

        // ---- work surface (spoilboard extent) ----
        //
        // Deliberately NOT expressed by shrinking $130/$131: the machine really can reach past the board to
        // the toolsetter, and must keep being allowed to or tc.macro can never drive there. See WorkSurface.cs.

        private bool loadingWorkSurface = false;

        // ---- the work surface is a STAGED edit -------------------------------------------------
        //
        // It is typed numbers, exactly like the $ settings beside it, and it used to write itself to
        // App.config on every keystroke while they waited for Apply. Two kinds of change on one page
        // committing at different moments, with nothing saying so, is the confusion underneath most of what
        // this page got wrong: an Apply whose scope you had to infer.
        //
        // Measured values are NOT staged and must not be - a probe result arrives with controller writes
        // that have already happened (G59.3 by G10 L2, G30 by G30.1), so a pending copy would contradict
        // the machine. Typed numbers land on Apply; things you did have already happened.
        //
        // WorkSurface.Current is still updated live, because the summary and the travel checks read it and
        // an operator has to see what they are typing. What is deferred is the SAVE - and leaving without
        // Apply puts the object back, or unapplied numbers would go on being live for the rest of the
        // session while disk said something else.
        private bool workSurfaceDirty = false;
        private bool wsSnapDefined;
        private double wsSnapMinX, wsSnapMaxX, wsSnapMinY, wsSnapMaxY;

        private void SnapshotWorkSurface()
        {
            var ws = WorkSurface.Current;
            wsSnapDefined = ws.Defined;
            wsSnapMinX = ws.MinX; wsSnapMaxX = ws.MaxX;
            wsSnapMinY = ws.MinY; wsSnapMaxY = ws.MaxY;
            workSurfaceDirty = false;
        }

        /// <summary>Put back what was on disk, discarding staged edits. Called when the page is left.</summary>
        private void RevertWorkSurface()
        {
            if (!workSurfaceDirty)
                return;

            var ws = WorkSurface.Current;
            ws.Defined = wsSnapDefined;
            ws.MinX = wsSnapMinX; ws.MaxX = wsSnapMaxX;
            ws.MinY = wsSnapMinY; ws.MaxY = wsSnapMaxY;
            workSurfaceDirty = false;
        }

        /// <summary>Commit the staged work surface. Called from Apply.</summary>
        private bool CommitWorkSurface()
        {
            if (!workSurfaceDirty)
                return false;
            AppConfig.Settings.Save();
            SnapshotWorkSurface();
            return true;
        }

        private void LoadWorkSurface()
        {
            var ws = WorkSurface.Current;
            loadingWorkSurface = true;
            chkWorkSurfaceDefined.IsChecked = ws.Defined;
            txtWsMinX.Text = ws.MinX.ToString("0.###", CultureInfo.InvariantCulture);
            txtWsMaxX.Text = ws.MaxX.ToString("0.###", CultureInfo.InvariantCulture);
            txtWsMinY.Text = ws.MinY.ToString("0.###", CultureInfo.InvariantCulture);
            txtWsMaxY.Text = ws.MaxY.ToString("0.###", CultureInfo.InvariantCulture);
            loadingWorkSurface = false;
            SnapshotWorkSurface();
            ShowWorkSurfaceSummary();
        }

        private static double ParseOr(string text, double fallback)
        {
            double v;
            return double.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float | NumberStyles.AllowLeadingSign,
                                   CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        private void WorkSurface_Changed(object sender, RoutedEventArgs e)
        {
            if (loadingWorkSurface)
                return;

            var ws = WorkSurface.Current;
            ws.Defined = chkWorkSurfaceDefined.IsChecked == true;
            ws.MinX = ParseOr(txtWsMinX.Text, ws.MinX);
            ws.MaxX = ParseOr(txtWsMaxX.Text, ws.MaxX);
            ws.MinY = ParseOr(txtWsMinY.Text, ws.MinY);
            ws.MaxY = ParseOr(txtWsMaxY.Text, ws.MaxY);
            workSurfaceDirty = true;    // staged - Apply writes it. See SnapshotWorkSurface.
            ShowWorkSurfaceSummary();
            UpdateApplyState();         // so Apply lights up for a typed change, as it does for a $ setting
        }

        /// <summary>
        /// State what the numbers actually mean once clamped, rather than echoing them back. A board typed
        /// larger than the machine is silently held inside the travel limits (WorkSurface.UsableMin/Max), and
        /// an operator who cannot see that would be left believing an extent that will not be used.
        /// </summary>
        private void ShowWorkSurfaceSummary()
        {
            if (txtWorkSurfaceSummary == null)
                return;

            var ws = WorkSurface.Current;
            string text = ws.Summary;

            if (ws.Defined && (ws.UsableSpan(0) <= 0d || ws.UsableSpan(1) <= 0d))
                text = "These numbers do not describe a usable area - check that 'from' is less than 'to' on both axes.";

            txtWorkSurfaceSummary.Text = text;
        }

        /// <summary>Fill the near corner from the spindle's current machine position - jog there, then click.</summary>
        private void WorkSurfaceHere_Click(object sender, RoutedEventArgs e)
        {
            if (model == null)
                return;

            txtWsMinX.Text = model.MachinePosition.X.ToString("0.###", CultureInfo.InvariantCulture);
            txtWsMinY.Text = model.MachinePosition.Y.ToString("0.###", CultureInfo.InvariantCulture);
            WorkSurface_Changed(sender, e);
        }

        private void Corner_Click(object sender, RoutedEventArgs e)
        {
            string corner = (string)((FrameworkElement)sender).Tag;   // FL / FR / BL / BR (front/back, left/right)

            var x = GetAxis("X");
            var y = GetAxis("Y");
            if (x != null) x.HomeAtMin = corner == "FL" || corner == "BL";   // left  = X min
            if (y != null) y.HomeAtMin = corner == "FL" || corner == "FR";   // front = Y min

            // Picking a home corner only takes visible effect with force-set-origin on (grblHAL): it puts
            // machine zero AT the chosen corner so the homing-direction ($23) choice and the 3D view match.
            // With it off, grblHAL keeps zero at the max corner regardless of $23 and the choice does nothing.
            if (GrblInfo.IsGrblHAL)
                Setup.ForceSetOrigin = true;

            HighlightCorner(corner);
            UpdateHomeCornerText();
        }

        private void HighlightCorner(string corner)
        {
            var dots = new Dictionary<string, System.Windows.Shapes.Ellipse>
            {
                { "FL", cornerFL }, { "FR", cornerFR }, { "BL", cornerBL }, { "BR", cornerBR }
            };
            foreach (var kv in dots)
                kv.Value.Fill = kv.Key == corner ? Brushes.LimeGreen : Brushes.White;
        }

        private void UpdateHomeCornerText()
        {
            var x = GetAxis("X");
            var y = GetAxis("Y");
            if (x == null || y == null)
            {
                HomeCornerText = string.Empty;
                return;
            }

            HomeCornerText = string.Format("Home: {0}, {1}, Z top.   X homes at {2}, Y homes at {3}.",
                y.HomeAtMin ? "front" : "back", x.HomeAtMin ? "left" : "right",
                x.HomeAtMin ? "min" : "max", y.HomeAtMin ? "min" : "max");

            HighlightCorner((y.HomeAtMin ? "F" : "B") + (x.HomeAtMin ? "L" : "R"));
        }

        #endregion

        #region Live limit indicators

        private void Model_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GrblViewModel.Signals))
            {
                UpdateLimitState();
                // Cheap self-heal for the firmware version label: it's only set from Activate(true), so a
                // reconnect to a different target (e.g. simulator -> real board) while this tab stays open
                // would otherwise leave it showing the previous connection's build stamp. Signals updates on
                // every status poll, so this notices within one poll after any reconnect - but only actually
                // refreshes (which also clears any in-progress/just-finished update check) when the reported
                // firmware identity has actually changed, so it doesn't clobber the check UI on every tick.
                string key = GrblInfo.Version + "|" + GrblInfo.DriverSha + "|" + GrblInfo.FirmwareMachine;
                if (key != _lastFirmwareKey)
                    RefreshFirmwareVersion();
            }
        }

        private void UpdateLimitState()
        {
            if (model == null)
                return;

            Signals s = model.Signals.Value;
            foreach (var axis in Setup.Axes)
            {
                Signals flag = (Signals)(1 << axis.Index);   // LimitX..LimitW share the low bits of Signals
                axis.LimitActive = (s & flag) != 0;
            }
        }

        #endregion

        #region Review + apply

        private int ApplyAxisBits(int current, Func<AxisSetup, bool> bitSet)
        {
            foreach (var axis in Setup.Axes)
            {
                if (bitSet(axis))
                    current |= axis.Bit;
                else
                    current &= ~axis.Bit;
            }
            return current;
        }

        // Collect (setting -> target value) for everything the wizard manages.
        private Dictionary<GrblSetting, string> BuildTargets()
        {
            var targets = new Dictionary<GrblSetting, string>();

            // Max travel ($13x) is written exactly as entered - no pull-off fudge. The old +/-2*pulloff
            // round-trip compounded across re-applies and silently shrank $13x (e.g. 120 -> 110 -> 100).
            foreach (var axis in Setup.Axes)
            {
                // Only write travel when it is KNOWN, exactly as steps/mm below already did. 0 is not a
                // travel, it is the absence of one: LoadCurrentSettingsCore stores 0 whenever $13x reads
                // back non-positive, so an unloaded/unavailable setting was indistinguishable from a real
                // value here and Apply would write $130=0 $131=0 $132=0 - a machine with soft limits enabled
                // and a zero envelope, where every move is out of bounds.
                //
                // Found 2026-08-19 with the Axis table displaying zeros while the controller held 860/840/135;
                // the guard was already three lines below for steps/mm and had simply never been extended up.
                if (axis.MaxTravel > 0d)
                    targets[GrblSetting.MaxTravelBase + axis.Index] = axis.MaxTravel.ToInvariantString();
                if (axis.MaxRate > 0d)      // same reasoning - a zero max rate is not a rate either
                    targets[GrblSetting.MaxFeedRateBase + axis.Index] = axis.MaxRate.ToInvariantString();
                if (axis.StepsPerMm > 0d)   // only write steps/mm when known (current value or a preset) - never clobber with 0
                    targets[GrblSetting.TravelResolutionBase + axis.Index] = axis.StepsPerMm.ToInvariantString();
            }

            targets[GrblSetting.DirInvertMask] =
                ApplyAxisBits(GrblSettings.GetInteger(GrblSetting.DirInvertMask), a => a.InvertDirection).ToString();
            targets[GrblSetting.HomingDirMask] =
                ApplyAxisBits(GrblSettings.GetInteger(GrblSetting.HomingDirMask), a => a.HomeAtMin).ToString();

            if (Setup.HasLimitSwitches)
            {
                targets[GrblSetting.LimitPinsInvertMask] =
                    ApplyAxisBits(GrblSettings.GetInteger(GrblSetting.LimitPinsInvertMask), a => a.LimitNormallyClosed).ToString();
                targets[GrblSetting.HardLimitsEnable] = Setup.HardLimitsEnable ? "1" : "0";
            }

            // Write the homing settings when the user wants homing (Setup.HomingEnable) OR it is already on -
            // NOT only when the controller currently has it enabled. On a fresh machine (the wizard's main use
            // case) homing starts off, so gating on the live state would refuse to ever turn it on.
            if (Setup.HomingEnable || GrblInfo.HomingEnabled)
            {
                // $22 is a bit-field on grblHAL (bit0 enable, bit3 force-set-origin, plus single-axis/init-lock/
                // ... bits) - read-modify-write only the two bits we own so the rest survive. Classic grbl: 0/1.
                if (GrblInfo.IsGrblHAL)
                {
                    int flags = GrblSettings.GetInteger(GrblSetting.HomingEnable);
                    if (flags < 0) flags = 0;
                    flags = (flags & ~0x09) | (Setup.HomingEnable ? 0x01 : 0) | (Setup.ForceSetOrigin ? 0x08 : 0);
                    targets[GrblSetting.HomingEnable] = flags.ToString();
                }
                else
                    targets[GrblSetting.HomingEnable] = Setup.HomingEnable ? "1" : "0";
                targets[GrblSetting.HomingPulloff] = Setup.HomingPulloff.ToInvariantString();
                targets[GrblSetting.HomingFeedRate] = Setup.HomingFeed.ToInvariantString();
                targets[GrblSetting.HomingSeekRate] = Setup.HomingSeek.ToInvariantString();
                targets[GrblSetting.HomingDebounceDelay] = Setup.HomingDebounce.ToString();
            }

            // grblHAL rejects soft limits ($20=1) unless homing is enabled (error:10), so only request them when
            // homing will be on. The two-pass write in Apply_Click also guarantees $22 is sent before $20.
            bool willHome = Setup.HomingEnable || GrblInfo.HomingEnabled;
            targets[GrblSetting.SoftLimitsEnable] = (Setup.SoftLimitsEnable && willHome) ? "1" : "0";

            return targets;
        }

        // Recompute the pending-change list (the diff between target values and what the controller holds now).
        private void BuildReview()
        {
            Changes.Clear();

            foreach (var kv in BuildTargets())
            {
                var detail = GrblSettings.Get(kv.Key);
                if (detail == null)
                    continue;   // setting not present on this firmware - skip silently

                if (TargetDiffers(detail, kv.Value))
                    Changes.Add(new SettingChange
                    {
                        Setting = "$" + (int)kv.Key,
                        Name = detail.Name ?? string.Empty,
                        OldValue = detail.Value,
                        NewValue = kv.Value
                    });
            }
        }

        // True when the target value would actually change the setting. INTEGER/FLOAT are compared numerically
        // so formatting-only differences (e.g. "1" vs "1.000") are not reported as changes. Internal: also used
        // by GrblConfigControl's Restore-from-file preview (same "what would actually change" comparison).
        internal static bool TargetDiffers(GrblSettingDetails detail, string target)
        {
            if (detail.DataType == GrblSettingDetails.DataTypes.FLOAT || detail.DataType == GrblSettingDetails.DataTypes.INTEGER)
            {
                if (double.TryParse(detail.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double cur) &&
                    double.TryParse(target, NumberStyles.Any, CultureInfo.InvariantCulture, out double tgt))
                    return cur != tgt;
            }
            return detail.Value != target;
        }

        // Any setting changed (machine pick, field edit, reload) - refresh the pending-change set and enable
        // Apply only when there is something to write.
        private void OnSetupChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!_loading)
                _userEdited = true;   // a real edit, not us filling the fields from the controller

            if (e.PropertyName == nameof(AxisSetup.HomeAtMin))
                UpdateHomeCornerText();   // keep the home-corner picture in sync when a checkbox is toggled
            UpdateApplyState();
            RefreshStepColors();
        }

        /// <summary>
        /// The next step whose dot is not green, EXCLUDING the one being shown - or 0 when there is nowhere
        /// to go.
        ///
        /// Apply carries the operator down the tree ("Apply, answer, Apply"), but its enable was purely
        /// "is there something to write". So finishing step 5 - probes chosen, target probed, G30 and G59.3
        /// taught - left nothing to write, Apply went dead, and the operator had to find step 6 by hand.
        /// Reported 2026-09-21 doing exactly that.
        ///
        /// Excluding the CURRENT tab is what makes this terminate. Step 6 is deliberately non-gating, so a
        /// machine with no fixtures keeps a red 6 for ever; without the exclusion Apply would sit there
        /// offering to take you to the page you are already on. With it, Apply simply goes quiet once the
        /// only thing left is the step in front of you.
        ///
        /// Graded on the DOTS, not on FirstIncompleteStep, because the dots are what the operator is
        /// reading - including step 6, which the gate ignores on purpose.
        /// </summary>
        private int NextIncompleteStepByColour()
        {
            int current = tabSteps == null ? -1 : tabSteps.SelectedIndex;   // tab index == step number
            for (int step = 1; step <= 7; step++)
            {
                if (step == current)
                    continue;
                if (StepStatusOf(step) != StepState.Complete)
                    return step;
            }
            return 0;
        }

        private void UpdateApplyState()
        {
            if (model == null || !GrblSettings.IsLoaded)
            {
                btnApply.IsEnabled = false;
                return;
            }
            BuildReview();
            // Preview is about pending WRITES, so it stays tied to the change set. Apply also commits the
            // machine identity, so it must stay live when that is all there is to commit - see
            // MachineIdentityUnsaved for the deadlock that came of conflating the two.
            btnPreview.IsEnabled = Changes.Count > 0;
            // ...or when it still has somewhere to take you. See NextIncompleteStepByColour.
            btnApply.IsEnabled = Changes.Count > 0 || MachineIdentityUnsaved() || workSurfaceDirty
                                 || NextIncompleteStepByColour() != 0;
        }

        // Preview the pending changes in a dialog (replaces the old inline expander).
        private void Preview_Click(object sender, RoutedEventArgs e)
        {
            BuildReview();
            if (Changes.Count == 0)
            {
                txtStatus.Text = "No pending changes.";
                return;
            }
            txtStatus.Text = string.Format("{0} pending change(s).", Changes.Count);
            new PendingChangesDialog(Changes) { Owner = Window.GetWindow(this) }.ShowDialog();
        }

        // Reload: discard any edits, re-read the controller's settings and return to the generic default.
        private void Reload_Click(object sender, RoutedEventArgs e)
        {
            BuildAxes();
            LoadCurrentSettings();
            cbxManufacturer.SelectedIndex = -1;   // force the change events so the machine is re-applied
            RestoreOrDefaultMachine();
            Changes.Clear();
            // Reload says "discard edits", and the work surface is an edit now - it was writing itself to
            // disk before, so there was nothing for Reload to discard and nothing here to do.
            RevertWorkSurface();
            LoadWorkSurface();
            txtStatus.Text = "Reloaded from controller.";
            // LAST, after the machine re-apply: re-selecting the dropdowns drives the fields and so trips the
            // edit flag. Leaving it set would quietly disable the settings-reloaded refresh for the rest of
            // the session - the page would go stale again and nothing would say so.
            _userEdited = false;
            UpdateApplyState();
        }

        // Forget the remembered machine so the first-run setup wizard reappears on the next launch. Does NOT
        // change any controller settings - it only clears the app's record of which machine was chosen.
        private void Forget_Click(object sender, RoutedEventArgs e)
        {
            if (AppConfig.Settings.Base != null)
            {
                AppConfig.Settings.Base.LastMachine = string.Empty;
                AppConfig.Settings.Save();
            }
            cbxManufacturer.SelectedIndex = -1;
            SelectDefaultMachine();
            txtStatus.Text = "Machine forgotten - the setup wizard will reappear next launch.";
        }

        // Probes are machine hardware, so the probe library is edited from here. Used by Load Stock and probing.
        // ---- Step 5: probe definitions (hosted inline) ----

        private void Probes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool sel = grdProbes.SelectedItem is ProbeDefinition;
            btnProbeEdit.IsEnabled = btnProbeDelete.IsEnabled = sel;

            // Everything below this grid reads the library - the tool-length picker's contents, which probe
            // the TLO step will use, and whether the 3D-probe question applies at all - so adding, editing
            // or removing a probe has to reach them. Cheap, and it catches every one of those paths without
            // each of them having to remember.
            LoadTloProbeChoices();
            UpdateTloRefControls();
        }

        private void Probes_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (grdProbes.SelectedItem is ProbeDefinition)
                EditSelectedProbe();
        }

        // ---- Step 5: the two reference positions, and what sits at G59.3 -------------------------------

        /// <summary>
        /// Show what G30 and G59.3 currently hold. "Not set" is a real answer here and has to look like
        /// one: both default to all-zero in the controller, and zero is a position - it is just never the
        /// one anybody meant, so a machine that has never been told either reads as configured.
        /// </summary>
        private void UpdateReferencePositions()
        {
            if (txtG30Value == null)
                return;

            txtG30Value.Text = DescribeStoredPosition("G30");

            // Always shown now, for a toolsetter as much as a plate.
            //
            // It used to be plate-only, and that followed from what the field used to MEAN: the spoilboard
            // the plate stands on, which is irrelevant to a puck that triggers on its own switch. The field
            // now means the top of whatever measures tool length - the surface the probe actually touches -
            // and a puck has one of those just as much as a plate does. Hiding it would leave a toolsetter
            // owner with no way to reach the Probe it button that sets all three numbers.
            bool needSurface = true;
            var surfaceVis = needSurface ? Visibility.Visible : Visibility.Collapsed;
            lblTloSurface.Visibility = txtTloSurfaceDesc.Visibility = txtTloSurfaceValue.Visibility =
                btnSetTloSurface.Visibility = surfaceVis;

            // Two items, and the first one covers both the target and G59.3 because one probe sets them.
            int step = 1;
            if (needSurface)
                lblTloSurface.Text = (step++) + ". Tool-length target and G59.3:";
            lblG30.Text = step + ". G30 - tool swap:";

            // Both numbers the probe produced, side by side - the height it found, and where G59.3 ended up
            // as a result. Showing only the first would leave the operator no confirmation that the part
            // with consequences for every tool change actually landed.
            double surface = AppConfig.Settings.Base.TloSurfaceZ;

            // THESE TWO ARE THE SAME MEASUREMENT, SO SAY SO WHEN THEY DISAGREE.
            // Since the field's meaning migrated to "the machine Z at which the reference tool triggers",
            // TloSurfaceZ and TloRefBaseline hold the same quantity, and both buttons now write both from
            // one touch. A gap between them means one of them predates something.
            //
            // It is not merely untidy: ComputeTloSearchDistance derives the probe's descent from the
            // surface, so a surface left behind at a value that is too LOW asks for a deeper seek than the
            // plate needs. The surface cannot check itself; a second measurement of the same thing can,
            // which is the cheapest non-circular signal available here.
            //
            // ⚠️ A value LEFT OVER FROM THE OLD MEANING is exactly what this catches. It used to mean the
            // spoilboard the plate stands on - a floor, deliberately well below any tool's trigger - so a
            // pre-migration install carries a surface tens of mm below its baseline and looks fine. On
            // 2026-10-27 that was -142.671 against a baseline of -123.211, and I read the 19.5 mm as
            // staleness within one meaning rather than as the two meanings disagreeing.
            //
            // A WARNING, NOT A REFUSAL, deliberately: re-probing is what clears this, and the run that
            // clears it is itself computed from the suspect value. A gate that blocked it would be a guard
            // that cannot be cleared - see pcorner's auto-retract deadlock for that exact mistake.
            double baseline = AppConfig.Settings.Base.TloRefBaseline;
            bool bothKnown = surface != 0d && baseline != 0d;
            double disagreement = bothKnown ? Math.Abs(surface - baseline) : 0d;

            txtTloSurfaceValue.Text = (surface == 0d ? "top not set" : "top Z" + surface.ToString("0.0", CultureInfo.CurrentCulture))
                                    + "   G59.3 " + DescribeStoredPosition("G59.3")
                                    + (disagreement > 1d
                                        ? string.Format(CultureInfo.CurrentCulture,
                                            "   STALE - disagrees with the tool-length baseline ({0:0.0##}) by {1:0.0##} mm, and they are the same measurement; re-probe",
                                            baseline, disagreement)
                                        : "");

            // Placing G30 relative to G59.3 needs G59.3 to exist.
            var g593known = GrblWorkParameters.GetCoordinateSystem("G59.3");
            bool haveG593 = g593known != null && g593known.Values.Length >= 3 &&
                            !double.IsNaN(g593known.Values[0]) && !double.IsNaN(g593known.Values[1]);
            btnG30Left.IsEnabled = btnG30Right.IsEnabled = haveG593;

            // Say what the numbers add up to, so a search that will fall short is visible here rather than
            // discovered as an alarm partway down. "Fixed 90 mm" is the honest label for the fallback.
            // Say what "Probe it" will do and where its limit comes from. The limit is a property of the
            // PROBE, edited two dialogs away, so nothing on this row would otherwise tell the operator what
            // bounds a descent that starts from wherever they happen to have jogged to.
            if (txtTloProbePlan != null)
            {
                var tp = ProbeDefinitions.TloTarget;
                txtTloProbePlan.Text = tp == null
                    ? "Choose what measures tool length above, and this will say how far the probe may travel."
                    : string.Format(CultureInfo.CurrentCulture,
                        "Probe it descends from wherever the machine is standing and stops after {0:0.#} mm if nothing is touched - that is {1}'s own Max search distance, on its Edit motion params.{2}",
                        tp.ProbeDistance > 0d ? tp.ProbeDistance : 90d, tp.Name,
                        baseline < 0d
                            ? string.Format(CultureInfo.CurrentCulture,
                                " From higher up it keeps going to {0:0.#} mm below the last recorded touch, Z{1:0.0##}.",
                                MacroProcessor.ShortToolAllowance, baseline)
                            : " Jog to within that of the target before pressing it.");
            }

            double search = ComputeTloSearchDistance(ProbeDefinitions.TloTarget);
            if (txtTloSearchValue != null)
                // SAY WHERE A MISS ENDS UP, in the terms the arithmetic actually uses. This line used to
                // promise "stopping 2 mm above the surface", which stopped being true when the stored Z
                // changed meaning from a floor to a trigger point - and a sentence like that is read as
                // the reassurance that makes the descent safe to start, so a wrong one is worse than
                // none. It is now the allowance, which is what the seek is really bounded by.
                txtTloSearchValue.Text = search <= 0d
                    ? "Tool-length probe searches a fixed 90 mm down. Set the target above, and give the machine a Z travel, and it becomes a real limit instead of a guess."
                    : disagreement > 1d
                        ? string.Format(CultureInfo.CurrentCulture,
                            "Tool-length probe searches up to {0:0.#} mm down - but the target and the tool-length baseline disagree by {1:0.0##} mm, and they should be the same measurement. Re-probe the target before trusting it.",
                            search, disagreement)
                        : string.Format(CultureInfo.CurrentCulture,
                            "Tool-length probe searches up to {0:0.#} mm down - enough to find a tool up to {1:0.#} mm shorter than the one that set the baseline. A tool shorter than that runs out of travel in air and alarms, which is a refusal rather than a crash.",
                            search, MacroProcessor.ShortToolAllowance);
        }

        private static string DescribeStoredPosition(string code)
        {
            var cs = GrblWorkParameters.GetCoordinateSystem(code);
            if (cs == null)
                return "not read";

            // Same "any axis non-zero" test MacroRunner.CoordinateSystemDefined uses - grbl has no explicit
            // "is defined" flag, so all-zero is how never-been-set looks. One deliberately left at machine
            // zero would read as unset, which is a known and accepted false negative there and here.
            bool any = false;
            var sb = new StringBuilder();
            for (int i = 0; i < GrblInfo.NumAxes && i < cs.Values.Length; i++)
            {
                double v = cs.Values[i];
                if (!double.IsNaN(v) && v != 0d)
                    any = true;
                sb.Append(i == 0 ? "" : " ").Append(AxisLetterAt(i)).Append(v.ToString("0.0", CultureInfo.CurrentCulture));
            }
            return any ? sb.ToString() : "not set";
        }

        private static string AxisLetterAt(int i)
        {
            string letters = GrblInfo.AxisLetters;
            return i >= 0 && i < letters.Length ? letters.Substring(i, 1) : "?";
        }

        /// <summary>
        /// Store the machine's current position as G30. No motion: G30.1 takes no coordinates, it captures
        /// wherever the machine physically is - which is why the instruction is "jog there first", the same
        /// workflow the Offsets tab settled on.
        /// </summary>
        private void SetG30_Click(object sender, RoutedEventArgs e)
        {
            if (model == null)
                return;

            if (AppDialogs.Show(Window.GetWindow(this),
                    "Store the machine's CURRENT position as G30, the tool-swap park?\r\n\r\n" +
                    "Nothing moves - this records where the machine is standing right now. Jog it to the park position first if it isn't there.",
                    "Set G30", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;

            Comms.com.WriteCommand("G30.1");
            RefreshStoredPositionsAfterWrite();
        }

        /// <summary>
        /// Store the machine's current position as the G59.3 origin.
        ///
        /// Goes through MacroProcessor.EmitWcsWrite rather than writing G10 on its own, and that is not
        /// ceremony: an offset write against a coordinate system that holds a rotation leaves the firmware's
        /// parser holding a corrupted position, and the next move that leaves an axis unnamed flies to it.
        /// The helper's own remarks carry the hardware incident. Every G10 L2/L20 in this app goes through
        /// it; this one is no exception just because it is being issued from a settings page.
        /// </summary>

        /// <summary>
        /// Place G30 a fixed distance to one side of G59.3 and store it there.
        ///
        /// Unlike the other two buttons on this row, this one MOVES the machine: G30.1 captures wherever
        /// the machine physically is and takes no coordinates, so the only way to store a computed position
        /// is to go to it first. Said plainly in the confirmation, because every other button here is a
        /// read.
        ///
        /// That offset to one side keeps the tool change near the measuring point - the gap between G30 and
        /// G59.3 is travelled twice per tool change - without the spindle parking over the toolsetter or
        /// plate while both your hands are on a collet.
        /// </summary>
        private void PlaceG30_Click(object sender, RoutedEventArgs e)
        {
            PlaceG30((sender as FrameworkElement)?.Tag as string == "-1" ? -G30ParkOffset : G30ParkOffset);
        }

        /// <summary>
        /// Guided setup: do the NEXT thing that has not been done, then stop.
        ///
        /// RESUMABLE BY STATE RATHER THAN BY A COUNTER, and that is the whole design. Each press asks what
        /// is actually stored - the chosen tool-length probe, G59.3, G30 - and acts on the first gap. So an
        /// abort half way through costs nothing but another press, a step redone by hand outside this
        /// button is simply seen as done, and there is no progress variable that can disagree with the
        /// machine. It reads the same facts <see cref="ProbeStepStatus"/> does, so the button and the step
        /// dot can never tell different stories.
        ///
        /// It also sidesteps the thing that would otherwise force a rewrite: the probe step finishes
        /// ASYNCHRONOUSLY (ProbeTloTarget_Click streams a program and completes on a message), so a
        /// straight-line sequencer would need that handler to grow a completion callback - a change to
        /// probing code. One step per press needs no such thing.
        ///
        /// Nothing here moves the machine except the probe descent and the G30 placement move, and both of
        /// those are the existing actions, with the existing confirmations and refusals.
        /// </summary>
        /// <summary>
        /// A re-run is in progress: the stored values are ignored and each step must be done again.
        ///
        /// Without this the button is a one-shot. Every predicate reads stored state, so once G59.3 and
        /// G30 are taught they are true for ever and the next press does nothing - and the manual controls
        /// that used to re-teach them are gone, so a toolsetter that moves would leave no way back.
        /// </summary>
        private bool _guidedRerun;

        /// <summary>
        /// Steps PERFORMED since the re-run began. Performed, not succeeded: the probe step finishes
        /// asynchronously, so there is nothing to wait on here - and a step the operator watched fail is
        /// one they can see failed, where a sequence that silently re-offered it would just look stuck.
        /// </summary>
        private readonly System.Collections.Generic.HashSet<string> _guidedRerunDone = new System.Collections.Generic.HashSet<string>();

        /// <summary>Is this step done - by stored state normally, by this re-run's progress during one.</summary>
        private bool GuidedStepDone(string step)
        {
            if (_guidedRerun)
                return _guidedRerunDone.Contains(step);

            if (step == "probe")
                return !string.IsNullOrEmpty(AppConfig.Settings?.Base?.TloProbeName);
            if (step == "g593")
                return PositionTaught("G59.3");
            return PositionTaught("G30");
        }

        private string _guidedLastStep;

        private void GuidedStepPerformed(string step)
        {
            _guidedLastStep = step;
            if (_guidedRerun)
                _guidedRerunDone.Add(step);
            RefreshStepColors();   // repaints the button, the next-step line and the summary
        }

        private void GuidedSetup_Click(object sender, RoutedEventArgs e)
        {
            if (model == null)
                return;

            var owner = Window.GetWindow(this);

            // Already set up: offer to re-teach rather than no-op.
            if (!_guidedRerun && ProbeStepStatus() == StepState.Complete)
            {
                if (AppDialogs.Show(owner,
                        "Tool changing is already set up.\r\n\r\nRun through it again? Nothing is replaced until each step actually runs, so stopping part way leaves what you have.",
                        "Guided setup", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;

                _guidedRerun = true;
                _guidedRerunDone.Clear();
                UpdateGuidedSetup();
            }

            GuidedNext();
        }

        /// <summary>
        /// Carry the sequence forward from wherever it is. ONE PRESS RUNS THE WHOLE THING: each step hands
        /// off to the next, the asynchronous ones by calling back here when their program finishes.
        ///
        /// It used to be a press per step, which was the implementation showing through the UI - the probe
        /// completes asynchronously, so making the operator press again was the sequencer's problem turned
        /// into the operator's job. MacroProcessor.Run has taken an onDone callback all along (the same one
        /// AutoSquareWizard and FixtureEditDialog use); the flow just had to be written to use it.
        ///
        /// Still driven by what is actually stored, so a step done elsewhere is seen as done and an abort
        /// costs nothing - but that is now an internal property, not something the operator has to know.
        /// </summary>
        private void GuidedNext()
        {
            var owner = Window.GetWindow(this);

            // There has to be something to measure with. The page seeds a generic touch plate, so this is
            // about a DELIBERATE answer existing, not about the list being non-empty.
            if ((ProbeDefinitions.Items?.Count ?? 0) == 0)
            {
                AppDialogs.Show(owner, "Add the probe you actually own in the list above first - a toolsetter, or the touch plate.",
                    "Guided setup", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 1 - which probe measures tool length. Only asked when there is a real choice.
            if (!GuidedStepDone("probe"))
            {
                var candidates = ProbeDefinitions.Items
                                    .Where(x => x.ProbeType == ProbeType.ToolSetter || x.ProbeType == ProbeType.TouchPlate)
                                    .ToList();
                if (candidates.Count == 0)
                {
                    AppDialogs.Show(owner, "None of the probes defined above can measure tool length. Add a toolsetter, or a touch plate.",
                        "Guided setup", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var chosen = candidates.FirstOrDefault(x => x.ProbeType == ProbeType.ToolSetter) ?? candidates[0];
                if (candidates.Count > 1 &&
                    AppDialogs.Show(owner,
                        string.Format("Which probe sits at the tool-measuring position?\r\n\r\nYes - {0}\r\nNo - pick a different one in the list above, then press Guided setup again.",
                                      chosen.Name),
                        "Guided setup", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                AppConfig.Settings.Base.TloProbeName = chosen.Name;
                GuidedStepPerformed("probe");
                // Falls straight through to the next step - no "press again".
            }

            // 2 - the target surface, the tool-length baseline and G59.3, from one probe.
            //
            // The prompt is NON-MODAL on purpose. "Jog over the toolsetter, then press OK" inside a modal
            // is a contradiction: the run strip's jog buttons stay visible and reachable and do nothing,
            // because the modal swallows their input, while keyboard jogging still works - so it reads as
            // a broken jog pad rather than a blocked one (reported 2026-10-31). Owned and
            // ShowInTaskbar=false, with ActivateOwnerOnClose, matching the firmware-info window below.
            if (!GuidedStepDone("g593"))
            {
                var p = SelectedTloProbe();
                ShowJogPrompt(string.Format("Jog the spindle over the middle of {0}, with a tool or probe fitted.\r\n\r\nPress OK when you are there and it will probe straight down.",
                                            p?.Name ?? "the tool-length probe"),
                    () =>
                    {
                        GuidedStepPerformed("g593");
                        ProbeTloTarget(true, GuidedContinue);
                    });
                return;
            }

            // 3 - the park, placed relative to G59.3. The operator types how far and which way, because
            // what is clear is a fact about the bench.
            if (!GuidedStepDone("g30"))
            {
                double distance;
                if (!AskParkDistance(owner, out distance))
                    return;

                AppConfig.Settings.Base.ParkDistance = distance;
                AppConfig.Settings.Save();

                GuidedStepPerformed("g30");
                PlaceG30(distance, confirmed: true, onDone: GuidedContinue);
                return;
            }

            // Done. The button turns green and the summary shows the three values - saying so in a dialog
            // would be a click to dismiss something already on screen.
            _guidedRerun = false;
            _guidedRerunDone.Clear();
            UpdateGuidedSetup();
        }

        /// <summary>
        /// Continue the chain after an asynchronous step, having RE-READ the stored positions first.
        ///
        /// PositionTaught asks GrblWorkParameters for the cached coordinate systems, and the only refresh
        /// in PlaceG30 happens BEFORE its macro - so after the park was stored the cache still said G30
        /// was untaught. The spindle moved, the dialog closed, and the button sat red saying "placing the
        /// park position" for ever: the step had succeeded and the page was reading a stale copy.
        ///
        /// A failed step stops the chain rather than re-offering itself, so a step that cannot succeed
        /// cannot become a loop of identical prompts. The status line then shows where it actually got to.
        /// </summary>
        private void GuidedContinue(bool ok)
        {
            GrblWorkParameters.Get(model);

            // Or a re-run goes on to say "Done" over a step that was refused, with the old position still stored.
            if (!ok)
                _guidedRerunDone.Remove(_guidedLastStep);

            if (ok)
                GuidedNext();
            else
                UpdateGuidedSetup();
        }
        private Window _jogPrompt;

        /// <summary>
        /// A non-modal "do this, then press OK" prompt. Non-modal is the whole point: the operator has to
        /// be able to use the jog buttons while it is up.
        /// </summary>
        private void ShowJogPrompt(string message, System.Action onOk)
        {
            _jogPrompt?.Close();

            var ok = new Button { Content = "OK", MinWidth = 86, MinHeight = 26, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Cancel", MinWidth = 86, MinHeight = 26, IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
            panel.Children.Add(buttons);

            var win = new Window
            {
                Title = "Guided setup",
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };

            bool accepted = false;
            ok.Click += (s, e) => { accepted = true; win.Close(); };
            cancel.Click += (s, e) => win.Close();
            win.Closed += (s, e) =>
            {
                _jogPrompt = null;
                if (accepted)
                    onOk?.Invoke();
            };
            UIUtils.ActivateOwnerOnClose(win);

            _jogPrompt = win;
            win.Show();   // NON-modal - the jog buttons must keep working
        }
        /// <summary>
        /// Paint the guided-setup button and its summary from the same facts the step dot uses. Red until
        /// the step is complete, so the page says at a glance whether this machine has been through it.
        /// </summary>
        private void UpdateGuidedSetup()
        {
            if (btnGuidedSetup == null)
                return;

            // Hide what the guided flow replaces. Done HERE, not with a static Visibility in the markup,
            // because UpdateTloRefControls and UpdateReferencePositions set these back to Visible as part
            // of their own logic - a static value would simply be overwritten the first time either ran.
            // The controls have to keep existing: ProbeTloTarget_Click reads chkTloRef3dProbe, and the
            // whole agreement was to sequence the existing actions rather than reimplement a probe path.
            foreach (var el in new UIElement[] { secTloHdr, secTloDesc, secTloPickRow, brdTloFixedWarn,
                                                 sec65Row, secRefHdr, secRefDesc, secRefGrid,
                                                 txtTloSearchValue, txtTloProbePlan, secRefAdjacent })
                if (el != null)
                    el.Visibility = Visibility.Collapsed;

            fldTloApproach.Visibility = ProbeDefinitions.TloTargetIsTouchPlate ? Visibility.Collapsed : Visibility.Visible;
            if (!fldTloApproach.IsKeyboardFocusWithin)
                fldTloApproach.Value = AppConfig.Settings.Base.TloApproachClearance;

            var st = ProbeStepStatus();
            btnGuidedSetup.Foreground = st == StepState.Complete ? StepGreen : StepRed;

            // Reads the same GuidedStepDone the sequence does, so during a re-run it says what the NEXT
            // press will actually do rather than describing the stored state the re-run is ignoring. Two
            // predicates would be two chances to disagree, and the line would be wrong exactly when the
            // operator was relying on it.
            if (txtGuidedStatus != null)
                txtGuidedStatus.Text =
                    !GuidedStepDone("probe") ? (_guidedRerun ? "Re-running - it will take you through each step."
                                                             : "Not run - one press takes you through the whole thing.")
                    : !GuidedStepDone("g593") ? "In progress - probing the tool-length target."
                    : !GuidedStepDone("g30") ? "In progress - placing the park position."
                    : "Done. Press to run through it again.";

            if (txtGuidedSummary != null)
            {
                string tlo = AppConfig.Settings?.Base?.TloProbeName;
                txtGuidedSummary.Text = string.Format(CultureInfo.InvariantCulture,
                    "tool-length probe : {0}\r\nG59.3             : {1}\r\nTLO reference     : {3}\r\nG30               : {2}",
                    string.IsNullOrEmpty(tlo) ? "not chosen" : tlo,
                    PositionTaught("G59.3") ? DescribeStoredPosition("G59.3") : "not taught",
                    PositionTaught("G30") ? DescribeStoredPosition("G30") : "not taught",
                    AppConfig.Settings.Base.TloRefBaseline < 0d
                        ? "set, Z" + AppConfig.Settings.Base.TloRefBaseline.ToString("0.0##", CultureInfo.InvariantCulture) : "not set");
            }
        }

        /// <summary>
        /// Ask how far along X from G59.3 to park. False = cancelled.
        /// </summary>
        private static bool AskParkDistance(Window owner, out double distance)
        {
            var cs = GrblWorkParameters.GetCoordinateSystem("G59.3");
            double min = double.NegativeInfinity, max = double.PositiveInfinity;
            if (cs != null && cs.Values.Length > 0 && !double.IsNaN(cs.Values[0]))
                ParkRange(cs.Values[0], out min, out max);
            double offer = Math.Max(min, Math.Min(max, AppConfig.Settings.Base.ParkDistance));

            var box = new TextBox
            {
                Uid = "txt_parkDistance",
                Text = offer.ToInvariantString("0.###"),
                FontSize = 20,
                Width = 110,
                Padding = new Thickness(4, 2, 4, 2),
                HorizontalContentAlignment = HorizontalAlignment.Right
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            row.Children.Add(new TextBlock { Text = "X distance:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(box);
            row.Children.Add(new TextBlock { Text = "mm", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });

            var ok = new Button { Uid = "btn_parkOk", Content = "OK", MinWidth = 86, MinHeight = 32, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Uid = "btn_parkCancel", Content = "Cancel", MinWidth = 86, MinHeight = 32, IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            string range = double.IsInfinity(min) ? string.Empty
                : string.Format(CultureInfo.InvariantCulture, "\r\n\r\nThere is room for {0:0.#} to +{1:0.#} mm. A larger number goes as far as it can.", min, max);
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock
            {
                Text = "How far from the tool setter (G59.3) should the machine park to swap tools?\r\n\r\nA minus number is towards \u2212X, a plus number towards +X." + range
                     + "\r\n\r\nThe machine will move there when you press OK, and store it as G30.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440
            });
            panel.Children.Add(row);
            panel.Children.Add(buttons);

            var win = new Window
            {
                Title = "Guided setup - park position",
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                Owner = owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };

            // A comma is how several of the supported locales write a decimal point.
            double value = 0d;
            Func<bool> parse = () => double.TryParse(box.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                                     && !double.IsNaN(value) && !double.IsInfinity(value);
            box.TextChanged += (s, e) => ok.IsEnabled = parse();
            NumberPad.Attach(box, "X distance", true, () => true, v => box.Text = v.ToInvariantString("0.###"));
            // With a mouse the number is ready to type over. A touch gets the pad instead, so no focus here:
            // it would bring up the Windows keyboard before anything was tapped.
            win.ContentRendered += (s, e) => { if (Tablet.TabletDevices.Count == 0) { box.Focus(); box.SelectAll(); } };
            ok.Click += (s, e) => { if (parse()) win.DialogResult = true; };
            UIUtils.ActivateOwnerOnClose(win);

            bool accepted = win.ShowDialog() == true;
            distance = value;
            return accepted;
        }

        /// <summary>
        /// Place G30 <paramref name="distance"/> mm along X from G59.3, or as far that way as the travel
        /// allows, and store it. Split out of
        /// the click handler so the guided sequence can call it with the number the operator typed.
        /// </summary>
        private void PlaceG30(double distance, bool confirmed = false, System.Action<bool> onDone = null)
        {
            if (model == null)
                return;

            // safeZ is the height the placement move travels at, NOT G59.3's Z - G59.3 stays at the top of
            // travel, which is the only height every tool clears on the way in (see ProbeTloTarget_Click).
            const double safeZ = -5d;

            GrblWorkParameters.Get(model);
            var cs = GrblWorkParameters.GetCoordinateSystem("G59.3");
            if (cs == null || cs.Values.Length < 2 || double.IsNaN(cs.Values[0]) || double.IsNaN(cs.Values[1]))
            {
                AppDialogs.Show(Window.GetWindow(this), "Set G59.3 first - G30 is placed relative to it.",
                    "Set G30", MessageBoxButton.OK, MessageBoxImage.Information);
                onDone?.Invoke(false);
                return;
            }

            // Too little room for the full distance is not a refusal: go as far as the travel allows.
            //
            // ASK ReachableLimit, do not assume a sign. This used to test "x > 0 || x < -travelX", which
            // hardcodes the usual convention of X running 0 .. -travel. On a machine whose X homes the
            // other way ($23 bit 0, as here) the envelope is 0 .. +travel and EVERY legal X is positive,
            // so that test refused all of them: G59.3 at X128.747 less 120 is X8.747, comfortably inside,
            // and it was rejected as outside travel. ReachableLimit already works out which end is which
            // from $23 and force-set-origin, and min/max of its two ends is true either way round.
            double x = cs.Values[0] + ClampPark(cs.Values[0], distance), y = cs.Values[1];

            if (!confirmed && AppDialogs.Show(Window.GetWindow(this),
                    string.Format(CultureInfo.CurrentCulture,
                        "THE MACHINE WILL MOVE.\r\n\r\nIt will lift Z to {0:0.0}, travel to X {1:0.0} Y {2:0.0}, and store that as G30.\r\n\r\n" +
                        "Make sure that path is clear. Unlike the other buttons here, this one does not just read the current position.",
                        safeZ, x, y),
                    "Set G30", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;

            var b = new StringBuilder();
            b.AppendLine("(Machine Setup - place G30 beside G59.3)");
            b.AppendLine("(PREREQ, connected, homed, noalarm)");
            b.AppendLine("G21 G90 G94 G17");
            // TOP OF TRAVEL FIRST, TRAVERSE, THEN DOWN ONTO THE PARK. This emitted the safe Z, then the
            // traverse, then G30.1 - so it dropped to -5 over wherever it happened to be standing and
            // crossed the table there. Five millimetres is a small exposure, but the ORDER is the thing:
            // the one height guaranteed clear for every tool is machine zero, and the descent belongs
            // after the crossing, over the destination. Same shape as Reference TLO above and #399's fix
            // for Test position.
            b.AppendLine("G53 G0 Z0");
            b.AppendLine(string.Format("G53 G0 X{0} Y{1}", x.ToInvariantString("0.0##"), y.ToInvariantString("0.0##")));
            b.AppendLine(string.Format(CultureInfo.InvariantCulture, "G53 G0 Z{0}", safeZ.ToInvariantString("0.0##")));
            b.AppendLine("G30.1");

            // confirm: !confirmed - MacroProcessor.Run asks its own "run this?" question, which is the
            // THIRD prompt for one decision when the guided step has already asked. The flag has to reach
            // here, not just the dialog above it, or the sequence still stutters.
            if (MacroProcessor.Run(model, "Set G30", b.ToString(), !confirmed, onDone: onDone))
                RefreshStoredPositionsAfterWrite();
            else
                onDone?.Invoke(false);
        }

        /// <summary>
        /// Capture the machine Z of the surface the tool-length target stands on. No motion - like G30 it
        /// records where the machine is standing, so the instruction is to jog a tool down until it just
        /// touches the spoilboard beside the target, then click.
        /// </summary>
        /// <summary>
        /// Find the target surface by PROBING it, and take everything that follows from that one touch.
        ///
        /// The old flow asked the operator to jog a tool down until it just kissed the spoilboard and then
        /// click. Three things were wrong with that. It asked for the spoilboard, when the number that
        /// matters is the top of the plate or puck - the surface every tool-length probe will actually hit.
        /// It asked for a hand-jogged eyeball where a probe would give a measurement. And it made the
        /// operator do the most delicate jog on the page for a number they could not check afterwards.
        ///
        /// So: jog roughly over the toolsetter, press this, and one probe settles all three of
        ///   - the target surface   (the probed machine Z - the real top)
        ///   - the tool-length baseline
        ///   - G59.3                (X and Y where you are standing, Z at the top of travel)
        /// which is the whole of question 3 bar G30.
        ///
        /// G59.3 is written LAST and inside the same program, so a probe that alarms never reaches it -
        /// fail closed. It is written with G10 L2 in machine coordinates for the reason the Set G59.3
        /// button now does: L20 would fold the live tool length into the stored position.
        ///
        /// Its Z is the top of Z travel rather than "just above the surface". G59.3 is an APPROACH height
        /// and tc.macro's contract is that the longest tool must clear the target on the way in; the top of
        /// travel is the only height that is true for every tool, and the search distance is computed from
        /// it afterwards anyway.
        /// </summary>
        private void ProbeTloTarget_Click(object sender, RoutedEventArgs e)
        {
            ProbeTloTarget(false);
        }

        /// <param name="confirmed">
        /// The caller has already asked. Guided setup confirms its own step, and a second dialog saying
        /// the same thing is the "ten dialogs to do three things" the operator objected to - the question
        /// was answered, so asking again is not safety, it is noise.
        /// </param>
        private void ProbeTloTarget(bool confirmed, System.Action<bool> onDone = null)
        {
            if (model == null)
                return;

            var p = SelectedTloProbe()
                    ?? ProbeDefinitions.Items.FirstOrDefault(x => x.ProbeType == ProbeType.ToolSetter)
                    ?? ProbeDefinitions.Items.FirstOrDefault(x => x.ProbeType == ProbeType.TouchPlate);
            if (p == null)
            {
                AppDialogs.Show(Window.GetWindow(this),
                    "Choose what measures tool length first (question 2 above).",
                    "Probe the target", MessageBoxButton.OK, MessageBoxImage.Information);
                onDone?.Invoke(false);
                return;
            }

            bool usingPlate = p.ProbeType == ProbeType.TouchPlate;

            // Same refusal Reference TLO makes, and for the same reason: with $65 bit 3 set the controller
            // re-routes any probe near G59.3 to the toolsetter input, and a plate is not on it.
            if (ToolsetterAutoSelectConflicts())
            {
                AppDialogs.Show(Window.GetWindow(this),
                    "$65 has \"Auto select toolsetter\" switched on and a touch plate is on the main probe input, " +
                    "so the probe could not trigger. Turn it off on the row above, then try again.",
                    "Probe the target", MessageBoxButton.OK, MessageBoxImage.Warning);
                onDone?.Invoke(false);
                return;
            }

            // The envelope has to be known before anything moves: G59.3's Z comes from it, and inventing a
            // bound is exactly what ReachableLimit refuses to do.
            double zTop = GrblInfo.ReachableLimit(2, true);
            if (double.IsNaN(zTop))
            {
                AppDialogs.Show(Window.GetWindow(this),
                    "The machine's Z travel or pull-off could not be read, so a safe approach height for G59.3 cannot be worked out. Finish steps 3 and 4 first.",
                    "Probe the target", MessageBoxButton.OK, MessageBoxImage.Warning);
                onDone?.Invoke(false);
                return;
            }

            // PULL A FRESH STATUS FIRST. model.MachinePosition is only as current as the last status
            // report, and this program bakes that position into G10 L2 P9 - so a stale one writes G59.3
            // to somewhere the machine is not.
            //
            // Measured 2026-10-31: the machine sat parked at X668.394, the operator pressed Guided setup
            // and jogged to the toolsetter at X788.391, and the console shows NO status reports at all
            // across those 31 seconds. The probe ran correctly at 788.391 and then wrote
            // "G10 L2 P9 X668.394" - the pre-jog position - putting G59.3 on the park and making G30 look
            // 240 mm away instead of 120. The park was right; G59.3 was written from a frozen copy.
            //
            // Polling is suspended by ~13 short query helpers sharing one bool, and an inner Resume
            // clears an outer Suspend (see PollGrbl's own header), so "it is normally polling" is not
            // something this can assume. Asking for one report and waiting for it costs ~ms and does not
            // care why the poller was quiet. Same WaitFor.SingleEvent on OnRealtimeStatusProcessed that
            // AppConfig uses to pull an authoritative report.
            EventUtils.RunPumped(() =>
            {
                WaitFor.SingleEvent<string>(
                    new System.Threading.CancellationToken(),
                    null,
                    a => model.OnRealtimeStatusProcessed += a,
                    a => model.OnRealtimeStatusProcessed -= a,
                    500, () => Comms.com.WriteByte(GrblConstants.CMD_STATUS_REPORT_ALL));
            });

            var here = model.MachinePosition;

            // How far down the machine can actually GO from here, as opposed to how far the probe is
            // willing to look. Missing this raised ALARM:2 on the first real run: standing at Z -61.254
            // with a 100 mm Max search distance asked for -161.254 against an envelope of -146..0, over the
            // bottom by 15.254 mm, and the dialog had just promised "up to 100 mm down".
            double zBottom = GrblInfo.ReachableLimit(2, false);
            if (double.IsNaN(zBottom))
            {
                AppDialogs.Show(Window.GetWindow(this),
                    "The machine's Z travel could not be read, so how far the probe may safely descend is unknown. Finish steps 3 and 4 first.",
                    "Probe the target", MessageBoxButton.OK, MessageBoxImage.Warning);
                onDone?.Invoke(false);
                return;
            }

            // A TARGET EXACTLY ON THE SOFT LIMIT IS REFUSED, so the descent has to stop short of it.
            // Measured 2026-10-31 on the simulator: standing at Z -102.907 with the far end at -146.000
            // (travel 152 less the 6 mm pull-off, force-set-origin folding it into this end), the probe
            // asked for G38.2 Z-43.093 - landing on -146.000 to three decimals - and grblHAL answered
            // Alarm:2 without moving a step. MPos was identical before and after, which is what made it
            // look like the probe had not run at all.
            //
            // This is the OPPOSITE failure to the one the clamp was added for: that was asking for 100 mm
            // from Z -61.254 and overshooting the floor by 15.254. Clamping to exactly the floor fixed the
            // overshoot and created this. The boundary itself is not a legal target, so leave margin.
            //
            // 1 mm, which is what the two probe wizards that got this right already use: both
            // AutoSquareProbeWizard.SeekFloorZ and StepperCalibrationProbeWizard.SeekFloorZ return
            // "floor + 1.0". This was the one seek that clamped to the floor itself. Matching them beats
            // inventing a third number, and the "no room" test below already refuses under 1 mm anyway.
            const double softLimitMargin = 1.0d;
            double room = here.Z - zBottom - softLimitMargin;   // both negative; descent left, less margin
            if (room <= 1d)
            {
                AppDialogs.Show(Window.GetWindow(this), string.Format(CultureInfo.CurrentCulture,
                    "There is no room to probe: Z is at {0:0.0##} and its travel stops at {1:0.0##}." + Environment.NewLine + Environment.NewLine +
                    "Jog up, then position over the target and try again.", here.Z, zBottom),
                    "Probe the target", MessageBoxButton.OK, MessageBoxImage.Warning);
                onDone?.Invoke(false);
                return;
            }

            // The smaller of the two bounds, and the dialog says WHICH - a silent clamp is how a stored
            // position 94 mm out of range got past the reachability guard earlier today.
            double want = p.ProbeDistance > 0d ? p.ProbeDistance : 90d;

            // The probe's own distance is counted from wherever the operator stopped jogging, so starting
            // a little high ended the search just above the target: 51 mm up with a 50 mm limit, Alarm:5,
            // 2026-12-28. Where the target was last touched is known, so reach for that as well, with the
            // same allowance past it that the tool-length search uses.
            double knownTouch = AppConfig.Settings.Base.TloRefBaseline;
            double toKnown = knownTouch < 0d ? here.Z - (knownTouch - MacroProcessor.ShortToolAllowance) : 0d;
            bool reachingKnown = toKnown > want;
            if (reachingKnown)
                want = toKnown;

            bool limitedByTravel = room < want;
            double search = limitedByTravel ? room : want;

            if (!confirmed && AppDialogs.Show(Window.GetWindow(this), string.Format(CultureInfo.CurrentCulture,
                    "Probe straight down from here to find the top of the {0}?" + Environment.NewLine + Environment.NewLine +
                    "It will search up to {1:0.#} mm down at the probe's own feeds{5}. Position it roughly over the target first - X and Y are not changed." +
                    Environment.NewLine + Environment.NewLine +
                    "On a successful touch it records:" + Environment.NewLine +
                    "  target surface = the probed height" + Environment.NewLine +
                    "  tool-length baseline" + Environment.NewLine +
                    "  G59.3 = X {2:0.0##}  Y {3:0.0##}  Z {4:0.0##} (top of travel, so any tool clears)" + Environment.NewLine + Environment.NewLine +
                    "Nothing is recorded if the probe does not touch.",
                    usingPlate ? "touch plate" : "toolsetter", search, here.X, here.Y, zTop,
                    limitedByTravel
                        ? string.Format(CultureInfo.CurrentCulture,
                            " - all the travel left below Z {0:0.0##}, which is less than the {1:0.#} mm it would otherwise search",
                            here.Z, want)
                        : reachingKnown
                        ? string.Format(CultureInfo.CurrentCulture,
                            " - to {0:0.#} mm below where the target was last touched", MacroProcessor.ShortToolAllowance)
                        : string.Format(CultureInfo.CurrentCulture, " ({0}'s Max search distance)", p.Name)),
                    "Probe the target", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;

            bool probeInSpindle = !usingPlate && chkTloRef3dProbe.IsChecked == true;
            string searchF = p.ProbeFeedRate.ToInvariantString("0.0##"), latchF = p.LatchFeedRate.ToInvariantString("0.0##");

            var b = new StringBuilder();
            b.AppendLine("(Machine Setup - probe the tool-length target from the current position)");
            // No G59.3 in the prereqs, deliberately: this is the probe that DEFINES it. G30 is not needed
            // either - nothing here goes to a park.
            b.AppendLine("(PREREQ, connected, homed, noalarm)");
            b.AppendLine("G21 G90 G94 G17");
            b.AppendLine("G49");
            b.AppendLine(string.Format(GrblCommand.ProbeSelect, (usingPlate || probeInSpindle) ? 0 : 1));
            b.AppendLine("G91");
            b.AppendLine(string.Format("G38.2 Z-{0} F{1}", search.ToInvariantString("0.0##"), searchF));
            b.AppendLine("G0 Z2");
            // 3 = the 2 mm lift plus 1. Longer runs a low target past the Z soft limit: Alarm:2, 2026-12-28.
            b.AppendLine(string.Format("G38.2 Z-3 F{0}", latchF));
            // No #<_probe_z> = #5063 here any more: nothing read it once the print stopped carrying a value,
            // and leaving a named parameter set on the controller is a hazard rather than a free diagnostic -
            // a later reader cannot tell this program's leftover from its own fresh probe.
            b.AppendLine("G0 Z10");
            b.AppendLine("G90");
            b.AppendLine(string.Format(GrblCommand.ProbeSelect, 0));
            // A MARKER, NOT A VALUE. This used to print "TLOREF_Z=<#5063>", which is a WORK Z - and after
            // the baseline started being stored from the PRB machine Z, the console showed 65.471 on one
            // line and "machine Z -50.002" on the next. Two numbers under one name, one of them wrong, and
            // the wrong one printed first and looked like the measurement.
            //
            // This program cannot print the machine Z: it never selects a coordinate system (deliberately -
            // that is what stopped it leaving G59.3 active), so converting #5063 would need the ACTIVE
            // system's offset, which means indexing a parameter by #5220 and a streamed program cannot
            // branch. The sender already has the right number from the PRB report and now says it, so the
            // Z is not lost from the log - only the misleading copy of it is.
            //
            // Flat parentheses, no nesting: a NESTED paren silently kills a grblHAL PRINT comment, which is
            // how tlo.macro's touch-plate TLO03 print stayed dead in exactly the branch that was failing.
            b.AppendLine("(PRINT, TLOREF_DONE)");
            // Only reached when the probe touched - an alarm ends the program above this line.
            MacroProcessor.EmitWcsWrite(l => b.AppendLine(l), string.Format(CultureInfo.InvariantCulture,
                "G10 L2 P9 X{0:0.0###} Y{1:0.0###} Z{2:0.0###}", here.X, here.Y, zTop));

            bool reachedPrint = false;
            PropertyChangedEventHandler zHandler = (s2, pe) =>
            {
                if (pe.PropertyName != nameof(GrblViewModel.Message) || string.IsNullOrEmpty(model.Message))
                    return;
                if (rxTloRefDone.IsMatch(model.Message))
                    reachedPrint = true;
            };
            model.PropertyChanged += zHandler;

            bool started = false;
            PropertyChangedEventHandler doneHandler = null;
            doneHandler = (s2, pe) =>
            {
                if (pe.PropertyName != nameof(GrblViewModel.StreamingState))
                    return;
                if (!started) { started = true; return; }

                var st = model.StreamingState;
                if (st != StreamingState.Idle && st != StreamingState.NoFile && st != StreamingState.Stop)
                    return;

                model.PropertyChanged -= doneHandler;
                model.PropertyChanged -= zHandler;

                bool alarmed = model.GrblState.State == GrblStates.Alarm;
                if (alarmed || !reachedPrint || !model.IsProbeSuccess)
                {
                    model.Message = "Probe did not touch - nothing recorded.";
                    return;
                }

                // The MACHINE Z of the touch, from the controller's own PRB report, not arithmetic on the
                // work position - the same reasoning the surface button already used for reading Z.
                //
                // BOTH of these now, and that is the fix. TloRefBaseline used to be stored from the value in
                // the old TLOREF_Z print, which was #5063 - the probe result expressed in whatever WCS
                // happened to be ACTIVE. EmitTloSeekDepth subtracts this baseline from G59.3's MACHINE Z
                // offset, so a work Z here is not a small error, it is a different quantity. That print
                // carries no value at all now, for the same reason.
                //
                // Measured on the simulator 2026-10-26: a probe at machine Z -50.002, under G54 with a WCO Z
                // of -115.473, stored 65.471. A POSITIVE baseline drives EmitTloSeekDepth's depth negative,
                // into its own "depth <= 0" refusal, so it emitted nothing and tlo.macro fell back to the 90
                // literal - the very number that threw ALARM:5 against this plate and started all of this.
                // It fails safe, which is the clamp doing its job, but the derived seek is then silently OFF
                // and nothing on screen says so.
                //
                // Why it ever worked: the probe used to run with G59.3 SELECTED and a G59.3 Z offset of 0,
                // where the work Z and the machine Z are the same number. Moving this program to G53 moves
                // (correct in itself - it stopped leaving G59.3 active) left the READ in an arbitrary frame.
                // The print is still the success signal; it is no longer the stored value.
                double fixtureRef = AppConfig.Settings.Base.FixtureTloReference;
                if (fixtureRef == 0d)
                    fixtureRef = AppConfig.Settings.Base.TloRefBaseline;   // read BEFORE it is replaced below
                bool moved = TloReferenceMoved(fixtureRef, model.ProbePosition.Z);

                AppConfig.Settings.Base.TloSurfaceZ = model.ProbePosition.Z;
                AppConfig.Settings.Base.TloRefBaseline = model.ProbePosition.Z;
                AppConfig.Settings.Base.FixtureTloReference = moved ? model.ProbePosition.Z : fixtureRef;
                AppConfig.Settings.Save();

                // A REFERENCE THAT MOVED INVALIDATES EVERY FIXTURE (more than TloReferenceMovedMm; a repeat
                // reading of the same surface does not - 0.045 mm once cost a re-test of all of them,
                // 2026-12-29). A fixture's position is a machine
                // coordinate captured against the bed as it was that day; re-probing the tool-length
                // reference is what happens when that bed has changed - a new spoilboard, a resurfaced
                // one, the table itself moved. The fixtures cannot have survived it, and nothing else
                // tells them so.
                //
                // Measured 2026-10-31: the T-slot bed came off the Mega V and the spoilboard went
                // straight onto the plywood top. Setup was redone, and the first fence tested afterwards
                // probed from its old Z of -99.001 down to -111.001, touched nothing and raised Alarm:5.
                // The page had gone on showing that fence as validated the whole time.
                //
                // THIS IS NOT COSMETIC: PositionValidated is what Start Job filters its fixture list on,
                // and what the offset flyout, AutoSquare and the stepper calibration wizards require. So
                // a stale fence stops being offered for a job until it has been re-taught and re-tested,
                // which is the point - it is a number from a bed that no longer exists.
                //
                // Cleared rather than deleted: the coordinates stay, so Test position still has somewhere
                // to start from and re-teaching is a correction rather than a re-entry from nothing.
                int invalidated = 0;
                foreach (var fx in Fixtures.Items)
                    if (moved && fx.PositionValidated)
                    {
                        fx.PositionValidated = false;
                        invalidated++;
                    }
                if (invalidated > 0)
                {
                    Fixtures.Save();
                    DebugLog.Write("run", string.Format("tool-length reference re-taught - {0} fixture position(s) marked unvalidated", invalidated));
                }
                DebugLog.Write("run", string.Format(CultureInfo.InvariantCulture,
                    "tool-length reference Z{0:0.0##}, fixtures' reference was Z{1:0.0##} - {2}", model.ProbePosition.Z, fixtureRef, moved ? "moved" : "unchanged, fixtures kept"));

                UpdateTloRefValueDisplay();
                UpdateReferencePositions();
                RefreshStoredPositionsAfterWrite();
                RefreshStepColors();
                model.Message = string.Format(
                    "Target surface, tool-length baseline and G59.3 all set from one probe: machine Z {0:0.0##} mm."
                    + (invalidated > 0
                        ? string.Format("  {0} fixture position(s) now need re-teaching - they were taught against the previous surface.", invalidated)
                        : string.Empty),
                    model.ProbePosition.Z);
            };
            model.PropertyChanged += doneHandler;

            // confirm: !confirmed - see PlaceG30. The guided step has already committed the operator.
            if (!MacroProcessor.Run(model, "Probe the target", b.ToString(), !confirmed, onDone: onDone))
            {
                model.PropertyChanged -= doneHandler;
                model.PropertyChanged -= zHandler;
                onDone?.Invoke(false);
            }
        }


        private const double TloReferenceMovedMm = 1d;

        /// <summary>
        /// Has the tool-length reference moved enough that fixture positions can no longer be trusted?
        /// An unknown previous reading (machine Z is negative; 0 = never captured) counts as moved.
        /// </summary>
        internal static bool TloReferenceMoved(double before, double now)
        {
            return !(before < 0d) || !(Math.Abs(now - before) <= TloReferenceMovedMm);
        }

        /// <summary>
        /// How far the tool-length probe should search downward from the G59.3 origin, or 0 to say "cannot
        /// work it out - use the caller's own default".
        ///
        /// search = (G59.3 origin Z) - (surface Z - MacroProcessor.ShortToolAllowance), envelope-clamped.
        ///
        /// IDENTICAL IN SHAPE TO MacroProcessor.EmitTloSeekDepth, and sharing its constants, because it is
        /// the same probe against the same plate - only the emitter differs. Read that method's remarks for
        /// why the allowance and the clamp are the safety property rather than the depth.
        ///
        /// WHAT THIS USED TO SAY, AND WHY IT WAS WRONG BY 2026-10-27. It described the stored Z as a FLOOR -
        /// the spoilboard the plate stands on - and computed "surface - 2 mm standoff" so the probe could
        /// travel to just above it and no further: a long enough tool touches the target first, a too-short
        /// tool runs out of travel in air and alarms. Coherent, tool-agnostic, and correct FOR THAT MEANING.
        ///
        /// But the field's meaning was deliberately migrated (see UpdateReferencePositions) to "the top of
        /// whatever measures tool length - the surface the probe actually touches", i.e. the machine Z at
        /// which the REFERENCE TOOL triggers. The same number TloRefBaseline holds. This arithmetic was
        /// never updated, and subtracting a standoff from a trigger Z puts the seek 2 mm SHORT of the
        /// trigger - so the probe refuses in mid-air, every time, for the very tool that recorded it.
        ///
        /// It stayed latent only because the stored value was still a floor-era number; the first button to
        /// write a trigger Z made it live. A stale COMMENT is not harmless when the arithmetic it justifies
        /// outlives the meaning of its input.
        ///
        /// So the allowance replaces the standoff and its sign flips: the seek now goes PAST the recorded
        /// trigger, far enough to find a tool up to the allowance shorter. A miss therefore bottoms out that
        /// far past the reference tool's trigger point rather than stopping short of it - bounded descent
        /// instead of guaranteed refusal, which is the trade EmitTloSeekDepth already made.
        /// </summary>
        internal static double ComputeTloSearchDistance(ProbeDefinition p)
        {
            if (p == null)
                return 0d;

            double surface = AppConfig.Settings.Base.TloSurfaceZ;
            if (surface == 0d)
                return 0d;                       // never captured - see the remarks

            var cs = GrblWorkParameters.GetCoordinateSystem("G59.3");
            if (cs == null || cs.Values.Length < 3 || double.IsNaN(cs.Values[2]))
                return 0d;

            double originZ = cs.Values[2];

            // PAST the recorded trigger by the allowance, not short of it by a standoff - see the remarks.
            // This is MacroProcessor.EmitTloSeekDepth's arithmetic, using its constant, so the two cannot
            // disagree about how deep a missed trigger is allowed to go.
            double search = originZ - (surface - MacroProcessor.ShortToolAllowance);

            // Backwards means the G59.3 origin is at or below the surface, which is not a search-distance
            // problem - it is a G59.3 that has been set wrong. Say nothing and let the literal apply.
            if (search <= 0d)
                return 0d;

            // REFUSE rather than guess when the envelope is unknown, exactly as EmitTloSeekDepth does: the
            // clamp is the safety property here, so an unclamped descent must not be the fallback. 0 sends
            // the caller to its own conservative literal.
            double travel = GrblSettings.GetDouble(GrblSetting.MaxTravelBase + 2);
            if (double.IsNaN(travel) || travel <= 0d)
                return 0d;

            // Never into the last few mm of travel. origin is negative, travel positive, so this is the
            // distance from the start point down to the margin above the floor.
            double available = originZ + travel - MacroProcessor.EnvelopeMargin;
            if (available <= 0d)
                return 0d;
            if (search > available)
                search = available;

            return search;
        }

        /// <summary>
        /// Re-read $# and repaint. The stored positions live in the controller, so the display is only as
        /// current as the last query - without this the row still says "not set" straight after setting it,
        /// which reads as the button having done nothing.
        /// </summary>
        private void RefreshStoredPositionsAfterWrite()
        {
            GrblWorkParameters.Get(model);
            UpdateReferencePositions();
        }

        /// <summary>
        /// A row in the tool-length probe picker: a probe definition the operator has already described,
        /// labelled the way they would recognise it rather than by type alone.
        /// </summary>
        private class TloProbeChoice
        {
            public string Name { get; set; }
            public string Label { get; set; }
        }

        /// <summary>
        /// Fill the picker from the probes actually defined. Only a toolsetter or a touch plate can do this
        /// job - a 3D probe measures the WORK, not the tool in the spindle, and an edge finder has no Z at
        /// all - so offering either would be offering a choice that cannot work.
        /// </summary>
        private void LoadTloProbeChoices()
        {
            if (cbxTloProbe == null)
                return;

            // The Name already carries the type (Renumber derives it from TypeName), so it reads as
            // "Touch plate (corner)" on its own - no need to append the type a second time.
            //
            // A corner plate gets told what choosing it MEANS, though. This picker only ever asks one
            // question - which of these measures tool length - and the answer for a corner plate is "that
            // one, turned over". Said on every corner-plate row rather than only the selected one, so it
            // reads as a property of the choice while the list is open, which is when it is useful.
            //
            // Label only. Name is what gets stored (SelectedValuePath), so the two must not be conflated -
            // decorating the stored value would break the lookup the moment the wording changed.
            var choices = ProbeDefinitions.Items
                .Where(p => p.ProbeType == ProbeType.ToolSetter || p.ProbeType == ProbeType.TouchPlate)
                .Select(p => new TloProbeChoice
                {
                    Name = p.Name,
                    Label = p.Name + (p.ProbeType == ProbeType.TouchPlate && p.CanProbeCorner
                                        ? "  -  used upside down"
                                        : string.Empty)
                })
                .ToList();

            bool wasLoading = _loading;
            _loading = true;
            cbxTloProbe.ItemsSource = choices;

            // Keep the stored choice if it still resolves; otherwise fall back the same way the TLO step
            // itself does, rather than leaving the box blank and the setting naming a probe that is gone.
            string want = AppConfig.Settings.Base.TloProbeName;
            var sel = choices.FirstOrDefault(c => c.Name == want)
                      ?? choices.FirstOrDefault(c => c.Name.StartsWith("Tool setter", StringComparison.OrdinalIgnoreCase))
                      ?? choices.FirstOrDefault();
            cbxTloProbe.SelectedValue = sel?.Name;
            _loading = wasLoading;

            UpdateTloTargetAdvice();
        }

        private void TloApproach_ValueChanged(object sender, EventArgs e)
        {
            double value = Math.Max(0d, Math.Min(fldTloApproach.Value, 200d));
            if (value == AppConfig.Settings.Base.TloApproachClearance)
                return;

            AppConfig.Settings.Base.TloApproachClearance = value;
            AppConfig.Settings.Save();
        }

        private void TloProbe_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading)
                return;

            AppConfig.Settings.Base.TloProbeName = (cbxTloProbe.SelectedValue as string) ?? string.Empty;
            UpdateTloTargetAdvice();
            UpdateTloRefControls();
            // The rows below depend on this answer too - whether the surface row applies at all, and how
            // the remaining steps are numbered. Without this they were only re-evaluated on tab
            // activation, so choosing a plate left the surface row hidden until you left and came back.
            UpdateReferencePositions();
        }

        // ---- $65 bit 3, "Auto select toolsetter" -------------------------------------------------------
        //
        // grblHAL re-routes any G38.2 starting within TOOLSETTER_RADIUS (5 mm) of G59.3 to the toolsetter
        // INPUT when this bit is set - whatever input the program just selected with G65 P5. That is a
        // convenience for a dedicated toolsetter and a guaranteed crash for a touch plate, which sits at
        // that very position and is wired to the MAIN input along with every other plate and the 3D probe.
        // The probe then cannot trigger, so the tool does not stop at the plate, it is driven into it.
        //
        // Which means the setting is not an independent preference: it follows from what the operator has
        // said is at G59.3, and step 5 is where they say it. It is an OUTPUT of this page.
        private const int ToolsetterAutoSelectBit = 8;

        /// <summary>
        /// What $65 bit 3 SHOULD be, given the chosen tool-length probe - or null when there is nothing to
        /// say (no probe chosen). True for a toolsetter, false for a touch plate.
        /// </summary>
        private static bool? WantToolsetterAutoSelect()
        {
            var p = ProbeDefinitions.TloTarget;
            if (p == null)
                return null;
            if (p.ProbeType == ProbeType.ToolSetter)
                return true;
            if (p.ProbeType == ProbeType.TouchPlate)
                return false;
            return null;
        }

        /// <summary>
        /// The current $65, or -1 when it could not be read. -1 is NOT "the bit is clear": firmware that
        /// predates this setting has no auto-select behaviour at all, and a lookup can also simply miss on
        /// a live machine. Either way the honest answer is "unknown", and callers must not turn that into
        /// a reassurance - the one thing a guard like this must never do is fail open while looking green.
        /// </summary>
        private static int ReadProbingFlags()
        {
            return GrblSettings.GetInteger(grblHALSetting.ProbingFlags);
        }

        /// <summary>
        /// True when the setting actively contradicts the chosen probe - a touch plate at G59.3 with
        /// auto-select ON, which is the combination that crashes. Unknown ($65 unreadable) is not a
        /// conflict: there is nothing to act on and refusing would block a machine whose firmware has no
        /// such feature.
        /// </summary>
        private static bool ToolsetterAutoSelectConflicts()
        {
            bool? want = WantToolsetterAutoSelect();
            int flags = ReadProbingFlags();
            if (want == null || flags < 0)
                return false;
            bool isSet = (flags & ToolsetterAutoSelectBit) != 0;
            return isSet && want == false;
        }

        /// <summary>Write $65 with bit 3 forced to <paramref name="on"/>, leaving every other bit alone.</summary>
        private bool ApplyToolsetterAutoSelect(bool on)
        {
            int flags = ReadProbingFlags();
            if (flags < 0)
                return false;

            int wanted = on ? (flags | ToolsetterAutoSelectBit) : (flags & ~ToolsetterAutoSelectBit);
            if (wanted == flags)
                return true;

            // Read-modify-write on the whole bitfield: the other bits are the operator's (feed override,
            // soft limits during probing, probe protection) and none of them are ours to change.
            Comms.com.WriteCommand(string.Format(CultureInfo.InvariantCulture, "${0}={1}", (int)grblHALSetting.ProbingFlags, wanted));
            // Re-read so the row below reflects what the controller now holds rather than what we asked for.
            GrblSettings.Load();
            UpdateTloRefControls();
            return true;
        }

        /// <summary>
        /// Say what $65 bit 3 is and what the chosen probe needs it to be. Visible rather than silent,
        /// because this is a controller setting the operator may well have set deliberately - the page
        /// states the consequence and offers the change; it does not reach in behind them.
        /// </summary>
        private void UpdateProbingFlagsRow()
        {
            if (txtProbingFlags == null)
                return;

            bool? want = WantToolsetterAutoSelect();
            int flags = ReadProbingFlags();

            if (want == null)
            {
                txtProbingFlags.Text = string.Empty;
                btnFixProbingFlags.Visibility = Visibility.Collapsed;
                return;
            }

            // The label says what the CHOSEN PROBE needs, not what the current state happens to be - so it
            // reads the same whether or not the setting already agrees, and the operator can see what the
            // right answer is rather than inferring it from a button that only appears when something is
            // wrong. Disabled when there is nothing to do; visible either way.
            btnFixProbingFlags.Visibility = Visibility.Visible;
            btnFixProbingFlags.Content = want.Value ? "Turn it on" : "Turn it off";

            if (flags < 0)
            {
                // Unknown, said as unknown. See ReadProbingFlags. Nothing to act on either - a
                // read-modify-write needs the value we could not read.
                txtProbingFlags.Text = "Probe input: could not read $65, so whether the controller auto-selects the toolsetter is unknown.";
                btnFixProbingFlags.IsEnabled = false;
                btnFixProbingFlags.ToolTip = "$65 could not be read from the controller.";
                return;
            }

            bool isSet = (flags & ToolsetterAutoSelectBit) != 0;
            btnFixProbingFlags.IsEnabled = isSet != want.Value;

            if (isSet == want.Value)
            {
                txtProbingFlags.Text = want.Value
                    ? "Probe input: $65 auto-selects the toolsetter near G59.3, which is right for a toolsetter."
                    : "Probe input: $65 leaves the probe input alone, which is right for a touch plate.";
                btnFixProbingFlags.ToolTip = "Already set correctly for the probe chosen above.";
                return;
            }

            txtProbingFlags.Text = want.Value
                ? "Probe input: $65 does NOT auto-select the toolsetter near G59.3. With a dedicated toolsetter that is usually wanted."
                : "Probe input: $65 auto-selects the TOOLSETTER input near G59.3 - but a touch plate is on the main input, so the probe would never trigger and the tool would be driven into the plate.";
            btnFixProbingFlags.ToolTip = "Change bit 3 of $65 on the controller, leaving its other bits alone.";
        }

        private void FixToolsetterAutoSelect_Click(object sender, RoutedEventArgs e)
        {
            bool? want = WantToolsetterAutoSelect();
            if (want == null)
                return;

            if (!ApplyToolsetterAutoSelect(want.Value))
                AppDialogs.Show(Window.GetWindow(this),
                    "Could not read $65 from the controller, so it was not changed.",
                    "Probing options", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        /// <summary>The probe definition chosen for tool length, or null if the choice no longer resolves.</summary>
        private static ProbeDefinition SelectedTloProbe()
        {
            string name = AppConfig.Settings.Base.TloProbeName;
            return string.IsNullOrEmpty(name) ? null : ProbeDefinitions.Items.FirstOrDefault(p => p.Name == name);
        }

        /// <summary>
        /// The advice that depends on WHICH probe was chosen. A puck is bolted down and needs nothing said.
        /// A plate is a loose object, and a loose object at the tool-length position is the one mistake here
        /// that does not announce itself: put it back a few tenths out and every tool is a few tenths out
        /// with it, in the finished part, with nothing on screen to say so.
        /// </summary>
        private void UpdateTloTargetAdvice()
        {
            if (brdTloFixedWarn == null)
                return;

            var p = SelectedTloProbe();
            if (p == null || p.ProbeType != ProbeType.TouchPlate)
            {
                brdTloFixedWarn.Visibility = Visibility.Collapsed;
                UpdateProbingFlagsRow();
                return;
            }

            UpdateProbingFlagsRow();

            brdTloFixedWarn.Visibility = Visibility.Visible;
            txtTloFixedWarn.Text =
                "Give this plate a home it cannot miss. Tool length is worked out by comparing today's probe against the stored " +
                "baseline, so the plate has to sit in exactly the same place every time - a few tenths out and every tool is a few " +
                "tenths out with it, with nothing on screen to say so.\r\n\r\n" +
                "A shallow pocket cut into the spoilboard that the plate drops into is the usual answer: it registers the plate in " +
                "X and Y by itself, and you can see at a glance whether it is seated." +
                (p.CanProbeCorner
                    // Only worth saying for the plate that has lips. On a flat plate there is nothing to avoid.
                    ? "\r\n\r\nThis is a corner plate, so upside down its lips point up - probe in the middle, clear of them."
                    : string.Empty);
        }

        private void ProbeAdd_Click(object sender, RoutedEventArgs e)
        {
            var def = new ProbeDefinition();
            var dlg = new ProbeDefinitionEditDialog(def) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true)
            {
                ProbeDefinitions.Items.Add(def);
                ProbeDefinitions.Renumber(ProbeDefinitions.Items);   // names derive from type + count
                ProbeDefinitions.Save();
                grdProbes.SelectedItem = def;
                RefreshStepColors();
            }
        }

        private void ProbeEdit_Click(object sender, RoutedEventArgs e)
        {
            EditSelectedProbe();
        }

        // Edit a clone and copy back on OK so Cancel reverts.
        private void EditSelectedProbe()
        {
            var sel = grdProbes.SelectedItem as ProbeDefinition;
            if (sel == null)
                return;

            var edit = sel.Clone();
            var dlg = new ProbeDefinitionEditDialog(edit) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true)
            {
                sel.CopyFrom(edit);
                ProbeDefinitions.Renumber(ProbeDefinitions.Items);   // type may have changed
                ProbeDefinitions.Save();
                grdProbes.Items.Refresh();
                RefreshStepColors();
            }
        }

        private void ProbeDelete_Click(object sender, RoutedEventArgs e)
        {
            var sel = grdProbes.SelectedItem as ProbeDefinition;
            if (sel != null && AppDialogs.Show(string.Format("Delete probe \"{0}\"?", sel.Name), "Probe definitions",
                                               MessageBoxButton.YesNo, MessageBoxImage.Question, id: "probe.delete") == MessageBoxResult.Yes)
            {
                ProbeDefinitions.Items.Remove(sel);
                ProbeDefinitions.Renumber(ProbeDefinitions.Items);
                ProbeDefinitions.Save();
                RefreshStepColors();
            }
        }

        // The user's own named fixtures (Kind is a fixed, code-defined choice - see FixtureKind - not itself
        // user-addable). Not gated (optional) - no RefreshStepColors calls.
        // ---- Step 6: fixture definitions (hosted inline) ----

        private void Fixtures_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool sel = grdFixtures.SelectedItem is Fixture;
            btnFixtureEdit.IsEnabled = btnFixtureDelete.IsEnabled = sel;
        }

        private void Fixtures_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (grdFixtures.SelectedItem is Fixture)
                EditSelectedFixture();
        }

        private void FixtureAdd_Click(object sender, RoutedEventArgs e)
        {
            var def = new Fixture();
            var dlg = new FixtureEditDialog(def, model) { Owner = Window.GetWindow(this) };
            // Non-modal (Show, not ShowDialog) - Set/Test position needs the main window's jog pad and
            // keyboard jogging reachable while this is open, which a modal dialog blocks entirely. The
            // ShowDialog()-return-value idiom becomes a Closed handler instead.
            dlg.Closed += (s, ev) =>
            {
                if (dlg.Saved)
                {
                    Fixtures.Items.Add(def);
                    Fixtures.Save();
                    grdFixtures.SelectedItem = def;
                }
            };
            dlg.Show();
        }

        private void FixtureEdit_Click(object sender, RoutedEventArgs e)
        {
            EditSelectedFixture();
        }

        // Edit a clone and copy back on OK so Cancel reverts.
        private void EditSelectedFixture()
        {
            var sel = grdFixtures.SelectedItem as Fixture;
            if (sel == null)
                return;

            var edit = sel.Clone();
            var dlg = new FixtureEditDialog(edit, model) { Owner = Window.GetWindow(this) };
            // Non-modal - see FixtureAdd_Click's own comment.
            dlg.Closed += (s, ev) =>
            {
                if (dlg.Saved)
                {
                    sel.CopyFrom(edit);
                    Fixtures.Save();
                    grdFixtures.Items.Refresh();
                }
            };
            dlg.Show();
        }

        private void FixtureDelete_Click(object sender, RoutedEventArgs e)
        {
            var sel = grdFixtures.SelectedItem as Fixture;
            if (sel != null && AppDialogs.Show(string.Format("Delete fixture \"{0}\"?", sel.Name), "Fixture definitions",
                                               MessageBoxButton.YesNo, MessageBoxImage.Question, id: "fixture.delete") == MessageBoxResult.Yes)
            {
                Fixtures.Items.Remove(sel);
                Fixtures.Save();
            }
        }

        // ---- Step 7: controller macros status ----

        private void Steps_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Refresh macro status when the macros step is shown (it queries the controller filesystem).
            // Deferred: GetStatus pumps the dispatcher, which throws if run during the layout pass that
            // generated this nested TabControl's items.
            if (e.OriginalSource == tabSteps && tabSteps.SelectedItem == tabStepMacros)
                Dispatcher.BeginInvoke((System.Action)RefreshMacroStatus, System.Windows.Threading.DispatcherPriority.Background);
        }

        private void RefreshMacroStatus()
        {
            if (grdMacros == null)
                return;

            var rows = AtcMacros.GetStatus(model);
            _macroStatus = rows;
            grdMacros.ItemsSource = rows;
            btnInstallMacros.Visibility = rows.Any(r => r.State != AtcMacros.MacroState.Installed)
                ? Visibility.Visible : Visibility.Collapsed;
            RefreshStepColors();
        }

        private void RefreshMacros_Click(object sender, RoutedEventArgs e)
        {
            RefreshMacroStatus();
        }

        // Install/update the controller-side macros - delegates to the SD Card view's proven path, then refresh.
        private void InstallMacros_Click(object sender, RoutedEventArgs e)
        {
            // SDCardView.Instance is set in that view's CONSTRUCTOR. It used to be constructed at app startup
            // with every other tab, so it was always there; since the SD Card view moved off the tab bar into
            // a menu-hosted window (2026-08-03) it is not constructed until the operator actually opens that
            // window - so this refused with "The SD Card view is not available." purely because they had never
            // visited it. Same class as the getTab(ViewType.X)-returns-null trap the menu-hosting change
            // introduced elsewhere.
            // Constructing one here is enough and is safe: the ctor only does InitializeComponent, sets
            // ctxMenu.DataContext and assigns Instance - no comms, no event wiring. Provisioning explicitly
            // does not need the view REALIZED either; ProvisionAtcMacros says so itself and deliberately reads
            // Grbl.GrblViewModel rather than the view's own (still-null) DataContext.
            var sdCard = SDCardView.Instance ?? new SDCardView();
            sdCard.InstallAtcMacros(Window.GetWindow(this));
            RefreshMacroStatus();
        }

        // Picks up (PRINT, TLOREF_DONE) below. A MARKER, not a value: it says "the program got past its
        // probe", which is all this is needed for - an alarm ends the program before this line. The value
        // itself comes from the PRB report, in machine coordinates.
        //
        // It used to be TLOREF_Z=<number> and that number was a WORK Z, so it disagreed with the stored
        // baseline by whatever the active WCS offset happened to be. Carrying a value here invited reading
        // it as the measurement, twice, on two different days.
        private static readonly System.Text.RegularExpressions.Regex rxTloRefDone =
            new System.Text.RegularExpressions.Regex(@"TLOREF_DONE", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private void UpdateTloRefValueDisplay()
        {
            double v = AppConfig.Settings.Base.TloRefBaseline;

            // The baseline is a MACHINE Z, on a machine whose Z travel runs from 0 downwards, so a real one
            // can only ever be NEGATIVE. A positive value is not a tight number, it is the wrong quantity -
            // a work Z, which is what the writers above stored until 2026-10-26 - and EmitTloSeekDepth will
            // refuse it and leave tlo.macro on its own 90 literal.
            //
            // That refusal is correct and completely invisible, which is the part worth fixing here:
            // "Baseline: 65.471 mm" reads like a measurement that works. An unusable stored value has to
            // survive to the screen as unusable.
            //
            // A good one says it is DONE, not just what it is. Guided setup stores it with the same touch
            // that teaches G59.3, and a bare number beside a "Reference TLO" button reads as a step still to do.
            txtTloRefValue.Text = v == 0d ? "Tool length reference not set yet. Guided setup above sets it."
                                : v > 0d  ? string.Format("Tool length reference {0:0.0##} mm can't be used (work Z, not machine Z). Run Guided setup again.", v)
                                          : string.Format("\u2713 Tool length reference is set: {0:0.0##} mm", v);
            txtTloRefValue.Foreground = v < 0d ? StepGreen : StepRed;
            btnReferenceTlo.Content = v < 0d ? "Reference TLO again" : "Reference TLO";
            UpdateTloRefControls();
        }

        /// <summary>
        /// The "3D probe is in the spindle now" question only makes sense against a PUCK - it chooses between
        /// the toolsetter input and the main one. A touch plate is always the main input, so on a machine
        /// with no toolsetter defined the checkbox is hidden rather than left sitting there inviting an
        /// answer that changes nothing.
        /// </summary>
        private void UpdateTloRefControls()
        {
            if (chkTloRef3dProbe == null)
                return;

            // Which probe will actually be used - the operator's choice if they made one, else the same
            // fallback ReferenceTlo_Click applies. Read it the same way, so the tooltip and the button
            // cannot describe different probes.
            var chosen = SelectedTloProbe()
                         ?? ProbeDefinitions.Items.FirstOrDefault(x => x.ProbeType == ProbeType.ToolSetter)
                         ?? ProbeDefinitions.Items.FirstOrDefault(x => x.ProbeType == ProbeType.TouchPlate);

            bool isSetter = chosen != null && chosen.ProbeType == ProbeType.ToolSetter;
            chkTloRef3dProbe.Visibility = isSetter ? Visibility.Visible : Visibility.Collapsed;

            if (btnReferenceTlo != null)
            {
                btnReferenceTlo.IsEnabled = chosen != null;
                btnReferenceTlo.ToolTip = chosen == null
                    ? "Define a tool setter or a touch plate above first."
                    : string.Format(isSetter
                        ? "Probe the toolsetter ({0}) at G59.3 and store the result as this machine's tool-length baseline."
                        : "Probe the touch plate ({0}) at G59.3 and store the result as this machine's tool-length baseline.",
                        chosen.Name);
            }
        }

        // Machine-wide TLO baseline (see the XAML comment on this section) - probes the puck exactly like
        // tc.macro's own non-T8 (rigid tool, toolsetter input) branch, or its T8 (self-triggering 3D probe,
        // main input) branch when the checkbox says a 3D probe is what's actually mounted right now - then
        // stores the RAW machine-Z touch point as the baseline every job will load into #<_tlo_ref> at its own
        // start. Uses the "Tool setter" probe definition's own feeds, not tc.macro's hardcoded F500/F25,
        // matching every other probe move already threaded through a ProbeDefinition in this app.
        private void ReferenceTlo_Click(object sender, RoutedEventArgs e)
        {
            if (model == null)
                return;

            // A toolsetter if there is one, otherwise the touch plate. Not a refusal: a machine with no
            // toolsetter is the common hobby case, and the rest of the app already expects it - tc.macro and
            // tlo.macro carry a touch-plate mode (#<_tc_touchplate>, set from GrblInfo.HasToolSetter) whose
            // whole premise is a fixed plate block sitting where the puck would be. This step was the one
            // place that still insisted on a puck, so the baseline those macros need could not be taken.
            //
            // ANY touch plate qualifies, corner-capable or not: this is a straight-down Z touch, which is
            // the one thing a flat plate is for.
            // The operator's own answer first - step 5 asks which probe sits at G59.3, and a machine can
            // hold a toolsetter AND plates, all of which could do this. Falling back only when they have
            // not said, which is what this did before the question existed.
            var p = SelectedTloProbe()
                    ?? ProbeDefinitions.Items.FirstOrDefault(x => x.ProbeType == ProbeType.ToolSetter)
                    ?? ProbeDefinitions.Items.FirstOrDefault(x => x.ProbeType == ProbeType.TouchPlate);
            if (p == null)
            {
                AppDialogs.Show(Window.GetWindow(this), "Define a tool setter or a touch plate first (above).", "Reference TLO", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool usingPlate = p.ProbeType == ProbeType.TouchPlate;

            // The firmware has the last word on which probe input is used, and with $65 bit 3 set it will
            // overrule the G65 P5 Q0 below: any G38.2 starting within 5 mm of G59.3 is re-routed to the
            // TOOLSETTER input. The plate is not on that input, so the probe cannot trigger and the tool is
            // driven into it. Refuse rather than start - and offer the one-line fix, since the correct value
            // is not a matter of opinion once the operator has said a plate is what is at G59.3.
            if (ToolsetterAutoSelectConflicts())
            {
                if (AppDialogs.Show(Window.GetWindow(this),
                        "This would drive the tool into the plate.\r\n\r\n" +
                        "$65 has \"Auto select toolsetter\" switched on, so the controller re-routes any probe starting near G59.3 to the toolsetter input - whatever this program asks for. " +
                        "Your touch plate is wired to the main probe input, so it would never trigger and the probe would not stop at it.\r\n\r\n" +
                        "Turn that option off now and carry on?",
                        "Reference TLO", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.OK) != MessageBoxResult.OK)
                    return;

                if (!ApplyToolsetterAutoSelect(false) || ToolsetterAutoSelectConflicts())
                {
                    AppDialogs.Show(Window.GetWindow(this),
                        "$65 could not be changed, so nothing has been run. Clear bit 3 (value 8) of $65 by hand and try again.",
                        "Reference TLO", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }

            // Where G59.3 actually is, in machine coordinates, read fresh - the program below drives to it
            // with G53 rather than selecting it, so these numbers ARE the move. Refuse rather than move if
            // they cannot be read: an unanswered $# would otherwise become a rapid to 0,0,0.
            GrblWorkParameters.Get(model);
            var g593cs = GrblWorkParameters.GetCoordinateSystem("G59.3");
            if (g593cs == null || g593cs.Values.Length < 3 ||
                double.IsNaN(g593cs.Values[0]) || double.IsNaN(g593cs.Values[1]) || double.IsNaN(g593cs.Values[2]))
            {
                AppDialogs.Show(Window.GetWindow(this),
                    "Could not read where G59.3 is. Set it above first, and make sure the controller has answered.",
                    "Reference TLO", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var g593 = new { X = g593cs.Values[0], Y = g593cs.Values[1], Z = g593cs.Values[2] };

            // The plate is a loose object, and the baseline is only worth anything if every later
            // tool-length probe finds it in the SAME place - tlo.macro goes to G59.3 and probes straight
            // down, exactly as this does. Say so before moving, because getting it wrong does not fail, it
            // silently shifts every tool length by however far the plate moved.
            if (usingPlate && AppDialogs.Show(Window.GetWindow(this),
                    "No tool setter is defined, so the baseline will be taken against the touch plate.\r\n\r\n" +
                    "Put the plate where it permanently lives - at the G59.3 position, which is where the tool-length macro will go looking for it every time.\r\n\r\n" +
                    "The machine will move to G59.3 and probe down. Ready?",
                    "Reference TLO", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;

            // Which probe input. A plate has no switch of its own - it closes the circuit through the tool on
            // the MAIN input, the same choice tlo.macro makes in touch-plate mode, so the checkbox below
            // (which only ever asked "rigid tool or self-triggering 3D probe?") does not apply to it.
            bool probeInSpindle = !usingPlate && chkTloRef3dProbe.IsChecked == true;
            string searchF = p.ProbeFeedRate.ToInvariantString("0.0##"), latchF = p.LatchFeedRate.ToInvariantString("0.0##");

            var b = new StringBuilder();
            b.AppendLine(usingPlate ? "(Machine Setup - reference TLO at the touch plate)" : "(Machine Setup - reference TLO at the puck)");
            b.AppendLine("(PREREQ, connected, homed, noalarm, ATC=1, G30, G59.3)");
            b.AppendLine("G21 G90 G94 G17");
            b.AppendLine("G49");
            // LIFT TO THE TOP OF Z BEFORE CROSSING, AND DESCEND ONLY ONCE OVER THE TARGET.
            //
            // This was "G53 G0 Z-5" before the traverse and "G53 G0 Z<g593.Z>" after it. Coming up from a
            // probe that retracts correctly - but arriving from G30, which PlaceG30 parks at Z-5, the
            // machine is already there and crosses the whole table 5 mm below the top, lifting only after
            // it has arrived. The lift after the crossing achieves nothing: anything standing proud - a
            // clamp, a vise, tall stock - is in the path on the way over. Reported on the Mega V,
            // 2026-10-31.
            //
            // Machine zero is the TOP of Z travel, so G53 G0 Z0 is the one height clear for every tool,
            // which is the same reasoning that keeps G59.3's own Z there. Same correction #399 made for
            // Test position: lift to the top of Z, travel in X and Y, descend last.
            b.AppendLine("G53 G0 Z0");
            // MACHINE COORDINATES, not "G59.3 then G0 X0 Y0".
            //
            // This used to SELECT G59.3 to get to it, and never put the operator's own coordinate system
            // back - so running Reference TLO once left G59.3 as the active WCS for everything afterwards.
            // tlo.macro does the same selection but restores the caller's WCS at the end, and its header
            // says in as many words that the restore must not be hardcoded; this inline copy took the
            // selection and left the restore behind.
            //
            // The fix is not to add a restore but to stop selecting anything. Nothing this page does needs
            // a work coordinate system: the approach is a fixed machine position and the probe itself runs
            // in G91, so machine coordinates express all of it, and there is then no state to put back and
            // nothing to get wrong. Resolved in C# because a streamed program cannot branch - an o-word
            // ELSE/ENDIF is dropped by the line pipeline and wedges the controller's o-word engine.
            b.AppendLine(string.Format("G53 G0 X{0} Y{1}", g593.X.ToInvariantString("0.0##"), g593.Y.ToInvariantString("0.0##")));
            b.AppendLine(string.Format("G53 G0 Z{0}", g593.Z.ToInvariantString("0.0##")));
            // Main probe input (Q0) for a plate - it has no switch, it closes the circuit through the tool -
            // or for a self-triggering 3D probe actually in the spindle; else the toolsetter input (Q1) for
            // a rigid/cutting tool pushing the puck's own switch. The same three-way choice tlo.macro's
            // o150 makes, and it has to agree with it: the baseline and the probes later measured against
            // it are subtracted from one another, so they must come off the same input and the same object.
            b.AppendLine(string.Format(GrblCommand.ProbeSelect, (usingPlate || probeInSpindle) ? 0 : 1));
            b.AppendLine("G91");
            // Computed from the surface, the target's height and where G59.3 sits; the literal 90 only
            // applies when one of those is missing. The old constant is too short for a plate low on the
            // table - the case that sent me looking - and needlessly far for a tall puck.
            double search = ComputeTloSearchDistance(p);
            string searchZ = (search > 0d ? search : 90d).ToInvariantString("0.0##");
            b.AppendLine(string.Format("G38.2 Z-{0} F{1}", searchZ, searchF));
            b.AppendLine("G0 Z2");
            // 3 = the 2 mm lift plus 1. Longer runs a low target past the Z soft limit: Alarm:2, 2026-12-28.
            b.AppendLine(string.Format("G38.2 Z-3 F{0}", latchF));
            // No #<_probe_z> = #5063 here any more: nothing read it once the print stopped carrying a value,
            // and leaving a named parameter set on the controller is a hazard rather than a free diagnostic -
            // a later reader cannot tell this program's leftover from its own fresh probe.
            b.AppendLine("G0 Z10");
            b.AppendLine("G90");
            b.AppendLine(string.Format(GrblCommand.ProbeSelect, 0));
            // A MARKER, NOT A VALUE. This used to print "TLOREF_Z=<#5063>", which is a WORK Z - and after
            // the baseline started being stored from the PRB machine Z, the console showed 65.471 on one
            // line and "machine Z -50.002" on the next. Two numbers under one name, one of them wrong, and
            // the wrong one printed first and looked like the measurement.
            //
            // This program cannot print the machine Z: it never selects a coordinate system (deliberately -
            // that is what stopped it leaving G59.3 active), so converting #5063 would need the ACTIVE
            // system's offset, which means indexing a parameter by #5220 and a streamed program cannot
            // branch. The sender already has the right number from the PRB report and now says it, so the
            // Z is not lost from the log - only the misleading copy of it is.
            //
            // Flat parentheses, no nesting: a NESTED paren silently kills a grblHAL PRINT comment, which is
            // how tlo.macro's touch-plate TLO03 print stayed dead in exactly the branch that was failing.
            b.AppendLine("(PRINT, TLOREF_DONE)");
            // Top of travel before the traverse home, then down onto G30 - see the approach above.
            b.AppendLine("G53 G0 Z0");
            b.AppendLine("G53 G0 X#5181 Y#5182");
            b.AppendLine("G53 G0 Z#5183");

            bool reachedPrint = false;
            PropertyChangedEventHandler zHandler = (s, pe) =>
            {
                if (pe.PropertyName != nameof(GrblViewModel.Message) || string.IsNullOrEmpty(model.Message))
                    return;
                if (rxTloRefDone.IsMatch(model.Message))
                    reachedPrint = true;
            };
            model.PropertyChanged += zHandler;

            bool started = false;
            PropertyChangedEventHandler doneHandler = null;
            doneHandler = (s, pe) =>
            {
                if (pe.PropertyName != nameof(GrblViewModel.StreamingState))
                    return;
                if (!started)
                {
                    started = true;
                    return;
                }
                var st = model.StreamingState;
                if (st == StreamingState.Idle || st == StreamingState.NoFile || st == StreamingState.Stop)
                {
                    model.PropertyChanged -= doneHandler;
                    model.PropertyChanged -= zHandler;
                    bool alarmed = model.GrblState.State == GrblStates.Alarm;

                    // The MACHINE Z from the controller's own PRB report - see the long
                    // remark on the other writer of this setting for the whole story. In short: the print is
                    // #5063, which is the probe result in the ACTIVE WCS, and EmitTloSeekDepth consumes this
                    // baseline against G59.3's MACHINE Z. This program drives in G53 and never selects a WCS,
                    // so the frame the print came back in is whatever the operator left active - G54 with a
                    // WCO Z of -115.473 on the run that exposed this, turning a probe at machine -50.002 into
                    // a stored 65.471.
                    //
                    // IsProbeSuccess is required BECAUSE of that change, not as an extra: ProbePosition is
                    // the last PRB the controller reported, so without it a cycle that never touched would
                    // quietly store a STALE touch from an earlier probe. reachedPrint stays as the
                    // "the program really did reach its print" signal.
                    if (!alarmed && reachedPrint && model.IsProbeSuccess)
                    {
                        double touchZ = model.ProbePosition.Z;
                        AppConfig.Settings.Base.TloRefBaseline = touchZ;

                        // AND THE SURFACE, from the same touch. These are two stored numbers for ONE
                        // physical surface, and until 2026-10-27 only ProbeTloTarget_Click refreshed the
                        // surface - so referencing HERE moved the baseline and left the surface on a
                        // previous fixture's value. Measured that day: baseline -123.211 against a surface
                        // still reading -142.671. 19.5 mm apart, describing the same plate top.
                        //
                        // That is not cosmetic, because the surface is the MISS GUARD.
                        // ComputeTloSearchDistance builds the seek as originZ - surface - 2, and that 2 mm
                        // is the only thing between a disconnected plate and the spoilboard. The stale
                        // surface inflated the seek to 140.671 against a plate top at -123.192, so a probe
                        // that failed to trigger would have gone 17.5 mm BELOW the plate instead of
                        // stopping 2 mm above it - while the page said, in as many words, "stopping 2 mm
                        // above the surface if nothing triggers". A guard whose datum can go stale behind
                        // it is not a guard.
                        //
                        // This probe just touched that exact surface, so the two are the same number by
                        // construction now rather than by someone remembering to press both buttons.
                        //
                        // PLATE ONLY, matching the sibling writer: its button lives inside the "Target
                        // surface" row, which UpdateReferencePositions HIDES for a dedicated toolsetter,
                        // so TloSurfaceZ has only ever been a plate concept. Writing it unconditionally
                        // would switch toolsetter machines from the conservative 90 literal to a derived
                        // seek, which is a behaviour change nobody asked for.
                        if (usingPlate)
                            AppConfig.Settings.Base.TloSurfaceZ = touchZ;

                        AppConfig.Settings.Save();

                        UpdateTloRefValueDisplay();
                        // The surface readout and the "searches up to N mm down" line both come off
                        // UpdateReferencePositions, and this handler never called it - so the number that
                        // just changed would have carried on displaying its old value until the page was
                        // rebuilt. RefreshStepColors because a surface going from unset to set completes
                        // a step.
                        UpdateReferencePositions();
                        RefreshStepColors();

                        // SAY THE NUMBER THAT WAS STORED. The program's own TLOREF_Z print is #5063, a WORK
                        // Z, and it is kept only as the "the program reached its print" signal - so after the
                        // frame fix the console shows one number and the config holds another. That is
                        // exactly how this bug stayed invisible: a run printed 65.471, looked like a pass,
                        // and nothing on screen was the value anything downstream would actually use.
                        model.Message = usingPlate
                            ? string.Format("TLO baseline and target surface referenced: machine Z {0:0.0##} mm.", touchZ)
                            : string.Format("TLO baseline referenced: machine Z {0:0.0##} mm.", touchZ);
                    }
                    else
                        model.Message = "Reference TLO failed or alarmed - baseline not changed.";
                }
            };
            model.PropertyChanged += doneHandler;

            if (!MacroProcessor.Run(model, "Reference TLO", b.ToString(), true))
            {
                model.PropertyChanged -= doneHandler;
                model.PropertyChanged -= zHandler;
            }
        }

        // Populate the Apply tooltip on hover with the exact pending changes (old -> new), recomputed live
        // against the current selection and the controller's current values.
        /// <summary>
        /// Say what Apply will actually do, in the order it will do it.
        ///
        /// It commits more than one kind of thing - controller settings, the staged work surface, the
        /// machine identity - and it also leads on to the next unfinished step. "No changes" was a
        /// statement about the SETTINGS alone, on a button doing all of that, so an enabled Apply with
        /// nothing to send read as a fault. Enumerate instead of summarising.
        /// </summary>
        private void btnApply_ToolTipOpening(object sender, ToolTipEventArgs e)
        {
            BuildReview();

            var parts = new List<string>();

            if (Changes.Count > 0)
                parts.Add(string.Format("{0} controller setting{1}:\n{2}",
                    Changes.Count, Changes.Count == 1 ? "" : "s",
                    string.Join("\n", Changes.Select(ch => string.Format("  {0} {1}: {2} → {3}",
                        ch.Setting, ch.Name, ch.OldValue, ch.NewValue)))));

            if (workSurfaceDirty)
                parts.Add("the work surface extents");

            if (MachineIdentityUnsaved())
                parts.Add("the machine, as " + SelectedMachineId());

            if (parts.Count > 0)
            {
                btnApply.ToolTip = "Apply writes " + string.Join(", and ", parts);
                return;
            }

            int nextStep = NextIncompleteStepByColour();
            btnApply.ToolTip = nextStep != 0
                ? "Nothing to write. Apply goes on to step " + nextStep + " - " + StepName(nextStep) + "."
                : "No changes - the target settings already match the controller.";
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            BuildReview();

            // Staged typed values go out with the settings - and on their own when there are none, which is
            // the case that used to report "Nothing changed" over an edit the operator had just made.
            bool wroteWorkSurface = CommitWorkSurface();
            if (wroteWorkSurface)
                UpdateApplyState();

            if (Changes.Count == 0)
            {
                // Nothing to WRITE - but the machine identity itself may still be uncommitted, and recording
                // it is what satisfies the first-run setup gate. A controller that already holds exactly the
                // right settings is the normal case for anyone setting ioSender up against a machine that was
                // already working, so refusing outright here stranded them (see MachineIdentityUnsaved).
                if (MachineIdentityUnsaved())
                {
                    SaveSelectedMachine();
                    txtStatus.Text = "Machine recorded - the controller already had these settings.";
                    if (model != null)
                        model.Message = "Machine setup: machine recorded (settings already matched).";
                    UpdateApplyState();
                    // Explicitly, for the same reason Apply needed enabling by hand on this path: no setting
                    // changed, so no PropertyChanged fires, so nothing else would repaint step 1's indicator -
                    // it stayed red after being satisfied. RefreshStepColors raises StepStatusChanged, which
                    // is what the navigation tree's dots listen to.
                    RefreshStepColors();
                    SetupApplied?.Invoke();
                    return;
                }

                // Nothing to write and nothing to record - but the tree may still have work in it, and
                // Apply is the button the operator is pressing to work down it. Take them there rather
                // than reporting that nothing happened, which is true of the settings and useless as an
                // answer to "what next".
                int next = NextIncompleteStepByColour();
                if (next != 0)
                {
                    GoToStep(next);                       // sets the status line itself
                    if (model != null)
                        model.Message = "Machine setup: step " + next + " - " + StepName(next) + " still needs attention.";
                    return;
                }

                txtStatus.Text = wroteWorkSurface ? "Work surface saved." : "Nothing changed.";
                if (model != null)
                    model.Message = wroteWorkSurface
                        ? "Machine setup: work surface saved."
                        : "Machine setup: nothing changed.";
                return;
            }

            var targets = BuildTargets();

            // grblHAL rejects $20=1 (soft limits) unless homing ($22) is already enabled, and GrblSettings.Save()
            // writes dirty settings in ascending id order ($20 before $22). So apply everything EXCEPT soft limits
            // first (which enables homing), then soft limits in a second pass once homing is on.
            string softLimits = null;
            foreach (var kv in targets)
            {
                if (kv.Key == GrblSetting.SoftLimitsEnable) { softLimits = kv.Value; continue; }
                var detail = GrblSettings.Get(kv.Key);
                if (detail != null)
                    detail.Value = kv.Value;
            }

            bool ok = GrblSettings.Save();

            if (softLimits != null)
            {
                var sd = GrblSettings.Get(GrblSetting.SoftLimitsEnable);
                if (sd != null)
                {
                    sd.Value = softLimits;
                    bool ok2 = GrblSettings.Save();   // separate pass: homing is enabled now, so $20=1 is accepted
                    ok = ok && ok2;
                }
            }

            // Collect any settings the controller rejected (Save records each error: reply on the setting), so we
            // can tell the user exactly which $ setting failed and why - not just "failed to write settings".
            var failures = new System.Collections.Generic.List<string>();
            foreach (var kv in targets)
            {
                var detail = GrblSettings.Get(kv.Key);
                if (detail == null || !detail.HasErrors)
                    continue;

                string reason = null;
                var errs = detail.GetErrors(string.Empty);
                if (errs != null)
                    foreach (var er in errs) { reason = er?.ToString(); break; }

                failures.Add("$" + (int)kv.Key + "=" + kv.Value
                    + (string.IsNullOrEmpty(detail.Name) ? string.Empty : "  (" + detail.Name + ")")
                    + (string.IsNullOrEmpty(reason) ? string.Empty : "  -> " + reason));
            }

            if (ok && failures.Count == 0)
            {
                int n = Changes.Count;
                txtStatus.Text = string.Format("Applied {0} setting(s).", n);
                if (model != null)
                    model.Message = string.Format("Machine setup: applied {0} setting(s).", n);
                BuildReview();   // should now be empty

                // The machine is now fully specified - remember it for next run and let the shell know setup is
                // done (first-run gating switches back to the normal UI on this event).
                SaveSelectedMachine();
                SetupApplied?.Invoke();
            }
            else
            {
                int failed = failures.Count;
                txtStatus.Text = failed > 0
                    ? string.Format("Failed to write {0} setting(s) - see details.", failed)
                    : "Failed to write settings.";
                if (model != null)
                    model.Message = "Machine setup: failed to write " + (failed > 0 ? failed + " setting(s)." : "settings.");

                string detail = failures.Count > 0
                    ? "The controller rejected these settings:\n\n" + string.Join("\n", failures)
                    : "The controller rejected the settings write (no specific error was reported).";
                AppDialogs.Show(detail, "Machine setup - settings rejected", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            UpdateApplyState();   // reflect the post-write state (cleared on success, still pending on failure)
        }

        #endregion

        #region Firmware update check + flash (grblHAL / SRW fork builds only)

        // Show what's connected and reset the update-check state - called on Activate and after a check.
        // Update checking only makes sense for a grblHAL board that emits the SRW fork's [BUILD:...] stamp
        // (GrblInfo.DriverSha) - stock grblHAL / classic grbl boards get an explanatory tooltip instead of
        // a permanently-visible text block, keeping the steady-state UI to just the two info lines + button.
        private void RefreshFirmwareVersion()
        {
            if (txtFwVersion == null)
                return;

            _lastFirmwareKey = GrblInfo.Version + "|" + GrblInfo.DriverSha + "|" + GrblInfo.FirmwareMachine;

            if (string.IsNullOrEmpty(GrblInfo.Version))
            {
                txtFwVersion.Text = "Not connected.";
                btnCheckFwUpdate.IsEnabled = btnRollBackFw.IsEnabled = false;
                btnCheckFwUpdate.ToolTip = null;
                return;
            }

            txtFwVersion.Text = "Firmware: " + GrblInfo.Firmware + (GrblInfo.IsGrblHAL ? " (grblHAL)" : "")
                + (string.IsNullOrEmpty(GrblInfo.Version) ? "" : ", version " + GrblInfo.Version)
                + (GrblInfo.Build > 0 ? ", build " + GrblInfo.Build : "")
                + (string.IsNullOrEmpty(GrblInfo.DriverRef) ? "" : "\nBuild: " + GrblInfo.DriverRef)
                + (string.IsNullOrEmpty(GrblInfo.FirmwareMachine) ? "" : ", for machine " + GrblInfo.FirmwareMachine);

            bool canCheck = GrblInfo.IsGrblHAL && !string.IsNullOrEmpty(GrblInfo.DriverSha);
            btnCheckFwUpdate.IsEnabled = canCheck;
            btnRollBackFw.IsEnabled = canCheck;
            btnCheckFwUpdate.ToolTip = canCheck ? null : (GrblInfo.IsGrblHAL
                ? "This build doesn't report a driver build stamp - update checking isn't available."
                : "Update checking is only available for grblHAL.");
        }

        // Query the fw-latest release (background thread - network I/O) and compare its driver sha against
        // the connected board's own; report the result in a message box rather than inline text. An update
        // available folds the former separate confirm-before-flash step into the same box: Yes ("Flash
        // Firmware") goes straight into StartFlashFirmware, No/Cancel/closing leaves nothing pending.
        private void CheckFwUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (!GrblInfo.IsGrblHAL || string.IsNullOrEmpty(GrblInfo.DriverSha))
                return;

            btnCheckFwUpdate.IsEnabled = false;
            string currentSha = GrblInfo.DriverSha;

            bool rp23 = FirmwareUpdateManager.IsRP23Board;
            string repo = FirmwareRepoFor(rp23), assetExt = FirmwareAssetFor(rp23);

            // On the dev machine (ioSender itself a dev build) the RP23's update source is the local
            // repo's own build output, not GitHub: a fresh ninja build IS the update there. Falls back
            // to the releases path when the file doesn't exist on this machine.
            bool localCheck = rp23 && FirmwareUpdateManager.IsDevHost
                              && System.IO.File.Exists(FirmwareUpdateManager.RP23LocalUf2Path);

            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string error;
                var release = localCheck
                    ? FirmwareUpdateManager.GetLocalUf2Info(FirmwareUpdateManager.RP23LocalUf2Path, out error)
                    : FirmwareUpdateManager.GetLatestRelease(repo, assetExt, out error);

                Dispatcher.BeginInvoke((System.Action)(() =>
                {
                    btnCheckFwUpdate.IsEnabled = true;
                    var owner = Window.GetWindow(this);

                    if (release == null)
                    {
                        AppDialogs.Show(owner, "Could not check for updates: " + error, "Check for updates",
                            MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.checkfwupdate.error");
                        return;
                    }

                    if (string.IsNullOrEmpty(release.DriverSha))
                    {
                        AppDialogs.Show(owner, "Latest release found, but its build stamp could not be read.",
                            "Check for updates", MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.checkfwupdate.nostamp");
                        return;
                    }

                    if (string.Equals(release.DriverSha, currentSha, StringComparison.OrdinalIgnoreCase))
                    {
                        AppDialogs.Show(owner,
                            localCheck ? "Up to date with the local build (" + currentSha + ")."
                                       : "Up to date (build " + currentSha + ").",
                            "Check for updates",
                            MessageBoxButton.OK, MessageBoxImage.Information, id: "machinesetup.checkfwupdate.uptodate");
                        return;
                    }

                    string header = localCheck
                        ? string.Format("Local build {0} available (you have {1}).", release.DriverSha, currentSha)
                        : string.Format("Update available: {0}{1} (you have {2}).", release.DriverSha,
                                        release.Prerelease ? ", a pre-release" : "", currentSha);
                    string changelog = string.IsNullOrEmpty(release.Changelog) ? "" : "\n\n" + release.Changelog;

                    if (!rp23 && FirmwareUpdateManager.FindTeensyLoaderCli() == null)
                    {
                        AppDialogs.Show(owner, header + changelog + "\n\nteensy_loader_cli.exe not found - cannot flash automatically.",
                            "Check for updates", MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.checkfwupdate.notoolcli");
                        return;
                    }

                    ConfirmAndFlash(owner, header + changelog, release, rp23);
                }));
            });
        }

        // Everything that ends in a flash asks here first.
        private void ConfirmAndFlash(Window owner, string intro, FirmwareUpdateManager.ReleaseInfo release, bool rp23)
        {
            // A kept image or a local build carries the answer inside it.
            string error, needs = release.MinSender, machine = release.Machine;
            if (release.LocalFile && rp23)
            {
                var image = FirmwareUpdateManager.GetLocalUf2Info(release.AssetUrl, out error);
                needs = image?.MinSender;
                machine = image?.Machine;
            }

            if (!FirmwareUpdateManager.SenderIsNewEnough(needs))
            {
                AppDialogs.Show(owner, string.Format("Firmware build {0} needs ioSender {1} or later, and this is {2}.\n\nUpdate ioSender first.",
                        release.DriverSha, needs, FirmwareUpdateManager.SenderVersion), "Flash firmware",
                    MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.flashfirmware.oldsender");
                return;
            }

            string machineText;
            if (!FirmwareUpdateManager.MachineMatches(GrblInfo.FirmwareMachine, machine, out machineText))
            {
                AppDialogs.Show(owner, string.Format("Firmware build {0} is not for this machine.\n\n{1}\n\nBuild your own from the firmware source: build.ps1 -Machine {2}",
                        release.DriverSha, machineText, GrblInfo.FirmwareMachine), "Flash firmware",
                    MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.flashfirmware.othermachine");
                return;
            }
            if (machineText != null)
                intro += "\n\n" + machineText;

            string prompt;
            if (rp23)
            {
                // $UF2 reboots the board into its ROM bootloader, which is a USB mass-storage
                // device - so the flash itself always needs the USB cable on this PC, even
                // though the $UF2 command happily goes out over telnet (bench-verified: telnet
                // session + USB cable flashes fine).
                prompt = intro +
                    "\n\nFlashing disconnects ioSender: the board is rebooted into its UF2 " +
                    "bootloader ($UF2), the new firmware is copied onto the USB drive that " +
                    "appears, and the board restarts on the new build. No buttons to press.";
                if (Comms.com.StreamType != Comms.StreamType.Serial)
                    prompt += "\n\nYou are connected over the NETWORK. The UF2 bootloader is " +
                        "USB-only - this only works if the board's USB cable is plugged into " +
                        "THIS PC. If it isn't, cancel and connect the cable first.";
            }
            else
                prompt = intro + string.Format(
                    "\n\nFlashing disconnects ioSender. Windows can't auto-reboot the board into its " +
                    "programming mode, so once it says \"Press RESET/PROGRAM on the board now\" you must press " +
                    "the RESET/PROGRAM button ON THE BOARD ITSELF within {0} seconds.", FlashWaitSeconds);

            if (AppDialogs.Show(owner, prompt, "Flash firmware",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No,
                    id: "machinesetup.flashfirmware", yesText: "Flash Firmware", noText: "Cancel") == MessageBoxResult.Yes)
                StartFlashFirmware(release, rp23);
        }

        // Which CI builds this board: the RP23 flashes a .uf2 from the RP2040 driver repo over its own USB
        // bootloader; everything else stamped with drv: is the Teensy 4.1 (.hex, HID loader).
        private static string FirmwareRepoFor(bool rp23) { return rp23 ? FirmwareUpdateManager.RP23FirmwareRepo : FirmwareUpdateManager.FirmwareRepo; }
        private static string FirmwareAssetFor(bool rp23) { return rp23 ? ".uf2" : ".hex"; }

        private void RollBackFw_Click(object sender, RoutedEventArgs e)
        {
            var owner = Window.GetWindow(this);
            bool rp23 = FirmwareUpdateManager.IsRP23Board;
            string running = GrblInfo.DriverRef;

            var kept = FirmwareArchive.List(GrblInfo.Board).Where(b => b.DriverRef != running).Select(b => new FirmwareRollbackDialog.Build
            {
                Release = new FirmwareUpdateManager.ReleaseInfo { DriverRef = b.DriverRef, DriverSha = b.DriverSha, AssetUrl = b.ImagePath, LocalFile = true },
                NvsVersion = b.NvsVersion,
                Date = b.Installed
            });

            var dialog = new FirmwareRollbackDialog(running, kept, (out string error) =>
                FirmwareUpdateManager.GetReleases(FirmwareRepoFor(rp23), FirmwareAssetFor(rp23), out error)
                    .Where(r => r.DriverRef != running)
                    .Select(r => new FirmwareRollbackDialog.Build { Release = r, Date = r.Created }).ToList()) { Owner = owner };
            if (dialog.ShowDialog() != true)
                return;

            var build = dialog.Selected;
            string intro = string.Format("Put back build {0}, in place of {1}?", build.Release.DriverRef, running);
            if (string.IsNullOrEmpty(build.NvsVersion))
                intro += "\n\nioSender does not know whether that build stores its settings the same way. If it does not, the " +
                         "controller resets them to defaults. Restore them from the latest restore point before you move anything.";
            else if (build.NvsVersion != GrblInfo.NvsVersion)
                intro += "\n\nThat build stores its settings differently, so THE CONTROLLER WILL RESET ITS SETTINGS TO DEFAULTS. " +
                         "Restore them from the latest restore point before you move anything.";

            ConfirmAndFlash(owner, intro, build.Release, rp23);
        }

        // Wait for the bootloader after ioSender disconnects: teensy_loader_cli does NOT support an
        // automatic/soft reboot on Windows (confirmed via its own "Soft reboot is not implemented for
        // Win32" message), so the user must press the board's physical RESET/PROGRAM button - this needs
        // to be long enough to walk over and do that, not just cover upload time. Also shown in the
        // Flash Firmware confirmation prompt above.
        private const int FlashWaitSeconds = 180;

        // How long to wait for the RP23's UF2 bootloader drive to enumerate after $UF2 goes out. The
        // reboot + USB re-enumeration takes a couple of seconds; a minute covers a slow hub plus the
        // "oh, the cable isn't plugged in" scramble the confirm dialog warns network users about.
        private const int Uf2WaitSeconds = 60;

        // Flash the release behind a dialog that stays up until the board is back, then reconnect when the
        // operator says so and check that the board really is running the new build.
        private void StartFlashFirmware(FirmwareUpdateManager.ReleaseInfo release, bool rp23)
        {
            string exe = null;
            if (!rp23 && (exe = FirmwareUpdateManager.FindTeensyLoaderCli()) == null)
            {
                // Defensive only - CheckFwUpdate_Click already gates the Flash Firmware choice on this.
                AppDialogs.Show("teensy_loader_cli.exe was not found alongside ioSender - cannot flash automatically.",
                    "Update firmware", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string target = AppConfig.Settings.Base.PortParams, board = GrblInfo.Board, machine = GrblInfo.FirmwareMachine;
            var owner = Window.GetWindow(this);

            var dialog = new FirmwareFlashDialog(status => FlashFirmware(release, rp23, exe, target, board, machine, status)) { Owner = owner };
            dialog.ShowDialog();

            if (!dialog.ReconnectRequested)
                return;

            if (FirmwareUpdateManager.Reconnect?.Invoke(target) != true)
            {
                AppDialogs.Show(owner, "Could not reconnect to " + target + ". Use Connect in the menu to try again.",
                    "Update firmware", MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.flashfirmware.noreconnect");
                return;
            }

            bool updated = string.Equals(GrblInfo.DriverSha, release.DriverSha, StringComparison.OrdinalIgnoreCase);
            if (updated)
                FirmwareArchive.SetNvsVersion(GrblInfo.Board, release.DriverSha, GrblInfo.NvsVersion);
            RefreshFirmwareVersion();

            if (!updated)
            {
                AppDialogs.Show(owner, "The controller is running build " + (string.IsNullOrEmpty(GrblInfo.DriverSha) ? "(unknown)" : GrblInfo.DriverSha) +
                      ", not " + release.DriverSha + ". The flash did not take.",
                    "Update firmware", MessageBoxButton.OK, MessageBoxImage.Warning, id: "machinesetup.flashfirmware.done");
                return;
            }

            string finished = "Finished. The controller is running build " + release.DriverSha + ".";
            if (!GrblInfo.HomingEnabled)
                AppDialogs.Show(owner, finished, "Update firmware", MessageBoxButton.OK, MessageBoxImage.Information,
                    id: "machinesetup.flashfirmware.done");
            else if (AppDialogs.Show(owner, finished + "\n\nThe restart lost the machine position. Home before you move anything.",
                        "Update firmware", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.Yes,
                        id: "machinesetup.flashfirmware.done", yesText: "Home", noText: "Cancel") == MessageBoxResult.Yes)
                model?.ExecuteCommand(GrblConstants.CMD_HOMING);
        }

        // The flash itself, on the dialog's worker thread. Teensy: close the connection and flash the .hex
        // via the bundled teensy_loader_cli (user presses the board's button). RP23: send $UF2 (the driver's
        // Bootloader Entry command - the board reboots as a UF2 mass-storage drive), close, and copy the .uf2
        // onto the drive; the board auto-resets. Returns once the board answers again on target.
        private FirmwareFlashDialog.Outcome FlashFirmware(FirmwareUpdateManager.ReleaseInfo release, bool rp23,
            string exe, string target, string board, string machine, System.Action<string> status)
        {
            string error, imagePath;
            if (release.LocalFile)
            {
                // A dev machine's own build output - flash it where it lies, nothing to download.
                imagePath = release.AssetUrl;
            }
            else
            {
                status("Downloading build " + release.DriverSha + "...");
                byte[] bytes = FirmwareUpdateManager.DownloadAsset(release.AssetUrl, out error);
                if (bytes == null)
                    return new FirmwareFlashDialog.Outcome { Text = "Download failed: " + error + "\nThe controller was not touched." };

                imagePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "iosender-fw-" + release.DriverSha + (rp23 ? ".uf2" : ".hex"));
                try { System.IO.File.WriteAllBytes(imagePath, bytes); }
                catch (Exception ex)
                {
                    return new FirmwareFlashDialog.Outcome { Text = "Could not save the download: " + ex.Message + "\nThe controller was not touched." };
                }
            }

            // What the image itself says decides, not the page it came from.
            if (rp23)
            {
                var image = FirmwareUpdateManager.GetLocalUf2Info(imagePath, out error);
                string why = error;
                if (image == null || !FirmwareUpdateManager.MachineMatches(machine, image.Machine, out why))
                    return new FirmwareFlashDialog.Outcome { Text = "Build " + release.DriverSha + " was not installed. " + why + "\nThe controller was not touched." };
            }

            // $UF2 goes out over the still-open connection (USB serial and telnet alike - registered
            // .allow_blocking firmware-side, so it is accepted even from an alarm state).
            status(rp23 ? "Restarting the board in update mode..." : "Disconnecting...");
            Dispatcher.Invoke(new System.Action(() => FirmwareUpdateManager.DisconnectForFlash?.Invoke(rp23 ? "$UF2" : null)));

            string log;
            bool ok;
            if (rp23)
            {
                status("Flashing build " + release.DriverSha + ". Leave the USB cable connected and the power on.");
                ok = FirmwareUpdateManager.FlashUf2(imagePath, Uf2WaitSeconds, out log, out error);
            }
            else
            {
                status("Press RESET/PROGRAM on the board now to flash build " + release.DriverSha + ".");
                ok = FirmwareUpdateManager.FlashHex(exe, imagePath, FlashWaitSeconds, out log, out error);
            }

            if (ok)
                FirmwareArchive.Add(board, release.DriverRef, release.DriverSha, imagePath);

            // A failed flash still waits, briefly: a board that never left its old firmware answers at once.
            status(ok ? "Flashed. Waiting for the board to restart..." : "Flash failed. Checking whether the board still answers...");
            bool back = FirmwareUpdateManager.WaitForController(target, ok ? 60000 : 10000);

            string text = ok
                ? "Build " + release.DriverSha + " is flashed."
                : "Flash failed: " + error + (string.IsNullOrEmpty(log) ? "" : "\n" + log.TrimEnd());
            text += back
                ? "\n\nThe board is back. Press Reconnect."
                : "\n\nThe board is not answering on " + target + ". Turn its power off and on, then press Reconnect.";

            return new FirmwareFlashDialog.Outcome { Text = text, Disconnected = true };
        }

        #endregion

        #region Firmware info ($I)

        // Format the cached $I response (parsed into GrblInfo at connect) as a simple label: value list.
        private string BuildFirmwareInfo()
        {
            var sb = new System.Text.StringBuilder();
            string axes = string.Join("", Setup.Axes.Select(a => a.Letter));

            sb.AppendLine("Firmware:         " + GrblInfo.Firmware + (GrblInfo.IsGrblHAL ? " (grblHAL)" : ""));
            if (!string.IsNullOrEmpty(GrblInfo.Version)) sb.AppendLine("Version:          " + GrblInfo.Version);
            if (GrblInfo.Build > 0) sb.AppendLine("Build:            " + GrblInfo.Build);
            // Settings-storage layout version, independent of the firmware version - see GrblInfo.NvsVersion.
            // Worth having in the copyable firmware block: it is what says whether a settings image on this
            // board matches the layout the running firmware expects.
            if (!string.IsNullOrEmpty(GrblInfo.NvsVersion)) sb.AppendLine("NVS layout:       " + GrblInfo.NvsVersion);
            if (!string.IsNullOrEmpty(GrblInfo.Board)) sb.AppendLine("Board:            " + GrblInfo.Board);
            if (!string.IsNullOrEmpty(GrblInfo.Identity)) sb.AppendLine("Board / identity: " + GrblInfo.Identity);
            sb.AppendLine("Axes:             " + GrblInfo.NumAxes + (string.IsNullOrEmpty(axes) ? "" : " (" + axes + ")"));
            if (!string.IsNullOrEmpty(GrblInfo.Options)) sb.AppendLine("Options (OPT):    " + GrblInfo.Options);
            if (!string.IsNullOrEmpty(GrblInfo.NewOptions)) sb.AppendLine("Options (NEWOPT): " + GrblInfo.NewOptions);
            if (!string.IsNullOrEmpty(GrblInfo.TrinamicDrivers)) sb.AppendLine("Trinamic drivers: " + GrblInfo.TrinamicDrivers);
            sb.AppendLine("Serial RX buffer: " + GrblInfo.SerialBufferSize);
            sb.AppendLine("Planner buffer:   " + GrblInfo.PlanBufferSize);

            var caps = new List<string>();
            if (GrblInfo.HomingEnabled) caps.Add("homing");
            if (GrblInfo.ForceSetOrigin) caps.Add("force-set-origin");
            if (GrblInfo.HasSDCard) caps.Add("SD card");
            if (GrblInfo.HasProbe) caps.Add("probe");
            if (GrblInfo.HasATC) caps.Add("ATC");
            if (GrblInfo.HasFS) caps.Add("flash FS");
            if (GrblInfo.ExpressionsSupported) caps.Add("expressions");
            if (caps.Count > 0) sb.AppendLine("Capabilities:     " + string.Join(", ", caps));

            return sb.ToString().TrimEnd();
        }

        // Non-modal popup so the user can read $I while filling the form. Reuse the open window on repeat clicks.
        private void FirmwareInfo_Click(object sender, RoutedEventArgs e)
        {
            if (_fwInfoWindow != null)
            {
                _fwInfoWindow.Activate();
                return;
            }

            var text = new TextBox
            {
                Text = BuildFirmwareInfo(),
                IsReadOnly = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(10)
            };
            var close = new Button { Content = "Close", Width = 80, Margin = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Right };

            var panel = new DockPanel();
            DockPanel.SetDock(close, Dock.Bottom);
            panel.Children.Add(close);
            panel.Children.Add(text);

            var win = new Window
            {
                Title = "Firmware information ($I)",
                Width = 540,
                Height = 360,
                Content = panel,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };
            close.Click += (s, ev) => win.Close();
            win.Closed += (s, ev) => _fwInfoWindow = null;
            // Same non-modal + owned + ShowInTaskbar=false combination as FixtureEditDialog, so the same
            // owner-minimized-on-close symptom applies here - see UIUtils.ActivateOwnerOnClose.
            UIUtils.ActivateOwnerOnClose(win);

            _fwInfoWindow = win;
            win.Show();   // non-modal
        }

        #endregion
    }
}
