/*
 * Program.cs - part of CNC Probing library
 *
 * v0.46 / 2025-05-05 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2020-2025, Io Engineering (Terje Io)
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
using System.Windows;
using System.Collections.Generic;
using System.Threading;
using System.Collections.Concurrent;
using CNC.Core;
using CNC.Controls;
using CNC.GCode;

namespace CNC.Controls.Probing
{
    public class LibStrings
    {
        static ResourceDictionary resource = new ResourceDictionary();

        public static string FindResource(string key)
        {
            if (resource.Source == null)
                try
                {
                    resource.Source = new Uri("pack://application:,,,/CNC.Controls.Probing;Component/LibStrings.xaml", UriKind.Absolute);
                }
                catch
                {
                }

            return resource.Source == null || !resource.Contains(key) ? string.Empty : (string)resource[key];
        }
    }

    public class Program
    {
        private GrblViewModel Grbl = null;
        private List<string> _program = new List<string>();
        ProbingViewModel probing;
        private bool probeProtect = false;
        private volatile bool probeAsserted = false, probeConnected = false;
        private volatile bool _isComplete = false, isRunning = false, cancelling = false, hasPause = false, probeOnCycleStart = false;
        // The step on the wire is a guarded descent (AddGuardedDescent), where NO contact is the good outcome.
        private volatile bool guardedDescent = false;
        private int step = 0;
        private ConcurrentQueue<string> cmd_response = new ConcurrentQueue<string>();
        private CancellationToken cancellationToken = new CancellationToken();

        public bool Silent = false;
        public Action<bool> OnCompleted;

        public Program(ProbingViewModel model)
        {
            Grbl = model.Grbl;
            probing = model;
            OnCompleted = Completed;
        }

        public bool IsCancelled { get; set; }

        /// <summary>The last run ended because a guarded descent touched something on the way down.</summary>
        public bool DescentHitSomething { get; private set; }

        private void Completed(bool success)
        {
            if (probing.Macro.SelectedMacro != null) {
                if(success && probing.Macro.PostJobCommands.Length > 0)
                    MacroProcessor.Run(Grbl, probing.Macro.SelectedMacro.Name, string.Join("\n", probing.Macro.PostJobCommands));
                if (probing.Macro.RunOnce)
                    probing.Macro.Clear();
            }
        }

        private void Grbl_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(GrblViewModel.IsProbeSuccess):
                    if (guardedDescent)
                    {
                        if (Grbl.IsProbeSuccess)
                        {
                            DescentHitSomething = true;
                            ResponseReceived("contact");
                        }
                    }
                    else if (Grbl.IsProbeSuccess)
                        probing.Positions.Add(new Position(Grbl.ProbePosition, Grbl.UnitFactor));
                    else
                        ResponseReceived("fail");
                    break;

                case nameof(GrblViewModel.GrblState):
                    if (Grbl.GrblState.State == GrblStates.Alarm)
                        ResponseReceived("alarm");
                    break;

                case nameof(GrblViewModel.Signals):
                    var model = sender as GrblViewModel;
                    if (model.Signals.Value.HasFlag(Signals.CycleStart)) {
                        if (probing.IsPaused && probeOnCycleStart)
                        {
                            probeOnCycleStart = false;
                            probing.IsPaused = false;
                        }
                        //TODO: add start as well?
                    }
                    if (probeProtect && model.Signals.Value.HasFlag(Signals.Probe) && model.GrblState.State == GrblStates.Run & model.GrblState.Substate != 2)
                    {
                        Comms.com.WriteByte(GrblConstants.CMD_STOP);
                        ResponseReceived("fail");
                    }
                    break;

                case nameof(GrblViewModel.Message):
                    if (!Silent)
                        probing.Message = Grbl.Message;
                    break;

                case nameof(GrblViewModel.GrblReset):
                    ResponseReceived("fail");
                    break;
            }
        }

        private void Probing_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ProbingViewModel.IsPaused) && hasPause && isRunning)
            {
                if (!probing.IsPaused)
                    ResponseReceived("ok");
                else if (Grbl.ResponseLogVerbose)
                    Grbl.ResponseLog.Add("PM:paused");
            }
        }

        public void Clear()
        {
            _program.Clear();
        }

        private void probeCheck(string data)
        {
            if (data.StartsWith("<"))
            {
                int pos;
                if ((probeAsserted = (pos = data.IndexOf("|Pn:")) > 0))
                {
                    string[] elements = (data.Substring(pos + 4).TrimEnd('>') + "|").Split('|');
                    probeAsserted = elements[0].Contains("P");
                    probeConnected = !elements[0].Contains("O");
                }
            }
        }

        public bool IsProbeReady(bool get_status = true)
        {
            bool ok = true;

            if (get_status) // Check for probe connected and not asserted in next real-time report
            {
                bool? res = null;
                CancellationToken cancellationToken = new CancellationToken();

                probeAsserted = probeConnected = true;

                // Timeout wait for skipping first report as this may have probe asserted true
                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    null,
                    a => Grbl.OnGrblReset += a,
                    a => Grbl.OnGrblReset -= a,
                    AppConfig.Settings.Base.PollInterval * 2 + 50);
                });

                res = null;

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    probeCheck,
                    a => Grbl.OnResponseReceived += a,
                    a => Grbl.OnResponseReceived -= a,
                    AppConfig.Settings.Base.PollInterval * 5);
                });
            }
            else
            {
                probeAsserted = Grbl.Signals.Value.HasFlag(Signals.Probe);
                probeConnected = !Grbl.Signals.Value.HasFlag(Signals.ProbeDisconnected);
            }

            if (ok && !probeConnected)
            {
                probing.Message = LibStrings.FindResource("NoProbe");
                ok = false;
            }

            if (ok && probeAsserted)
            {
                probing.Message = LibStrings.FindResource("ProbeAsserted");
                ok = false;
            }

            return ok;
        }

        public bool Init(bool check_probe = true)
        {
            bool? res = null;

            IsCancelled = false;
            DescentHitSomething = guardedDescent = false;
            probing.Message = string.Empty;

            Grbl.Poller.SetState(0);  // Disable status polling during initialization

            // Clear error status if set
            if (Grbl.GrblError != 0)
            {
                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.AckResponse<string>(
                    cancellationToken,
                    null,
                    a => Grbl.OnResponseReceived += a,
                    a => Grbl.OnResponseReceived -= a,
                    1000, () => Grbl.ExecuteCommand(""));
                });

                res = null;
            }

            // Get a status report in order to establish current machine position
            EventUtils.RunPumped(() =>
            {
                res = WaitFor.SingleEvent<string>(
                cancellationToken,
                null,
                a => Grbl.OnResponseReceived += a,
                a => Grbl.OnResponseReceived -= a,
                AppConfig.Settings.Base.PollInterval * 5, () => Comms.com.WriteByte(GrblInfo.IsGrblHAL ? GrblConstants.CMD_STATUS_REPORT_ALL : GrblLegacy.ConvertRTCommand(GrblConstants.CMD_STATUS_REPORT)));
            });

            Grbl.Poller.SetState(AppConfig.Settings.Base.PollInterval);

            if (Grbl.GrblState.State == GrblStates.Alarm)
            {
                probing.Message = GrblAlarms.GetMessage(Grbl.GrblState.Substate.ToString());
                res = false;
            }

            if (res == true && check_probe)
                res = IsProbeReady(false);

            if (res == true && !(Grbl.GrblState.State == GrblStates.Idle || Grbl.GrblState.State == GrblStates.Tool))
            {
                probing.Message = LibStrings.FindResource("FailedNotIdle");
                res = false;
            }

            if (res == true && !Grbl.IsMachinePositionKnown)
            {
                probing.Message = LibStrings.FindResource("FailedNoPos");
                res = false;
            }

            probing.StartPosition.Set(probing.Grbl.MachinePosition);
            if(probing.Grbl.UnitFactor != 1d)
                probing.StartPosition.Scale(probing.Grbl.UnitFactor);

            hasPause = probeOnCycleStart = false;
            _program.Clear();

            return res == true;
        }

        public void AddProbingAction(AxisFlags axis, bool negative)
        {
            var axisLetter = axis.ToString();
            _program.Add(probing.FastProbe + axisLetter + (negative ? "-" : "") + probing.ProbeDistance.ToInvariantString());
            if (probing.LatchDistance > 0d)
            {
                _program.Add("!G0" + axisLetter + (negative ? "" : "-") + probing.LatchDistance.ToInvariantString());
                _program.Add(probing.SlowProbe + axisLetter + (negative ? "-" : "") + Math.Max((probing.LatchDistance * 1.5d), 2d / probing.Grbl.UnitFactor).ToInvariantString());
            }
        }

        /// <summary>
        /// Come down quickly through air that should be empty. Sent as a probe move, so touching anything
        /// stops the tool there and ends the run. '^' marks the step and never reaches the controller.
        /// </summary>
        public void AddGuardedDescent(double distance, double feed)
        {
            _program.Add(string.Format("^G38.3F{0}Z-{1}", feed.ToInvariantString(), distance.ToInvariantString(probing.Grbl.Format)));
        }

        public void AddMessage(string msg)
        {
            _program.Add("#" + msg);
        }

        public void AddSimulatedProbe(int p)
        {
            probing.IsSuccess = true;
            probing.Positions.Add(new Position(probing.StartPosition));
            probing.Positions.Add(new Position(probing.StartPosition));
        }

        public void Add(string cmd)
        {
            _program.Add(cmd);
        }

        public void AddRapid(string cmd)
        {
            _program.Add("G0" + cmd);
        }

        public void AddPause()
        {
            hasPause = true;
            _program.Add("pause");
        }

        public void AddRapidToMPos(string cmd)
        {
            _program.Add("G53G0" + cmd);
        }

        public void AddRapidToMPos(Position pos, AxisFlags axisflags)
        {
            _program.Add("G53G0" + pos.ToString(axisflags));
        }

        public void ClearResponseQueue ()
        {
            string response;

            Comms.com.PurgeQueue();

            while (!cmd_response.IsEmpty)
                cmd_response.TryDequeue(out response);
        }

        public void Cancel()
        {
            IsCancelled = true;
            Comms.com.WriteByte(GrblInfo.IsGrblHAL ? GrblConstants.CMD_STOP : GrblConstants.CMD_RESET);
            if(!_isComplete)
                ResponseReceived("cancel");
        }

        public void End(string message, bool force_message = false)
        {
            if (isRunning)
            {
                Grbl.PropertyChanged -= Grbl_PropertyChanged;
                Grbl.OnCommandResponseReceived -= ResponseReceived;
                if (hasPause)
                    probing.PropertyChanged -= Probing_PropertyChanged;
                isRunning = Grbl.IsJobRunning = false;

                // Through the same wait as every other dispatch. This restores the distance mode after
                // probing has run in G91, and it was being dropped by the streamingState gate on exactly the
                // paths that need it most - a cancelled or failed run - leaving the controller in RELATIVE
                // mode with nothing on screen saying so, so the next hand-typed move went somewhere nobody
                // intended (2026-08-19: SendCommand DROPPED "G90").
                WaitForDispatchable();
                Grbl.ExecuteCommand(probing.DistanceMode == DistanceMode.Absolute ? "G90" : "G91");
            }
            if (!_isComplete || probing.IsSuccess || force_message)
                probing.Message = message;
            _isComplete = true;
        }

        public bool Execute(bool go)
        {
            _isComplete = false;

            probing.ClearExeStatus();

            if (_program.Count > 0)
            {
                step = 0;
                probing.CameraPositions = 0;
                probing.Positions.Clear();
                probing.Machine.Clear();

                Comms.com.PurgeQueue();

                if (!isRunning)
                {
                    isRunning = true;
                    probeProtect = GrblInfo.HasSimpleProbeProtect;

                    ClearResponseQueue();
                    Grbl.OnCommandResponseReceived += ResponseReceived;
                    Grbl.PropertyChanged += Grbl_PropertyChanged;
                    if(hasPause)
                        probing.PropertyChanged += Probing_PropertyChanged;
                }

                if (probing.Macro.PreJobCommands.Length > 0)
                    _program.InsertRange(0, probing.Macro.PreJobCommands);

                cancelling = false;
                Grbl.IsJobRunning = true;

                if (probing.Macro.PreJobCommands.Length > 0)
                    _program.InsertRange(0, probing.Macro.PreJobCommands);

                if (probing.Message == string.Empty)
                    probing.Message = LibStrings.FindResource("Probing");

                Grbl.ExecuteCommand(_program[step]);

                while (!_isComplete)
                {
                    string response;

                    EventUtils.DoEvents();

                    if (cmd_response.TryDequeue(out response))
                    {
                        if (Grbl.ResponseLogVerbose)
                            Grbl.ResponseLog.Add("PM:" + response);

                        if (response == "ok")
                        {
                            if (++step < _program.Count)
                            {
                                //int i;
                                //if ((i = _program[step].IndexOf('$')) > 0)
                                //{
                                //    string rp = _program[step].Substring(i, 2);
                                //    i = GrblInfo.AxisLetterToIndex(rp[1]);
                                //    double val = _positions[_positions.Count - 1].Values[i] + dbl.Parse(_program[step].Substring(i, 3));
                                //    _program[step] = _program[step] + val.ToInvariantString();
                                //}
                                // FUTURE WORK: these prefixes should be a flags field on a per-step record,
                                // not characters glued to the front of the line. Three conventions live
                                // here - '#' is a message, '!' drops the last recorded position, and a bare
                                // "pause" is a sentinel - and every producer has to remember all three with
                                // no compiler help.
                                //
                                // The character choice is the part that matters: '!' is a realtime FEED HOLD
                                // on the wire. It is safe only because every path reaches the controller
                                // through this one strip-and-dispatch loop, and nothing enforces that -
                                // anything that ever forwards, replays or copies one of these strings
                                // without coming through here sends a feed hold. Same shape as the bug where
                                // an exclamation mark inside a g-code COMMENT held a running job.
                                //
                                // Mechanical to fix (line + flags enum; producers set what they already
                                // know; this parsing is deleted rather than rewritten) and no behaviour
                                // change intended. Not urgent - the loop is correct today.
                                if (_program[step].StartsWith("#"))
                                {
                                    Grbl.Message = _program[step].Substring(1);
                                    if (++step == _program.Count)
                                        break;
                                }

                                if (_program[step].StartsWith("!"))
                                {
                                    _program[step] = _program[step].Substring(1);
                                    probing.RemoveLastPosition();
                                }

                                if ((guardedDescent = _program[step].StartsWith("^")))
                                    _program[step] = _program[step].Substring(1);

                                if (_program[step] == "pause")
                                {
                                    probing.IsPaused = true;
                                    probeOnCycleStart = !probing.Grbl.Signals.Value.HasFlag(Signals.CycleStart);
                                }
                                else
                                {
                                    // This fails with a hang if probe is asserted when it should not be...
                                    //if ((isProbing = _program[step].Contains("G38")) && !IsProbeReady())
                                    //    response = "probe!";
                                    //else
                                        WaitForDispatchable();
                                        Grbl.ExecuteCommand(_program[step]);
                                }
                            }
                        }

                        if (step == _program.Count || response != "ok")
                        {
                            probing.IsSuccess = step == _program.Count && response == "ok";
                            if (!probing.IsSuccess && response != "probe!")
                                End(LibStrings.FindResource(Grbl.GrblState.State == GrblStates.Alarm ? "FailedAlarm" : "FailedCancelled"));
                            _isComplete = probing.IsCompleted = true;
                        }
                    }

                }

                if (probing.Message == LibStrings.FindResource("Probing"))
                    probing.Message = string.Empty;
            }

            return probing.IsSuccess;
        }

        public bool ProbeZ(double x, double y)
        {
            probing.WaitForIdle();

            if (!probing.Program.Init(false))
                return false;

            probing.Program.AddRapid(string.Format("G90X{0}Y{1}", x.ToInvariantString(probing.Grbl.Format), y.ToInvariantString(probing.Grbl.Format)));
            probing.Program.AddMessage(LibStrings.FindResource("ProbingAtX0Y0"));
            probing.Program.Add(string.Format("G91F{0}", probing.ProbeFeedRate.ToInvariantString()));
            probing.Program.AddProbingAction(AxisFlags.Z, true);

            return probing.Program.Execute(true) && probing.Positions.Count == 1;
        }

        /// <summary>
        /// Hold until the dispatcher will actually accept a command.
        ///
        /// JobRunner.SendCommand DROPS g-code, silently and without queueing, whenever streamingState is
        /// Send - and this engine dispatches its next step the instant the previous "ok" arrives, which for
        /// a long move is milliseconds before the streaming state has finished transitioning back. So the
        /// step after a probe went nowhere: no wire traffic, no error, and a run that sat waiting for the
        /// reply to a command that was never sent (2026-08-19, "SendCommand DROPPED G0Z2 -
        /// streamingState=Send is not in the allowed set" - the retract after a successful probe).
        ///
        /// Waiting here rather than widening SendCommand's allowed set: the gate exists to keep typed
        /// commands out of an active stream, which is right, and this engine is simply faster off the ack
        /// than the state machine is. The race is ours, so the wait is ours.
        ///
        /// Bounded, and it pumps: a state that never clears must not become a frozen UI. Falling through on
        /// timeout leaves the pre-existing behaviour (the command is dropped and the run stalls), which is no
        /// worse than before and still visible in the log.
        /// </summary>
        private void WaitForDispatchable()
        {
            var until = DateTime.Now.AddMilliseconds(2000d);

            while (Grbl.StreamingState == StreamingState.Send && DateTime.Now < until)
                EventUtils.DoEvents();

            if (Grbl.StreamingState == StreamingState.Send && Grbl.ResponseLogVerbose)
                Grbl.ResponseLog.Add("PM: still streaming after 2s - the next command may be dropped");
        }

        private void ResponseReceived(string response)
        {
            if (!cancelling)
                cmd_response.Enqueue(response);

            if (response == "cancel")
                cancelling = true;
        }

        public override string ToString()
        {
            return string.Join("\n", _program);
        }
    }
}
