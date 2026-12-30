/*
 * JobControl.xaml.cs - part of CNC Controls library for Grbl
 *
 * v0.47 / 2026-02-22 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2018-2026, Io Engineering (Terje Io)
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using System;
using System.ComponentModel;
using System.Data;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Threading;
using CNC.Core;
using CNC.GCode;

namespace CNC.Controls
{
    public partial class JobControl : UserControl
    {
        private static bool keyboardMappingsOk = false;

        private bool initOK = false, isActive = false;

        // The streaming engine. It owns the job, the pump, the handler table and every decision about what
        // the machine does next; this control owns what the operator sees. The run-control enable state it
        // decides is mirrored into this control's DependencyProperties by Runner_PropertyChanged, so the XAML
        // and every binding are untouched.
        private readonly JobRunner runner = new JobRunner();

        private GrblViewModel model;

        // MacroProcessor.ActiveProgramVersion at the time the "ready - press Run" prompt was last posted, so
        // it is posted once per program rather than once per ready edge. -1 = nothing announced yet.
        private int announcedProgramVersion = -1;

        public JobControl()
        {
            InitializeComponent();

            DataContextChanged += JobControl_DataContextChanged;
            runner.PropertyChanged += Runner_PropertyChanged;
            RegisterActiveProgramPolicy();
            RegisterEngineSeams();

            Loaded += JobControl_Loaded;

            // The run bar is fixed at the main-window bottom and visible on every tab, but its state machine is
            // only "active" on the Grbl tab. A wizard tab registers its program as a runnable source while the
            // Grbl tab is not active, so refresh the Run enable directly when the active program changes -
            // otherwise the bar's enables stay frozen and Run looks dead on the wizard tab.
            MacroProcessor.ActiveProgramChanged += OnActiveProgramChanged;
            ProgramView.ActiveChanged += OnActiveProgramChanged;   // a connected ProgramView is an active program too
        }

        // Tell the runner what "the active program" means here. MacroProcessor's active-program surface is
        // pure client bookkeeping - which tool tab is focused, whether it has generated yet - so the engine
        // asks these instead of reading it. Each returns whether it handled the press; false falls through.
        // Both conditions are the ones Run used to test inline, unchanged; only WHERE they are evaluated moved.
        private void RegisterActiveProgramPolicy()
        {
            runner.GenerateActiveProgram = () =>
            {
                if (!MacroProcessor.SupportsGenerateMode || MacroProcessor.IsProgramGenerated ||
                    MacroProcessor.ActiveGenerate == null)
                    return false;

                // Pressing "Generate" only generates - it does NOT also run. The second press, once
                // IsProgramGenerated flips true and the button reads "Run", falls through to
                // RunActiveProgram below like any other wizard tab.
                MacroProcessor.ActiveGenerate();
                return true;
            };

            runner.RunActiveProgram = () =>
            {
                if (MacroProcessor.ActiveRun == null)
                    return false;

                MacroProcessor.ActiveRun();
                return true;
            };

            // The run-mode selector's "Simulate" only arms the intent - the actual connection switch happens
            // here, right before the run it was meant to gate would otherwise start. Blocking (launches and
            // connects the simulator synchronously, a few seconds worst case) - the same cost every other
            // connect path in this app already pays, not something new. If the session is already on the
            // simulator there is nothing to switch, so SimulateActive stays false and ResetRunModeAfterJob
            // won't try to "restore" a connection that was never disturbed.
            // Returns false only when the switch was wanted and failed - that aborts the run.
            // Whether a tool tab's program is the active one, and whether it still has to generate first,
            // are read off MacroProcessor/ProgramView - client bookkeeping the engine used to reach into.
            // Same predicates as before, evaluated in the same place; only WHO evaluates them moved.
            runner.HasActiveProgram = () => HasActiveProgram;
            runner.GenerateModeBlocking = () => IsGenerateModeBlocking;

            runner.PrepareRun = () =>
            {
                if (!simulateArmed)
                    return true;

                simulateArmed = false;

                if (!SimulatorManager.IsSimulatorConnection())
                {
                    // MainWindow lives in the app project, which CNC Controls cannot reference directly (the
                    // dependency runs the other way) - SwitchToSimulatorForRun is a hook MainWindow registers
                    // at startup, same pattern as AppConfig.DeviceEnumerator.
                    bool switched = SimulatorManager.SwitchToSimulatorForRun?.Invoke() ?? false;
                    if (!switched)
                    {
                        model.Message = "Could not switch to the simulator.";
                        UpdateRunButtonLabel();
                        return false;
                    }
                    runner.SimulateActive = true;
                }

                UpdateRunButtonLabel();
                return true;
            };
        }

        // Mirror the portable run-control state onto this control's DependencyProperties, which is what the
        // XAML actually binds to. One-way by design: the state machine decides, the view reflects.
        // Assignment-per-change (not a blanket refresh) preserves the DP semantics the machine already
        // relied on - notably that IsRunEnabled's PropertyChangedCallback fires UpdateRunButtonLabel only on
        // a real transition. JobRunner's setters dedupe for the same reason.
        private void Runner_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(JobRunner.CanRun):
                    IsRunEnabled = runner.CanRun;
                    break;

                case nameof(JobRunner.CanFeedHold):
                    IsFeedHoldEnabled = runner.CanFeedHold;
                    // Record every transition of the one control that stops a moving machine. A press
                    // that never reaches btnHold_Click leaves NO trace - a disabled button and a click
                    // lost to a busy UI thread look identical from the log - and on 2026-10-30 that was
                    // exactly the gap: the operator reported Feed Hold "locked out" during a job and the
                    // only evidence available was the single press that DID get through. Both inputs to
                    // the gate are named because they fail for different reasons: FeedHoldArmed is the
                    // engine's "a hold would mean something here", and the M53 gate is the controller's.
                    if (PollDiag.Enabled)
                        DebugLog.Write("poll", string.Format("feed hold gate -> {0}  (armed={1}, controller-disabled={2}, state={3})",
                            runner.CanFeedHold ? "ENABLED" : "disabled",
                            runner.FeedHoldArmed,
                            (DataContext as GrblViewModel)?.FeedHoldDisabled,
                            runner.MachineState));
                    break;

                case nameof(JobRunner.CanStop):
                    IsStopEnabled = runner.CanStop;
                    UpdateRunBarVisibility();   // Stop shows exactly when it would do something
                    break;

                case nameof(JobRunner.CanPeek):
                    IsPeekEnabled = runner.CanPeek;
                    UpdateRunBarVisibility();
                    break;

                // State in, words out - same split as StopShowsPause below. Core owns "am I peeking",
                // the view owns what that is called.
                case nameof(JobRunner.IsPeeking):
                    if (btnPeek != null)
                        btnPeek.Content = (string)FindResource(runner.IsPeeking ? "JobPeekResume" : "JobPeek");
                    UpdateRunBarVisibility();
                    break;

                // JobRunner.CanRewind is deliberately NOT mirrored - the Rewind button was removed (see
                // JobControl.xaml). The runner still maintains the state for any other host to surface.

                // State in, words out: Core does not know "Stop" from "Pause" - see JobRunner's header on
                // why nothing in Core resolves a localized resource.
                case nameof(JobRunner.StopShowsPause):
                    if (btnStop != null)
                        btnStop.Content = (string)FindResource(runner.StopShowsPause ? "JobPause" : "JobStop");
                    break;

                case nameof(JobRunner.ControlsEnabled):
                    IsEnabled = runner.ControlsEnabled;
                    break;

                // Same split again: the engine decides a tool tab's program is ready to run, this decides
                // what that looks like - the button cue, and the status line naming the program.
                case nameof(JobRunner.ActiveProgramReady):
                    SetActiveProgramReady(runner.ActiveProgramReady);
                    break;
            }
        }

        private void OnActiveProgramChanged()
        {
            if (model == null)
                return;

            // A wizard program is a runnable source even though the Grbl tab isn't active. Keep status reports
            // flowing so the bar's state machine (GrblStateChanged, relaxed below) stays live - otherwise its
            // enables freeze and Run re-disables after the first run.
            if (HasActiveProgram)
                EnablePolling(true);

            // Refresh Run now (only meaningful when idle; a running/held job manages its own enables).
            // Through the runner, NOT SetActiveProgramReady directly: the runner is the single source of
            // truth for this cue and the mirror is the only thing that writes the DependencyProperty.
            // Setting the DP behind the runner's back would let the two diverge - the engine sets ready
            // true, a tab change sets the DP false directly, and the engine's next identical assignment
            // then dedupes to nothing, leaving the cue stuck off with no way to recover.
            if (!JobTimer.IsRunning && runner.MachineState == GrblStates.Idle)
            {
                runner.CanRun = Source.IsLoaded || HasActiveProgram || (model.IsSDCardJob && model.SDRewind);
                runner.ActiveProgramReady = HasActiveProgram && runner.CanRun && !IsGenerateModeBlocking;
            }
            else
                runner.ActiveProgramReady = false;

            // IsRunEnabled's own DP callback only re-fires UpdateRunButtonLabel on an actual value CHANGE - but
            // Generate-mode readiness (MacroProcessor.IsGenerateReady/IsProgramGenerated) can flip without
            // IsRunEnabled itself changing (e.g. HasActiveProgram was already true from ActiveGenerate being
            // registered). This event covers both, so just always refresh here too.
            UpdateRunButtonLabel();
        }

        // An "active program" the streamer can run with no loaded job: the legacy MacroProcessor.ActiveRun (tools
        // not yet migrated) OR a connected ProgramView (stack top) OR a Generate-first tab registered but not
        // yet generated (ActiveGenerate) - that last case keeps IsRunEnabled true while such a tab is focused so
        // IsRunActionEnabled's extra IsGenerateReady gate (see UpdateRunButtonLabel) is what actually governs the
        // button, not this state-machine flag. Both coexist during the ProgramView migration; ProgramView.Active
        // is null until a view connects, so this is inert for tools still on ActiveRun.
        private static bool HasActiveProgram { get { return MacroProcessor.ActiveRun != null || MacroProcessor.ActiveGenerate != null || ProgramView.Active != null; } }

        // A Generate-first tab (Start Job etc.) registers MacroProcessor.ActiveGenerate as soon as it's
        // focused - well before the operator has actually pressed Generate - so HasActiveProgram alone goes
        // true too early for "ready to press Run" purposes. The "<name> ready - press Run to run." status
        // line means what it says - actually RUNNING - so it must stay quiet the whole time the button still
        // reads "Generate" (UpdateRunButtonLabel), even once IsGenerateReady is true: pressing it in that
        // state only generates, it does not run.
        private static bool IsGenerateModeBlocking { get { return MacroProcessor.SupportsGenerateMode && !MacroProcessor.IsProgramGenerated; } }

        // PropertyChangedCallback (not a manual call at every one of this DP's many "IsRunEnabled = ..."
        // assignment sites throughout this file) keeps btnStart's disabled-state tooltip in sync regardless of
        // which state-machine branch flips it - see UpdateRunButtonLabel.
        public static readonly DependencyProperty IsRunEnabledProperty = DependencyProperty.Register(nameof(IsRunEnabled), typeof(bool), typeof(JobControl),
            new PropertyMetadata(false, (d, e) => (d as JobControl)?.UpdateRunButtonLabel()));
        public bool IsRunEnabled
        {
            get { return (bool)GetValue(IsRunEnabledProperty); }
            set { SetValue(IsRunEnabledProperty, value); }
        }

        // The Run bar button's/dropdown's actual IsEnabled (XAML-bound) - IsRunEnabled ANDed with the
        // Generate-mode readiness gate (MacroProcessor.IsGenerateReady) while a Generate-first tab is focused
        // and hasn't generated yet. A separate DP rather than overloading IsRunEnabled itself: IsRunEnabled is
        // also read directly elsewhere (e.g. SetActiveProgramReady) as the plain "is there a runnable source"
        // state-machine signal, independent of per-tab Generate readiness. Recomputed in UpdateRunButtonLabel,
        // the single place that already reacts to every input that can change either side of the AND.
        public static readonly DependencyProperty IsRunActionEnabledProperty = DependencyProperty.Register(nameof(IsRunActionEnabled), typeof(bool), typeof(JobControl));
        public bool IsRunActionEnabled
        {
            get { return (bool)GetValue(IsRunActionEnabledProperty); }
            set { SetValue(IsRunActionEnabledProperty, value); }
        }

        // True when a wizard program is the active source and the machine is idle, ready to run on Run.
        // Drives the green highlight on the Run button (XAML) - a "press me to run" cue.
        public static readonly DependencyProperty IsActiveProgramReadyProperty = DependencyProperty.Register(nameof(IsActiveProgramReady), typeof(bool), typeof(JobControl));
        public bool IsActiveProgramReady
        {
            get { return (bool)GetValue(IsActiveProgramReadyProperty); }
            set { SetValue(IsActiveProgramReadyProperty, value); }
        }

        // Same green "press me" cue, but for the button while it still reads "Generate" (a Generate-first tab
        // focused, not yet generated). Deliberately a SEPARATE flag from IsActiveProgramReady: that one also
        // drives the "<name> ready - press Run to run." status line (SetActiveProgramReady), which must stay
        // quiet until the program has actually been generated - see IsGenerateModeBlocking's own comment. This
        // one only paints the button; set alongside IsRunActionEnabled in UpdateRunButtonLabel.
        public static readonly DependencyProperty IsGenerateActionReadyProperty = DependencyProperty.Register(nameof(IsGenerateActionReady), typeof(bool), typeof(JobControl));
        public bool IsGenerateActionReady
        {
            get { return (bool)GetValue(IsGenerateActionReadyProperty); }
            set { SetValue(IsGenerateActionReadyProperty, value); }
        }

        // Set the "ready to run the active program" cue. On the false->true edge, also drop a one-time status-line
        // prompt ("<name> ready - press Run to run."); the markers/scroll otherwise behave as on the job.
        private void SetActiveProgramReady(bool ready)
        {
            if (ready == IsActiveProgramReady)
                return;
            IsActiveProgramReady = ready;
            if (model == null)
                return;
            if (ready)
            {
                // Once per PROGRAM, not once per ready edge. The cue goes false and true again every time
                // the Job tab is activated, so keying the prompt on that edge alone re-posted the same
                // sentence on every visit - each one now also popping the status log. The version only
                // moves when new program text is published to the program view (PublishGenerated).
                if (announcedProgramVersion == MacroProcessor.ActiveProgramVersion)
                    return;
                announcedProgramVersion = MacroProcessor.ActiveProgramVersion;

                // The compile stats ride along instead of being wiped: this prompt lands right after
                // Generate posts its "compiled - N lines in X s" message, and used to overwrite it.
                model.Message = string.Format(LibStrings.FindResource("ReadyCycleStart"), MacroProcessor.ActiveProgramName ?? "Program", RunLabels.CycleStart)
                    + (string.IsNullOrEmpty(MacroProcessor.ActiveProgramStats) ? string.Empty : "  (" + MacroProcessor.ActiveProgramStats + ")");
            }
            else
                // Drop the prompt along with the cue itself - previously only the (invisible) boolean flipped
                // here, leaving the "<name> ready - press Run to run." TEXT stale on screen through an entire
                // normal run (only Check/DryRun overwrite model.Message at run-start - see StreamingState.Send
                // just below this call site - a plain run never did), confirmed on real hardware as still
                // reading "ready to run" well after Run had already been pressed and the job was streaming.
                model.Message = string.Empty;
        }

        public static readonly DependencyProperty IsFeedHoldEnabledProperty = DependencyProperty.Register(nameof(IsFeedHoldEnabled), typeof(bool), typeof(JobControl));
        public bool IsFeedHoldEnabled
        {
            get { return (bool)GetValue(IsFeedHoldEnabledProperty); }
            set { SetValue(IsFeedHoldEnabledProperty, value); }
        }

        public static readonly DependencyProperty IsStopEnabledEnabledProperty = DependencyProperty.Register(nameof(IsStopEnabled), typeof(bool), typeof(JobControl));
        public bool IsStopEnabled
        {
            get { return (bool)GetValue(IsStopEnabledEnabledProperty); }
            set { SetValue(IsStopEnabledEnabledProperty, value); }
        }

        // Feed Hold and Stop are HIDDEN when they mean nothing, rather than sitting there greyed out.
        //
        // They follow DIFFERENT rules, because they answer different questions (user's call 2026-09-15):
        //
        //   Feed Hold is about MOTION. It is the one control that stops a moving machine, so it appears
        //   whenever the machine can move - Run, Hold, Jog, Tool, Door. Jog matters and is easy to miss:
        //   grblHAL reports it as its own state, not as Run, and a feed hold during a jog decelerates and
        //   cancels it. Hiding it there would take the brake away in exactly the case JobRunner's own
        //   comment singles out - "a jog into a fixture is when you reach for it".
        //
        //   Stop is about a JOB. With nothing streaming there is nothing to stop, so it simply follows
        //   IsStopEnabled - visible exactly when pressing it would do something.
        //
        // Collapsed, not Hidden: both are the LAST two controls in the run strip's StackPanel, so
        // reclaiming their space shifts nothing else. (Were anything to their right, this would have to be
        // Hidden - a control bar whose buttons move under the cursor is how a mis-click happens.)
        public static readonly DependencyProperty FeedHoldVisibilityProperty =
            DependencyProperty.Register(nameof(FeedHoldVisibility), typeof(Visibility), typeof(JobControl),
                                        new PropertyMetadata(Visibility.Collapsed));
        public Visibility FeedHoldVisibility
        {
            get { return (Visibility)GetValue(FeedHoldVisibilityProperty); }
            set { SetValue(FeedHoldVisibilityProperty, value); }
        }

        public static readonly DependencyProperty StopVisibilityProperty =
            DependencyProperty.Register(nameof(StopVisibility), typeof(Visibility), typeof(JobControl),
                                        new PropertyMetadata(Visibility.Collapsed));
        public Visibility StopVisibility
        {
            get { return (Visibility)GetValue(StopVisibilityProperty); }
            set { SetValue(StopVisibilityProperty, value); }
        }

        public static readonly DependencyProperty IsPeekEnabledProperty =
            DependencyProperty.Register(nameof(IsPeekEnabled), typeof(bool), typeof(JobControl));
        public bool IsPeekEnabled
        {
            get { return (bool)GetValue(IsPeekEnabledProperty); }
            set { SetValue(IsPeekEnabledProperty, value); }
        }

        public static readonly DependencyProperty PeekVisibilityProperty =
            DependencyProperty.Register(nameof(PeekVisibility), typeof(Visibility), typeof(JobControl),
                                        new PropertyMetadata(Visibility.Collapsed));
        public Visibility PeekVisibility
        {
            get { return (Visibility)GetValue(PeekVisibilityProperty); }
            set { SetValue(PeekVisibilityProperty, value); }
        }

        /// <summary>
        /// Re-evaluate which of Feed Hold / Stop are worth showing. Called on every GrblState change and
        /// whenever the runner's own Stop gate moves.
        /// </summary>
        private void UpdateRunBarVisibility()
        {
            var state = model == null ? GrblStates.Unknown : model.GrblState.State;

            bool canMove = state == GrblStates.Run || state == GrblStates.Hold || state == GrblStates.Jog ||
                           state == GrblStates.Tool || state == GrblStates.Door;

            bool peeking = runner != null && runner.IsPeeking;

            // While PEEKING, Feed Hold goes Hidden rather than Collapsed. A parked machine reports Idle, so
            // canMove is false and Feed Hold would collapse - which, now that Peek sits to its right, would
            // slide the Peek/Resume button leftward under the cursor at precisely the moment the operator is
            // reaching for it. That is the mis-click this control's own layout rule exists to prevent; the
            // rule said "were anything to their right, this would have to be Hidden", and now there is.
            FeedHoldVisibility = canMove ? Visibility.Visible
                                         : (peeking ? Visibility.Hidden : Visibility.Collapsed);
            StopVisibility = IsStopEnabled ? Visibility.Visible : Visibility.Collapsed;

            // Shown whenever a peek is in progress, so the way out is never merely absent. Whether it is
            // ENABLED is the runner's call alone (JobRunner.UpdatePeekGate) - this used to OR in "peeking",
            // which made the button appear while CanPeek was still false, i.e. visible and dead, which is how
            // a job ended up parked at G30 with no route back.
            PeekVisibility = (IsPeekEnabled || peeking) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void JobControl_Loaded(object sender, RoutedEventArgs e)
        {
            if (!System.ComponentModel.DesignerProperties.GetIsInDesignMode(this))
            {
                AppConfig.Settings.Base.PropertyChanged += Base_PropertyChanged;

                // Started from here because this control owns the Feed Hold button, which is the input
                // whose latency the probe exists to stand for. Inert unless PollDiag is on, and it does
                // not even create its timer then - see UiLatencyProbe.
                UiLatencyProbe.Start();

                // Hand the shutter remote the REAL buttons, not copies of what they do - so a remote press
                // inherits their enabled state and their meaning, including Start's "resume a held job".
                // Same reasoning as PeekButton's, and the same reason this is a registration rather than a
                // duplicate set of Comms.WriteByte calls over in RemoteActions.
                RemoteActions.StartButton = btnStart;
                RemoteActions.HoldButton = btnHold;
                RemoteActions.StopButton = btnStop;
                // Not a button - the run strip has none for it - but the same principle: ONE
                // implementation, registered by whoever owns it, so a remote assignment cannot drift
                // from what the keyboard binding of the same name does.
                RemoteActions.ResetAndUnlock = () => ResetAndUnlock(Key.None);
                RemoteActions.Sync();
                Keypads.Update();

                // Keyboard is the portable JogController unless the host registered the WPF handler
                // (see KeypressHandler.Register) - no handler, no key bindings to register.
                if (!keyboardMappingsOk && (DataContext as GrblViewModel)?.Keyboard is KeypressHandler keyboard)
                {
                    keyboardMappingsOk = true;

                    var parent = UIUtils.TryFindParent<UserControl>(this);

                    keyboard.AddHandler(Key.R, ModifierKeys.Alt, StartJob, parent);
                    keyboard.AddHandler(Key.S, ModifierKeys.Alt, StopJob, parent);
                    keyboard.AddHandler(Key.H, ModifierKeys.Control, Home, parent);
                    keyboard.AddHandler(Key.U, ModifierKeys.Control, Unlock);
                    keyboard.AddHandler(Key.R, ModifierKeys.Shift | ModifierKeys.Control, Reset);
                    keyboard.AddHandler(Key.None, ModifierKeys.None, ResetAndUnlock);   // unbound by default; assign in the Key Bindings editor
                    keyboard.AddHandler(Key.Space, ModifierKeys.None, FeedHold, parent);
                    keyboard.AddHandler(Key.F1, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F2, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F3, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F4, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F5, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F6, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F7, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F8, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F9, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F10, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F11, ModifierKeys.None, FnKeyHandler);
                    keyboard.AddHandler(Key.F12, ModifierKeys.None, FnKeyHandler);

                    keyboard.AddHandler(Key.OemMinus, ModifierKeys.Control, FeedRateDown);
                    keyboard.AddHandler(Key.OemPlus, ModifierKeys.Control, FeedRateUp);
                    keyboard.AddHandler(Key.OemMinus, ModifierKeys.Shift | ModifierKeys.Control, FeedRateDownFine);
                    keyboard.AddHandler(Key.OemPlus, ModifierKeys.Shift | ModifierKeys.Control, FeedRateUpFine);
                }

                GCodeParser.IgnoreM6 = AppConfig.Settings.Base.IgnoreM6;
                GCodeParser.IgnoreM7 = AppConfig.Settings.Base.IgnoreM7;
                GCodeParser.IgnoreM8 = AppConfig.Settings.Base.IgnoreM8;

                runner.UseBuffering = AppConfig.Settings.Base.UseBuffering; // && GrblInfo.IsGrblHAL;
            }
        }

        private void Base_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            GCodeParser.IgnoreM6 = AppConfig.Settings.Base.IgnoreM6;
            GCodeParser.IgnoreM7 = AppConfig.Settings.Base.IgnoreM7;
            GCodeParser.IgnoreM8 = AppConfig.Settings.Base.IgnoreM8;
            GCodeParser.IgnoreG61G64 = AppConfig.Settings.Base.IgnoreG61G64;

            runner.UseBuffering = AppConfig.Settings.Base.UseBuffering; // && GrblInfo.IsGrblHAL;
        }

        private void JobControl_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.OldValue != null && e.OldValue is INotifyPropertyChanged)
                ((INotifyPropertyChanged)e.OldValue).PropertyChanged -= OnDataContextPropertyChanged;
            if (e.NewValue != null && e.NewValue is INotifyPropertyChanged)
            {
                model = (GrblViewModel)e.NewValue;
                model.PropertyChanged += OnDataContextPropertyChanged;
                model.OnRealtimeStatusProcessed += RealtimeStatusProcessed;
                runner.Attach(model);   // the engine takes the command responses it does flow control on
                model.OnCycleStart += OnCycleStart;
                model.OnStop += OnStop;
                GCode.File.Model = model;   // wire the loaded job's model (job setup, not the streamed Source)
                UpdateRunButtonLabel();   // reflect whatever mode is already active (e.g. reattaching to a live controller)
            }
        }

        private void OnStop(object sender, EventArgs e)
        {
            runner.Stop();
        }

        private void OnCycleStart(object sender, EventArgs e)
        {
            if (isActive && runner.JobPending)
            {
                Run(0);
            }
        }

        private void RealtimeStatusProcessed(string response)
        {
            if (JobTimer.IsRunning && !JobTimer.IsPaused)
                model.RunTime = JobTimer.RunTime;
        }

        // The model is where the machine reports in, and both halves have work to do on it. This routes each
        // notification: the engine's half through the JobRunner entry point for that case, this control's half
        // (the run button's label, the load-time warnings) inline. Order within each case is the order the
        // single inline switch had before step 4c-4 moved the engine out - for GrblState the engine goes
        // first and the label follows, for a newly loaded file the warnings come before the engine settles
        // the enables. That ordering is why this stays one switch rather than becoming a second subscriber.
        private void OnDataContextPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (sender is GrblViewModel) switch (e.PropertyName)
            {
                case nameof(GrblViewModel.LineNumber):
                    runner.OnLineNumberChanged((sender as GrblViewModel).LineNumber);
                    break;

                case nameof(GrblViewModel.GrblState):
                    runner.GrblStateChanged((sender as GrblViewModel).GrblState);
                    UpdateRunButtonLabel();   // IsCheckMode is derived from GrblState - no PropertyChanged of its own
                    UpdateRunBarVisibility();
                    break;

                case nameof(GrblViewModel.IsDryRunMode):
                    UpdateRunButtonLabel();
                    break;

                case nameof(GrblViewModel.IsConnectionLost):
                    // A mid-job socket drop (controller/simulator going away) leaves the streaming state
                    // machine waiting on 'ok' responses that will never arrive, so the job stays "running"
                    // with no indication while the link is actually gone. Stop the job so the UI reflects the
                    // lost connection (idle-time loss is already surfaced by the poller). Only fires while a
                    // job is active, so it cannot affect normal streaming.
                    if ((sender as GrblViewModel).IsConnectionLost)
                        runner.OnConnectionLost();
                    break;

                case nameof(GrblViewModel.MDI):
                    runner.SendCommand((sender as GrblViewModel).MDI);
                    break;

                case nameof(GrblViewModel.StartFromBlockNum):
                    // "Start from this toolpath/block" always streams the loaded job, never a wizard's program.
                    Run((sender as GrblViewModel).StartFromBlockNum, false);
                    break;

                case nameof(GrblViewModel.IsMPGActive):
                    runner.OnMPGChanged((sender as GrblViewModel).IsMPGActive == true);
                    break;

                case nameof(GrblViewModel.ProgramEnd):
                    runner.OnProgramEnd();
                    break;

                case nameof(GrblViewModel.FileName):
                    runner.OnFileNameChanged();   // raises LoadedJobWarning for the two load-time warnings
                    break;

                case nameof(GrblViewModel.FeedHoldDisabled):
                    runner.RefreshFeedHoldGate((sender as GrblViewModel).FeedHoldDisabled);
                    break;

                case nameof(GrblViewModel.GrblReset):
                    runner.OnGrblReset();
                    MacroProcessor.DiscardGenerated?.Invoke();
                    break;

                case nameof(GrblViewModel.HomedState):
                    // A homing cycle just re-established trusted position - the same moment "resume the same
                    // generated program" (see MacroProcessor.DiscardGenerated's own comment, and the
                    // GrblReset case above) stops making sense: a home doesn't continue anything, it re-zeros
                    // the very position reference the paused job's remaining lines were written against.
                    // Confirmed on real hardware 2026-07-29: after a real collision alarm and a controller
                    // power cycle, the surviving generated program silently resumed and ran to completion -
                    // including a toolsetter probe - the moment a stray Cycle Start signal arrived after a
                    // successful rehome, with no operator "Run" click at all.
                    if ((sender as GrblViewModel).HomedState == HomedState.Homed)
                        DiscardResumableJob();
                    break;
            }
        }

        // Wipes everything that lets a later Cycle Start (or Run) silently continue a job from wherever it
        // left off. Called after a controller reboot or a completed homing cycle - the two events that make
        // "resume the same run" unsafe regardless of which alarm, if any, preceded them. Deliberately
        // narrower than a plain Stop/error abort (see OnStop, and MainWindow's own DiscardGenerated call,
        // which stay resumable on purpose) - e.g. Alarm:5 (a probe search came up empty; nothing was ever
        // touched) is fine to unlock and continue right where it left off, without either of these two
        // events happening first.
        private void DiscardResumableJob()
        {
            runner.ResetJobData();
            MacroProcessor.DiscardGenerated?.Invoke();
        }

        public bool canJog { get { return runner.CanJog; } }
        // A job is ready to start: a loaded job, or an active wizard program (so the physical Run button
        // runs a wizard's program too, not just a loaded file). False once a job/stream is actually running.
        public bool JobPending { get { return runner.JobPending; } }

        public bool Activate(bool activate)
        {
            if (activate && !initOK)
            {
                initOK = true;
                runner.SerialSize = Math.Min(AppConfig.Settings.Base.MaxBufferSize, (int)(GrblInfo.SerialBufferSize * 0.9f)); // size should be less than hardware handshake HWM
                Source.Parser.Dialect = GrblInfo.IsGrblHAL ? Dialect.GrblHAL : Dialect.Grbl;
                Source.Parser.ExpressionsSupported = GrblInfo.ExpressionsSupported;

                if (GrblInfo.HasRTC)
                    runner.SendCommand("$RTC=" + DateTime.Now.ToLocalTime().ToString("s"));
            }

            EnablePolling(activate);

            isActive = activate;
            runner.IsActive = activate;

            return isActive;
        }

        public void EnablePolling(bool enable)
        {
            if (enable)
                model.Poller.SetState(AppConfig.Settings.Base.PollInterval);
            else if (model.Poller.IsEnabled && model.GrblState.State != GrblStates.Home)
                model.Poller.SetState(0);
        }

        #region Keyboard shortcut handlers

        private bool FeedRateUpFine(Key key)
        {
            Comms.com.WriteByte((byte)GrblConstants.CMD_FEED_OVR_FINE_PLUS);
            return true;
        }

        private bool FeedRateDownFine(Key key)
        {
            Comms.com.WriteByte((byte)GrblConstants.CMD_FEED_OVR_FINE_MINUS);
            return true;
        }

        private bool FeedRateUp(Key key)
        {
            Comms.com.WriteByte((byte)GrblConstants.CMD_FEED_OVR_COARSE_PLUS);
            return true;
        }

        private bool FeedRateDown(Key key)
        {
            Comms.com.WriteByte((byte)GrblConstants.CMD_FEED_OVR_COARSE_MINUS);
            return true;
        }

        private bool StopJob(Key key)
        {
            runner.CallHandler(StreamingState.Stop, false);
            return true;
        }

        private bool StartJob(Key key)
        {
            Run(0);
            return true;
        }

        private bool Home(Key key)
        {
            model.ExecuteCommand(GrblConstants.CMD_HOMING);
            return true;
        }

        private bool Unlock(Key key)
        {
            model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
            return true;
        }

        private bool Reset(Key key)
        {
            Grbl.NoteUserRecovery();
            Comms.com.WriteByte((byte)GrblConstants.CMD_RESET);
            return true;
        }

        // Soft-reset, then clear the alarm ($X) once the controller has warm-restarted. One key for the common
        // "get me out of alarm" recovery (the same intent as the status-bar Reset+Unlock). Bindable, unbound by
        // default. The delay lets the controller finish its restart before $X, which it would otherwise drop.
        private bool ResetAndUnlock(Key key)
        {
            Grbl.NoteUserRecovery();
            Comms.com.WriteByte((byte)GrblConstants.CMD_RESET);
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            timer.Tick += (s, e) => { timer.Stop(); Grbl.NoteUserRecovery(); model.ExecuteCommand(GrblConstants.CMD_UNLOCK); };
            timer.Start();
            return true;
        }

        private bool FeedHold(Key key)
        {
            if (runner.MachineState != GrblStates.Idle)
                btnHold_Click(null, null);
            return runner.MachineState != GrblStates.Idle;
        }

        private bool FnKeyHandler(Key key)
        {
            if(!model.IsJobRunning)
            {
                int fkey = int.Parse(key.ToString().Substring(1));
                var macro = AppConfig.Settings.Macros.FirstOrDefault(o => o.FKey == fkey);
                if (macro != null)
                {
                    if (MacroProcessor.Run(model, macro.Name, macro.Code, macro.ConfirmOnExecute))
                        AppConfig.Settings.RecordMacroRun(macro.Id);
                    return true;
                }
            }
            return false;
        }

        #endregion

        #region UIevents

        void btnHold_Click(object sender, RoutedEventArgs e)
        {
            // Read the lateness first but SEND THE HOLD BEFORE LOGGING IT. DebugLog.Write is a disk write,
            // and putting any of it ahead of the realtime byte would mean an instrument measuring operator
            // latency had added to it - on the one command whose whole purpose is to be immediate.
            double uiLate = PollDiag.Enabled ? PollDiag.LastUiLate : 0d;

            Comms.com.WriteByte(GrblLegacy.ConvertRTCommand(GrblConstants.CMD_FEED_HOLD));

            // A real press on the record, stamped with how backed up the UI thread was when the handler
            // ran - the sampled figure, since a click handler cannot see when its own click happened. The
            // minute report says what the thread was like in general; this says what the operator got.
            if (PollDiag.Enabled)
                DebugLog.Write("poll", string.Format("FEED HOLD pressed - UI input lateness was {0:F0}ms when this handler ran", uiLate));
        }

        void btnStop_Click(object sender, RoutedEventArgs e)
        {
            runner.Abort();
        }

        // One button, two jobs, decided by the runner's own state rather than by a flag kept here - so the
        // label and the action can never disagree about which half of the peek we are in.
        void btnPeek_Click(object sender, RoutedEventArgs e)
        {
            if (runner.IsPeeking)
                runner.ResumePeek();
            else
                runner.Peek();
        }

        /// <summary>
        /// The Peek button itself, for the host to register a keyboard action against (MainWindow's
        /// registerButtonAction). Exposed rather than wrapped so the key presses the ACTUAL button - one
        /// implementation, and the key cannot drift from what clicking does. It also inherits the button's
        /// own IsEnabled, so a key can never do what a click currently cannot.
        /// </summary>
        public Button PeekButton { get { return btnPeek; } }

        void btnStart_Click(object sender, RoutedEventArgs e)
        {
            Run(0);
        }

        // Armed by selecting "Check Run" from the dropdown - NOT the same as model.IsCheckMode (which reflects
        // the controller ACTUALLY being in Check state right now). $C isn't sent here: picking the mode should
        // only be a label/intent change (Home and other Idle-gated controls must stay enabled until the
        // operator actually presses Run) - the real $C fires from Run() itself, right before it would otherwise
        // start streaming. Cleared by picking a different mode, or once Run() actually sends $C.
        // "Check Run" armed intent now lives on the runner - see JobRunner.CheckModeArmed.

        // Armed by selecting "Simulate" from the dropdown, same deferred-until-Run() idiom as checkModeArmed -
        // the connection switch to the bundled simulator only happens once the operator actually presses Run,
        // not at selection time (picking a mode from the dropdown must stay a label/intent change only).
        private bool simulateArmed = false;

        // Sets the popup's MIN width explicitly at the moment it opens, reading startPanel's already-settled
        // ActualWidth - see the XAML comment on Popup.Opened for why a live Width binding clips content on
        // the first open (a WPF Popup-layout-timing quirk, not fixable by just binding harder). MinWidth, not
        // Width: the row's width varies with whichever mode is CURRENTLY shown (btnStart.Content), and "Run"
        // is shorter than "Dry Run"/"Check Run" - a fixed Width bound to the row while it reads "Run" clipped
        // the longer entries. MinWidth keeps the popup at least as wide as the row (the original "full width"
        // ask) while still letting it grow to fit its own widest item when the row itself is narrower.
        private void StartModePopup_Opened(object sender, EventArgs e)
        {
            startModePopup.MinWidth = startPanel.ActualWidth;
        }

        // Run's mode dropdown (replaces the old right-click context menu): Run (normal) / Dry
        // Run / Check Run, each a Button in the popup tagged with which one it is. Applies the underlying mode
        // exactly as the old checkable menu items did (grbl Reset for check mode, the sender-side IsDryRunMode
        // flag for dry run - see checkModeArmed's own comment for why $C itself is deferred), then relabels
        // btnStart to match via UpdateRunButtonLabel - so the button's own text is always a live reflection
        // of the current mode, not just "whatever was last clicked" (e.g. it correctly reverts to Run if check
        // mode exits some other way, like Reset).
        private void StartMode_Click(object sender, RoutedEventArgs e)
        {
            startModePopup.IsOpen = false;

            var m = DataContext as GrblViewModel;
            if (m == null || !(sender is Button btn))
                return;

            GrblStates state = m.GrblState.State;
            switch (btn.Tag as string)
            {
                case "check":
                    m.IsDryRunMode = false;
                    runner.CheckModeArmed = true;
                    simulateArmed = false;
                    break;

                case "dryrun":
                    runner.CheckModeArmed = false;
                    simulateArmed = false;
                    if (state == GrblStates.Check)
                        Grbl.Reset();
                    m.IsDryRunMode = true;
                    break;

                case "simulate":
                    runner.CheckModeArmed = false;
                    if (state == GrblStates.Check)
                        Grbl.Reset();
                    m.IsDryRunMode = false;
                    simulateArmed = true;
                    break;

                default:   // normal Run
                    runner.CheckModeArmed = false;
                    simulateArmed = false;
                    if (state == GrblStates.Check)
                        Grbl.Reset();
                    m.IsDryRunMode = false;
                    break;
            }
            UpdateRunButtonLabel();
        }

        // Reflects the CURRENT mode, not the last dropdown click - GrblViewModel.IsCheckMode is itself derived
        // from GrblState (see its own getter), so this must be re-run on every GrblState change too (e.g. a
        // Reset elsewhere exits check mode without going through StartMode_Click at all). Also drives btnStart's
        // tooltip: disabled -> guidance on what to do first (shown even while disabled - see
        // ToolTipService.ShowOnDisabled in XAML); enabled -> what THIS press will actually do, matching the
        // selected mode - a plain "Alt+R" static tip left an operator to discover Dry Run/Check Run's real
        // effect (Z offset, spindle/coolant forced off, etc.) only by reading the dropdown's own tooltips first.
        // Shared by both Generate-first early-return branches in UpdateRunButtonLabel (pre- and post-generate) -
        // a tab that opted in via MacroProcessor.SupportsGenerateAndRun gets the mode dropdown back just to
        // offer that one entry, in either state (pressing it before Generate has run just means "build it,
        // then run it" instead of the normal two clicks).
        private void UpdateGenerateAndRunVisibility()
        {
            bool show = MacroProcessor.SupportsGenerateAndRun && MacroProcessor.ActiveGenerateAndRun != null;
            if (btnStartMode != null)
                btnStartMode.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (pnlNormalModes != null)
                pnlNormalModes.Visibility = Visibility.Collapsed;
            if (pnlGenerateAndRun != null)
                pnlGenerateAndRun.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private void GenerateAndRun_Click(object sender, RoutedEventArgs e)
        {
            startModePopup.IsOpen = false;
            MacroProcessor.ActiveGenerateAndRun?.Invoke();
        }

        // "Cycle Start"/"Start" (and the dropdown item that shares the same text) and "Feed Hold"/"Pause" -
        // see RunLabels' own comment (the single source of truth every other user-facing reference to these
        // two actions reads from too - signal tooltips, key-binding names, status messages).
        private object NormalModeLabel()
        {
            return RunLabels.CycleStart;
        }

        private void UpdateRunButtonLabel()
        {
            if (model == null || btnStart == null)
                return;

            if (btnHold != null)
                btnHold.Content = RunLabels.FeedHold;
            if (btnStartModeNormalItem != null)
                btnStartModeNormalItem.Content = NormalModeLabel();

            // A Generate-first tool tab (Start Job, Stepper Calibration, Auto Square, Surface Spoilboard,
            // Odd Jobs' job wizards) is focused: it owns no standalone Generate button of its own any more
            // (see MacroProcessor's Generate-mode plumbing) - the Run bar itself reads "Generate" (gated on
            // IsGenerateReady) until the tab has built its program, then flips to plain "Run" (or, for a tab
            // that opted in via AllowRunModesWhenGenerated, the normal mode dropdown - see below).
            if (MacroProcessor.SupportsGenerateMode && !MacroProcessor.IsProgramGenerated)
            {
                btnStart.Content = FindResource("GenerateLabel");
                IsRunActionEnabled = IsRunEnabled && MacroProcessor.IsGenerateReady;
                IsGenerateActionReady = IsRunActionEnabled;
                // Say WHY it is refusing, same as the normal-Run path below. This branch used to return here
                // with the generic text, and since every Generate-first tab reaches the bar through exactly
                // this branch, MacroProcessor.GenerateBlockedReason was never once displayed - including for
                // the work order whose unreadable validation failure is the reason it exists. Fall back to
                // the generic text only when no tab published a reason, or when the bar is disabled for a
                // reason that has nothing to do with the gate (disconnected, mid-job: IsRunEnabled false).
                string genBlocked = MacroProcessor.GenerateBlockedReason;
                btnStart.ToolTip = IsRunActionEnabled ? FindResource("GenerateTipReady")
                                 : IsRunEnabled && !string.IsNullOrEmpty(genBlocked) ? (object)genBlocked
                                 : FindResource("GenerateTipDisabled");
                UpdateGenerateAndRunVisibility();
                return;
            }
            // Program's generated (or this isn't a Generate-first tab at all). Most Generate-first tabs are
            // pure setup/probing macros where Dry Run/Check Run/Simulate don't mean anything, so they stay
            // hidden even now - only a tab that explicitly opted in (Odd Jobs' cutting wizards - a generated
            // program there IS real toolpath worth dry-running) falls through to the normal mode-dropdown
            // logic below instead.
            if (MacroProcessor.SupportsGenerateMode && !MacroProcessor.AllowRunModesWhenGenerated)
            {
                btnStart.Content = NormalModeLabel();
                IsRunActionEnabled = IsRunEnabled;
                IsGenerateActionReady = false;
                btnStart.ToolTip = FindResource("StartTipNormal");
                UpdateGenerateAndRunVisibility();
                return;
            }
            if (btnStartMode != null)
                btnStartMode.Visibility = Visibility.Visible;
            if (pnlNormalModes != null)
                pnlNormalModes.Visibility = Visibility.Visible;
            if (pnlGenerateAndRun != null)
                pnlGenerateAndRun.Visibility = Visibility.Collapsed;
            IsRunActionEnabled = IsRunEnabled;
            IsGenerateActionReady = false;

            // Neither mode is ever saved to config (IsDryRunMode is a plain in-memory GrblViewModel field,
            // always false on a fresh instance; IsCheckMode is a live read of GrblState.State - see their own
            // declarations) - so there is nothing here to "reset on startup". What LOOKED like the selection
            // surviving a restart was actually the CONTROLLER genuinely still sitting in its own real Check
            // state from before (grblHAL has no auto-exit for $C - see ResetRunModeAfterJob), which a fresh
            // reconnect would truthfully re-report. Belt-and-suspenders anyway: before a real connection
            // exists (GrblState still Unknown - the pre-connect default), neither mode is meaningful, so
            // always show plain Run regardless of whatever IsCheckMode/IsDryRunMode happen to read right now.
            bool connected = model.GrblState.State != GrblStates.Unknown;
            // checkModeArmed (picked from the dropdown, $C not sent yet - see its own comment) reads the same
            // as actually being in Check state (a real, already-running check) - both mean "Run will behave
            // as Check Run", just at different points before/after the operator actually presses it.
            bool showCheck = runner.CheckModeArmed || (connected && model.IsCheckMode);
            // simulateActive (the run already switched connections and is streaming against the sim right
            // now) reads the same as simulateArmed (picked but not yet pressed) - both mean "this run is/will
            // be against the simulator", matching checkModeArmed/model.IsCheckMode's own before/after pairing.
            bool showSimulate = simulateArmed || runner.SimulateActive;
            btnStart.Content = showCheck ? FindResource("StartModeCheck")
                              : showSimulate ? FindResource("StartModeSimulate")
                              : connected && model.IsDryRunMode ? FindResource("StartModeDryRun")
                              : NormalModeLabel();
            // Branch on IsRunActionEnabled, which is what actually gates the button - NOT IsRunEnabled, which
            // is only half of it (IsRunActionEnabled = IsRunEnabled && MacroProcessor.IsGenerateReady). With
            // the old test, a tab that had blocked generation left the button DISABLED wearing an ENABLED
            // tooltip: it greyed out and, hovered, cheerfully described the run it was refusing to start.
            // Reported against a work order whose drill sizes failed validation - "it doesn't tell me what it
            // doesn't like" - and the reason was sitting in the tab's warnings panel the whole time.
            //
            // MacroProcessor.GenerateBlockedReason is that reason, published by whichever tab set the gate.
            // Empty falls back to the generic text, which is right for "nothing loaded at all".
            string blocked = MacroProcessor.GenerateBlockedReason;
            btnStart.ToolTip = !IsRunActionEnabled
                                  ? (IsRunEnabled && !string.IsNullOrEmpty(blocked)
                                        ? (object)blocked
                                        : FindResource("StartTipDisabled"))
                              : showCheck ? FindResource("StartTipCheck")
                              : showSimulate ? FindResource("StartTipSimulate")
                              : connected && model.IsDryRunMode ? FindResource("StartTipDryRun")
                              : FindResource("StartTipNormal");
        }

        #endregion

        // The streaming state machine itself lives in CNC.Core.JobRunner as of step 4c-4 - Run, the six
        // Streaming* handlers, ResponseReceived's flow control, SendNextLine and GrblStateChanged. What is
        // left here is the operator's side of it: the DependencyProperties the XAML binds to, the run button
        // and its mode dropdown, the keyboard shortcuts, and the handful of host services the engine asks for
        // (words, a wait cursor, a timer, the marshals). The forwarders below keep every existing caller -
        // MainWindow.RunControl.*, JobView - spelled exactly as before.

        // The pump-stall watchdog's timer. It stays on this side because its PRIORITY is the point: a
        // Background-priority DispatcherTimer can never preempt streaming or operator input, and it is a
        // watchdog - being late is harmless, being in the way is not. The engine owns the decision (is the
        // pump actually stalled?), this owns the clock.
        private DispatcherTimer idleKickTimer;

        // Tell the engine how to reach the operator. Every one of these is optional to the engine and each
        // unset default is the headless one - registering them is what makes it a desktop sender rather than
        // a server. See JobRunner's "Host seams" region for what each is for.
        private void RegisterEngineSeams()
        {
            // The engine names a message, this resolves it - the strings are JobControl.xaml's own resources,
            // localized per-locale like every other UI string. Core has no dictionary that contains them (it
            // has its OWN LibStrings, which is exactly how a FindResource in the wrong assembly resolves to
            // nothing and still compiles).
            runner.Localizer = key => FindResource(key) as string;

            // DeclaredStock, NOT the .Stock property - .Stock falls back to the machine's FULL Z travel range
            // as a conservative default when the program has no (STOCK ...) comment, which is right for other
            // features but wildly wrong as a dry-run clearance. No declaration = 0 extra clearance.
            runner.DeclaredStockZ = () => ProgramView.LoadedJob != null && ProgramView.LoadedJob.IsLoadedJob
                                            ? (ProgramView.LoadedJob.DeclaredStock?.Z ?? 0d) : 0d;

            runner.BusyCursor = () => new UIUtils.WaitCursor();

            // Two marshals, and the difference is deliberate - the priorities stay here in the WPF host rather
            // than inside the now-portable pump. Control flow (job finished / error) at Normal, because the
            // state machine must not wait behind display work; the coalesced per-line status markers at
            // Background, because they must never compete with the streaming itself or with operator input.
            runner.ControlMarshal = a => Dispatcher.BeginInvoke(a, DispatcherPriority.Normal);
            runner.DisplayMarshal = a => Dispatcher.BeginInvoke(a, DispatcherPriority.Background);

            // Read live, not captured - a Settings change applies to the next line streamed.
            runner.GetSendComments = () => AppConfig.Settings.Base.SendComments;
            runner.GetStartSimulator = () => AppConfig.Settings.Base.StartSimulator;

            // The mirror of PrepareRun: a "Simulate" run switched the live connection to the bundled
            // simulator, so the end of the run switches it back - whatever ended it. See SimulatorManager.
            runner.RestoreAfterRun = () => SimulatorManager.RestoreConnectionAfterSimulate?.Invoke();

            // Resolved lazily so it does not force GCode.File creation during early startup.
            runner.DefaultSource = () => GCode.File;

            // Unguarded on purpose: this is the "set the poll rate" primitive the engine drives (MPG taking
            // control stops polling outright). EnablePolling below is the guarded variant this control uses
            // for its own tab-activation bookkeeping.
            runner.SetPolling = enable => model?.Poller.SetState(enable ? AppConfig.Settings.Base.PollInterval : 0);

            runner.RequestIdleKick = ArmIdleKick;
            runner.CancelIdleKick = () => idleKickTimer?.Stop();

            // Core states the condition, this words it. Both are load-time warnings about the program that
            // was just opened, raised before the engine settles the run controls.
            runner.LoadedJobWarning = warning =>
            {
                switch (warning)
                {
                    case JobRunner.JobLoadWarning.ToolReferenceNotSet:
                        AppDialogs.Show(string.Format((string)FindResource("JobToolReference"), runner.Source.ToolChanges), "ioSender", MessageBoxButton.OK, MessageBoxImage.Warning);
                        break;

                    case JobRunner.JobLoadWarning.NotHomedForPredefinedPosition:
                        AppDialogs.Show((string)FindResource("JobG28G30"), "ioSender", MessageBoxButton.OK, MessageBoxImage.Warning);
                        break;
                }
            };
        }

        // (Re)arm the pump-stall watchdog: if the controller is still idle a short while from now while the
        // pump still thinks a job is in flight, the pump has stalled - nudge it to resume sending / finish.
        // One-shot; re-armed on each idle report and cancelled by any non-idle report (see the engine's
        // GrblStateChanged, which drives both through RequestIdleKick/CancelIdleKick).
        private void ArmIdleKick()
        {
            if (idleKickTimer == null)
            {
                idleKickTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(700)
                };
                idleKickTimer.Tick += (s, e) =>
                {
                    idleKickTimer.Stop();
                    runner.OnIdleKick();
                };
            }
            idleKickTimer.Stop();
            idleKickTimer.Start();
        }

        #region Engine forwarders
        // Kept so every existing caller - MainWindow.RunControl.Run/Source, JobView's RewindFile/CallHandler -
        // reads exactly as it did before the engine moved. Same approach as MacroProcessor.Run forwarding to
        // MacroRunner.Run: relocating the code should not churn 17 unrelated call sites.

        /// <summary>The engine instance itself - for host wiring that needs the real JobRunner (the
        /// command channel's run-control door, MainWindow's MachineCommandChannel). Everything else
        /// should keep using the forwarders below.</summary>
        public JobRunner Runner { get { return runner; } }

        /// <summary>The program the streamer reads - a tool can point this at its own in-memory program.</summary>
        public IProgramSource Source
        {
            get { return runner.Source; }
            set { runner.Source = value; }
        }

        // honorActiveProgram: when a wizard tab is up it registers its program as the active program
        // (MacroProcessor.ActiveRun). A fresh (idle) Run then runs THAT instead of the loaded job - so one
        // Run runs whatever program is active, loaded file or wizard. The internal stream-starters that
        // already have a Source primed (the in-place run, StartLoadedJob) pass false so they don't re-enter it.
        public void Run(int fromBlock, bool honorActiveProgram = true)
        {
            // Core states the condition (JobRunner.ToolOffsetMissingForProgram), this words it. One-shot per
            // Run: if the operator takes the offer, the remedy's own completion calls back in here and by
            // then an offset IS applied, so the gate is false and the run proceeds - no need for a flag.
            if (!referencingForRun && runner.ToolOffsetMissingForProgram())
            {
                if (!OfferToolReferenceBeforeRun(fromBlock, honorActiveProgram))
                    return;
            }

            runner.Run(fromBlock, honorActiveProgram);
        }

        // Set only while the pre-run reference program is itself being streamed, so its own Run does not
        // re-enter the gate.
        private bool referencingForRun;

        /// <summary>
        /// The loaded program never changes tools and no tool length offset is applied, so its Z numbers are
        /// out by the reference tool's length. Offer to measure the tool that is actually in the spindle
        /// before streaming. Returns true to run now, false if the run was deferred or cancelled.
        /// </summary>
        private bool OfferToolReferenceBeforeRun(int fromBlock, bool honorActiveProgram)
        {
            // A program that cancels the offset throws away anything the reference step applies - its first
            // line is G49 and that is the end of the matter - so for those the offer has to cover BOTH steps
            // or it is worthless. ONE prompt, not two: the operator was explicit about not being walked
            // through a dialog per step.
            var cancelling = Source.Data.Where(blk => blk.HasToolOffsetCancel).ToList();
            var answer = AppDialogs.Show(Window.GetWindow(this),
                                         (string)FindResource(cancelling.Count > 0
                                                              ? "JobNoOffsetAndG49" : "JobNoToolChangeNoOffset"),
                                         "ioSender",
                                         MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);

            if (answer == MessageBoxResult.Cancel)
                return false;
            if (answer == MessageBoxResult.No)
                return true;        // run it as written - the operator's call

            // ---- NO STORED BASELINE MEANS THIS REMEDY CANNOT DELIVER --------------------------------
            // tlo.macro MEASURES a tool against #<_tlo_ref>; with #<_tlo_ref> at 0 it instead makes the tool
            // in the spindle the new reference and applies no offset at all. That is the right behaviour for
            // a first-ever reference and completely wrong here: the work Z0 already on the machine was stored
            // against the OLD reference, so silently re-baselining onto the cutter redefines the frame that
            // Z0 lives in and every depth in the program moves with it. Observed 2026-10-31 - the remedy ran,
            // $TLR went true, and the offset was still zero, which is also why the prompt came back.
            //
            // Named parameters do not survive a controller reset, so #<_tlo_ref> being 0 says nothing about
            // whether a reference exists - the machine-wide one is held app-side in TloRefBaseline. Zero
            // THERE means no reference has ever been taught, and then there is genuinely nothing to measure
            // against. Say so rather than doing the destructive thing quietly.
            double baseline = AppConfig.Settings.Base.TloRefBaseline;
            if (baseline == 0d)
            {
                AppDialogs.Show(Window.GetWindow(this), (string)FindResource("JobNoTloBaseline"), "ioSender",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            // What is in the spindle is a CUTTING TOOL: a job is about to run. tlo.macro reads the tool id
            // only to pick which probe input to watch, and 8 means the 3D probe stylus - which probes the
            // MAIN input because it must not bear down on the puck. Sending 8 for a rigid cutter would watch
            // an input the cutter never closes, and the probe would drive into the toolsetter rather than
            // stop at it. So never 8 here, whatever the controller currently reports as the tool number.
            int toolId;
            if (!int.TryParse(model.Tool, System.Globalization.NumberStyles.Integer,
                              System.Globalization.CultureInfo.InvariantCulture, out toolId)
                || toolId == 8 || toolId <= 0)
                toolId = 1;

            var b = new System.Text.StringBuilder();
            b.AppendLine("(Reference the tool in the spindle - the loaded program never changes tools)");
            b.AppendLine("G21 G90 G94 G17");

            // LOAD THE BASELINE FIRST, exactly as Setup does (StartJobView.BuildProgram) - this is an INPUT
            // to tlo.macro, not a reset. It is what turns the call from "make this tool the reference" into
            // "measure this tool against the reference the machine was taught", which is the only version
            // that leaves the stored work Z0 meaning what it meant. Decided here in C# from the controller's
            // own $TLR report rather than with an O-word IF in the streamed program: a bare ELSE/ENDIF is
            // dropped by the line pipeline and wedges the controller's o-word engine.
            MacroProcessor.EmitTloBaseline(l => b.AppendLine(l), model.IsTloReferenceSet, baseline);
            MacroProcessor.EmitTloReference(l => b.AppendLine(l), toolId,
                string.IsNullOrEmpty(model.WorkCoordinateSystem) ? "G54" : model.WorkCoordinateSystem);

            // ---- HAND THE PROGRAM OFF OVER THE WORK, NOT FROM THE PARK -------------------------------
            // EmitTloReference's documented post-condition is "LEAVES THE MACHINE PARKED AT G30", which is
            // beside the toolsetter and nowhere near the stock. Streaming a program from there is the
            // lift-before-traverse hazard one level up: a post whose first motion is a bare XY rapid would
            // cross the whole table at G30's height, and one that opens with a work-coordinate G0 to its
            // clearance plane would DESCEND to that height while still over G30 and then cross low.
            //
            // So finish over the work origin at machine top. G0 X0 Y0 names no Z, so it traverses at the
            // height the G53 above put it at - machine top, the only height guaranteed clear for any tool.
            // The program's own first Z move then descends over the stock, and its first XY runs inside the
            // footprint it is about to cut.
            //
            // THE PROGRAM'S OWN FIRST XY when the parse can give one, the work origin otherwise.
            //
            // The origin was the only destination at first, on the grounds that Setup proves it clear - which
            // is true, and still the wrong place to stand: a program that descends before it finishes
            // positioning cuts from wherever it starts to wherever it is going, and the origin only makes
            // that trench shorter. The one position that removes it is the point the program is about to work
            // at, so there is nothing left to traverse at depth. Asked for 2026-10-31 after exactly that
            // trench, by an operator pointing out the extents already come out of the same token walk.
            //
            // Null when the first motion names no X or Y - then fall back to the origin rather than inventing
            // a number, and the origin is still the proven-clear point it always was.
            // A program that starts with a G53 move names a MACHINE position: go there in the same frame, naming
            // only the axes it names (the other one is NaN).
            double[] firstXY = Source.Parser?.FirstMotionXY;
            bool firstIsMachine = firstXY != null && Source.Parser.FirstMotionIsMachine;
            b.AppendLine("G53 G0 Z0");
            if (firstIsMachine)
                b.AppendLine("G53 G0"
                    + (double.IsNaN(firstXY[0]) ? string.Empty : string.Format(System.Globalization.CultureInfo.InvariantCulture, " X{0:0.###}", firstXY[0]))
                    + (double.IsNaN(firstXY[1]) ? string.Empty : string.Format(System.Globalization.CultureInfo.InvariantCulture, " Y{0:0.###}", firstXY[1])));
            else if (firstXY != null)
                b.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                           "G0 X{0:0.###} Y{1:0.###}", firstXY[0], firstXY[1]));
            else
                b.AppendLine("G0 X0 Y0");
            DebugLog.Write("run", firstXY != null
                ? string.Format("Pre-run park: program's first XY {0:0.###},{1:0.###}{2}", firstXY[0], firstXY[1], firstIsMachine ? " (machine)" : string.Empty)
                : "Pre-run park: no first XY from the parse - using the work origin");

            referencingForRun = true;
            bool started = MacroProcessor.Run(model, "Reference tool before job", b.ToString(), false, false,
                ok => {
                    referencingForRun = false;

                    // NOT gated on ok. That flag is the controller's own "Pgm End", and this program has no
                    // program end, so it comes back false on a run that worked - measured 2026-10-31, the
                    // offset was applied and this callback still said no, which silently skipped both the
                    // strip and the start. Ask whether the offset is actually in force instead, with a fresh
                    // $G. Anything but true is a refusal: null means the controller could not be asked, and
                    // stripping a G49 without an offset to protect would make the depths worse, not better.
                    bool? applied = runner.ToolOffsetApplied();
                    DebugLog.Write("run", string.Format(
                        "Reference-before-run finished: onDone={0}, offset applied now={1}",
                        ok, applied.HasValue ? applied.Value.ToString() : "unknown"));
                    if (applied != true)
                        return;

                    // AFTER the reference, not before: if the probe fails the operator's program is still
                    // exactly as they wrote it.
                    StripToolOffsetCancel(cancelling);
                    Run(fromBlock, honorActiveProgram);
                });

            if (!started)
                referencingForRun = false;

            return false;       // either the remedy is running and will start the job, or it never started
        }

        // No lookbehind. It used to begin (?<![0-9.]) to keep the match off the inside of a number, and that
        // was the bug: blocks are stored with their spaces stripped, so the line arrives as "G90G21G49G17F4000"
        // where the character before the G is the "1" of G21 - the guard refused every real case. The
        // lookbehind was never needed anyway: a G cannot be part of a number, and "G149" does not match
        // because 0* takes nothing and "49" then has to line up against "14". The LOOKAHEAD stays, so a
        // hypothetical G49.x or G490 is left alone.
        private static readonly System.Text.RegularExpressions.Regex _g49Word =
            new System.Text.RegularExpressions.Regex(@"[Gg]0*49(?![0-9.])");

        /// <summary>
        /// Remove the G49 word from the blocks that carry it, so the tool length offset measured a moment ago
        /// survives into the program. Consented to on the pre-run prompt, never silent.
        /// </summary>
        /// <remarks>
        /// 🔴 THIS EDITS WHAT THE CONTROLLER WILL SEE, which is otherwise forbidden here - a parser gap that
        /// rewrote a program silently dropped whole blocks and crashed the machine. Three things keep this on
        /// the right side of that rule and all three are load-bearing:
        ///
        /// 1. The operator agreed to it on a prompt that said so, and it is written to the job log. Nothing
        ///    happens quietly.
        /// 2. A WORD is removed, not a block. Block count, line numbering and every index the streamer and
        ///    the program list hold stay exactly as they were - the crash was caused by blocks disappearing.
        /// 3. The blocks were identified from the PARSER's own Commands.G49 token, so a "G49" inside a
        ///    comment is not touched, and the regex then removes only a standalone G49 word.
        ///
        /// Not written back to the file, and lost on reload - this is a decision about one run.
        ///
        /// WHY NOT SUBSTITUTE G54, as first suggested: G49 and G54 are different modal groups, and that
        /// program selects no WCS anywhere in 67,554 blocks - it inherits whatever is active. Writing G54 in
        /// would force work coordinate system 1 and silently relocate the origin the day the job is run in
        /// G55. Removing the word leaves every other modal state the program set exactly as it was.
        /// </remarks>
        private void StripToolOffsetCancel(System.Collections.Generic.List<GCodeBlock> blocks)
        {
            // Logged even when there is nothing to do. "No line appeared" said only that this method had
            // returned early, which could have meant the detector found nothing OR the regex matched nothing -
            // two different bugs, and one round trip on real hardware was spent not knowing which.
            DebugLog.Write("run", string.Format("StripToolOffsetCancel: {0} block(s) flagged", blocks?.Count ?? 0));
            if (blocks == null || blocks.Count == 0)
                return;

            foreach (var blk in blocks)
            {
                string before = blk.Data;
                string after = _g49Word.Replace(before, string.Empty).TrimEnd();
                if (after == before)
                {
                    DebugLog.Write("run", string.Format(
                        "StripToolOffsetCancel: line {0} flagged but NO G49 word matched in '{1}'",
                        blk.LineNum, before));
                    continue;
                }

                blk.Data = after;
                // The operator's own log, not just the debug channel: a run that behaved differently from
                // the file on disk has to be answerable afterwards.
                model.LogDetail(string.Format(
                    "Tool length offset kept: removed G49 from line {0} - '{1}' is now '{2}'",
                    blk.LineNum, before.Trim(), after.Trim()), false);
                DebugLog.Write("run", string.Format("StripToolOffsetCancel: line {0} '{1}' -> '{2}'",
                    blk.LineNum, before.Trim(), after.Trim()));
            }
        }

        // Step 7 (unified streaming engine): start the just-pushed/loaded macro program through the
        // ordinary streaming path, flagged as a macro run (skips the dry-run Z-shift preamble; unattended
        // additionally auto-answers prompts/holds - see JobRunner.ArmMacroRun). honorActiveProgram: false,
        // same as every internal starter with a Source already primed - a wizard tab is typically the
        // caller here, and re-entering its ActiveRun would recurse.
        public void RunMacro(bool unattended)
        {
            runner.ArmMacroRun(unattended);
            runner.Run(0, false);
        }

        public bool CallHandler(StreamingState state, bool always)
        {
            return runner.CallHandler(state, always);
        }

        public void RewindFile()
        {
            runner.RewindFile();
        }

        public void SendRTCommand(string command)
        {
            runner.SendRTCommand(command);
        }

        #endregion
    }
}
