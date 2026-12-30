/*
 * GrblViewModel.cs - part of CNC Controls library
 *
 * v0.47 / 2026-04-29 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2019-2026, Io Engineering (Terje Io)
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
using System.Linq;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Threading;
using CNC.GCode;

namespace CNC.Core
{
    public class GrblViewModel : MeasureViewModel
    {
        private string _message, _WPos, _MPos, _wco, _a, _fs, _ov, _pn, _sc, _sd, _fans, _d, _gc, _h, _thcv, _thcs, _spindle;
        private string _mdiCommand, _mdiText, _fileName, _fsCwd, _programPath;
        private string[] _rtState = new string[3];
        private bool has_wco = false, _hasFans = false, _multiProbe = false;
        private SDState _sdMounted = SDState.Unmounted;
        private bool _flood, _mist, _fan0, _toolChange, _reset, _isJobRunning, _pgmEnd, _isParserStateLive;
        private bool _isCameraVisible = false, _responseLogVerbose = false, _hasOutline = false, _isLoading = false;
        private bool _isDryRunMode = false;
        private bool _feedOverrideDisabled = false, _rpmOverrideDisabled = false, _feedHoldDisabled = false;
        private int _line, _scrollpos, _blocks = 0, _startFromBlock = 0, _executingBlock = 0, _auxinValue = -2, _spindle_num = 0;
        private double _rpmInput = 0d, _rpmDisplay = 0d, _jogStep = 0.1d;
        private string _pb_avail, _rxb_avail;
        private GrblEncoderMode _encoder_ovr = GrblEncoderMode.Unknown;
        private StreamingState _streamingState;
        public SpindleState _spindleStatePrev = GCode.SpindleState.Off;


        public Action<string> OnCommandResponseReceived;
        public Action<string> OnResponseReceived;
        public Action<string> OnGrblReset;
        public Action<string> OnRealtimeStatusProcessed;
        public Action<string> OnWCOUpdated;

        // Incremented the instant a transition INTO Alarm is parsed (see DataReceived) - a latch, not a
        // sampled value, so a caller polling GrblState.State later can miss an alarm entirely if the
        // operator clears it (Reset+Unlock) faster than the poll happens to run. Confirmed as a real bug
        // 2026-08-01: MacroProcessor.WaitForIdle's poll-then-read-current-state pattern silently treated a
        // probe-failure alarm the operator had already manually cleared as "finished successfully", letting
        // the macro continue on to its next move as if nothing had happened. Thread-safe (Interlocked) since
        // DataReceived isn't guaranteed to run on the UI thread.
        public long AlarmEventCounter;

        public delegate void GrblResetHandler();
        public event EventHandler OnCycleStart;
        public event EventHandler OnStop;

        public GrblViewModel()
        {
            _a = _pn = _fs = _sc = string.Empty;
            State.Tool = string.Empty;

            Clear();

            Keyboard = KeyboardFactory != null ? KeyboardFactory(this) : new JogController(this);

            // Xbox controller input is client-side (CNC.Controls.GamepadInput) - it is a human input
            // device, and XInput is a Windows P/Invoke. It used to be constructed here, which meant every
            // GrblViewModel started its own 60Hz poller; MainWindow now attaches exactly one to the main model.

            MDICommand = new ActionCommand<string>(ExecuteMDI);
            StartFromBlock = new ActionCommand<int>(ExecuteStartFromBlock, canExecuteStartFromBlock);

            // Poller.Run() only constructs the System.Timers.Timer and wires its Elapsed handler - it does
            // not loop, so it was running on a dedicated Thread that exited within microseconds of starting.
            // Polling itself happens on timer threadpool threads.
            Poller.Run();

            State.GrblState.LastAlarm = 0;

            AxisLetter.PropertyChanged += Axisletter_PropertyChanged;
            Signals.PropertyChanged += Signals_PropertyChanged;
            THCSignals.PropertyChanged += THCSignals_PropertyChanged;
            OptionalSignals.PropertyChanged += OptionalSignals_PropertyChanged;
            SpindleState.PropertyChanged += SpindleState_PropertyChanged;
            AxisScaled.PropertyChanged += AxisScaled_PropertyChanged;
            Position.PropertyChanged += Position_PropertyChanged;
            MachinePosition.PropertyChanged += MachinePosition_PropertyChanged;
            WorkPositionOffset.PropertyChanged += WorkPositionOffset_PropertyChanged;
            ProbePosition.PropertyChanged += ProbePosition_PropertyChanged;
            ToolOffset.PropertyChanged += ToolOffset_PropertyChanged;
            GrblSpindles.Spindles.CollectionChanged += Spindles_CollectionChanged;
            ResponseLog.CollectionChanged += ResponseLog_CollectionChanged;
        }

        // Mirror every line the on-screen Console tab shows to the durable console.log file - see
        // ConsoleLog.cs. ResponseLog is trimmed to the last 2000 lines in memory; the file isn't.
        private void ResponseLog_CollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add || e.NewItems == null)
                return;
            foreach (var item in e.NewItems)
                ConsoleLog.Write(item as string);
        }

        private void Spindles_CollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            OnPropertyChanged(nameof(MultiSpindle));
        }

        private void Axisletter_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(AxisLetter));
        }

        private void WorkPositionOffset_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Core.Position))
                OnPropertyChanged(nameof(WorkPositionOffset));
        }

        // No finalizer. It called pollThread.Abort() on a thread that had already terminated - a no-op
        // in practice, and Thread.Abort throws PlatformNotSupportedException on .NET 5+, so it was also a
        // hard blocker for running CNC.Core on .NET 8. Polling is stopped deterministically instead, via
        // Poller.SetState(0) on disconnect/shutdown; the timer's threads are background, so an unstopped
        // timer cannot hold the process open either.

        /// <summary>
        /// The tool length offset has changed and the controller will not report it by itself: only a $#
        /// reply carries it. Keeps <see cref="ToolOffset"/> true through a program's own tool changes.
        /// </summary>
        private void SetToolLengthOffset(double z)
        {
            ToolOffset.Z = GrblWorkParameters.ToolLengtOffset.Z = z;
            OnPropertyChanged(nameof(ToolOffset));      // also when it is the same number again
        }

        // tlo.macro prints the offset it has just applied: "TLO06 TLO APPLIED tlo=0.039 probe_z=...".
        private const string TloAppliedPrefix = "TLO06 TLO APPLIED tlo=";

        private void NoteToolLengthOffset(string msg)
        {
            double z;
            if (msg.StartsWith(TloAppliedPrefix, StringComparison.Ordinal) &&
                 double.TryParse(msg.Substring(TloAppliedPrefix.Length).Split(' ')[0], System.Globalization.NumberStyles.Float,
                                  System.Globalization.CultureInfo.InvariantCulture, out z))
                SetToolLengthOffset(z);
        }

        /// <summary>A program line has been answered: G49 cancels the tool length offset.</summary>
        internal void NoteBlockDone(GCodeBlock block, string response)
        {
            if (block.HasToolOffsetCancel && response == "ok" && GrblState.State != GrblStates.Check)
                SetToolLengthOffset(0d);
        }

        private void ToolOffset_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Core.Position))
                OnPropertyChanged(nameof(ToolOffset));
        }

        private void ProbePosition_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Core.Position))
                OnPropertyChanged(nameof(ProbePosition));
        }

        private void Position_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Core.Position))
                OnPropertyChanged(nameof(Position));
        }

        private void MachinePosition_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Core.Position))
                OnPropertyChanged(nameof(MachinePosition));
        }

        private void AxisScaled_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(AxisScaled));
        }

        private void SpindleState_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            _rpmDisplay = _spindleStatePrev == GCode.SpindleState.Off ? _rpmInput : State.ProgrammedRPM;
            if (!(SpindleState.Value.HasFlag(GCode.SpindleState.Off | GCode.SpindleState.CW) || SpindleState.Value.HasFlag(GCode.SpindleState.Off | GCode.SpindleState.CCW)))
            {
                OnPropertyChanged(nameof(SpindleState));
                OnPropertyChanged(nameof(RPM));
                _spindleStatePrev = SpindleState.Value;
            }
        }

        private void Signals_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(Signals));
        }

        private void THCSignals_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(THCSignals));
        }

        private void OptionalSignals_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(OptionalSignals));
        }

        public void Clear()
        {
            _fileName = _mdiCommand = _mdiText = _programPath = string.Empty;
            _streamingState = StreamingState.NoFile;
            _reset = _isJobRunning = _pgmEnd = false;
            State.IsMachinePosition = State.IsProbeSuccess = State.IsTloReferenceSet = false;
            _feedOverrideDisabled = _rpmOverrideDisabled = _feedHoldDisabled = false;
            _pb_avail = _rxb_avail = _rtState[0] = _rtState[1] = _rtState[2] = _spindle = string.Empty;
            State.Probe = string.Empty;
            State.IsMPGActive = null;
            _line = _scrollpos = _spindle_num = 0;
            State.PWM = 0;
            _auxinValue = -2; // No value read (use a nullable type?)

            State.GrblState.Error = 0;
            State.GrblState.State = GrblStates.Unknown;
            State.GrblState.Substate = 0;
            State.GrblState.MPG = false;
            GrblState = State.GrblState;
            IsMPGActive = null; //??

            ClearPosition();

            Set("Pn", string.Empty);
            Set("A", string.Empty);
            Set("FS", string.Empty);
            Set("Sc", string.Empty);
            Set("T", "0");
            Set("P", "0");
            Set("Ov", string.Empty);
            Set("Ex", string.Empty);
            FsCwd = "/";
            SDCardStatus = string.Empty;
            HomedState = HomedState.Unknown;
            if (State.LatheMode != LatheMode.Disabled)
                LatheMode = LatheMode.Radius;

            _thcv = _thcs = string.Empty;

            IgnoreNextCycleStart = true;
        }

        public void ClearPosition()
        {
            has_wco = false;
            _MPos = _WPos = _wco = _h = string.Empty;
            MachinePosition.Zero(); // clearing this stops updates of machine position flyout when > 3 axes, seemingly due to internal timing/sequencing issue.
            WorkPosition.Clear();
            WorkPositionOffset.Clear();
            Position.Clear();
            ProgramLimits.Clear();
        }

        public void ClearSignals()
        {
            Set("Pn", string.Empty);
            IgnoreNextCycleStart = true;
        }

        public PollGrbl Poller { get; } = new PollGrbl();

        public ICommand MDICommand { get; private set; }
        public ICommand StartFromBlock { get; private set; }

        // IsProbing + CameraProbed/OnCameraProbe DELETED (contracts-only discipline): they were
        // client-to-client coordination (camera <-> probing view) riding on this model as an event
        // hub. Both live on CNC.Client.MachineViewModel now - deleted rather than orphaned so there
        // are not two plausible hubs with one live (the dead-KeypressHandler.cs lesson).

        /// <summary>
        /// Whether grblHAL would treat this as a G-CODE command - the only kind its alarm/jog lockout
        /// rejects. System ($) commands, realtime bytes and jogs themselves must always get through:
        /// gating those would break jog cancel and feed hold, which is far worse than an error:9.
        /// </summary>
        private static bool IsGCodeCommand(string command)
        {
            string c = command == null ? string.Empty : command.TrimStart();
            if (c.Length <= 1)
                return false;       // realtime byte: 0x18/0x85/!/~/? - single characters, never g-code
            return c[0] != '$';     // $J=, $$, $X, $TPW ... - not subject to the g-code lockout
        }

        private bool ApplyCommand(string command)
        {
            bool ok;
            string ucmd = command.ToUpper();

            // Single characters are realtime bytes - written directly, never queued.
            if (command.Length > 1 && IsLinkDown)
            {
                Message = string.Format("Connection lost - not sent: {0}", command);
                if (DebugLog.Enabled)
                    DebugLog.Write("jobrunner", string.Format("ApplyCommand REFUSED \"{0}\" - link is down", command));
                return false;
            }

            if (SpindleLock.Blocks(command, (SpindleState.Value & (GCode.SpindleState.CW | GCode.SpindleState.CCW)) != 0))
            {
                SetErrorMessage(string.Format("Not sent: {0} - {1}", command, SpindleLock.Hint));
                if (DebugLog.Enabled)
                    DebugLog.Write("jobrunner", string.Format("ApplyCommand REFUSED \"{0}\" - spindle lock", command));
                return false;
            }

            if ((ok = !(GrblState.State == GrblStates.Tool && !(ucmd.StartsWith("$J=") || ucmd == "$TPW" || ucmd.Contains("G10L20")))))
            {
                // A jog that has been SENT but not yet answered locks g-code out the instant it starts,
                // while the controller still reports Idle - so this cannot be gated on GrblState, and
                // wasn't gated at all. Zeroing Z straight after a jog returned "error:9 - G-code commands
                // are locked out during alarm or jog state" with three Idle reports in between
                // (2026-08-10). One seam for every caller: both the typed MDI path and the programmatic
                // ExecuteCommand path come through here.
                //
                // REFUSED, never queued-and-sent-later. "G10 L20" means "make HERE read zero", and by the
                // time the jog finishes, here has moved - in that report, a millimetre further down. A
                // deferred zero would silently set the origin somewhere the operator never chose, which on
                // Z is a crash or a scrapped part. Dropping it is the same doctrine JogGate already
                // applies to jogs: the request referred to a position that no longer exists.
                if (JogGate.Pending && IsGCodeCommand(command))
                {
                    ok = false;
                    Message = "Jog still running - wait for it to stop, then try again.";
                    if (DebugLog.Enabled)
                        DebugLog.Write("jobrunner", string.Format("ApplyCommand REFUSED \"{0}\" - a jog is outstanding (grblHAL would answer error:9)", command));
                }
                else
                    MDI = command;
            }
            else
            {
                Message = LibStrings.FindResource("JoggingOnly");
                // Diagnostic only, 2026-08-08: the one refusal ApplyCommand itself can make - GrblState is
                // Tool (mid tool-change) and this isn't one of the few commands allowed through anyway.
                // Logged so a repro can rule this specific gate in or out alongside JobRunner's.
                if (DebugLog.Enabled)
                    DebugLog.Write("jobrunner", string.Format("ApplyCommand REFUSED \"{0}\" - GrblState is Tool", command));
            }

            return ok;
        }

        private void ExecuteMDI(string command)
        {
            if (!string.IsNullOrEmpty(command) && ApplyCommand(command))
            {
                if (command.Length > 1)
                {
                    CommandLog.Add(command);
                    ResponseLog.Add(command);
                }
                // A user-typed $ command (e.g. $$, $?, $pins) is a deliberate request for its reply,
                // so let its response through the console even with Verbose off - see DataReceived's
                // use of _mdiQueryPending. Programmatic $ commands (ExecuteCommand, e.g. macro-issued
                // G49/$TLR) don't set this - only what was actually typed at the prompt.
                if (command.TrimStart().StartsWith("$"))
                    _mdiQueryPending = true;
            }
        }

        public void ExecuteCommand(string command)
        {
            if (command != null)
            {
                if (command == string.Empty)
                {
                    MDI = command;
                    SetGrblError(0);
                }
                else if (ApplyCommand(command))
                {
                    if (ResponseLogVerbose && !string.IsNullOrEmpty(command) && (command.Length > 1 || (!char.IsControl(command[0]) && command[0] < 0x7F)))
                        ResponseLog.Add(command);
                }
            }
        }

        private bool canExecuteStartFromBlock(int block)
        {
            return IsFileLoaded && StreamingState == StreamingState.Idle;
        }
        private void ExecuteStartFromBlock(int block)
        {
            if (canExecuteStartFromBlock(block))
                StartFromBlockNum = block;
        }

        /// <summary>
        /// Jog configuration and execution for this model. Typed as the portable <see cref="JogController"/>;
        /// a keyboard-capable host (the WPF client) supplies a <see cref="KeyboardFactory"/> that returns its
        /// own subclass (CNC.Controls.KeypressHandler) so key dispatch stays out of CNC.Core. A headless host
        /// leaves the factory null and gets plain jog control - the property is never null.
        /// </summary>
        public JogController Keyboard { get; private set; }

        /// <summary>
        /// Set by the host before any GrblViewModel is constructed (see CNC.Controls.KeypressHandler.Register,
        /// called from App.OnStartup alongside AppMessageBox.Register).
        /// </summary>
        public static Func<GrblViewModel, JogController> KeyboardFactory;


        // Supplied by the jog panel (CNC Controls) so non-UI code (e.g. controller jogging) can use the
        // same distance/feed the on-screen jog uses. Null until the jog panel has loaded.
        public Func<double> JogDistanceProvider { get; set; }
        public Func<double> JogFeedProvider { get; set; }
        // Steps the UI jog panel's speed preset selection by +1/-1 (controller bumpers). Null until loaded.
        public Action<int> CycleJogFeed { get; set; }
        // Steps the UI jog panel's distance preset selection by +1/-1 (assignable controller action). Null until loaded.
        public Action<int> CycleJogDistance { get; set; }

        public bool ResponseLogVerbose { get { return _responseLogVerbose; } set { _responseLogVerbose = value; OnPropertyChanged(); } }
        public bool ResponseLogFilterRT { get; set; } = false;
        public bool ResponseLogFilterOk { get; set; } = false;
        public bool ResponseLogShowRTAll { get; set; } = false;

        // Set by ExecuteMDI when the user types a $ command; cleared in DataReceived once the reply
        // completes (ok / error:). Lets that one reply bypass ResponseLogVerbose - see DataReceived.
        private bool _mdiQueryPending = false;

        public bool IsReady { get; set; } = false;
        public bool IsGrblHAL { get { return GrblInfo.IsGrblHAL; } }
        public string Firmware { get; set; } = string.Empty;

        // Status poll interval (ms), captured at connect so polling can be resumed after an
        // auto-reconnect. 0 = polling disabled.
        public int PollInterval { get; set; } = 0;

        private bool _isConnectionLost = false;
        public bool IsConnectionLost
        {
            get { return _isConnectionLost; }
            private set { if (_isConnectionLost != value) { _isConnectionLost = value; OnPropertyChanged(); } }
        }

        /// <summary>
        /// The link has dropped and has not come back. Anything sent now must be REFUSED, never held: the
        /// first command goes into the dead link, the next waits behind it, and on reconnect the first "ok"
        /// to anything at all sends the second one alone. For the go-to buttons' retract-then-travel pair
        /// that is an XY traverse with Z never lifted (reproduced by tools/linkdown-probe).
        ///
        /// Read from the transport rather than from IsConnectionLost: that flag is only cleared by a
        /// reconnect, so connecting to a different target instead would leave every command refused.
        /// </summary>
        public bool IsLinkDown { get { return Comms.com != null && Comms.com.IsReconnecting; } }

        private string _connectionTarget = null;
        public string ConnectionTarget
        {
            get { return _connectionTarget; }
            set { if (_connectionTarget != value) { _connectionTarget = value; OnPropertyChanged(); } }
        }

        // Wired (at connect, see AppConfig) to the active StreamComms' ConnectionLost/Reconnected
        // events. These fire on a background reconnect-timer thread, so marshal to the UI thread.
        public void OnConnectionLost()
        {
            RunOnUIThread(() =>
            {
                IsConnectionLost = true;
                Poller.SetState(0); // stop polling a dead link; resumed on reconnect
                var msg = LibStrings.FindResource("ConnectionLost");
                Message = msg == string.Empty ? "Connection lost - attempting to reconnect..." : msg;
            });
        }

        // Raised (on the UI thread) after the link is re-established, so a view can re-run the controller
        // handshake - the reconnect may follow a controller reboot ($REBOOT) that changed its reported
        // capabilities ($I), and resuming polling alone would keep the stale pre-reboot values.
        public event System.Action ReconnectInit;

        public void OnReconnected()
        {
            RunOnUIThread(() =>
            {
                IsConnectionLost = false;
                if (PollInterval > 0)
                    Poller.SetState(PollInterval);
                var msg = LibStrings.FindResource("Reconnected");
                Message = msg == string.Empty ? "Connection re-established." : msg;
                ReconnectInit?.Invoke();
            });
        }

        private static void RunOnUIThread(System.Action action)
        {
            UiContext.Run(action);
        }
        public bool SuspendProcessing { get; set; } = false;
        public bool IgnoreNextCycleStart { get; set; } = false;

        public bool LimitTriggered {
            get {
                return Signals.Value.HasFlag(Core.Signals.LimitX) ||
                        Signals.Value.HasFlag(Core.Signals.LimitY) ||
                         Signals.Value.HasFlag(Core.Signals.LimitZ) ||
                          Signals.Value.HasFlag(Core.Signals.LimitA) ||
                           Signals.Value.HasFlag(Core.Signals.LimitB) ||
                            Signals.Value.HasFlag(Core.Signals.LimitC);
            }
        }

        #region Dependencyproperties

        public ObservableCollection<string> ResponseLog { get; private set; } = new ObservableCollection<string>();
        public ObservableCollection<string> CommandLog { get; private set; } = new ObservableCollection<string>();

        // Shared command history for the MDI strip and the console prompt, newest first.
        // Both call AddMDIHistory() when a command is sent so the two share one list.
        public ObservableCollection<string> MDIHistory { get; private set; } = new ObservableCollection<string>();

        public void AddMDIHistory(string command)
        {
            if (string.IsNullOrEmpty(command))
                return;

            int idx = MDIHistory.IndexOf(command);
            if (idx == 0)               // already newest - nothing to do
                return;
            if (idx > 0)                // seen before - move to front
                MDIHistory.RemoveAt(idx);
            MDIHistory.Insert(0, command);

            while (MDIHistory.Count > 200)
                MDIHistory.RemoveAt(MDIHistory.Count - 1);
        }

        public ProgramLimits ProgramLimits { get; private set; } = new ProgramLimits();
        public string MDI { get { return _mdiCommand; } private set { _mdiCommand = value; OnPropertyChanged(); _mdiCommand = string.Empty; } }
        public string MDIText { get { return _mdiText; } set { _mdiText = value; OnPropertyChanged(); } }
        public ObservableCollection<CoordinateSystem> CoordinateSystems { get { return GrblWorkParameters.CoordinateSystems; } }
        public ObservableCollection<Tool> Tools { get { return GrblWorkParameters.Tools; } }
        public ObservableCollection<Axis> Axes { get { return GrblInfo.Axes; } }
        public ObservableCollection<Probe> Probes { get { return GrblInfo.Probes; } }
        public bool MultiProbe { get { return _multiProbe; } set { _multiProbe = value; OnPropertyChanged(); } }
        public ObservableCollection<string> SystemInfo { get { return GrblInfo.SystemInfo; } }
        public string Tool { get { return State.Tool; } set { State.Tool = GrblParserState.Tool = value; OnPropertyChanged(); } }
        public int Probe { get { return int.Parse(State.Probe); } set { State.Probe = (GrblParserState.Probe = value).ToString(); OnPropertyChanged(); } }
        public double TloReference { get { return State.TloReference; } private set { State.TloReference = value; OnPropertyChanged(); OnPropertyChanged(nameof(TloReferenceTooltip)); } }
        public bool IsTloReferenceSet {
            get { return State.IsTloReferenceSet; }
            private set
            {
                if (State.IsTloReferenceSet != value)
                {
                    if (State.IsTloReferenceSet)
                        TloReference = double.NaN;
                    State.IsTloReferenceSet = value;
                    OnPropertyChanged();
                    NotifySavedTloReference();
                }
            }
        }
        /// <summary>
        /// The tool length reference ioSender has saved for this machine, NaN when there is none. The
        /// controller forgets its own at every reset, so the saved one is sent to it before a tool change.
        /// Read through a hook because the app's settings live in the client.
        /// </summary>
        public static Func<double> GetSavedTloReference { get; set; }
        private static double SavedTloReference { get { return GetSavedTloReference == null ? double.NaN : GetSavedTloReference(); } }

        /// <summary>The saved reference, or whether there is one, may have changed.</summary>
        public void NotifySavedTloReference()
        {
            OnPropertyChanged(nameof(HasTloReference));
            OnPropertyChanged(nameof(TloReferenceTooltip));
        }

        /// <summary>Is there a reference to measure a tool against: the controller's own, or a saved one?</summary>
        public bool HasTloReference { get { return IsTloReferenceSet || !double.IsNaN(SavedTloReference); } }

        /// <summary>That reference: the controller's own if it has one, else the saved one. NaN = none.</summary>
        public double KnownTloReference
        {
            get { return IsTloReferenceSet && !double.IsNaN(TloReference) ? TloReference : SavedTloReference; }
        }

        // Signal indicator tooltips only showed IsTloReferenceSet's bool ("Tool length reference set") with no
        // way to see WHAT it was set to short of digging into a console log - added so the value itself is
        // visible at a glance (SignalsControl's "T" LED).
        public string TloReferenceTooltip
        {
            get
            {
                double known = KnownTloReference;
                return !double.IsNaN(known)
                    ? string.Format("Tool length reference set: {0:0.000}", known)
                    : "Tool length reference not set";
            }
        }
        public bool IsCameraVisible { get { return _isCameraVisible; } set { if (_isCameraVisible != value) { _isCameraVisible = value; OnPropertyChanged(); } } }

        //        public bool CanReset { get { return _canReset; } private set { if(value != _canReset) { _canReset = value; OnPropertyChanged(); } } }
        public bool GrblReset { get { return _reset; } set { if ((_reset = value)) { State.GrblState.Error = 0; OnPropertyChanged(); Message = ""; } } }
        public GrblState GrblState { get { return State.GrblState; } set { State.GrblState = value; OnPropertyChanged(); } }
        public bool AutoReportingEnabled { get { return State.AutoReportingEnabled; } set { { State.AutoReportingEnabled = value; OnPropertyChanged(); } } }
        public int AutoReportInterval { get { return State.AutoReportInterval; } private set { { State.AutoReportInterval = value; OnPropertyChanged(); } } }
        public bool IsGCLock { get { return State.GrblState.State == GrblStates.Hold || State.GrblState.State == GrblStates.Alarm; } }
        public bool GcodeCommandsAllowed { get { return !(IsGCLock || IsJobRunning); } }
        public bool SystemCommandsAllowed { get { return !(State.GrblState.State == GrblStates.Hold || (State.GrblState.State == GrblStates.Alarm && !IsGrblHAL)); } }
        public bool IsCheckMode { get { return State.GrblState.State == GrblStates.Check; } }
        // Sender-side toggle (not a grbl state): the NEXT run offsets Z clear of stock (G92) and forces
        // spindle/coolant off for the whole run regardless of program content - M3/M4/M7/M8 lines are
        // neutralised as they stream (StreamPump.SendNext / JobControl.SendNextLine, via
        // GCodeBlock.HasSpindleOrCoolantOn) and M5/M9 are sent as a preamble. Cleared (G92.1) at every
        // job-end path. See JobControl.CycleStart / miDryRun_Click.
        public bool IsDryRunMode { get { return _isDryRunMode; } set { if (_isDryRunMode != value) { _isDryRunMode = value; OnPropertyChanged(); } } }
        public bool IsSleepMode { get { return State.GrblState.State == GrblStates.Sleep; } }
        public bool IsG92Active { get { return GrblParserState.IsActive("G92") != null; } }
        public bool IsToolOffsetActive { get { return IsGrblHAL ? GrblParserState.IsActive("G49") == null : !(double.IsNaN(ToolOffset.Z) || ToolOffset.Z == 0d); } }
        public bool IsJobRunning {
            get { return _isJobRunning; }
            set {
                if (_isJobRunning != value) {
                    _isJobRunning = value;
                    if (!_isJobRunning && GrblState.State != GrblStates.Tool)
                        JobTimer.Stop();
                    DemoMarker.Mark(_isJobRunning ? "RUN_START" : "RUN_END");
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GcodeCommandsAllowed));
                }
            }
        }
        // Units mode ($13) storage seam - MeasureViewModel raises the notifications, MachineState
        // holds the value so the delta producer can put it on the wire.
        protected override bool IsMetricStore
        {
            get { return State.IsMetric; }
            set { State.IsMetric = value; }
        }
        public bool ProgramEnd { get { return _pgmEnd; } set { _pgmEnd = value; if (_pgmEnd) OnPropertyChanged(); } }
        public int GrblError { get { return State.GrblState.Error; } set { State.GrblState.Error = value; OnPropertyChanged(); } }
        public StreamingState StreamingState { get { return _streamingState; } set { if (_streamingState != value) { _streamingState = value; if (value == StreamingState.JobFinished) _jobFinishedSeq++; OnPropertyChanged(); } } }

        private int _jobFinishedSeq;

        /// <summary>
        /// Bumped every time streaming reaches JobFinished. Compare it against the value captured when a
        /// watcher armed: differing means a job finished in between, whether or not anyone SAW it.
        /// </summary>
        /// <remarks>
        /// A PropertyChanged handler carries no value - it reads StreamingState when it runs - so two
        /// transitions that queue while the UI thread is busy are both read as the LATER state, and
        /// JobFinished simply never appears to have happened. Not theoretical: a modal dialog raised from
        /// the last PRINT of a Setup measure run held the UI thread across the program's own end (M2, Pgm
        /// End, a logged 414 ms marshal stall), the handoff watcher logged terminal=Idle jobFinished=False
        /// for a run that had completed perfectly, and the height-map pass gated on that flag never ran -
        /// silently, because "the run finished and nothing followed" looks like a run that had nothing to
        /// follow it (2026-09-18).
        ///
        /// A counter rather than a latched bool: nothing has to remember to clear it, and two runs in a row
        /// are distinguishable from one.
        /// </remarks>
        public int JobFinishedSeq { get { return _jobFinishedSeq; } }

        /// <summary>For a job that finished with the machine already idle: StreamingState goes straight to Idle.</summary>
        internal void CountJobFinished() { _jobFinishedSeq++; }
        public string WorkCoordinateSystem { get { return State.WorkCoordinateSystem; } private set { State.WorkCoordinateSystem = value; OnPropertyChanged(); } }
        // The machine's own state, owned separately from this view model's display concerns - step 5 of
        // the client/server split. These properties forward to it and return the SAME instances they always
        // did, so every binding in the app is unaffected; see MachineState's header for why composition
        // rather than the inheritance the two earlier splits used.
        public MachineState State { get; private set; } = new MachineState();

        public Position MachinePosition { get { return State.MachinePosition; } }
        public Position WorkPosition { get { return State.WorkPosition; } }
        public Position Position { get { return State.Position; } }
        public bool IsMachinePosition { get { return State.IsMachinePosition; } private set { State.IsMachinePosition = value; OnPropertyChanged(); } }
        public bool IsMachinePositionKnown { get { return MachinePosition.IsSet(GrblInfo.AxisFlags); } }
        public bool SuspendPositionNotifications
        {
            get { return Position.SuspendNotifications; }
            set { Position.SuspendNotifications = MachinePosition.SuspendNotifications = value; }
        }

        public AxisLetter AxisLetter { get { return State.AxisLetter; } }
        public EnumFlags<AxisFlags> AxisHomed { get { return State.AxisHomed; } }
        public Position HomePosition { get { return State.HomePosition; } }

        public Position WorkPositionOffset { get { return State.WorkPositionOffset; } }
        public Position ToolOffset { get { return State.ToolOffset; } }

        #region Work frame under a rotated WCS

        // grblHAL maps work to machine as (gcode.c, the ROTATION_ENABLE block):
        //
        //     machine = R(rot) * (work + g5x) + g92 + TLO
        //
        // It rotates the SUM, so the pivot is MACHINE zero, not the WCS origin - which is also why the
        // stored origin has to be written counter-rotated (see StartJobView / the measure macro). The
        // inverse, and what this does:
        //
        //     work = R(-rot) * (machine - g92 - TLO) - g5x
        //
        // THE CONTROLLER DOES NOT DO THIS FOR US. report.c:1314 computes the WCO it reports as
        // wco[idx] = gc_get_offset(idx, true), and gc_get_offset (gcode.c:299) returns
        // g5x + g92 + TLO as a plain per-axis sum with no rotation anywhere; the WPos branch above it
        // subtracts that same plain sum. Read in the firmware source 2026-09-19 against the build
        // actually flashed - the two fixes in it (paired G10 L2 guards, G91 delta rotation) are both in
        // gcode.c and neither touches report.c. So the drive side is correct and the REPORT is not, and
        // the sender has to undo it.
        //
        // Measured, not inferred: with G54 rotated 0.10 deg and WCO 151.704,-631.263,-88.322, standing
        // at MPos 153.318,-632.743 the DRO read X1.614 Y-1.480 - exactly MPos - WCO - where the true
        // work position is X0.509 Y-1.747. The error is (-rot * MPos_Y, +rot * MPos_X), so it grows with
        // distance from MACHINE zero and cancels nowhere.
        //
        // Since WCO is the summed offset, g5x = WCO - (g92 + TLO). With rot == 0 every expression here
        // collapses to the plain machine - WCO it replaces, which is why this was invisible until WCS
        // rotation shipped.

        /// <summary>
        /// The active coordinate system's rotation in DEGREES, or 0 when there is none.
        /// </summary>
        /// <remarks>
        /// Read from the $# cache (GrblWorkParameters), which is refreshed at job start, before every
        /// macro run, by the probing views and by the validator - so it is current everywhere a rotation
        /// is written. It is NOT re-read on a bare WCS switch, so a G55 selected by hand from the MDI
        /// after connect could be one $# behind. That is a smaller wrong than the status quo, never a
        /// larger one: a stale rotation is at worst the unrotated answer this code replaces.
        /// </remarks>
        private double ActiveRotation
        {
            get
            {
                if (!GrblInfo.RotationSupported || string.IsNullOrEmpty(WorkCoordinateSystem))
                    return 0d;
                var cs = GrblWorkParameters.GetCoordinateSystem(WorkCoordinateSystem);
                return cs == null || double.IsNaN(cs.Rotation) ? 0d : cs.Rotation;
            }
        }

        // The part of WCO the rotation does NOT act on: g92 + TLO. Missing entries count as zero rather
        // than NaN - an unread $# must not turn the whole DRO into blanks.
        private static void AddPlaneOffset(Position p, ref double x, ref double y)
        {
            if (p == null)
                return;
            if (!double.IsNaN(p.X))
                x += p.X;
            if (!double.IsNaN(p.Y))
                y += p.Y;
        }

        /// <summary>
        /// Convert a machine position into the work frame, undoing the active WCS rotation.
        /// </summary>
        private Position ToWorkFrame(Position machine)
        {
            var work = machine - WorkPositionOffset;   // the unrotated answer - exact whenever rot == 0
            double rot = ActiveRotation;

            if (rot == 0d || double.IsNaN(rot) || double.IsNaN(machine.X) || double.IsNaN(machine.Y))
                return work;

            // Only the plane pair rotates: the rotation is about Z, so Z and the rotary axes are already
            // right in the subtraction above and must be left alone.
            double ux = 0d, uy = 0d;
            AddPlaneOffset(GrblWorkParameters.GetCoordinateSystem("G92"), ref ux, ref uy);
            AddPlaneOffset(GrblWorkParameters.ToolLengtOffset, ref ux, ref uy);

            double mx = machine.X - ux, my = machine.Y - uy;
            double c = Math.Cos(-rot * Math.PI / 180d), s = Math.Sin(-rot * Math.PI / 180d);

            work.X = (mx * c - my * s) - (WorkPositionOffset.X - ux);
            work.Y = (mx * s + my * c) - (WorkPositionOffset.Y - uy);

            return work;
        }

        /// <summary>
        /// Where a work XY is in machine coordinates under the active coordinate system - the inverse of
        /// ToWorkFrame. False when the offsets are not known. Everything here comes from the $# cache, so a
        /// caller about to move on the answer calls GrblWorkParameters.Get first.
        /// </summary>
        public bool TryWorkToMachine(double x, double y, out double machineX, out double machineY)
        {
            machineX = machineY = double.NaN;
            var cs = string.IsNullOrEmpty(WorkCoordinateSystem) ? null : GrblWorkParameters.GetCoordinateSystem(WorkCoordinateSystem);
            if (cs == null || double.IsNaN(cs.X) || double.IsNaN(cs.Y))
                return false;

            double ux = 0d, uy = 0d;
            AddPlaneOffset(GrblWorkParameters.GetCoordinateSystem("G92"), ref ux, ref uy);
            AddPlaneOffset(GrblWorkParameters.ToolLengtOffset, ref ux, ref uy);

            double rot = ActiveRotation * Math.PI / 180d, c = Math.Cos(rot), s = Math.Sin(rot);
            double px = x + cs.X, py = y + cs.Y;
            machineX = px * c - py * s + ux;
            machineY = px * s + py * c + uy;
            return true;
        }

        #endregion
        public Position ProbePosition { get { return State.ProbePosition; } }
        public bool IsProbeSuccess { get { return State.IsProbeSuccess; } private set { State.IsProbeSuccess = value; OnPropertyChanged(); } }
        public EnumFlags<Signals> Signals { get { return State.Signals; } }
        public EnumFlags<Signals> OptionalSignals { get { return State.OptionalSignals; } set { State.OptionalSignals = value; } }
        public EnumFlags<AxisFlags> AxisScaled { get { return State.AxisScaled; } }
        public string FileName { get { return _fileName; } set { _fileName = value; SDRewind = false; OnPropertyChanged(); OnPropertyChanged(nameof(IsFileLoaded)); OnPropertyChanged(nameof(IsPhysicalFileLoaded)); } }
        // Full source path for display tooltips: the file path for a loaded file, or the tool/wizard name for
        // a generated program (no on-disk path). Set in GCode.
        public string ProgramPath { get { return _programPath; } set { _programPath = value; OnPropertyChanged(); } }
        public bool IsSDCardJob { get { return FileName.StartsWith("SDCard:"); } }
        public bool SDRewind { get; set; }
        public bool IsFileLoaded { get { return _fileName != string.Empty; } }
        public int Blocks
        {
            get { return _blocks; }
            set
            {
                _blocks = value;
                if (value == 0)
                    BlockExecuting = 0;
                OnPropertyChanged();
            }
        }
        public int StartFromBlockNum { get { return _startFromBlock; } private set { _startFromBlock = value; OnPropertyChanged(); _startFromBlock = 0; } }
        // One-shot end-bound for a run: block index to stop after; -1 = run to program end.
        // Consumed (and reset) by CycleStart. Used by "Run just this toolpath".
        public int RunToBlock { get; set; } = -1;

        // One-shot BLOCK FILTER for a run, same lifetime and the same consumed-by-CycleStart contract as
        // RunToBlock above: given a block index, false means "send it as an empty comment instead".
        //
        // This is what lets "Run just this toolpath" run the program's own preamble and wind-down around the
        // chosen section instead of the section alone - the real G54/G21/G90 the author wrote, and a genuine
        // M5 and park at the end, rather than inheriting whatever modal state happened to be live and
        // finishing with the spindle still turning.
        //
        // A filter rather than a range list because the pump only ever asks about one block at a time, and
        // because neutralising a line is not the same as not sending it: the line still goes out (as "()"),
        // so ack accounting and the per-line status column stay exactly aligned with the displayed program.
        // That is the same mechanism dry run uses to skip M6.
        public System.Func<int, bool> RunBlockFilter { get; set; } = null;
        public int BlockExecuting { get { return _executingBlock; } set { _executingBlock = value; OnPropertyChanged(); } }
        // True when the loaded program has an outline to show - Load File recognizing the Fusion add-in's
        // (--- seq: name (Tn) ---) section markers (GCodeJob.HasSections) - the Program list then renders as
        // a grouped outline.
        public bool HasOutline { get { return _hasOutline; } set { if (_hasOutline != value) { _hasOutline = value; OnPropertyChanged(); } } }

        /// <summary>
        /// Re-raise HasOutline even when its VALUE has not changed, because a program whose blocks have all
        /// been REPLACED is not the same state even when the answer is still "yes, it has sections".
        /// </summary>
        /// <remarks>
        /// The program list rebuilds its grouping only on this notification (GCodeListControl's
        /// HasOutline-changed handler) or on SetProgram, and the Job tab's docked list (ProgramPanel) is
        /// never handed a SetProgram at all - so a rebuild that leaves the value alone left that list
        /// showing whatever grouping it last computed. Observed 2026-09-18 on real hardware: a work order
        /// generated a five-section outline, the height-map transform then rebuilt the program - same five
        /// sections, HasOutline still true, no notification - and the outline vanished, because the
        /// collection Reset the rebuild raised regrouped the list while every new block's Section was still
        /// null (the sections are derived afterwards, at Action.End).
        /// </remarks>
        public void RefreshOutline() { OnPropertyChanged(nameof(HasOutline)); }
        // True while a file is being read+parsed on the background loader. The program view(s) show a
        // Wait cursor while it is set; the rest of the UI stays responsive. See GCode.BackgroundLoad.
        public bool IsLoading { get { return _isLoading; } set { if (_isLoading != value) { _isLoading = value; OnPropertyChanged(); } } }
        public string FsCwd { get { return _fsCwd; } private set { _fsCwd = value; OnPropertyChanged(); } }
        public bool IsPhysicalFileLoaded { get { return _fileName != string.Empty && (_fileName.StartsWith(@"\\") || _fileName[1] == ':'); } }
        public bool? IsMPGActive { get { return State.IsMPGActive; } private set { if (State.IsMPGActive != value) { State.IsMPGActive = value; OnPropertyChanged(); } } }
        public string Scaling { get { return _sc; } private set { _sc = value; OnPropertyChanged(); } }
        public string SDCardStatus { get { return _sd; } private set { _sd = value; OnPropertyChanged(); } }
        public SDState SDCardMountStatus { get { return _sdMounted; } set { _sdMounted = value; OnPropertyChanged(); } }
        public bool IsHomingEnabled { get { return GrblInfo.HomingEnabled; } }
        public HomedState HomedState { get { return State.HomedState; } private set { State.HomedState = value; OnPropertyChanged(); } }
        public LatheMode LatheMode
        {
            get { return State.LatheMode; }
            private set
            {
                if (State.LatheMode != value)
                {
                    State.LatheMode = value;
                    if (State.LatheMode != LatheMode.Disabled && NumAxes == 2)
                    {
                        Position.Y = MachinePosition.Y = WorkPosition.Y = WorkPositionOffset.Y = 0d;
                    }
                    OnPropertyChanged();
                }
            }
        }
        public bool LatheModeEnabled {
            get { return GrblInfo.LatheModeEnabled; }
            set {
                OnPropertyChanged();
                Keyboard.Configure(GrblInfo.NumAxes, GrblInfo.AxisLetters, GrblInfo.LatheModeEnabled);
            }
        }
        public int NumAxes { get { return GrblInfo.NumAxes; } set { OnPropertyChanged(); } }
        public AxisFlags AxisEnabledFlags {
            get { return GrblInfo.AxisFlags; }
            set {
                OnPropertyChanged();
                if (State.IsMachinePosition)
                {
                    if (has_wco)
                        Position.Set(ToWorkFrame(MachinePosition));   // undoes the WCS rotation - see ToWorkFrame
                    else
                        Position.Set(MachinePosition);
                }
                else
                {
                    if (has_wco)
                        MachinePosition.Set(WorkPosition + WorkPositionOffset);
                    else if (WorkPosition.IsSet(GrblInfo.AxisFlags))
                        Position.Set(WorkPosition);
                }
            }
        }
        public int ScrollPosition { get { return _scrollpos; } set { _scrollpos = value; OnPropertyChanged(); } }
        public double JogStep { get { return _jogStep; } set { _jogStep = value; OnPropertyChanged(); } }
        public GrblEncoderMode OverrideEncoderMode { get { return _encoder_ovr; } set { _encoder_ovr = value; OnPropertyChanged(); } }

        public string RunTime { get { return JobTimer.RunTime; } set { OnPropertyChanged(); } } // Cannot be set...
                                                                                                // CO2 Laser
        public bool HasFans { get { return _hasFans; } set { _hasFans = value; OnPropertyChanged(); } }
        public bool Fan0 { get { return _fan0; } set { _fan0 = value; OnPropertyChanged(); } }
        public int LineNumber { get { return _line; } private set { _line = value; OnPropertyChanged(); } }

        public double THCVoltage { get { return State.THCVoltage; } private set { State.THCVoltage = value; OnPropertyChanged(); } }
        public EnumFlags<THCSignals> THCSignals { get { return State.THCSignals; } }

        #region Spindle

        public bool MultiSpindle { get { return GrblSpindles.Spindles.Count > 1; } }
        public ObservableCollection<Spindle> Spindles { get { return GrblSpindles.Spindles; } }
        public int SpindleNum {
            get { return _spindle_num; }
            set {
                if (value < Spindles.Count)
                {
                    _spindle_num = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsSpindleVariable));
                    OnPropertyChanged(nameof(IsSpindleReversible));
                }
            }
        }
        public EnumFlags<SpindleState> SpindleState { get { return State.SpindleState; } }

        public bool IsSpindleVariable { get { return Spindles.Count > 0 ? Spindles[_spindle_num].Variable : GrblInfo.HasVariableSpindle; } }
        public bool IsSpindleReversible { get { return Spindles.Count > 0 ? Spindles[_spindle_num].Direction : GrblInfo.HasReversableSpindle; } }

        #endregion

        #region A - Spindle, Coolant and Tool change status

        public bool Mist
        {
            get { return _mist; }
            set
            {
                if (_mist != value)
                {
                    _mist = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool Flood
        {
            get { return _flood; }
            set
            {
                if (_flood != value)
                {
                    _flood = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsToolChanging
        {
            get { return _toolChange; }
            set
            {
                if (_toolChange != value)
                {
                    _toolChange = value;
                    OnPropertyChanged();
                }
            }
        }

        #endregion

        #region FS - Feed and Speed (RPM)

        public double FeedRate { get { return State.FeedRate; } private set { State.FeedRate = value; OnPropertyChanged(); } }
        public double ProgrammedRPM
        {
            get { return State.ProgrammedRPM; }
            set {
                if (State.ProgrammedRPM != value)
                {
                    State.ProgrammedRPM = value;
                    OnPropertyChanged();

                    if (State.ProgrammedRPM != 0d)
                        _rpmInput = State.ProgrammedRPM / (RPMOverride / 100d);
                    else if (!IsGrblHAL && (_a == "S" || _a == "C")) // Hack for legacy Grbl no informing about spindle going off
                    {
                        _a = "";
                        SpindleState.Value = GCode.SpindleState.Off;
                    }

                    if (double.IsNaN(ActualRPM))
                    {
                        _rpmDisplay = State.ProgrammedRPM == 0d ? _rpmInput : State.ProgrammedRPM;
                        OnPropertyChanged(nameof(RPM));
                    }
                }
            }
        }
        public double ActualRPM
        {
            get { return State.ActualRPM; }
            private set
            {
                if (State.ActualRPM != value)
                {
                    State.ActualRPM = value;
                    OnPropertyChanged();
                    if (!double.IsNaN(ActualRPM))
                    {
                        _rpmDisplay = State.ActualRPM == 0d ? _rpmInput : State.ActualRPM;
                        OnPropertyChanged(nameof(RPM));
                    }
                }
            }
        }
        public double RPM {
            get { return _rpmDisplay; }
            set { _rpmDisplay = _rpmInput = value; OnPropertyChanged(); }
        }

        public int PWM { get { return State.PWM; } private set { State.PWM = value; OnPropertyChanged(); } }
        #endregion

        #region Ov - Feed and spindle overrides

        public double FeedOverride { get { return State.FeedOverride; } private set { State.FeedOverride = value; OnPropertyChanged(); } }
        public bool FeedOverrideDisabled { get { return _feedOverrideDisabled; } private set { _feedOverrideDisabled = value; OnPropertyChanged(); } }
        public double RapidsOverride { get { return State.RapidsOverride; } private set { State.RapidsOverride = value; OnPropertyChanged(); } }
        public double RPMOverride { get { return State.RPMOverride; } private set { State.RPMOverride = value; OnPropertyChanged(); } }
        public bool RPMOverrideDisabled { get { return _rpmOverrideDisabled; } private set { _rpmOverrideDisabled = value; OnPropertyChanged(); } }
        public bool FeedHoldDisabled { get { return _feedHoldDisabled; } private set { _feedHoldDisabled = value; OnPropertyChanged(); } }

        #endregion

        #region Ov - Buffer information

        public int PlanBufferSize { get { return GrblInfo.PlanBufferSize; } }
        public int PlanBufferAvailable { get { return int.Parse(_pb_avail); } }

        public int RxBufferSize { get { return GrblInfo.SerialBufferSize; } }
        public int RxBufferAvailable { get { return int.Parse(_rxb_avail); } }

        #endregion

        public int AuxInputValue { get { return _auxinValue; } private set { _auxinValue = value; OnPropertyChanged(); } }

        public bool Silent { get; set; } = false;

        // True when the current Message represents a real error/alarm (set by SetErrorMessage, used by
        // SetGrblError and the Alarm-state transition below) rather than a plain status update - the status
        // bar flashes light red instead of light green for these (see MainWindow.xaml.cs's FlashMessage).
        // Reset to false on every OTHER Message assignment so a stale error flag can't outlive its message.
        public bool IsMessageError { get; private set; } = false;

        // Estimated run time of the loaded program, "~14 min" (see GCodeRunTime), or empty when nothing is
        // loaded / the estimate hasn't landed yet. Computed off the UI thread after a load completes, so a
        // big file's load is not made slower by it - it simply appears a moment later.
        private string _estimatedRunTime = string.Empty;
        public string EstimatedRunTime
        {
            get { return _estimatedRunTime; }
            set { if (_estimatedRunTime != value) { _estimatedRunTime = value; OnPropertyChanged(); } }
        }

        // Every non-empty status message since launch, timestamped, errors marked "!". The status line
        // shows one message at a time and later ones overwrite freely, so this is where "what did it say
        // a minute ago" gets answered - click the status line (MainWindow) to see it. Read on demand,
        // deliberately NOT observable: appends must stay cheap (see ConsoleControl's scrollback history
        // for what a per-append UI rebuild does to a busy stream).
        public System.Collections.Generic.List<string> MessageLog { get; } = new System.Collections.Generic.List<string>();

        /// <summary>
        /// Whether a message is one the log actually records - and therefore the only kind worth popping
        /// the log window for. The window follows the LOG, not the property: assigning Message raises a
        /// change for a clear (every tab switch does one - see ProbingView.Activate) and for firmware
        /// bookkeeping, neither of which puts a line in the log. Popping a window to show nothing new is
        /// exactly the bug this predicate exists to prevent, so both sides ask the same question here
        /// rather than each keeping their own copy of the rule.
        ///
        /// grblHAL announces which input claimed the link ("SERIAL STREAM ACTIVE", "TELNET STREAM
        /// ACTIVE") every time one is opened. It is firmware bookkeeping, not something an operator can
        /// act on, and switching between serial and network makes it repeat several times per reconnect.
        /// </summary>
        public static bool IsLoggableMessage(string message)
        {
            return !string.IsNullOrWhiteSpace(message)
                && message.IndexOf("STREAM ACTIVE", StringComparison.OrdinalIgnoreCase) < 0
                // "Pgm End" is grblHAL's own [MSG:] at M2/M30 - the controller noting it reached the end
                // of the program. JobRunner logs the same event with everything an operator actually wants
                // ("Program end - <file>, runtime 00:00:23"), so keeping this too puts two lines in the log
                // for one event, the terser of which says neither what ended nor how long it took. Still
                // assigned to Message, so the status line and the ProgramEnd flag are unaffected - this
                // only keeps it out of the log.
                && !message.Equals("Pgm End", StringComparison.OrdinalIgnoreCase);
        }

        // "firmware" while the [MSG:...] parse case is assigning Message - the one place that
        // knows a status line came from the controller rather than this application. Read by the
        // status log's source column, so "what did the MACHINE actually say" stays greppable.
        private string _messageSource = "app";

        /// <summary>
        /// Append a line to the status log (and the on-screen message list) WITHOUT touching Message.
        ///
        /// Assigning Message is the usual way a line reaches the log, but it also replaces the one-line
        /// status readout - so a connect that wants to report four facts can only leave the last one on
        /// screen, and the first three read as though they were overwritten by something more important.
        /// This is for the supporting detail under a headline that Message already set: the settings
        /// count, the firmware's capabilities, an alarm that is already latched.
        ///
        /// Worth having because status.log is the ONLY log an operator sees. The empty-settings fault of
        /// 2026-08-24 sat in front of one for hours reading as a perfectly ordinary connect; it took
        /// debug-only instrumentation to find that GrblSettings.Count was 0. A connect that says how many
        /// settings it actually read makes that self-evident to whoever is standing at the machine.
        /// </summary>
        public void LogDetail(string message, bool isError = false)
        {
            LogMessage(message, isError);
        }

        private void LogMessage(string message, bool isError)
        {
            if (!IsLoggableMessage(message))
                return;

            MessageLog.Add(string.Format("{0:HH:mm:ss}  {1}{2}", DateTime.Now, isError ? "! " : string.Empty, message));
            if (MessageLog.Count > 1200)
                MessageLog.RemoveRange(0, 200);

            // Durable copy. MessageLog above is memory-only and drops its OLDEST 200 lines on
            // overflow, so without this the lines explaining how a session got into trouble are
            // the first ones lost - and none of it survived a restart.
            StatusLog.Write(isError ? "error" : "info", _messageSource, message);
        }

        public string Message
        {
            get { return _message == null ? string.Empty : _message; }
            set
            {
                if (_message != value)
                {
                    _message = value;
                    IsMessageError = false;
                    LogMessage(value, false);
                    if(!Silent)
                        OnPropertyChanged();
                }
            }
        }

        // Sets Message flagged as an error/alarm (see IsMessageError) - the controller's own error sources
        // (SetGrblError, the Alarm-state transition) go through this instead of a plain Message assignment.
        // Sets IsMessageError BEFORE raising Message's PropertyChanged (mirrors the Message setter's own
        // dedupe, deliberately NOT routed through it - that setter resets IsMessageError to false as its
        // first action, which would clobber the flag if set afterward) so a subscriber reacting to the
        // Message change (MainWindow's FlashMessage) already sees the correct flag, not a stale false.
        //
        // PUBLIC (2026-08-12) because "the controller reported an error" is not the only thing an operator
        // has to be told. A command the UI REFUSES to send - "home the machine first" - is exactly as
        // actionable, and since the run strip lost its message line (2026-08-10) only a flagged message is
        // displayed at all: FlashMessage pops the log window for those and merely refreshes it for the
        // rest. A refusal written as a plain Message therefore goes into a log nobody has open, and the
        // button that refused looks broken. If you decline to act, say so through here.
        public void SetErrorMessage(string message)
        {
            IsMessageError = true;
            if (_message != message)
            {
                _message = message;
                LogMessage(message, true);
                if (!Silent)
                    OnPropertyChanged(nameof(Message));
            }
        }

        public string ParserState
        {
            get { return _gc; }
            set
            {
                _gc = value;
                if (GrblParserState.WorkOffset != State.WorkCoordinateSystem)
                    WorkCoordinateSystem = GrblParserState.WorkOffset;
                if (GrblParserState.Tool != State.Tool)
                    Tool = GrblParserState.Tool;
                if (GrblParserState.LatheMode != State.LatheMode)
                    LatheMode = GrblParserState.LatheMode;
                if (GrblParserState.IsActive("G51") != null)
                    Set("Sc", GrblParserState.IsActive("G51"));
                if (GrblState.State != GrblStates.Check)
                {
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsG92Active));
                    OnPropertyChanged(nameof(IsToolOffsetActive));
                }
            }
        }

        public bool IsParserStateLive { get { return _isParserStateLive; } set { _isParserStateLive = value; OnPropertyChanged(); } }
        public bool SysCommandsAlwaysAvailable { get; private set; }
        
        #endregion

        public bool SetGRBLState(string newState, int substate, bool force)
        {
            GrblStates newstate = State.GrblState.State;

            Enum.TryParse(newState, true, out newstate);

            if (newstate != State.GrblState.State || substate != State.GrblState.Substate || force)
            {
                GrblStates prevState = State.GrblState.State;   // captured before the assignment below (demo cut markers)
                bool checkChanged = State.GrblState.State == GrblStates.Check || newstate == GrblStates.Check;
                bool sleepChanged = State.GrblState.State == GrblStates.Sleep || newstate == GrblStates.Sleep;
                bool alarmChanged = State.GrblState.State == GrblStates.Alarm || newstate == GrblStates.Alarm;

                if (State.GrblState.State == GrblStates.Door && newstate != GrblStates.Door)
                    Message = string.Empty;

                if (newstate == GrblStates.Alarm && substate > 0)
                    State.GrblState.LastAlarm = substate;

                State.GrblState.State = newstate;
                State.GrblState.Substate = substate;

                //                force = true;

                // The state -> colour mapping moved to CNC.Controls' GrblStateToColorConverter: which colour
                // represents a machine state is client presentation policy, not machine state itself.

                OnPropertyChanged(nameof(GrblState));

                // Demo-video cut markers: RUN_START/RUN_END bracket the actual cutting. A tool change pauses
                // the cut, so entering the Tool state ends the current cut segment and leaving it starts the
                // next - i.e. ...RUN_END <M6 tool-change gcode> RUN_START... Only while a job is running; the
                // job-level RUN_START/RUN_END come from the IsJobRunning setter. No-op unless -demomarker.
                if (_isJobRunning && newstate != prevState)
                {
                    if (newstate == GrblStates.Tool)
                        DemoMarker.Mark("RUN_END");
                    else if (prevState == GrblStates.Tool)
                        DemoMarker.Mark("RUN_START");
                }

//                CanReset = canReset();

                if (checkChanged || force)
                    OnPropertyChanged(nameof(IsCheckMode));

                if (sleepChanged || force)
                    OnPropertyChanged(nameof(IsSleepMode));

                if (alarmChanged || force)
                {
                    OnPropertyChanged(nameof(IsGCLock));
                    OnPropertyChanged(nameof(GcodeCommandsAllowed));
                    OnPropertyChanged(nameof(SystemCommandsAllowed));
                }

                if (newstate == GrblStates.Sleep)
                    Message += ", " + "<Reset> to continue";
                else if (newstate == GrblStates.Alarm)
                {
                    if (substate == 11)
                        HomedState = HomedState.NotHomed;
                }
            }

            return force;
        }

        // A macro's (ABORT, reason) arrives as "[MSG:Error: reason]" followed by error 253, whose own text is
        // only "User defined error occured".
        private const int UserDefinedError = 253;
        private const string AbortPrefix = "Error: ";
        private string abortReason = null;

        public void SetGrblError(int error)
        {
            GrblError = error;
            if (error == 0)
                Message = string.Empty;
            else
                SetErrorMessage(error == UserDefinedError && abortReason != null ? abortReason : GrblErrors.GetMessage(error.ToString()));
            abortReason = null;
        }

        public void ParseGCStatus(string data)
        {
            if (GrblParserState.Process(data) && GrblParserState.IsLoaded) {
                ParserState = data.Substring(4).TrimEnd(']');
                FeedOverrideDisabled = ParserState.Contains("M50");
                RPMOverrideDisabled = ParserState.Contains("M51");
                FeedHoldDisabled = ParserState.Contains("M53");
            }
        }

        public bool ParseProbeStatus(string data)
        {
            string[] values = data.TrimEnd(']').Split(':');
            if (values.Length == 3 && ProbePosition.Parse(values[1]))
            {
                IsProbeSuccess = values[2] == "1";
                for (int i = 0; i < GrblInfo.NumAxes; i++)
                    GrblWorkParameters.ProbePosition.Values[i] = ProbePosition.Values[i];
            }
            else
                IsProbeSuccess = false;

            return IsProbeSuccess && values.Length == 3;
        }

        public void ParseHomedStatus(string data)
        {
            string[] values = data.TrimEnd(']').Split(':');
            if (values.Length == 3 && HomePosition.Parse(values[1]))
            {
                AxisHomed.Value = (AxisFlags)int.Parse(values[2]);
                for (int i = 0; i < GrblInfo.NumAxes; i++)
                {
                    if(!AxisHomed.Value.HasFlag(GrblInfo.AxisIndexToFlag(i)))
                        HomePosition.Values[i] = double.NaN;
                }
            }
        }

        public bool ParseStatus(string data)
        {
            bool changed, wco_present = data.Contains("|WCO:");
            int rti = data.Contains("|WCO:") || data.Contains("|MPG:") ? 1 : (data.Contains("|Ov:") ? 2 : 0);

            if ((changed = (_rtState[rti] != data) || State.GrblState.State == GrblStates.Unknown)) {

                bool pos_changed = false;
                string[] elements = data.TrimEnd('>').Split('|');

                _rtState[rti] = data;

                if (elements.Length > 1)
                {
                    string[] pair = elements[0].Split(':');
                    SetGRBLState(pair[0].Substring(1), pair.Count() == 1 ? -1 : int.Parse(pair[1]), false);

                    for (int i = elements.Length - 1; i > 0; i--)
                    {
                        pair = elements[i].Split(':');

                        if (pair.Length == 2 && Set(pair[0], pair[1]))
                            pos_changed = true;
                    }

                    if (!data.Contains("|Pn:"))
                        Set("Pn", string.Empty);

                    if (pos_changed)
                    {
                        if(State.IsMachinePosition)
                        {
                            if (has_wco)
                                Position.Set(ToWorkFrame(MachinePosition));   // undoes the WCS rotation - see ToWorkFrame
                            else
                                Position.Set(MachinePosition);
                        }
                        else
                        {
                            // The controller reported WPos, which it derived as print_position - WCO with the
                            // same plain per-axis subtraction (report.c:1311). Inverting that recovers the true
                            // machine position exactly, and the work frame is then computed from it as above -
                            // taking WPos at face value would carry the controller's missing rotation straight
                            // through. Without a WCO there is nothing to invert and WPos is all there is.
                            if (has_wco)
                            {
                                MachinePosition.Set(WorkPosition + WorkPositionOffset);
                                Position.Set(ToWorkFrame(MachinePosition));
                            }
                            else
                                Position.Set(WorkPosition);
                        }
                    }
                }
            }

            return changed;
        }

        private bool canReset ()
        {
            return !(GrblState.State == GrblStates.Door || (GrblState.State == GrblStates.Alarm && GrblState.Substate == 11) || Signals.Value.HasFlag(Core.Signals.EStop));
        }

        private bool Set(string parameter, string value)
        {
            bool pos_changed = false;

            switch (parameter)
            {
                case "MPos":
                    if ((pos_changed = _MPos != value))
                    {
                        if (!State.IsMachinePosition)
                            IsMachinePosition = true;
                        _MPos = value;
                        MachinePosition.Parse(_MPos);
                    }
                    break;

                case "WPos":
                    if ((pos_changed = _WPos != value))
                    {
                        if (State.IsMachinePosition)
                            IsMachinePosition = false;
                        _WPos = value;
                        WorkPosition.Parse(_WPos);
                    }
                    break;

                case "WCO":
                    if ((pos_changed = _wco != value))
                    {
                        _wco = value;
                        has_wco = true;
                        WorkPositionOffset.Parse(value);
                    }
                    OnWCOUpdated?.Invoke(_wco);
                    break;

                case "A":
                    if (_a != value)
                    {
                        _a = value;

                        if (_a == "")
                        {
                            Mist = Flood = IsToolChanging = false;
                            SpindleState.Value = GCode.SpindleState.Off;
                        }
                        else
                        {
                            Mist = value.Contains("M");
                            Flood = value.Contains("F");
                            IsToolChanging = value.Contains("T");
                            SpindleState.Value = value.Contains("S") ? GCode.SpindleState.CW : (value.Contains("C") ? GCode.SpindleState.CCW : GCode.SpindleState.Off);
                        }
                    }
                    break;

                case "WCS":
                    if (State.WorkCoordinateSystem != value)
                        WorkCoordinateSystem = GrblParserState.WorkOffset = value;
                    break;

                case "Bf":
                    string[] buffers = value.Split(',');
                    if(buffers[0] != _pb_avail)
                    {
                        _pb_avail = buffers[0];
                        OnPropertyChanged(nameof(PlanBufferAvailable));
                    }
                    if (buffers[1] != _rxb_avail)
                    {
                        _rxb_avail = buffers[1];
                        OnPropertyChanged(nameof(RxBufferAvailable));
                    }
                    break;

                case "Ln":
                    LineNumber = int.Parse(value);
                    break;

                case "FS":
                    if (_fs != value)
                    {
                        _fs = value;
                        if (_fs == string.Empty)
                        {
                            FeedRate = ProgrammedRPM = 0d;
                            if (!double.IsNaN(ActualRPM))
                                ActualRPM = 0d;
                        }
                        else try
                        {
                            double[] values = dbl.ParseList(_fs);
                            if (State.FeedRate != values[0])
                                FeedRate = values[0];
                            if (State.ProgrammedRPM != values[1])
                                ProgrammedRPM = values[1];
                            if (values.Length > 2 && State.ActualRPM != values[2])
                                ActualRPM = values[2];
                        }
                        catch { }
                    }
                    break;

                case "F":
                    if (_fs != value)
                    {
                        _fs = value;
                        if (_fs == string.Empty)
                        {
                            FeedRate = ProgrammedRPM = 0d;
                            if (!double.IsNaN(ActualRPM))
                                ActualRPM = 0d;
                        }
                        else
                            FeedRate = dbl.Parse(_fs);
                    }
                    break;

                case "FW":
                    Firmware = value;
                    break;

                case "PWM":
                    PWM = int.Parse(value);
                    break;

                case "P":
                    if (State.Probe != value)
                    {
                        var state = value.Split(',');
                        Probe = int.Parse(state[0]);
                        if(state.Count() > 1)
                        {
                            // Set protection status
                        }
                    }
                    break;

                case "Pn":
                    if (_pn != value)
                    {
                        bool isCycleStart = value.Contains('S') && !_pn.Contains('S');

                        _pn = value;

                        if (!IgnoreNextCycleStart)
                        {
                            if (isCycleStart && !_pn.Contains('H') && (GrblState.State == GrblStates.Idle || GrblState.State == GrblStates.Tool))
                                OnCycleStart?.Invoke(this, EventArgs.Empty);
                        } else
                            IgnoreNextCycleStart = false;

                        int s = 0;
                        foreach (char c in _pn)
                        {
                            int i = GrblInfo.SignalLetters.IndexOf(c);
                            if (i >= 0)
                                s |= (1 << i);
                        }
                        Signals.Value = (Signals)s;
                        if(Signals.Value.HasFlag(Core.Signals.EStop) && !OptionalSignals.Value.HasFlag(Core.Signals.EStop))
                            OptionalSignals.Value |= Core.Signals.EStop;
//                        CanReset = canReset();
                    }
                    break;

                case "Ov":
                    if (_ov != value)
                    {
                        _ov = value;
                        if (_ov == string.Empty)
                            FeedOverride = RapidsOverride = RPMOverride = 100d;
                        else try 
                        {
                            double[] values = dbl.ParseList(_ov);
                            if (State.FeedOverride != values[0])
                                FeedOverride = values[0];
                            if (State.RapidsOverride != values[1])
                                RapidsOverride = values[1];
                            if (State.RPMOverride != values[2])
                                RPMOverride = values[2];
                        }
                        catch { }
                    }
                    break;

                case "S":
                    if(_spindle != value)
                    {
                        _spindle = value;
                        try
                        {
                            SpindleNum = int.Parse(value);
                        }
                        catch { };
                    }
                    break;

                case "Sc":
                    if (_sc != value)
                    {
                        int s = 0;
                        foreach (char c in value)
                        {
                            int i = GrblInfo.AxisLetterToIndex(c);
                            if (i >= 0)
                                s |= (1 << i);
                        }
                        AxisScaled.Value = (AxisFlags)s;
                        Scaling = value;
                    }
                    break;

                case "Fan":
                    if (_fans != value)
                    {
                        _fans = value;
                        try
                        {
                            Fan0 = (int.Parse(value) & 0x1) == 1;
                        }
                        catch { };
                    }
                    break;

                case "SD":
                    if (value != "Pending")
                    {
                        var opts = value.Split(',');
                        if (opts.Length == 1)
                        {
                            SDState mntstate;
                            if(Enum.TryParse(opts[0], out mntstate))
                                SDCardMountStatus = mntstate;
                        }
                        else
                        {
                            value = string.Format(LibStrings.FindResource("SdStreamComplete"), opts[0]);
                            if (SDCardStatus != value)
                                Message = SDCardStatus = value;
                            if (IsSDCardJob && !JobTimer.IsRunning && GrblState.State == GrblStates.Run)
                                JobTimer.Start();
                        }
                    }
                    break;

                case "T":
                    if (State.Tool != value)
                        Tool = value == "0" ? GrblConstants.NO_TOOL : value;
                    break;

                case "TLR":
                    // Instrumented 2026-07-27 to chase a real-hardware report: TLR read back false right
                    // before running Contour, moments after Setup's own run had just set it. Logs every
                    // TLR report (not just changes) so a repro shows exactly when/how often the controller
                    // itself reports this, without needing a debugger attached. Enable via -debuglog=tlo
                    // (or IOSENDER_DEBUGLOG=1 + categories) and check %AppData%\ioSender\ioSender.debug.log.
                    if (DebugLog.Enabled)
                        DebugLog.Write("tlo", string.Format("TLR report: value=\"{0}\" -> IsTloReferenceSet {1} -> {2}",
                            value, IsTloReferenceSet, value != "0"));
                    IsTloReferenceSet = value != "0";
                    break;

                case "MPG":
                    GrblInfo.MPGMode = State.GrblState.MPG = value == "1";
                    IsMPGActive = State.GrblState.MPG;
                    if (IsMPGActive == false && AutoReportingEnabled)
                    {
                        AutoReportingEnabled = false;
                        Comms.com.WriteByte(GrblConstants.CMD_AUTO_REPORTING_TOGGLE);
                    }
                    break;

                case "H":
                    if (_h != value)
                    {
                        _h = value;
                        var hs = _h.Split(',');
                        HomedState = hs[0] == "1" ? HomedState.Homed : (GrblState.State == GrblStates.Alarm && GrblState.Substate == 11 ? HomedState.NotHomed : HomedState.Unknown);
                    }
                    break;

                case "D":
                    _d = value;
                    LatheMode = GrblParserState.LatheMode = value == "0" ? LatheMode.Radius : LatheMode.Diameter;
                    break;

                case "$C":
                    SysCommandsAlwaysAvailable = value != "0";
                    break;

                case "AR":
                    AutoReportingEnabled = true;
                    AutoReportInterval = value == string.Empty ? 0 : int.Parse(value);
                    break;

                case "THC":
                    {
                        var values = value.Split(',');

                        if (_thcv != values[0])
                        {
                            _thcv = values[0];
                            THCVoltage = dbl.Parse(_thcv);
                        }

                        value = values.Length > 1 ? values[1] : "";

                        if (_thcs != value)
                        {
                            _thcs = value;

                            int s = 0;
                            foreach (char c in _thcs)
                            {
                                int i = GrblConstants.THCSIGNALS.IndexOf(c);
                                if (i >= 0)
                                    s |= (1 << i);
                            }
                            THCSignals.Value = (THCSignals)s;
                        }
                    }
                    break;

                case "Enc":
                    {
                        var enc = value.Split(',');
                        OverrideEncoderMode = (GrblEncoderMode)int.Parse(enc[0]);
                    }
                    break;

                case "In":
                    AuxInputValue = int.Parse(value);
                    break;
            }

            return pos_changed;
        }

        private bool DataIsEnumeration (string data)
        {
            return data.StartsWith("[SETTING:") || data.StartsWith("[ERRORCODE:") || data.StartsWith("[ALARMCODE:") || data.StartsWith("[SETTINGGROUP:") || data.StartsWith("[SETTINGDESCR:");
        }

        public void DataReceived(string data)
        {
            if (PollDiag.Enabled)
            {
                // Wrapped rather than instrumented inline: this method has a dozen early returns, and a
                // measurement that misses half of them is worse than none. See PollDiag's header.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { DataReceivedCore(data); }
                finally { PollDiag.Processed(sw.Elapsed.TotalMilliseconds); }
                return;
            }

            DataReceivedCore(data);
        }

        /// <summary>
        /// This model's hot-event subscriber counts, for the periodic PollDiag line. If these climb across a
        /// session, handlers are being added on tab activation without being removed and every status report
        /// is doing more work than the last - which is the leading theory for the latency drift PollDiag was
        /// written to measure.
        /// </summary>
        internal string DiagSubscriberCounts()
        {
            return string.Format("resp={0} status={1} propchg={2}",
                PollDiag.Subscribers(OnCommandResponseReceived),
                PollDiag.Subscribers(OnRealtimeStatusProcessed),
                PollDiag.Subscribers(PropertyChangedHandler));
        }

        private void DataReceivedCore(string data)
        {
            if (data.Length == 0)
                return;

            if(SuspendProcessing)
            {
                OnResponseReceived?.Invoke(data);
                return;
            }

            bool stateChanged = true, inAlarm = GrblState.State == GrblStates.Alarm;

            if (data.First() == '<')
            {
                // The controller is answering - which is the only thing the jog back-pressure gate actually
                // needs to know, and the one thing it cannot learn from a jog's own "ok" (grblHAL withholds
                // that when the $J arrives during Jog state). See JogGate.Alive.
                JogGate.Alive();

                stateChanged = ParseStatus(data);

                OnRealtimeStatusProcessed?.Invoke(data);
            }
            else if (data.StartsWith("ALARM"))
            {
                string[] alarm = data.Split(':');

                SetGRBLState("Alarm", alarm.Length == 2 ? int.Parse(alarm[1]) : -1, false);
            }
            else if (data.First() == '[')
            {
                int sep = data.IndexOf(':');
                if(sep > 1) switch (data.Substring(1, sep - 1))
                {
                    case "PRB":
                        ParseProbeStatus(data);
                        break;

                    case "GC":
                        ParseGCStatus(data);
                        break;

                    case "TLR":
                        TloReference = dbl.Parse(data.Substring(5).TrimEnd(']'));
                        break;

                    case "TLO":
                        // Workaround for legacy grbl, it reports only one offset...
                        ToolOffset.SuspendNotifications = true;
                        ToolOffset.Z = double.NaN;
                        ToolOffset.SuspendNotifications = false;
                        // End workaround    

                        ToolOffset.Parse(data.Substring(5).TrimEnd(']'));

                        // Workaround for legacy grbl, copy X offset to Z (there is no info available for which axis...)
                        if (double.IsNaN(ToolOffset.Z))
                        {
                            ToolOffset.Z = ToolOffset.X;
                            ToolOffset.X = ToolOffset.Y = 0d;
                            OnPropertyChanged(nameof(IsToolOffsetActive));
                        }

                        GrblWorkParameters.ToolLengtOffset.Z = ToolOffset.Z;
                        // End workaround
                        break;

                    case "HOME":
                        ParseHomedStatus(data);
                        break;

                    case "CWD":
                        FsCwd = data.Substring(sep + 1).TrimEnd(']');
                        break;

                    case "MSG":
                        // ONE closing bracket, not every trailing one. TrimEnd(']') ate the PAYLOAD'S
                        // own bracket whenever a message happened to end in one, which is exactly what
                        // a g-code PRINT of a bracketed expression does:
                        //
                        //   on the wire   [MSG:TLO06 TLO APPLIED tlo=[-123.192 - -123.205]]
                        //   in the console      TLO06 TLO APPLIED tlo=[-123.192 - -123.205
                        //
                        // Verified against latest_wire.log 2026-10-27 - the controller sent both
                        // brackets and this line dropped one. Silent, and it corrupts the console
                        // copy of precisely the diagnostic line someone reads when a probe goes
                        // wrong, while the wire log looks fine. The last character is the wrapper's;
                        // anything before it belongs to the message.
                        var msg = data.Substring(5).Trim();
                        if (msg.EndsWith("]", StringComparison.Ordinal))
                            msg = msg.Substring(0, msg.Length - 1);
                        NoteToolLengthOffset(msg);
                        if (msg.StartsWith(AbortPrefix, StringComparison.Ordinal))
                            abortReason = msg.Substring(AbortPrefix.Length);
                        // Everything this case writes to Message came from the controller - tag
                        // the status log accordingly (reset below, same case, every path).
                        _messageSource = "firmware";
                        if (msg == "'$H'|'$X' to unlock")
                            Message = LibStrings.FindResource(GrblInfo.IsGrblHAL ? "ContUnlock" : "ContHomeUnlock");
                        else if (GrblState.State == GrblStates.Alarm && msg != "Caution: Unlocked")
                        {
                            switch(GrblState.Substate)
                            {
                                case 10:
                                    if (GrblSettings.GetInteger(grblHALSetting.UnlockAfterEStop) != 0)
                                    {
                                        msg = "Emergecy stop";
                                        _message = LibStrings.FindResource("ContClearResetUnlock");
                                    }
                                    break;
                                case 11:
                                    _message = LibStrings.FindResource("ContHome");
                                    break;

                                default:
                                    _message = LibStrings.FindResource("ContResetUnlock");
                                    break;
                            }
                            Message = (msg == "Reset to continue" ? string.Empty : msg + ", ") + _message;
                        }
                        else
                            Message = msg;
                            _messageSource = "app";
                            if (msg == "Pgm End")
                            {
                                ProgramEnd = true;
                                if (IsSDCardJob)
                                    IsJobRunning = false;
                            }
                            else if (msg == "Stop")
                                OnStop?.Invoke(this, EventArgs.Empty);
                            break;
                }
            }
            else if (data.ToLower().StartsWith("grbl"))
            {
                if(Poller != null)
                    Poller.SetState(0);
                State.GrblState.State = GrblStates.Unknown;
                var msg = Message;
                // Capture BEFORE GrblReset, whose Message = "" runs the setter and clears the flag.
                // The save/restore below exists so transient status text (the reconnect notice, say)
                // survives the controller's banner. An ERROR must not: a soft reset is the operator
                // explicitly clearing one, and restoring it made Reset look completely dead - confirmed
                // on real hardware 2026-08-04, where "G-code commands are locked out during alarm or jog
                // state" sat in the message bar through repeated resets with the machine plainly Idle.
                bool wasError = IsMessageError;
                GrblReset = true;
                IsJobRunning = false;
                OnGrblReset?.Invoke(data);
                if (!wasError)
                    Message = msg;
                _reset = false;
                OnPropertyChanged(nameof(IsCheckMode));
                OnPropertyChanged(nameof(IsSleepMode));
                if (IsReady && AutoReportingEnabled)
                {
                    AutoReportingEnabled = false;
                    Comms.com.WriteByte(GrblConstants.CMD_AUTO_REPORTING_TOGGLE);
                }
            }
            // Responses used to be suppressed entirely while the state was Jog. That silently starved the jog
            // back-pressure gate of the very acknowledgement it waits for: the first $J puts the controller in
            // Jog, so that jog's "ok" - and every later one - was swallowed, leaving JogGate to fall back on
            // its 2s timeout and eventually emit an UNACKNOWLEDGED $J, exactly what it exists to prevent.
            // Delivered unconditionally now; JobControl.ResponseReceived carries the Jog filter instead, since
            // its streaming/MDI ack accounting is the one consumer that actually needed it.
            else
            {
                if (data == "ok")
                {
                    JogGate.Ack();
                    OnCommandResponseReceived?.Invoke(data);
                }
                else
                {
                    if (data.StartsWith("error:"))
                    {
                        try
                        {
                            SetGrblError(int.Parse(data.Substring(6)));
                        }
                        catch
                        {
                        }
                        JogGate.Ack();
                        OnCommandResponseReceived?.Invoke(data);
                    }
                    else if (!data.StartsWith("?"))
                    {
                        //                 Message = data; //??
                    }
                }
            }

            bool mdiQueryReply = _mdiQueryPending;
            // The controller's reset/boot banner ("Grbl 1.1f ..." / "GrblHAL ...") always gets through,
            // even mid-handshake with Silent set (e.g. the $I query in Grbl.Get) - it's genuinely useful
            // and its suppression there was an unintended side effect of gating the $I chatter, not the
            // point of that gate (see the 4ffe669 commit that added the Silent check here).
            bool isBootBanner = data.ToLower().StartsWith("grbl");

            if (!inAlarm && GrblState.State == GrblStates.Alarm) {
                System.Threading.Interlocked.Increment(ref AlarmEventCounter);

                // ALARM:2 names neither the axis nor the number - "G-code motion target exceeds machine
                // travel" is the whole of it. Everything needed to say which and by how much is already
                // here, so say it. SoftLimitExplainer returns null rather than guess when the frame or the
                // envelope cannot be settled honestly.
                string alarmText = GrblAlarms.GetMessage(State.GrblState.Substate.ToString());
                if (State.GrblState.Substate == 2)
                {
                    string why = SoftLimitExplainer.Explain(MachinePosition, WorkPositionOffset);
                    if (!string.IsNullOrEmpty(why))
                        alarmText = alarmText + "  " + why;
                }

                SetErrorMessage(alarmText);
                ResponseLog.Add(string.Format("Alarm:{0} - {1}", State.GrblState.Substate, Message));
            }
            else if ((!Silent || isBootBanner) && (ResponseLogVerbose || mdiQueryReply || !(data.First() == '<' || data.First() == '$' || data.First() == 'o' || (data.First() == '[' && (data.StartsWith("[GC") || DataIsEnumeration(data)))) || data.StartsWith("error")))
            {
                if (!(data.First() == '<' && ResponseLogFilterRT))
                {
                    if (data.StartsWith("error:"))
                    {
                        var msg = GrblErrors.GetMessage(data.Substring(6));
                        ResponseLog.Add(data + (msg == data ? "" : " - " + msg));
                    }
                    else if (data == "ok" ? !ResponseLogFilterOk : stateChanged || ResponseLogShowRTAll)
                        ResponseLog.Add(data);

                    if (ResponseLog.Count > 2000)
                        ResponseLog.RemoveAt(0);
                }
            }

            // The $ command's reply is done once "ok"/"error:" comes back - go quiet again for
            // whatever gets typed or streamed next.
            if (mdiQueryReply && (data == "ok" || data.StartsWith("error:")))
                _mdiQueryPending = false;

            OnResponseReceived?.Invoke(data);
        }
    }
}

