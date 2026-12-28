/*
 * JogBaseControl.xaml.cs - part of CNC Controls library
 *
 * v0.47 / 2026-03-26 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2020-2026, Io Engineering (Terje Io)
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
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CNC.Core;

namespace CNC.Controls
{
    /// <summary>
    /// Interaction logic for JogControl.xaml
    /// </summary>
    public partial class JogBaseControl : UserControl
    {
        private string mode = "G21"; // Metric
        private bool softLimits = false;
        private int distance = 2, feedrate = 2;
        private double limitSwitchesClearance = .5d, position = 0d;
        private bool jogIsContinuous = false;   // last jog was continuous (selected Continuous, or a Shift/Ctrl+Shift speed tier) - so cancel on release
        private System.Windows.Threading.DispatcherTimer holdTimer;  // tap-vs-hold timer for a UI arrow while Continuous is selected
        private string holdCmd;                 // the axis command captured on press, decided on release/timeout
        private bool holdFired;                 // the hold threshold elapsed -> a continuous jog was started
        private const int HoldThresholdMs = 250;
        private JogButton pressed;              // the button whose press is in charge; null = whatever is held is ignored
        // A continuous jog was started and nothing has stopped it yet. Static: the pad on the Job tab and the
        // one in the run strip are separate instances, and either must be able to stop the other's jog.
        private static bool continuousRunning = false;
        private static DateTime continuousSentUtc;
        private KeypressHandler keyboard;
        private static bool keyboardMappingsOk = false;
        private static volatile int jogAxis = -1;
        private static bool _uiSelectionRestored = false;   // restore the saved jog selection only once per run

        // The overlapping-unacknowledged-$J guard now lives in CNC.Core.JogGate, shared with the Xbox
        // controller's D-pad (ControllerMapper.JogStep) - which built and sent its own $J and so was never
        // covered by the private statics that used to sit here, leaving the 2026-07-15 wedge fully
        // reproducible from the gamepad. See JogGate for the hardware evidence and the reasoning.

        private const Key xplus = Key.J, xminus = Key.H, yplus = Key.K, yminus = Key.L, zplus = Key.I, zminus = Key.M, aplus = Key.U, aminus = Key.N;

        public JogBaseControl()
        {
            InitializeComponent();

            // JogData is a shared singleton: keep the existing instance so the distance/speed/Continuous
            // selection survives a second jog panel being built (flyout, view switch, reconnect). Recreating
            // it here reset the selection to defaults, and the once-per-run RestoreUiSelection guard meant it
            // was never restored - so Continuous (and the chosen step/feed) silently reverted.
            if (JogData == null)
                JogData = new JogViewModel();

            Focusable = true;
        }

        public static JogViewModel JogData { get; private set; }
        public string MenuLabel { get { return (string)FindResource("MenuLabel"); } }

        // Arrows-only mode for embedding (e.g. the run bar): hide the Distance/Feed selector column and pull the
        // arrow pad flush left, so only the jog buttons show. The distance/feed selection then comes from the Jog
        // tab / UI Jogging panel via the shared JogData.
        public static readonly DependencyProperty ArrowsOnlyProperty =
            DependencyProperty.Register(nameof(ArrowsOnly), typeof(bool), typeof(JogBaseControl), new PropertyMetadata(false));
        public bool ArrowsOnly
        {
            get { return (bool)GetValue(ArrowsOnlyProperty); }
            set { SetValue(ArrowsOnlyProperty, value); }
        }

        private void Model_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GrblViewModel.MachinePosition) || e.PropertyName == nameof(GrblViewModel.GrblState))
            {
                if ((sender as GrblViewModel).GrblState.State != GrblStates.Jog)
                    jogAxis = -1;
            }
        }

        private void JogControl_Loaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is GrblViewModel)
            {
                // Mirror the DRO/model rule (Grbl.cs: IsMetric = $13 != 1): only an explicit $13=1 means
                // inches. GetInteger returns -1 when $13 is absent (or not yet loaded) - default that to
                // metric, otherwise the jog panel silently falls back to G20 + imperial step presets while
                // the DRO stays in mm.
                mode = GrblSettings.GetInteger(GrblSetting.ReportInches) == 1 ? "G20" : "G21";
                softLimits = !(GrblInfo.IsGrblHAL && GrblSettings.GetInteger(grblHALSetting.SoftLimitJogging) == 1) && GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) == 1;

                if (DebugLog.Enabled)
                    DebugLog.Write("jog", string.Format("JogControl loaded: softLimits={0} $20={1} $40={2} isGrblHAL={3}",
                        softLimits, GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable), GrblSettings.GetInteger(grblHALSetting.SoftLimitJogging), GrblInfo.IsGrblHAL));
                limitSwitchesClearance = GrblSettings.GetDouble(GrblSetting.HomingPulloff);

                JogData.SetMetric(mode == "G21");

                // Restore last session's distance/speed selection (once per run), then start persisting changes.
                if (!_uiSelectionRestored)
                {
                    JogData.RestoreUiSelection();
                    _uiSelectionRestored = true;
                }

                // If the user placed the "UI Jogging" slider panel (main page or flyout), it now
                // provides the distance/feed selection - hide the in-panel radio selectors.
                if (ArrowsOnly || (MainPanelRegistry.LayoutEnabled &&
                     (AppConfig.Settings.Base.MainPanels.Contains("UIJogging") || AppConfig.Settings.Base.LeftPanels.Contains("UIJogging") || AppConfig.Settings.Base.FlyoutItems.Contains("UIJogging"))))
                {
                    selectorPanel.Visibility = Visibility.Collapsed;
                    arrowPanel.Margin = ArrowsOnly ? new Thickness(0) : new Thickness(5, 10, 5, 0);
                }

                // Controller (Xbox) jogging mirrors the on-screen UI jog panel's selected distance/feed (the 2x4
                // grid / sliders). Set unconditionally on every load so the live view-model always has these,
                // regardless of which jog control happened to trip the one-shot keyboardMappingsOk guard first -
                // otherwise ControllerMapper falls back to the keyboard step distance and slow feed.
                var gvm = DataContext as GrblViewModel;
                // Use the retained discrete selection (SelectedDistance/SelectedFeedrate via DistanceIndex/FeedIndex)
                // - the same value the 2x4 grid highlights - NOT Distance/FeedRate, whose Distance is -1 while
                // StepSize is Continuous (keyboard jogging flips it there), which made the controller fall back to
                // the keyboard step size instead of the chosen UI jog distance.
                gvm.JogDistanceProvider = () => JogData.SelectedDistance;
                gvm.JogFeedProvider = () => JogData.SelectedFeedrate;
                gvm.CycleJogFeed = dir => JogData.FeedIndex = JogData.FeedIndex + dir;   // controller bumpers
                gvm.CycleJogDistance = dir => JogData.DistanceIndex = JogData.DistanceIndex + dir;   // assignable controller action

                if (!keyboardMappingsOk)
                {
                    if (softLimits)
                        (DataContext as GrblViewModel).PropertyChanged += Model_PropertyChanged;

                    keyboard = (DataContext as GrblViewModel).Keyboard as KeypressHandler;

                    keyboardMappingsOk = true;

                    // Keyboard arrows jog through the keyboard's own continuous path (its Slow/Fast/Step config),
                    // independent of the on-screen UI selection - so no cursor-key handlers are registered here.

                    keyboard.AddHandler(xplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogXplus, false);
                    keyboard.AddHandler(xplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                    keyboard.AddHandler(xminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogXminus, false);
                    keyboard.AddHandler(xminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                    keyboard.AddHandler(yplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogYplus, false);
                    keyboard.AddHandler(yplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                    keyboard.AddHandler(yminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogYminus, false);
                    keyboard.AddHandler(yminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                    keyboard.AddHandler(zplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogZplus, false);
                    keyboard.AddHandler(zplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                    keyboard.AddHandler(zminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogZminus, false);
                    keyboard.AddHandler(zminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);

                    if (GrblInfo.AxisLetterToIndex('A') >= 0)
                    {
                        keyboard.AddHandler(aplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogAplus, false);
                        keyboard.AddHandler(aplus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                        keyboard.AddHandler(aminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogAminus, false);
                        keyboard.AddHandler(aminus, ModifierKeys.Control | ModifierKeys.Shift, KeyJogCancel, true);
                    }
                    if (GrblInfo.AxisLetterToIndex('B') >= 0)
                    {
                        keyboard.AddFunction(KeyJogBplus, null);
                        keyboard.AddFunction(KeyJogBminus, null);
                    }
                    if (GrblInfo.AxisLetterToIndex('C') >= 0)
                    {
                        keyboard.AddFunction(KeyJogCplus, null);
                        keyboard.AddFunction(KeyJogCminus, null);
                    }
                    if (GrblInfo.AxisLetterToIndex('U') >= 0)
                    {
                        keyboard.AddFunction(KeyJogUplus, null);
                        keyboard.AddFunction(KeyJogUminus, null);
                    }
                    if (GrblInfo.AxisLetterToIndex('V') >= 0)
                    {
                        keyboard.AddFunction(KeyJogVplus, null);
                        keyboard.AddFunction(KeyJogVminus, null);
                    }
                    if (GrblInfo.AxisLetterToIndex('W') >= 0)
                    {
                        keyboard.AddFunction(KeyJogWplus, null);
                        keyboard.AddFunction(KeyJogWminus, null);
                    }
                    
                    // UI-jog selection shortcuts (NumPad picks the on-screen distance/feed preset; End cancels) -
                    // always registered: UI jogging is always available.
                    keyboard.AddHandler(Key.End, ModifierKeys.None, EndJog, false);

                    keyboard.AddHandler(Key.NumPad0, ModifierKeys.Control, JogStep0);
                    keyboard.AddHandler(Key.NumPad1, ModifierKeys.Control, JogStep1);
                    keyboard.AddHandler(Key.NumPad2, ModifierKeys.Control, JogStep2);
                    keyboard.AddHandler(Key.NumPad3, ModifierKeys.Control, JogStep3);
                    keyboard.AddHandler(Key.NumPad4, ModifierKeys.Control, JogFeed0);
                    keyboard.AddHandler(Key.NumPad5, ModifierKeys.Control, JogFeed1);
                    keyboard.AddHandler(Key.NumPad6, ModifierKeys.Control, JogFeed2);
                    keyboard.AddHandler(Key.NumPad7, ModifierKeys.Control, JogFeed3);

                    keyboard.AddHandler(Key.NumPad2, ModifierKeys.None, FeedDec);
                    keyboard.AddHandler(Key.NumPad4, ModifierKeys.None, StepDec);
                    keyboard.AddHandler(Key.NumPad6, ModifierKeys.None, StepInc);
                    keyboard.AddHandler(Key.NumPad8, ModifierKeys.None, FeedInc);
                }
            }
        }

        private bool KeyJogCancel(Key key)
        {
            if (JogData.StepSize == JogViewModel.JogStep.Continuous || jogIsContinuous)
            {
                while (Comms.com.OutCount != 0) ;
                Comms.com.WriteByte(GrblConstants.CMD_JOG_CANCEL);
            }
            return true;
        }

        private bool KeyJogXplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand(GrblInfo.LatheModeEnabled ? "Z+" : "X+");

            return true;
        }

        private bool KeyJogXminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand(GrblInfo.LatheModeEnabled ? "Z-" : "X-");

            return true;
        }

        private bool KeyJogYplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand(GrblInfo.LatheModeEnabled ? "X-" : "Y+");

            return true;
        }

        private bool KeyJogYminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand(GrblInfo.LatheModeEnabled ? "X+" : "Y-");

            return true;
        }

        private bool KeyJogZplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating && !GrblInfo.LatheModeEnabled)
                JogCommand("Z+");

            return true;
        }

        private bool KeyJogZminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating && !GrblInfo.LatheModeEnabled)
                JogCommand("Z-");

            return true;
        }

        private bool KeyJogAplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("A+");

            return true;
        }

        private bool KeyJogAminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("A-");

            return true;
        }

        private bool KeyJogBplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("B+");

            return true;
        }

        private bool KeyJogBminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("B-");

            return true;
        }

        private bool KeyJogCplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("C+");

            return true;
        }

        private bool KeyJogCminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("C-");

            return true;
        }

        private bool KeyJogUplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("U+");

            return true;
        }

        private bool KeyJogUminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("U-");

            return true;
        }

        private bool KeyJogVplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("V+");

            return true;
        }

        private bool KeyJogVminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("V-");

            return true;
        }

        private bool KeyJogWplus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("W+");

            return true;
        }

        private bool KeyJogWminus(Key key)
        {
            if (keyboard.CanJog2 && !keyboard.IsRepeating)
                JogCommand("W-");

            return true;
        }

        private void distance_Click(object sender, RoutedEventArgs e)
        {
            distance = int.Parse((string)(sender as RadioButton).Tag);
        }

        private void feedrate_Click(object sender, RoutedEventArgs e)
        {
            feedrate = int.Parse((string)(sender as RadioButton).Tag);
        }

        private bool EndJog(Key key)
        {
            if (!keyboard.IsRepeating && keyboard.IsJogging)
                JogCommand("stop");

            return keyboard.IsJogging;
        }

        private bool JogStep0(Key key)
        {
            JogData.StepSize = JogViewModel.JogStep.Step0;

            return true;
        }

        private bool JogStep1(Key key)
        {
            JogData.StepSize = JogViewModel.JogStep.Step1;

            return true;
        }

        private bool JogStep2(Key key)
        {
            JogData.StepSize = JogViewModel.JogStep.Step2;

            return true;
        }

        private bool JogStep3(Key key)
        {
            JogData.StepSize = JogViewModel.JogStep.Step3;

            return true;
        }

        private bool JogFeed0(Key key)
        {
            JogData.Feed = JogViewModel.JogFeed.Feed0;

            return true;
        }

        private bool JogFeed1(Key key)
        {
            JogData.Feed = JogViewModel.JogFeed.Feed1;

            return true;
        }

        private bool JogFeed2(Key key)
        {
            JogData.Feed = JogViewModel.JogFeed.Feed2;

            return true;
        }

        private bool JogFeed3(Key key)
        {
            JogData.Feed = JogViewModel.JogFeed.Feed3;

            return true;
        }

        private bool FeedDec(Key key)
        {
            JogData.FeedDec();

            return true;
        }
        private bool FeedInc(Key key)
        {
            JogData.FeedInc();

            return true;
        }

        private bool StepDec(Key key)
        {
            JogData.StepDec();

            return true;
        }

        private bool StepInc(Key key)
        {
            JogData.StepInc();

            return true;
        }

        private bool canJog(GrblStates state)
        {
            return state == GrblStates.Idle || state == GrblStates.Jog || state == GrblStates.Tool;
        }

        // How the no-modifier UI-jog path resolves its distance: Auto honours the Continuous checkbox (the
        // default for keyboard/controller callers), Step forces one discrete increment (a tap), Continuous
        // forces a continuous jog (a hold) regardless of the checkbox.
        private enum JogKind { Auto, Step, Continuous }

        private void JogCommand(string cmd)
        {
            JogCommand(cmd, JogKind.Auto);
        }

        private void JogCommand(string cmd, JogKind kind)
        {
            // Diagnostic only, 2026-08-08: entry-point trace, before ANYTHING else in this method - the
            // 80s-silent repro left zero [jog]/[jobrunner] lines, meaning the click never reached even
            // JogGate.TryBegin(). This answers whether JogCommand itself is being entered at all.
            if (DebugLog.Enabled)
                DebugLog.Write("jog", string.Format("JogCommand ENTERED cmd=\"{0}\" kind={1}", cmd, kind));

            GrblViewModel model = DataContext as GrblViewModel;

            if (cmd == "stop") {
                jogAxis = -1;
                JogGate.Clear();   // cancel is a realtime byte, not gated - and clears whatever it's cancelling
                JogSoftLimitFeedback.Reset();   // a fresh press at the wall announces again
                continuousRunning = false;
                // Straight to the controller, NOT through ExecuteCommand: that refuses everything but a jog
                // while the controller is in its tool change state, and a stop must never be refused.
                MdiDispatcher.CancelJog();
                return;
            }
            else
            {
                // Ahead of the gate and the accumulator, both of which a refused jog must leave alone.
                if (model != null && model.IsLinkDown)
                {
                    model.Message = "Connection lost - jog not sent.";
                    return;
                }

                // Claimed BEFORE the soft-limit accumulator below runs, not at the send site: `position` is a
                // running total that += each jog's distance, so bailing out after mutating it would leave the
                // next accepted jog aiming at a target that includes a move which never happened. Any early
                // return past this point therefore has to hand the gate back (JogGate.Clear).
                if (!JogGate.TryBegin())
                    return;

                int axis = GrblInfo.AxisLetterToIndex(cmd[0]);

                // Unified modifier tiers (panel buttons + keyboard arrows, sharing the keyboard's own Slow/Fast/Step
                // config): Shift = Fast, Ctrl = a single Step increment, Ctrl+Shift = Slow, no modifier = the
                // on-screen selected distance/feed. Fast/Slow are continuous (jog while held); Step is one finite
                // increment. A -1 distance means continuous.
                JogConfig jogcfg = AppConfig.Settings.Jog;
                ModifierKeys mods = Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
                double jogDistance, jogFeed;
                if (mods == ModifierKeys.Control)                               // Ctrl -> single step
                { jogDistance = jogcfg.StepDistance; jogFeed = jogcfg.StepFeedrate; }
                else if (mods == ModifierKeys.Shift)                            // Shift -> fast continuous
                { jogDistance = -1d; jogFeed = jogcfg.FastFeedrate; }
                else if (mods == (ModifierKeys.Control | ModifierKeys.Shift))   // Ctrl+Shift -> slow continuous
                { jogDistance = -1d; jogFeed = jogcfg.SlowFeedrate; }
                else                                                            // no modifier -> selected preset
                {
                    jogFeed = JogData.FeedRate;
                    if (kind == JogKind.Step)                                    // tap while Continuous -> one discrete step
                        jogDistance = JogData.SelectedDistance;
                    else if (kind == JogKind.Continuous)                         // hold while Continuous -> continuous jog
                        jogDistance = -1d;
                    else                                                         // Auto -> honour the Continuous checkbox
                        jogDistance = JogData.Distance;
                }
                jogIsContinuous = jogDistance == -1d;

                var distance = (jogDistance == -1 ? GrblInfo.MaxTravel.Values[axis] : jogDistance) * (cmd[1] == '-' ? -1d : 1d);

                if (softLimits)
                {
                    if (!canJog(model.GrblState.State) || (jogAxis != -1 && axis != jogAxis))
                    {
                        JogGate.Clear();   // nothing sent - don't hold the gate closed for the timeout
                        return;
                    }

                    // basePos: where this axis effectively is for this request - the live machine
                    // position on a fresh jog, the accumulated target while a jog is in flight. Kept
                    // so the clamp outcome below can tell "truncated" from "no move at all".
                    double basePos = (axis != jogAxis || model.GrblState.State != GrblStates.Jog)
                                      ? model.MachinePosition.Values[axis] : position;
                    position = basePos + distance;
                    double requested = position;

                    if (GrblInfo.ForceSetOrigin)
                    {
                        if (!GrblInfo.HomingDirection.HasFlag(GrblInfo.AxisIndexToFlag(axis)))
                        {
                            if (position > 0d)
                                position = 0d;
                            else if (position < (-GrblInfo.MaxTravel.Values[axis] + limitSwitchesClearance))
                                position = (-GrblInfo.MaxTravel.Values[axis] + limitSwitchesClearance);
                        }
                        else
                        {
                            if (position < 0d)
                                position = 0d;
                            else if (position > (GrblInfo.MaxTravel.Values[axis] - limitSwitchesClearance))
                                position = GrblInfo.MaxTravel.Values[axis] - limitSwitchesClearance;
                        }
                    }
                    else
                    {
                        if (position > -limitSwitchesClearance)
                            position = -limitSwitchesClearance;
                        else if (position < -(GrblInfo.MaxTravel.Values[axis] - limitSwitchesClearance))
                            position = -(GrblInfo.MaxTravel.Values[axis] - limitSwitchesClearance);
                    }

                    int jogDir = cmd[1] == '-' ? -1 : 1;

                    if (position == 0d)
                    {
                        JogSoftLimitFeedback.Report(model, axis, jogDir, JogSoftLimitFeedback.Outcome.Refused, 0d);
                        JogGate.Clear();   // clamped to a no-op move - nothing sent, so release the gate
                        return;
                    }

                    // Say so when the clamp above changed the move: refused when it can't move at all,
                    // clamped when a step got truncated. A continuous jog clamped to end at the wall
                    // announces on ARRIVAL (the state-watch in JogSoftLimitFeedback), not at send.
                    bool clamped = position != requested;
                    JogSoftLimitFeedback.Report(model, axis, jogDir,
                        !clamped ? JogSoftLimitFeedback.Outcome.Free
                        : Math.Abs(position - basePos) < JogSoftLimitFeedback.NoMoveEps ? JogSoftLimitFeedback.Outcome.Refused
                        : jogIsContinuous ? JogSoftLimitFeedback.Outcome.Free
                        : JogSoftLimitFeedback.Outcome.Clamped,
                        position);
                    if (clamped && jogIsContinuous && Math.Abs(position - basePos) >= JogSoftLimitFeedback.NoMoveEps)
                        JogSoftLimitFeedback.Arm(model, axis, jogDir, position);

                    jogAxis = axis;

                    cmd = string.Format("$J=G53{0}{1}{2}F{3}", mode, cmd.Substring(0, 1), position.ToInvariantString(), Math.Ceiling(jogFeed).ToInvariantString());
                }
                else
                {
                    // grblHAL clamps this incremental jog to the envelope itself ($40=1) and says
                    // nothing - predict the clamp purely to tell the operator. The command is sent
                    // unchanged either way. Settings are read per send, NOT cached at Loaded: this
                    // control can load before the $-settings have arrived (GetInteger then returns
                    // -1), and a flag cached then would be silently wrong for the whole session.
                    bool fwClampsJog = GrblInfo.IsGrblHAL && GrblSettings.GetInteger(grblHALSetting.SoftLimitJogging) == 1
                                        && GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) == 1;

                    if (fwClampsJog && canJog(model.GrblState.State))
                        JogSoftLimitFeedback.PredictFirmwareClamp(model, axis, cmd[1] == '-' ? -1 : 1, Math.Abs(distance), jogIsContinuous);
                    else if (DebugLog.Enabled)
                        DebugLog.Write("jog", string.Format("JogCommand no-predict: fwClampsJog={0} ($40={1} $20={2} isGrblHAL={3}) canJog={4}",
                            fwClampsJog, GrblSettings.GetInteger(grblHALSetting.SoftLimitJogging), GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable),
                            GrblInfo.IsGrblHAL, canJog(model.GrblState.State)));

                    cmd = string.Format("$J=G91{0}{1}{2}F{3}", mode, cmd.Substring(0, 1), distance.ToInvariantString(), Math.Ceiling(jogFeed).ToInvariantString());
                }
            }

            if (jogIsContinuous)
            {
                continuousRunning = true;
                continuousSentUtc = DateTime.UtcNow;
            }

            model.ExecuteCommand(cmd);
        }

        // Is a continuous jog still going? One that reached the end of its travel stops by itself, and the
        // status report is what says so - it is given a second to show the jog in the first place. With
        // polling off there is no report to go by, so the answer stays yes: a press then costs a needless
        // stop instead of queueing a move behind one nobody can see.
        private bool IsContinuousRunning()
        {
            GrblViewModel model = DataContext as GrblViewModel;

            if (continuousRunning && model != null && model.Poller.IsEnabled && model.GrblState.State != GrblStates.Jog &&
                 (DateTime.UtcNow - continuousSentUtc).TotalMilliseconds > 1000d)
                continuousRunning = false;

            return continuousRunning;
        }

        private void JogButton_JogStart(object sender, EventArgs e)
        {
            // A press while a continuous jog is running, or while another button is waiting to become one,
            // stops that and does nothing else - its own release included (pressed stays null). Moves must
            // never pile up behind one that is running away.
            bool waiting = holdTimer != null && holdTimer.IsEnabled;
            if (waiting)
                holdTimer.Stop();
            if (IsContinuousRunning() || waiting)
            {
                if (DebugLog.Enabled)
                    DebugLog.Write("jog", string.Format("press on {0} used to stop the jog in progress", (sender as JogButton).Content));
                pressed = null;
                holdFired = false;
                JogCommand("stop");
                return;
            }

            pressed = sender as JogButton;

            string cmd = (string)(sender as JogButton).Tag == "stop" ? "stop" : (string)(sender as JogButton).Content;

            if (cmd == "stop") {
                JogCommand("stop");
                return;
            }

            // "Continuous" is timer-based: a tap (press + quick release) moves one discrete step at the selected
            // distance; pressing and holding past the threshold starts a true continuous jog (cancelled on
            // release). So when Continuous is selected and no modifier is held, defer the move - JogButton_JogEnd
            // turns a quick release into a single step, HoldTimer_Tick turns a held press into continuous motion.
            // Discrete-step mode and the Shift/Ctrl modifier tiers keep their immediate behaviour.
            ModifierKeys mods = Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
            if (mods == ModifierKeys.None && JogData.StepSize == JogViewModel.JogStep.Continuous)
            {
                holdCmd = cmd;
                holdFired = false;
                if (holdTimer == null) {
                    holdTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldThresholdMs) };
                    holdTimer.Tick += HoldTimer_Tick;
                }
                holdTimer.Start();
            }
            else
                JogCommand(cmd);
        }

        private void HoldTimer_Tick(object sender, EventArgs e)
        {
            holdTimer.Stop();
            if (pressed == null || !pressed.CheckContact())   // the finger went without the timer being told
                return;
            holdFired = true;
            JogCommand(holdCmd, JogKind.Continuous);   // held past the threshold -> start the continuous jog
        }

        private void JogButton_JogEnd(object sender, JogEndEventArgs e)
        {
            if (sender != pressed)   // this press only stopped a jog, or was overruled by a later one
                return;
            pressed = null;

            if (holdTimer != null && holdTimer.IsEnabled)   // released before the threshold -> tap -> one discrete step
            {
                holdTimer.Stop();
                if (e.Released)      // slid off or interrupted is not a tap: no move
                    JogCommand(holdCmd, JogKind.Step);
                return;
            }

            if (holdFired)   // a hold-started continuous jog -> stop on release
            {
                holdFired = false;
                JogCommand("stop");
                return;
            }

            if (jogIsContinuous)   // modifier-tier continuous (Shift / Ctrl+Shift) - stop on release
                JogCommand("stop");
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            JogCommand((string)(sender as Button).Tag == "stop" ? "stop" : (string)(sender as Button).Content);
        }

        // Centre button (bullseye): rapids to the MACHINE envelope centre at safe Z - never the loaded
        // program/stock's own bounding box, regardless of what happens to be loaded (see GoToCenter's own
        // comment). The move always retracts Z to the top first and stays there (never plunges) - the same
        // safe G53 jog pattern the 3D click-to-jog uses.
        // It used to cancel an in-progress jog instead when one was running; that hidden second job came out
        // 2026-08-03 (nothing on the button advertised it). GoToCenter's own idle check reports the state
        // instead. Same removal on CornerButton_Click.
        private void CenterButton_Click(object sender, RoutedEventArgs e)
        {
            GoToCenter();
        }

        private void GoToCenter()
        {
            GrblViewModel model = DataContext as GrblViewModel;

            if (model == null)
                return;

            if (model.IsLinkDown) {
                model.SetErrorMessage("Go to centre: the connection to the controller is lost.");
                return;
            }

            if (model.HomedState != HomedState.Homed) {
                model.SetErrorMessage("Go to centre: home the machine first.");
                return;
            }

            if (model.IsJobRunning ||
                 !(model.GrblState.State == GrblStates.Idle || model.GrblState.State == GrblStates.Jog || model.GrblState.State == GrblStates.Tool)) {
                model.SetErrorMessage("Go to centre: the machine must be idle.");
                return;
            }

            if (GrblInfo.MaxTravel.X <= 0d || GrblInfo.MaxTravel.Y <= 0d || GrblInfo.MaxTravel.Z <= 0d) {
                model.SetErrorMessage("Go to centre: set max travel ($130-$132) first.");
                return;
            }

            if (GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) != 1) {
                model.SetErrorMessage("Go to centre: enable soft limits ($20=1) first.");
                return;
            }

            // Always the machine envelope centre - never the loaded program/stock's bounding box, regardless
            // of what's loaded (confirmed 2026-08-01: centering on stock instead surprised the operator when
            // a file happened to be loaded for an unrelated reason, e.g. testing Check mode).
            double mx = (ClampMachine(0, double.MaxValue) + ClampMachine(0, double.MinValue)) / 2d;
            double my = (ClampMachine(1, double.MaxValue) + ClampMachine(1, double.MinValue)) / 2d;
            model.Message = "Go to centre of machine at safe Z.";

            double mtop = ClampMachine(2, double.MaxValue);   // fully retracted toward the home/top end (safe Z)
            double zFeed = RapidFeed(2), xyFeed = Math.Max(RapidFeed(0), RapidFeed(1));

            // Retract Z to the top first, then rapid to the centre XY and stay there. grblHAL runs queued $J=
            // jogs strictly FIFO, so the Z retract always completes before the XY traverse - never at depth.
            model.ExecuteCommand(string.Format("$J=G53G21Z{0}F{1}", mtop.ToInvariantString(), Math.Ceiling(zFeed).ToInvariantString()));
            model.ExecuteCommand(string.Format("$J=G53G21X{0}Y{1}F{2}", mx.ToInvariantString(), my.ToInvariantString(), Math.Ceiling(xyFeed).ToInvariantString()));
        }

        // Corner buttons: rapid to the corresponding machine corner, held back 20 mm from each travel limit
        // (a fixed clearance, not the homing pull-off ClampMachine's other caller uses - see its own comment).
        // Tag is "TL"/"TR"/"BL"/"BR" - matches the icon each button draws, which points at its own corner.
        private const double CornerClearanceMm = 20d;

        private void CornerButton_Click(object sender, RoutedEventArgs e)
        {
            string tag = (string)(sender as Button)?.Tag;
            if (tag != null && tag.Length == 2)
                GoToCorner(tag[1] == 'R', tag[0] == 'T');
        }

        // ---- Go to a stored position -------------------------------------------------------------------

        /// <summary>One thing the machine can be sent to, as the operator would recognise it.</summary>
        private class GotoTarget
        {
            public string Name;         // "Vise", "G28", "G54"
            public string Kind;         // what sort of thing it is, for the menu's grouping
            public double X, Y, Z;      // MACHINE coordinates
            public bool DriveZ;         // see DrivesZ below
        }

        /// <summary>
        /// Whether this target's stored Z is somewhere to GO, or merely somewhere that happens to be
        /// recorded.
        ///
        /// For almost everything it is the latter. A fixture's Z and a work offset's Z are at the WORK -
        /// the top of the stock, the face of a vise jaw - so driving to them is a plunge into whatever is
        /// clamped there now, at a height decided before it was clamped.
        ///
        /// G30 and G59.3 are the exceptions, and they are exceptions by definition rather than by luck.
        /// G30 is the tool-swap park, set near the top of travel over clear air so you can reach the
        /// collet. G59.3 is the approach position over whatever measures tool length, and tc.macro's own
        /// contract requires its Z to be high enough that the LONGEST tool still clears the target on the
        /// way in. Both stored Zs ARE the height meant to be gone to; stopping at the top instead leaves
        /// the machine somewhere the operator did not ask for.
        ///
        /// G28 is deliberately NOT in this list. It is conventionally a park too, but nothing in this app
        /// writes or relies on it, so its Z is whatever a previous owner of the machine left there.
        /// </summary>
        private static bool DrivesZ(string code)
        {
            return code == "G30" || code == "G59.3";
        }

        /// <summary>
        /// Everything worth offering: the fixtures that have a captured position, the stored machine
        /// positions that have been set, and the work offsets that are not still at zero.
        ///
        /// Zero is the filter throughout, and it is the same convention the rest of the app uses - grbl has
        /// no "is defined" flag for any of these, so all-zero is what never-been-set looks like. It also
        /// happens to be the right SAFETY filter: an unset G28 reads as machine zero, and offering "go to
        /// G28" on a machine whose G28 was never taught would send it to the top corner at rapid.
        /// </summary>
        private List<GotoTarget> BuildGotoTargets()
        {
            var list = new List<GotoTarget>();

            foreach (var fx in Fixtures.Items)
                if (fx.HasPosition)
                    list.Add(new GotoTarget { Name = fx.Name, Kind = "Fixture", X = fx.X, Y = fx.Y, Z = fx.Z, DriveZ = false });

            foreach (var cs in GrblWorkParameters.CoordinateSystems)
            {
                bool any = false;
                for (int i = 0; i < GrblInfo.NumAxes && i < cs.Values.Length; i++)
                    if (!double.IsNaN(cs.Values[i]) && cs.Values[i] != 0d)
                        any = true;
                if (!any)
                    continue;

                // G92 is an offset applied ON TOP of the active WCS, not a place - there is nothing to go
                // to. Everything else here resolves to a machine position.
                if (cs.Code == "G92")
                    continue;

                list.Add(new GotoTarget
                {
                    Name = cs.Code,
                    Kind = cs.IsSelectableWcs ? "Work offset" : "Stored position",
                    X = cs.Values.Length > 0 ? cs.Values[0] : 0d,
                    Y = cs.Values.Length > 1 ? cs.Values[1] : 0d,
                    Z = cs.Values.Length > 2 ? cs.Values[2] : 0d,
                    DriveZ = DrivesZ(cs.Code)
                });
            }

            return list;
        }

        private void GotoTargets_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as FrameworkElement;
            var menu = btn?.ContextMenu;
            var model = DataContext as GrblViewModel;
            if (menu == null)
                return;

            menu.Items.Clear();

            var targets = BuildGotoTargets();
            if (model == null || targets.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = "Nothing stored to go to yet", IsEnabled = false });
            }
            else
            {
                string kind = null;
                foreach (var t in targets)
                {
                    if (t.Kind != kind)     // a separator where the sort of thing changes
                    {
                        if (kind != null)
                            menu.Items.Add(new Separator());
                        kind = t.Kind;
                    }

                    menu.Items.Add(new MenuItem
                    {
                        Header = t.Name,
                        Tag = t,
                        // Where it will actually go, before it goes - these are machine coordinates, and a
                        // fixture's name says nothing about where it is.
                        ToolTip = string.Format(CultureInfo.CurrentCulture,
                                    t.DriveZ
                                      ? "{0}\r\nMachine X {1:0.0##}  Y {2:0.0##}  Z {3:0.0##}\r\nRetracts Z, travels in X and Y, then LOWERS Z to {3:0.0##}."
                                      : "{0}\r\nMachine X {1:0.0##}  Y {2:0.0##}\r\nRetracts Z and travels in X and Y. Z {3:0.0##} is NOT driven to - it is at the work.",
                                    t.Kind, t.X, t.Y, t.Z)
                    });
                }

                foreach (var item in menu.Items)
                    if (item is MenuItem mi)
                        mi.Click += GotoTarget_Click;
            }

            menu.PlacementTarget = btn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
            menu.IsOpen = true;
        }

        private void GotoTarget_Click(object sender, RoutedEventArgs e)
        {
            var t = (sender as MenuItem)?.Tag as GotoTarget;
            if (t != null)
                GoToMachineXY(t.X, t.Y, t.Name, t.DriveZ ? (double?)t.Z : null);
        }

        /// <summary>
        /// Retract Z, then travel to a machine X/Y - the same move the corner buttons make, through the same
        /// guards, for the same reasons.
        ///
        /// Z is driven down ONLY when <paramref name="z"/> is given, which is only for the two targets whose
        /// stored Z is a height meant to be gone to - see DrivesZ. For everything else the target's Z is at
        /// the WORK, and lowering to it would be a plunge to a height chosen before whatever is currently
        /// clamped to the table was clamped there.
        ///
        /// Even when it is driven, it happens LAST and as its own jog: up, across, then down. Never down
        /// before across, and never combined with the XY move - a diagonal into a park position is a
        /// different path from the one the operator pictured, and the only clearance anyone has actually
        /// checked is "at the top".
        /// </summary>
        private void GoToMachineXY(double x, double y, string what, double? z = null)
        {
            GrblViewModel model = DataContext as GrblViewModel;

            if (model == null)
                return;

            if (model.IsLinkDown) {
                model.SetErrorMessage("Go to " + what + ": the connection to the controller is lost.");
                return;
            }

            if (model.HomedState != HomedState.Homed) {
                model.SetErrorMessage("Go to " + what + ": home the machine first.");
                return;
            }

            if (model.IsJobRunning ||
                 !(model.GrblState.State == GrblStates.Idle || model.GrblState.State == GrblStates.Jog || model.GrblState.State == GrblStates.Tool)) {
                model.SetErrorMessage("Go to " + what + ": the machine must be idle.");
                return;
            }

            if (GrblInfo.MaxTravel.X <= 0d || GrblInfo.MaxTravel.Y <= 0d || GrblInfo.MaxTravel.Z <= 0d) {
                model.SetErrorMessage("Go to " + what + ": set max travel ($130-$132) first.");
                return;
            }

            if (GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) != 1) {
                model.SetErrorMessage("Go to " + what + ": enable soft limits ($20=1) first.");
                return;
            }

            // Clamped rather than refused: a stored position a little outside the envelope (a pull-off
            // changed, say) should still take the machine as close as it can safely get, which is what the
            // corner buttons already do. The clamp is what keeps this inside travel whatever is stored.
            double mx = ClampMachine(0, x), my = ClampMachine(1, y);
            double mtop = ClampMachine(2, double.MaxValue);
            double zFeed = RapidFeed(2), xyFeed = Math.Max(RapidFeed(0), RapidFeed(1));

            model.Message = z.HasValue
                ? string.Format(CultureInfo.CurrentCulture, "Go to {0} - X {1:0.0##} Y {2:0.0##}, then Z {3:0.0##}.", what, mx, my, ClampMachine(2, z.Value))
                : string.Format(CultureInfo.CurrentCulture, "Go to {0} at safe Z - X {1:0.0##} Y {2:0.0##}.", what, mx, my);

            // Z first, then XY, as queued jogs. $J= rather than G0 throughout: a jog is cancellable, and it
            // does not touch the modal state or the parser's idea of position - which matters more here than
            // it looks, given what an offset write can do to that.
            model.ExecuteCommand(string.Format("$J=G53G21Z{0}F{1}", mtop.ToInvariantString(), Math.Ceiling(zFeed).ToInvariantString()));
            model.ExecuteCommand(string.Format("$J=G53G21X{0}Y{1}F{2}", mx.ToInvariantString(), my.ToInvariantString(), Math.Ceiling(xyFeed).ToInvariantString()));

            // ...and only then down, for the two targets that are over clear air by definition. Clamped like
            // the rest: a stored Z below the machine's travel is not a reason to try to reach it.
            if (z.HasValue)
                model.ExecuteCommand(string.Format("$J=G53G21Z{0}F{1}", ClampMachine(2, z.Value).ToInvariantString(), Math.Ceiling(zFeed).ToInvariantString()));
        }

        private void GoToCorner(bool xMax, bool yMax)
        {
            GrblViewModel model = DataContext as GrblViewModel;

            if (model == null)
                return;

            if (model.IsLinkDown) {
                model.SetErrorMessage("Go to corner: the connection to the controller is lost.");
                return;
            }

            if (model.HomedState != HomedState.Homed) {
                model.SetErrorMessage("Go to corner: home the machine first.");
                return;
            }

            if (model.IsJobRunning ||
                 !(model.GrblState.State == GrblStates.Idle || model.GrblState.State == GrblStates.Jog || model.GrblState.State == GrblStates.Tool)) {
                model.SetErrorMessage("Go to corner: the machine must be idle.");
                return;
            }

            if (GrblInfo.MaxTravel.X <= 0d || GrblInfo.MaxTravel.Y <= 0d || GrblInfo.MaxTravel.Z <= 0d) {
                model.SetErrorMessage("Go to corner: set max travel ($130-$132) first.");
                return;
            }

            if (GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) != 1) {
                model.SetErrorMessage("Go to corner: enable soft limits ($20=1) first.");
                return;
            }

            double mx = xMax ? ClampMachine(0, double.MaxValue, CornerClearanceMm) : ClampMachine(0, double.MinValue, CornerClearanceMm);
            double my = yMax ? ClampMachine(1, double.MaxValue, CornerClearanceMm) : ClampMachine(1, double.MinValue, CornerClearanceMm);
            model.Message = string.Format("Go to {0}-{1} corner at safe Z.", yMax ? "back" : "front", xMax ? "right" : "left");

            double mtop = ClampMachine(2, double.MaxValue);   // fully retracted toward the home/top end (safe Z)
            double zFeed = RapidFeed(2), xyFeed = Math.Max(RapidFeed(0), RapidFeed(1));

            // Retract Z to the top first, then rapid to the corner XY and stay there - same FIFO-$J= pattern
            // as GoToCenter.
            model.ExecuteCommand(string.Format("$J=G53G21Z{0}F{1}", mtop.ToInvariantString(), Math.Ceiling(zFeed).ToInvariantString()));
            model.ExecuteCommand(string.Format("$J=G53G21X{0}Y{1}F{2}", mx.ToInvariantString(), my.ToInvariantString(), Math.Ceiling(xyFeed).ToInvariantString()));
        }

        // Per-axis max feed ($110-$112), used so the jog moves at rapid speed; falls back to the fast-jog feed.
        private double RapidFeed(int axis)
        {
            double rate = GrblSettings.GetDouble(GrblSetting.MaxFeedRateBase + axis);
            return rate > 0d ? rate : AppConfig.Settings.Jog.FastFeedrate;
        }

        // Clamp an absolute machine-axis target to the safe travel range (mirrors the jog limiter above).
        private double ClampMachine(int axis, double pos)
        {
            return ClampMachine(axis, pos, GrblSettings.GetDouble(GrblSetting.HomingPulloff));
        }

        private double ClampMachine(int axis, double pos, double clearance)
        {
            double maxTravel = GrblInfo.MaxTravel.Values[axis];

            if (GrblInfo.ForceSetOrigin) {
                // Clearance at BOTH ends. It used to clamp the home end to exactly 0 - the limit switch
                // itself, with no set-back at all - and only held the far end off. Confirmed on the machine
                // 2026-08-12 ($22=9, so this branch): a go-to-corner emitted "$J=G53G21Z0F4570", i.e. drive
                // Z hard to the top limit. It happened to be a no-op that time because Z was already home,
                // but from any other height that is a jog into the switch. The far end was right (X869 of
                // $130=889), which is why only this end had gone unnoticed.
                //
                // It also silently skewed the centre: (max+min)/2 with min pinned at 0 put "centre" half a
                // clearance off the true middle. With the set-back symmetric, the midpoint is correct again.
                if (!GrblInfo.HomingDirection.HasFlag(GrblInfo.AxisIndexToFlag(axis))) {
                    if (pos > -clearance) pos = -clearance;                                  // 0 .. -maxTravel
                    else if (pos < -maxTravel + clearance) pos = -maxTravel + clearance;
                } else {
                    if (pos < clearance) pos = clearance;                                    // 0 .. +maxTravel
                    else if (pos > maxTravel - clearance) pos = maxTravel - clearance;
                }
            } else {
                if (pos > -clearance) pos = -clearance;
                else if (pos < -(maxTravel - clearance)) pos = -(maxTravel - clearance);
            }

            return pos;
        }

    }

    internal class ArrayValues<T> : ViewModelBase
    {
        private T[] arr = new T[4];

        public int Length { get { return arr.Length; } }

        public T this[int i]
        {
            get { return arr[i]; }
            set
            {
                if (!value.Equals(arr[i]))
                {
                    arr[i] = value;
                    OnPropertyChanged(i.ToString());
                }
            }
        }
    }

    public class JogViewModel : ViewModelBase
    {
        public enum JogStep
        {
            Step0 = 0,
            Step1,
            Step2,
            Step3,
            Continuous
        }
        public enum JogFeed
        {
            Feed0 = 0,
            Feed1,
            Feed2,
            Feed3
        }

        JogStep _jogStep = JogStep.Step1;
        JogFeed _jogFeed = JogFeed.Feed1;
        JogStep _lastStep = JogStep.Step1;      // last discrete step, retained while in Continuous mode
        private bool _metric = true;
        private double[] _distance = new double[5];
        private int[] _feedRate = new int[4];
        private bool _persistSelection = false;   // set after the initial restore so we don't save defaults

        // Restore the distance/speed selection saved at the end of the previous session (if the option is on),
        // then start persisting subsequent changes. Called once from JogControl_Loaded after SetMetric.
        public void RestoreUiSelection()
        {
            if (AppConfig.Settings.Base != null && AppConfig.Settings.Base.Jog.KeepUiJogSelection)
            {
                var ui = UiState.Current;
                _lastStep = (JogStep)System.Math.Max(0, System.Math.Min(3, ui.UiJogStep));
                Feed = (JogFeed)System.Math.Max(0, System.Math.Min(3, ui.UiJogFeed));
                StepSize = ui.UiJogContinuous ? JogStep.Continuous : _lastStep;
            }
            _persistSelection = true;

            // Enabling the option in Settings:App after a selection was already made should capture the current
            // selection right away - otherwise nothing is saved until the next change (too late on restart).
            if (AppConfig.Settings.Base != null)
                AppConfig.Settings.Base.Jog.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(JogConfig.KeepUiJogSelection) && AppConfig.Settings.Base.Jog.KeepUiJogSelection)
                        PersistSelection();
                };
        }

        // Persist the current selection immediately. Now stored in App.config's UiState section rather than
        // user.config - see UiState.cs for why that isolation was given up. Gated on KeepUiJogSelection, so
        // this only writes when the user asked for the selection to be remembered.
        private void PersistSelection()
        {
            if (!_persistSelection || AppConfig.Settings.Base == null || !AppConfig.Settings.Base.Jog.KeepUiJogSelection)
                return;

            var ui = UiState.Current;
            ui.UiJogStep = DistanceIndex;
            ui.UiJogContinuous = Continuous;
            ui.UiJogFeed = (int)_jogFeed;
            AppConfig.Settings.Save();
        }

        public void SetMetric(bool on)
        {
            _metric = on;
            for (int i = 0; i < _feedRate.Length; i++)
            {
                _distance[i] = on ? AppConfig.Settings.JogUiMetric.Distance[i] : AppConfig.Settings.JogUiImperial.Distance[i];
                _feedRate[i] = on ? AppConfig.Settings.JogUiMetric.Feedrate[i] : AppConfig.Settings.JogUiImperial.Feedrate[i];
                OnPropertyChanged("Feedrate" + i.ToString());
                OnPropertyChanged("Distance" + i.ToString());
            }
            _distance[(int)JogStep.Continuous] = -1d;
            OnPropertyChanged(nameof(SelectedDistance));
            OnPropertyChanged(nameof(SelectedFeedrate));
            OnPropertyChanged(nameof(SelectedDistanceText));
            OnPropertyChanged(nameof(SelectedFeedrateText));
            OnPropertyChanged(nameof(DistanceHeader));
            OnPropertyChanged(nameof(SpeedHeader));
        }

        public JogStep StepSize { get { return _jogStep; } set { _jogStep = value; OnPropertyChanged(); OnPropertyChanged(nameof(Distance)); OnPropertyChanged(nameof(DistanceIndex)); OnPropertyChanged(nameof(Continuous)); OnPropertyChanged(nameof(SelectedDistance)); OnPropertyChanged(nameof(SelectedDistanceText)); PersistSelection(); } }
        public double Distance { get { return _distance[(int)_jogStep]; } }
        public JogFeed Feed { get { return _jogFeed; } set { _jogFeed = value; OnPropertyChanged(); OnPropertyChanged(nameof(FeedRate)); OnPropertyChanged(nameof(FeedIndex)); OnPropertyChanged(nameof(SelectedFeedrate)); OnPropertyChanged(nameof(SelectedFeedrateText)); PersistSelection(); } }
        public double FeedRate { get { return _feedRate[(int)_jogFeed]; } }

        public int Feedrate0 { get { return _feedRate[0]; } }
        public int Feedrate1 { get { return _feedRate[1]; } }
        public int Feedrate2 { get { return _feedRate[2]; } }
        public int Feedrate3 { get { return _feedRate[3]; } }

        public double Distance0 { get { return _distance[0]; } }
        public double Distance1 { get { return _distance[1]; } }
        public double Distance2 { get { return _distance[2]; } }
        public double Distance3 { get { return _distance[3]; } }

        // Slider-friendly accessors: a 0-3 selector over the 4 presets, a Continuous toggle for distance,
        // and read-only display values for the selected level (values are edited on the Settings:App tab).
        public int DistanceIndex
        {
            get { return _jogStep == JogStep.Continuous ? (int)_lastStep : (int)_jogStep; }
            set
            {
                _lastStep = (JogStep)System.Math.Max(0, System.Math.Min(3, value));
                // The UI jog panel presents distance and Continuous as separate controls, so changing the
                // distance must not silently turn Continuous off. While Continuous is on, just update the
                // stored finite preset (the distance used once Continuous is unchecked) and refresh the
                // readouts; only leave Continuous when the user explicitly unchecks it.
                if (_jogStep == JogStep.Continuous)
                {
                    OnPropertyChanged(nameof(DistanceIndex));
                    OnPropertyChanged(nameof(SelectedDistance));
                    OnPropertyChanged(nameof(SelectedDistanceText));
                    PersistSelection();
                }
                else
                    StepSize = _lastStep;
            }
        }
        public bool Continuous
        {
            get { return _jogStep == JogStep.Continuous; }
            set { StepSize = value ? JogStep.Continuous : _lastStep; }
        }
        public int FeedIndex
        {
            get { return (int)_jogFeed; }
            set { Feed = (JogFeed)System.Math.Max(0, System.Math.Min(3, value)); }
        }
        public double SelectedDistance { get { return _distance[DistanceIndex]; } }
        public int SelectedFeedrate { get { return _feedRate[FeedIndex]; } }
        // Read-only readouts shown between the slider buttons - bare values; the unit lives in the header.
        public string SelectedDistanceText { get { return SelectedDistance.ToString("0.0###"); } }
        public string SelectedFeedrateText { get { return SelectedFeedrate.ToString(); } }
        public bool IsMetric { get { return _metric; } }
        public string DistanceHeader { get { return "Distance (" + (_metric ? "mm" : "in") + ")"; } }
        public string SpeedHeader { get { return "Speed (" + (_metric ? "mm/min" : "in/min") + ")"; } }

        public void StepInc()
        {
            if (StepSize != JogStep.Continuous)
                StepSize += 1;
        }
        public void StepDec()
        {
            if (StepSize != JogStep.Step0)
                StepSize -= 1;
        }

        public void FeedInc()
        {
            if (Feed != JogFeed.Feed3)
                Feed += 1;
        }

        public void FeedDec()
        {
            if (Feed != JogFeed.Feed0)
                Feed -= 1;
        }
    }

    // Backs the "Keyboard Jogging" panel: a single selector that sets the DEFAULT continuous keyboard-jog
    // speed (Slow or Fast) used while an arrow key is held with no modifier; Shift then jogs at the other
    // speed. The slider position IS the setting (Config.Jog.DefaultSpeedFast), pushed live into the handler.
    // Bare value (the feed rate) is shown; the unit lives in the header and follows the UI jog panel.
    public class KeyboardJogViewModel : ViewModelBase
    {
        // Only DefaultSpeedFast is touched here, which is portable jog config - so this takes the base
        // JogController and does not care whether a keyboard handler is installed.
        private readonly JogController keyboard;

        public KeyboardJogViewModel(JogController keyboard)
        {
            this.keyboard = keyboard;

            // FastText/SlowText/SelectedFeedrateText below are computed straight from Jog.*Feedrate on
            // every read, but plain computed getters never tell WPF's binding engine to re-query them -
            // that only happens on a PropertyChanged for THIS view model, not the Config object it reads
            // from. Without this, an edit on Settings:Jogging leaves the Job-tab Slow/Fast badges showing
            // their value from whenever this view model was first constructed, until the app restarts.
            AppConfig.Settings.Jog.PropertyChanged += Jog_PropertyChanged;
        }

        private void Jog_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(JogConfig.FastFeedrate) || e.PropertyName == nameof(JogConfig.SlowFeedrate))
            {
                OnPropertyChanged(nameof(FastText));
                OnPropertyChanged(nameof(SlowText));
                OnPropertyChanged(nameof(SelectedFeedrateText));
            }
        }

        public int SpeedIndex
        {
            get { return AppConfig.Settings.Jog.DefaultSpeedFast ? 1 : 0; }    // 0 = Slow, 1 = Fast
            set
            {
                bool fast = value >= 1;
                AppConfig.Settings.Jog.DefaultSpeedFast = fast;
                if (keyboard != null)
                    keyboard.DefaultSpeedFast = fast;       // take effect immediately
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedFeedrateText));
            }
        }

        private double SelectedFeedrate
        {
            get { var j = AppConfig.Settings.Jog; return j.DefaultSpeedFast ? j.FastFeedrate : j.SlowFeedrate; }
        }

        public string SelectedFeedrateText { get { return SelectedFeedrate.ToString("0.###"); } }

        // The two selectable speeds, for the side-panel grid (the flyout uses the slider + SelectedFeedrateText).
        public string SlowText { get { return AppConfig.Settings.Jog.SlowFeedrate.ToString("0.###"); } }
        public string FastText { get { return AppConfig.Settings.Jog.FastFeedrate.ToString("0.###"); } }

        public string SpeedHeader
        {
            get
            {
                bool metric = JogBaseControl.JogData == null || JogBaseControl.JogData.IsMetric;
                return "Default speed (" + (metric ? "mm/min" : "in/min") + ")";
            }
        }
    }
}
