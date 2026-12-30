/*
 * Grbl.cs - part of CNC Controls library
 *
 * v0.47 / 2026-04-29 / Io Engineering (Terje Io)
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

//#define USE_ASYNC

using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Data;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using CNC.GCode;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace CNC.Core
{
    public delegate void GCodePushHandler(string gcode, Action action);

    // GrblConstants moved to CNC Contracts (GrblConstants.cs), same namespace - the command
    // bytes/strings ARE the wire protocol, and clients need them without a CNC.Core reference.

    // CameraMoveMode moved to CNC.Controls (ICamera.cs), same namespace - camera move sequencing is
    // client policy, not machine state; nothing in Core reads it.
    // GrblStates moved to CNC Contracts (MachineEnums.cs), same namespace - the wire messages carry it.
    // GrblMode, GrblEncoderMode, GrblSetting and grblHALSetting moved to CNC Contracts
    // (SettingEnums.cs), same namespace - the $-setting number map is wire addressing.

    public enum StreamingState
    {
        NoFile = 0,
        Idle,
        Send,
        // SendMDI removed 2026-08-11: it was the busy flag of JobRunner's private MDI pacing, which
        // MdiDispatcher replaced (docs/Architecture-MDI-Dispatch-Unification.md). It was never assigned
        // to model.StreamingState - only to the engine's own field - so no UI ever observed it.
        Home,
        Halted,
        FeedHold,
        ToolChange,
        Start,
        Stop,
        Paused,
        JobFinished,
        Reset,
        AwaitResetAck,
        Disabled,
        Error
    }

    // HomedState moved to CNC Contracts (MachineEnums.cs), same namespace.

    public enum SDState
    {
        Unmounted = 0,
        Mounted = 1,
        Undetected = 2,
        Detected = 3
    }

    // Signals and THCSignals moved to CNC Contracts (MachineEnums.cs), same namespace. Signals must
    // stay in sync with the GrblInfo.SignalLetters constant below.

    [Flags]
    public enum Probes : int
    {
        None = 0,
        Standard = 1 << 0,
        Toolsetter = 1 << 1,
        Probe2 = 1 << 2
    }

    // The GrblState struct moved to CNC Contracts (MachineEnums.cs), same namespace - it is the wire
    // shape of the controller's run state and MachineState.GrblState's type.

    // Resources (the config/locale/logs path statics) moved to CNC Common (Resources.cs), same
    // namespace - pure host-environment paths both sides need. Its IsLegacyController flag was
    // machine truth parked on a paths class; it lives on GrblInfo now.

    public static class Grbl
    {
        public static void Reset()
        {
            NoteUserRecovery();
            Comms.com.WriteByte((byte)GrblConstants.CMD_RESET);
            System.Threading.Thread.Sleep(20);
            //grblState.State = GrblStates.Unknown;
            //grblState.Substate = 0;
        }

        // Operator-initiated reset/recovery window. A soft reset the USER just asked for (status-bar
        // Reset / Reset and Unlock, the bindable reset keys, a gamepad reset) produces expected
        // fallout - the alarm banner, a refused $X - and popping the error message box over each one
        // tells the operator nothing they don't know. While this window is open those messages go to
        // the log and status line only. Every reset path that is a direct user gesture notes it;
        // automatic sequences that write CMD_RESET themselves (connect handshake, validator, fixture
        // flows) deliberately do not.
        private static System.DateTime lastUserRecovery = System.DateTime.MinValue;

        public static void NoteUserRecovery()
        {
            lastUserRecovery = System.DateTime.UtcNow;
        }

        public static bool UserRecoveryActive
        {
            get { return (System.DateTime.UtcNow - lastUserRecovery).TotalSeconds < 3d; }
        }

        public static GrblViewModel GrblViewModel { get; set; } = null;

        //       public static GrblInfo Info { get; private set; };

        public static bool WaitForResponse(string command)
        {
            bool? res = null;
            CancellationToken cancellationToken = new CancellationToken();

            if (GrblViewModel == null)
                return false;

            // Respect Silent for this echo too - a caller doing internal housekeeping (e.g. SDCardView's
            // $CWD navigation while checking/provisioning ATC macros) sets Silent around the call
            // specifically so this doesn't show even with Verbose on.
            if (GrblViewModel.ResponseLogVerbose && !GrblViewModel.Silent)
                GrblViewModel.ResponseLog.Add(command);

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                cancellationToken,
                null,
                a => GrblViewModel.OnResponseReceived += a,
                a => GrblViewModel.OnResponseReceived -= a,
                5000, () => GrblViewModel.ExecuteCommand(command));
            });

            return res == true;
        }

        public static bool WaitForIdle(string command)
        {
            bool? res = null;
            CancellationToken cancellationToken = new CancellationToken();

            if (GrblViewModel == null)
                return false;

            // Respect Silent for this echo too - a caller doing internal housekeeping (e.g. SDCardView's
            // $CWD navigation while checking/provisioning ATC macros) sets Silent around the call
            // specifically so this doesn't show even with Verbose on.
            if (GrblViewModel.ResponseLogVerbose && !GrblViewModel.Silent)
                GrblViewModel.ResponseLog.Add(command);

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                cancellationToken,
                null,
                a => GrblViewModel.OnResponseReceived += a,
                a => GrblViewModel.OnResponseReceived -= a,
                1000, () => GrblViewModel.ExecuteCommand(command));
            });

            if (res == true)
                res = null;

            while (res == null)
            {
                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    null,
                    a => GrblViewModel.OnResponseReceived += a,
                    a => GrblViewModel.OnResponseReceived -= a,
                    5000);
                });

                if (GrblViewModel.GrblState.State != GrblStates.Idle)
                    res = null;
            }

            return res == true;
        }

        public static bool WaitForWcoUpdate()
        {
            bool? res = null;
            CancellationToken cancellationToken = new CancellationToken();

            if (GrblViewModel == null)
                return false;

            // Wait for WCO update to get current work offsets.
            //
            // The wait is INSIDE the poller check now. It used to sit outside it, so with the poller
            // disabled no thread was ever started, nothing could ever assign res, and this pumped the UI
            // for ever - an unconditional hang that, unlike the rest of this family, needed no exception
            // to trigger it. A WCO update only arrives because something is polling for one, so with the
            // poller off there is nothing to wait for: report "no update" rather than never returning.
            if (!GrblViewModel.Poller.IsEnabled)
                return false;

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.SingleEvent<string>(
                cancellationToken,
                null,
                a => GrblViewModel.OnWCOUpdated += a,
                a => GrblViewModel.OnWCOUpdated -= a,
                5000);
            });

            return res == true;
        }

        public static bool SendRealtimeCommand (string command)
        {
            bool ok = true;
            byte cmd = 0;

            switch(command.ToLower())
            {
                case "{park}":
                case "{safetydoor}":
                    cmd = GrblConstants.CMD_SAFETY_DOOR;
                    break;

                case "{optionalstop}":
                    cmd = GrblConstants.CMD_OPTIONAL_STOP_TOGGLE;
                    break;

                case "{singleblock}":
                    cmd = GrblConstants.CMD_SINGLE_BLOCK_TOGGLE;
                    break;

                case "{probeconnected}":
                    cmd = GrblConstants.CMD_PROBE_CONNECTED_TOGGLE;
                    break;

                default:
                    ok = false;
                    break;
            }

            if(ok)
                Comms.com.WriteByte(cmd);

            return ok;
        }
    }

    public class CoordinateValues<T> : ViewModelBase
    {
        private bool _suspend = false;
        private T[] arr = new T[9];

        public int Length { get { return 9; } }
        public bool SuspendNotifications
        {
            get { return _suspend; }
            set
            {
                if(!(_suspend = value))
                {
                    //for(int i = 0; i < Length; i++)
                    //  //  if(!double.IsNaN((double)arr[i]))
                    //        OnPropertyChanged(GrblInfo.AxisLetters.Substring(i, 1));
                }
            }
        }

        public T[] Array { get { return arr; } }

        public T this[int i]
        {
            get { return arr[i]; }
            set
            {
                if(!value.Equals(arr[i]))
                {
                    arr[i] = value;
                    if(!_suspend)
                        OnPropertyChanged(GrblConstants.AXISLETTERS.Substring(i, 1));
                }
            }
        }
    }

    public class Axis
    {
        public Axis(int index, string letter)
        {
            Index = index;
            Letter = letter;
        }

        public int Index { get; private set; }
        public string Letter { get; private set; }
    }

    public class AxisLetter : ViewModelBase
    {
        public AxisLetter()
        {
            Values.PropertyChanged += Values_PropertyChanged;

            Remap(GrblInfo.AxisLetters);
        }

        private void Values_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            OnPropertyChanged(e.PropertyName);
        }

        public void Remap(string map)
        {
            int i;
            for (i = 0; i < map.Length; i++)
                Values[i] = map.Substring(i, 1);

            for(; i < Values.Length; i++)
                Values[i] = "-";
        }

        public string All
        {
            get
            {
                string all = string.Empty;
                for (int i = 0; i < Values.Length; i++)
                    all += Values[i];

                return all;
            }
        }

        public CoordinateValues<string> Values { get; private set; } = new CoordinateValues<string>();
        public string X { get { return Values[0]; } set { Values[0] = value; } }
        public string Y { get { return Values[1]; } set { Values[1] = value; } }
        public string Z { get { return Values[2]; } set { Values[2] = value; } }
        public string A { get { return Values[3]; } set { Values[3] = value; } }
        public string B { get { return Values[4]; } set { Values[4] = value; } }
        public string C { get { return Values[5]; } set { Values[5] = value; } }
        public string U { get { return Values[6]; } set { Values[6] = value; } }
        public string V { get { return Values[7]; } set { Values[7] = value; } }
        public string W { get { return Values[8]; } set { Values[8] = value; } }
    }

    public class Position : ViewModelBase
    {
        public Position()
        {
            init();
        }

        public Position(string values)
        {
            init();
            Parse(values);
        }

        public Position(double x, double y, double z)
        {
            init();
            X = x;
            Y = y;
            Z = z;
        }

        public Position(Position pos)
        {
            init();
            for (var i = 0; i < Values.Length; i++)
                Values[i] = pos.Values[i];
        }

        public Position(Position pos, double scaleFactor)
        {
            init();
            foreach (int i in GrblInfo.AxisFlags.ToIndices())
                Values[i] = pos.Values[i] * scaleFactor;

            if (double.IsNaN(Y))
                Y = pos.Y;
        }

        private void init()
        {
            for (var i = 0; i < Values.Length; i++)
                Values[i] = double.NaN;

            Name = GetType().Name;
            Values.PropertyChanged += Values_PropertyChanged;
        }

        public void Clear()
        {
            bool changed = false;

            for (var i = 0; i < Values.Length; i++)
            {
                changed |= !Values[i].Equals(double.NaN);
                Values[i] = double.NaN;
            }

            if (changed && !Values.SuspendNotifications)
                OnPropertyChanged(nameof(Position));
        }

        public void Zero()
        {
            bool changed = false;

            for (var i = 0; i < Values.Length; i++)
            {
                changed |= !Values[i].Equals(0d);
                Values[i] = 0d;
            }

            if (changed && !Values.SuspendNotifications)
                OnPropertyChanged(nameof(Position));
        }

        public static Position operator +(Position b, Position c)
        {
            Position a = new Position();

            for (var i = 0; i < a.Values.Length; i++)
                a.Values[i] = b.Values[i] + c.Values[i];

            return a;
        }

        public static Position operator -(Position b, Position c)
        {
            Position a = new Position();

            for (var i = 0; i < a.Values.Length; i++)
                a.Values[i] = b.Values[i] - c.Values[i];

            return a;
        }

        public void Add (Position pos)
        {
            foreach(int i in GrblInfo.AxisFlags.ToIndices())
                Values[i] += pos.Values[i];

            if (!Values.SuspendNotifications)
                OnPropertyChanged(nameof(Position));
        }

        public void Subtract(Position pos)
        {
            foreach (int i in GrblInfo.AxisFlags.ToIndices())
                Values[i] -= pos.Values[i];

            if (!Values.SuspendNotifications)
                OnPropertyChanged(nameof(Position));
        }

        public void Set(Position pos)
        {
            foreach (int i in GrblInfo.AxisFlags.ToIndices())
            {
                if (!Values[i].Equals(pos.Values[i]))
                    Values[i] = pos.Values[i];
            }

            if (!Values.SuspendNotifications)
                OnPropertyChanged(nameof(Position));
        }

        public void Scale(double factor)
        {
            foreach (int i in GrblInfo.AxisFlags.ToIndices())
                Values[i] *= factor;

            if (factor != 1d && !Values.SuspendNotifications)
                OnPropertyChanged(nameof(Position));
        }

        public bool IsSet(AxisFlags axisflags)
        {
            bool ok = true;

            foreach (int i in axisflags.ToIndices())
                ok = ok && !double.IsNaN(Values[i]);

            return ok;
        }

        public bool Equals(Position pos)
        {
            bool equal = true;

            foreach (int i in GrblInfo.AxisFlags.ToIndices())
            {
                if (!(equal = Values[i].Equals(pos.Values[i])))
                    break;
            }

            return equal;
        }

        public string Name { get; internal set; }

        public bool SuspendNotifications
        {
            get { return Values.SuspendNotifications; }
            set { Values.SuspendNotifications = value; }
        }

        private void Values_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            OnPropertyChanged(e.PropertyName);
        }

        public bool Parse(string values)
        {
            bool changed = false, ok = false;

            try
            {
                double[] position = dbl.ParseList(values.Split(':')[0]);

                for (var i = 0; i < position.Length; i++)
                {
                    if (double.IsNaN(Values[i]) ? !double.IsNaN(position[i]) : Values[i] != position[i])
                    {
                        Values[i] = position[i];
                        changed = true;
                    }
                }

                if (changed && !Values.SuspendNotifications)
                    OnPropertyChanged("Position");

                ok = true;
            }
            catch { }

            return ok;
        }

        public string ToString(AxisFlags axisflags, int precision = 3)
        {
            string parameters = string.Empty;

            foreach (int i in axisflags.ToIndices())
                parameters += GrblInfo.AxisIndexToLetter(i) + (Math.Round(Values[i], precision).ToInvariantString());

            return parameters;
        }
        public string ToString(AxisFlags axisflags, Direction direction, int precision = 3)
        {
            string parameters = string.Empty;

            foreach (int i in axisflags.ToIndices())
                parameters += GrblInfo.AxisIndexToLetter(i) + (Math.Round(direction == Direction.Negative ? -Values[i] : Values[i], precision).ToInvariantString());

            return parameters;
        }
        public string ToString(AxisFlags axisflags, AxisFlags toNegative, int precision = 3)
        {
            string parameters = string.Empty;

            foreach (int i in axisflags.ToIndices())
                parameters += GrblInfo.AxisIndexToLetter(i) + (Math.Round(toNegative.HasFlag(GCodeParser.AxisFlag[i]) ? -Values[i] : Values[i], precision).ToInvariantString());

            return parameters;
        }

        public CoordinateValues<double> Values { get; private set; } = new CoordinateValues<double>();
        public double X { get { return Values[0]; } set { Values[0] = value; } }
        public double Y { get { return Values[1]; } set { Values[1] = value; } }
        public double Z { get { return Values[2]; } set { Values[2] = value; } }
        public double A { get { return Values[3]; } set { Values[3] = value; } }
        public double B { get { return Values[4]; } set { Values[4] = value; } }
        public double C { get { return Values[5]; } set { Values[5] = value; } }
        public double U { get { return Values[6]; } set { Values[6] = value; } }
        public double V { get { return Values[7]; } set { Values[7] = value; } }
        public double W { get { return Values[8]; } set { Values[8] = value; } }
    }

    // Change-tracking for the Offsets tab (OffsetView): mirrors GrblSettingDetails' own IsEdited/
    // IsSavedModified/IsModified convention (same colors/semantics - orange = unsaved edit, blue = saved
    // but different from startup) so a work-offset row reads the same way a changed Grbl setting does.
    // _startup is captured once (first Activate) as the session baseline; _lastCommitted tracks what's
    // actually on the controller right now, so "edited" means "differs from what's committed", not "differs
    // from startup" (that's IsSavedModified's job).
    public class CoordinateSystem : Position
    {
        string _code = string.Empty;
        double[] _startup;
        double[] _lastCommitted;

        public CoordinateSystem() : base()
        {
            PropertyChanged += CoordinateSystem_PropertyChanged;
        }

        public CoordinateSystem(string code, string data) : base(data)
        {
            PropertyChanged += CoordinateSystem_PropertyChanged;

            Code = code;

            if (code.StartsWith("G5"))
            {
                double id = Math.Round(double.Parse(code.Substring(2), CultureInfo.InvariantCulture) - 3.0d, 1);

                Id = (int)Math.Floor(id) + (int)Math.Round((id - Math.Floor(id)) * 10.0d, 0);

                ParseRotation(data);
            }
        }

        /// <summary>
        /// Read the rotation out of a <c>[G5x:x,y,z:rot]</c> payload.
        /// </summary>
        /// <remarks>
        /// Split out of the constructor 2026-09-15 because that is the only place it used to live, and
        /// AddOrUpdateCS updates an EXISTING entry with Position.Parse - which splits on ':' and keeps only
        /// the coordinates, by design. So the rotation was read once, when the entry was first created at
        /// connect, and never again: every later $# left it frozen at its connect-time value.
        ///
        /// That is not cosmetic. WorkOrderRules.Validate refuses to generate a Work Order against a rotated
        /// WCS - it is the only thing standing between a rotation set by ordinary Setup use and a program
        /// that cuts skewed - and it reads this property. On 2026-09-15 Setup put -0.10 deg on G54, the
        /// gate read 0.00, and the work order generated and ran. Re-reading $# before validating did NOT
        /// fix it, because the refresh could not update the one field being asked about.
        /// </remarks>
        public void ParseRotation(string data)
        {
            if (data != null && data.Contains(':'))
                Rotation = dbl.Parse(data.Split(':')[1]);
        }

        public int Id { get; private set; }

        /// <summary>
        /// True when this entry is a work offset an operator may SELECT - G54 through G59.3.
        ///
        /// The collection these live in is everything the controller's parameter report mentions, which
        /// also includes G28, G30 and G92. Those are STORED POSITIONS, not coordinate systems, and the
        /// difference is not cosmetic: sending "G54" selects an offset, while sending "G28" RAPIDS THE
        /// MACHINE to the stored G28 position. Anything that offers this collection as a list of work
        /// offsets to pick from has to filter on this, or it is offering a move disguised as a setting.
        ///
        /// Lives here rather than in either piece of UI that needs it, because two copies of the list
        /// would be two chances to get it wrong, and only one of the two mistakes moves a machine.
        /// </summary>
        public bool IsSelectableWcs
        {
            get { return _code.Length > 2 && _code.StartsWith("G5") && _code != "G53"; }
        }

        /// <summary>
        /// This coordinate system's rotation, in DEGREES - as the controller reports it in $# and as the R
        /// word writes it. Stated because it was not: one writer (GCodeEmulator's G10 handler) stored
        /// radians into this same field, and the reader that mattered treated every value as radians, so a
        /// 0.09 deg rotation drew the whole toolpath tilted by 5.16 deg. A reader that needs radians
        /// converts at the point of use.
        /// </summary>
        public double Rotation { get; set; }

        public string Code { get { return _code; } set { _code = value; OnPropertyChanged(); } }

        // Re-raise the 3 Is* notifications whenever an axis value (or Code) changes live - Position's own
        // Values_PropertyChanged already forwards X/Y/Z/etc changes to THIS object's PropertyChanged, so
        // self-subscribing here is the only hook needed; the name-exclusion guards against the infinite
        // loop that would otherwise come from re-raising inside a PropertyChanged handler for those exact
        // names.
        private void CoordinateSystem_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IsEdited) || e.PropertyName == nameof(IsSavedModified) || e.PropertyName == nameof(IsModified))
                return;
            OnPropertyChanged(nameof(IsEdited));
            OnPropertyChanged(nameof(IsSavedModified));
            OnPropertyChanged(nameof(IsModified));
        }

        private static bool ValuesEqual(double[] a, double[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                if (double.IsNaN(a[i]) != double.IsNaN(b[i]))
                    return false;
                // Tolerance wider than the display precision (3 decimals) - a G92 row-leave commits the
                // exact Get-MPos snapshot, but the value $# echoes back after the write actually lands can
                // be a couple thousandths off from normal machine settling/backlash (confirmed on real
                // hardware via -debuglog=offsets: committed 427.002 vs echoed-back 427.000), which used to
                // read as "still edited" (orange) for one extra tab round-trip until the numbers happened
                // to land on the same value.
                if (!double.IsNaN(a[i]) && Math.Abs(a[i] - b[i]) > 0.005)
                    return false;
            }
            return true;
        }

        // Orange (takes precedence): fields differ from what's actually committed on the controller.
        public bool IsEdited { get { return _lastCommitted != null && !ValuesEqual(_lastCommitted, Values.Array); } }
        // Blue: committed, but still different from the session-startup baseline.
        public bool IsSavedModified { get { return !IsEdited && _startup != null && !ValuesEqual(_startup, Values.Array); } }
        // Drives the "Restore to value at startup" context-menu item's enabled state.
        public bool IsModified { get { return _startup != null && !ValuesEqual(_startup, Values.Array); } }

        // Called once per session (OffsetView.Activate, first time only) to set the "changed since startup" baseline.
        public void CaptureStartup()
        {
            _startup = (double[])Values.Array.Clone();
            _lastCommitted = (double[])Values.Array.Clone();
            OnPropertyChanged(nameof(IsEdited));
            OnPropertyChanged(nameof(IsSavedModified));
            OnPropertyChanged(nameof(IsModified));
        }

        // Called right after a successful write to the controller (saveOffset) - clears IsEdited; may leave
        // IsSavedModified true if the committed value still differs from the startup baseline.
        public void MarkCommitted()
        {
            _lastCommitted = (double[])Values.Array.Clone();
            OnPropertyChanged(nameof(IsEdited));
            OnPropertyChanged(nameof(IsSavedModified));
            OnPropertyChanged(nameof(IsModified));
        }

        // "Restore to value at startup" - resets the displayed/staged fields only, does NOT write to the
        // controller (same as GrblSettingDetails' own revert - the operator reviews, then the normal
        // row-leave commit path takes it from there if they want it applied).
        public void RestoreStartup()
        {
            if (_startup == null)
                return;
            for (var i = 0; i < Values.Length; i++)
                Values[i] = _startup[i];
        }
    }

    public class Probe
    {
        public Probe(int id, string name)
        {
            Id = id;
            Name = name;
        }

        public int Id { get; private set; }
        public string Name { get; private set; }
    }

    public class Tool : Position
    {
        private int _id;

        public Tool(string code) : base()
        {
            Code = code;
            Name = string.Empty;
            if (!int.TryParse(code, out _id))
                _id = -1;
        }

        public Tool(string code, string offsets, string name) : base(offsets)
        {
            Code = code;
            Name = name;
            if (!int.TryParse(code, out _id))
                _id = -1;
        }

        public int Id { get { return _id; } }

        public string Code { get; private set; }

        double _r;

        public double R { get { return _r; } set { _r = value; OnPropertyChanged(); } }

        public new string ToString(AxisFlags axisflags, int precision = 3)
        {
            return "P" + Code + base.ToString(axisflags, precision);
        }
    }

    public static class GrblCommand
    {
        public static string Mist { get; set; } = ((char)GrblConstants.CMD_COOLANT_MIST_OVR_TOGGLE).ToString();
        public static string Flood { get; set; } = ((char)GrblConstants.CMD_COOLANT_FLOOD_OVR_TOGGLE).ToString();
        public static string Fan { get; set; } = ((char)GrblConstants.CMD_OVERRIDE_FAN0_TOGGLE).ToString();
        public static string SpindleChange { get; set; } = "M104Q{0}";
        public static string ToolChange { get; set; } = "T{0}";
        public static string ProbeSelect { get; set; } = "G65P5Q{0}";
    }

    public static class GrblAuxIO
    {
        public static int DigitalInputs { get; internal set; }
        public static int DigitalOutputs { get; internal set; }
        public static int AnalogInputs { get; internal set; }
        public static int AnalogOutputs { get; internal set; }

        public static bool IsEnabled { get { return DigitalInputs + DigitalOutputs + AnalogInputs + AnalogOutputs > 0; } }

        internal static void ParseConfig (string config)
        {
            var values = config.Split(':')[1].TrimEnd(']').Split(',');
            if(values.Length == 4)
            {
                DigitalInputs = int.Parse(values[0]);
                DigitalOutputs = int.Parse(values[1]);
                AnalogInputs = int.Parse(values[2]);
                AnalogOutputs = int.Parse(values[3]);
            }
        }
    }

    public static class GrblInfo
    {
        #region Attributes

        private static SyncTarget target;   // thread that began the request; responses may arrive on a comms/worker thread
        private static bool _probeProtect = false, _latheUVWMode = false;
        private static int _numAxes;
        private static string _axisLetters = GrblConstants.AXISLETTERS;

        private static Action<string> dataReceived;

        static GrblInfo()
        {
            NumAxes = 3;
            Probes.Add(new Probe(0, LibStrings.FindResource("ProbePrimary")));
        }

        public static string AxisLetters
        {
            get { return _axisLetters; }
            private set
            {
                _axisLetters = value;
            }
        }
        public static string SignalLetters { get; private set; } = "XYZABCUVWEPRDHSLTOMF"; // Keep in sync with Signals enum above!!
        // Moved here from Resources: "controller is legacy Grbl v1.1" is machine truth, and every
        // reader sits next to GrblInfo.IsGrblHAL/Build checks anyway. Set by AppConfig from the
        // connection profile; gates the extended-protocol requests below.
        public static bool IsLegacyController { get; set; } = false;
        public static string PositionFormatString { get; private set; } = string.Empty;
        public static string Version { get; private set; } = string.Empty;
        public static int Build { get; private set; } = 0;
        // The firmware's semantic version, non-null ONLY when [VER:] carries the git-tag scheme
        // (all-numeric dotted, e.g. "2.0.0"). grblHAL deleted the hand-typed GRBL_VERSION/GRBL_BUILD
        // in firmware 2.0.0 and derives the version from the nearest v*.*.* git tag, so the trailing
        // ".YYYYMMDD" build date that Build was parsed out of is GONE. Classic grbl ("1.1f") and the
        // old grblHAL scheme ("1.1f.20250901") do not parse here and leave this null.
        public static System.Version FirmwareVersion { get; private set; } = null;
        // True when the controller reports the git-tag semver scheme rather than a date-stamped build.
        public static bool HasSemanticVersion { get { return FirmwareVersion != null; } }
        // "Is the firmware at least as new as this old-scheme build date?" - the ONE place the
        // disappearance of the build date is absorbed. A semver-scheme controller answers true for
        // every such date (the scheme postdates all of them); a date-stamped build compares
        // numerically; classic grbl, which never reported a date at all, answers false as before.
        // NOTE: two callers gate a workaround for a controller bug on the NEGATION of this - with Build
        // stuck at 0 they were switching the workaround ON against firmware that does not have the bug.
        public static bool BuildAtLeast(int buildDate)
        {
            return HasSemanticVersion || Build >= buildDate;
        }
        // $I's [NVSVER:<major>.<minor>-<layout fingerprint>] - the settings-storage layout version,
        // DELIBERATELY independent of the firmware version above (a git-derived firmware version
        // changes on every commit, so keying NVS migration on it would rewrite all of NVS on every
        // flash). Empty on firmware that does not report it.
        public static string NvsVersion { get; private set; } = string.Empty;
        public static bool IsGrblHAL { get; internal set; }
        public static string Firmware { get; internal set; } = "Grbl";
        public static bool ExtendedProtocol { get; internal set; }
        public static string Identity { get; private set; } = string.Empty;
        // Raw "[BUILD:...]" line (custom SRW build-stamp report - report.c::report_build_info, see
        // touch_build_stamp.py), e.g. "2026-07-15 12:34:56 drv:srw/local-build-config@abc1234 grbl:heads/srw/combined".
        // Empty on stock firmware / other boards that don't emit this line.
        public static string BuildStamp { get; private set; } = string.Empty;
        // "<branch>@<short-sha>" parsed out of BuildStamp's "drv:" field - the driver (iMXRT1062) repo checkout
        // that produced this firmware. Used to compare against the latest CI-built firmware for update checks.
        public static string DriverRef { get; private set; } = string.Empty;
        // Firmware identity seen on the previous successful connection, for detecting a firmware change
        // across connections/reboots (BuildStamp when present, else "<Version> <Identity>"). Set by the
        // app at startup from persisted config (AppConfig.Settings.Base.LastFirmwareBuild); Get() below
        // compares against it each connection and calls FirmwareChangedHook + a console message when
        // it differs from a non-empty previous value, then persists the new one via PersistHook.
        public static string LastKnownBuild { get; set; } = string.Empty;
        public static Action<string, string> FirmwareChangedHook { get; set; }
        public static Action<string> PersistHook { get; set; }
        // Fired when a "[MSG:Restart after controller hang processing: <line>]" turns up (see the
        // iMXRT1062 driver's hang watchdog) - the app wires this to a report-it dialog. Argument is the
        // g-code line/command that was in flight when the controller hung, exactly as the firmware sent it.
        public static Action<string> HangDetectedHook { get; set; }
        private const string HangRestartPrefix = "[MSG:Restart after controller hang processing: ";
        public static string DriverSha { get; private set; } = string.Empty;
        // The oldest ioSender the firmware says it works with, BuildStamp's "ios:" field. Empty when the
        // firmware does not say.
        public static string MinSenderVersion { get; private set; } = string.Empty;
        // When the source it was built from was committed, BuildStamp's "date:" field, in local time. Firmware
        // without that field gives the time at the start of the stamp. Null when there is neither.
        public static DateTime? BuildDate { get; private set; } = null;
        // $I's [BOARD:..] - the driver's board name (e.g. "T41U5XBB", "RP23U5XBB"). Selects the
        // firmware-update path: the Teensy flashes over HID via teensy_loader_cli, the RP23 reboots
        // into its UF2 mass-storage bootloader via $UF2. Empty when the controller doesn't report it.
        public static string Board { get; private set; } = string.Empty;
        public static string Options { get; private set; } = string.Empty;
        public static string NewOptions { get; private set; } = string.Empty;
        // $I's [DRIVER:..] and [DRIVER VERSION:..]. Captured because nothing at connect could answer
        // "WHICH build am I talking to?": [VER:] is the grbl CORE version, which is identical across
        // every build of a given core, and these two lines fell through to SystemInfo where nothing
        // read them. On the simulator that question is the common one - it is the thing being rebuilt -
        // and its driver version now carries its build stamp (YYYYMMDD.HHMMSS) rather than a frozen
        // literal, so this is what distinguishes one simulator binary from another.
        public static string Driver { get; private set; } = string.Empty;
        public static string DriverVersion { get; private set; } = string.Empty;
        public static string TrinamicDrivers { get; private set; } = string.Empty;
        public static int SerialBufferSize { get; private set; } = 128;
        public static int PlanBufferSize { get; private set; } = 16;
        public static bool ReportProbeResult { get; internal set; } = false;
        private static bool _forceSetOrigin = false;
        // True when machine zero is set AT the home corner (axes travel positive per $23). On grblHAL this is
        // the LIVE $22 bit3 runtime setting - read on every access so a re-parse of $I (whose OPT 'Z' flag is
        // absent on some builds, e.g. the simulator, even when bit3 is set) cannot stomp it back to false. The
        // OPT-derived value is only a fallback before settings are read / on classic grbl.
        public static bool ForceSetOrigin
        {
            get
            {
                if (IsGrblHAL && GrblSettings.IsLoaded)
                {
                    int v = GrblSettings.GetInteger(GrblSetting.HomingEnable);
                    if (v >= 0)
                        return (v & 0x08) != 0;
                }
                return _forceSetOrigin;
            }
            private set { _forceSetOrigin = value; }
        }
        public static bool ExpressionsSupported { get; private set; } = false;
        // Coordinate-system rotation (G68/G69, G10 L2 P.. R<deg>) - firmware built with ROTATION_ENABLE, reported
        // as "WCSROT" in $I [NEWOPT:..]. Used to gate the Load Stock skew->WCS rotation so it is never emitted on
        // firmware that would reject the R word with error:20.
        public static bool RotationSupported { get; private set; } = false;
        public static int NumAxes
        {
            get { return _numAxes; }
            private set
            {
                _numAxes = LatheModeEnabled ? Math.Max(value, 3) : value;
                int flags = 0;
                PositionFormatString = string.Empty;
                for (int i = 0; i < _numAxes; i++)
                {
                    flags = (flags << 1) | 0x01;
                 // flags |= (int)AxisIndexToFlag(GrblConstants.AXISLETTERS.IndexOf(AxisLetters[i]));
                    if (!LatheModeEnabled || i != 1)
                        PositionFormatString += AxisIndexToLetter(i) + ": {" + i.ToString() + "}  ";
                }
                if (LatheModeEnabled && _numAxes == 3)
                {
                    flags &= ~0x02;
                    _numAxes--;
                }
                PositionFormatString = PositionFormatString.TrimEnd(' ');
                AxisFlags = (AxisFlags)flags;
            }
        }
        public static Position TravelResolution { get; private set; } = new Position();
        public static Position MaxTravel { get; private set; } = new Position();
        public static Signals OptionalSignals { get; private set; } = Signals.Off;
        public static AxisFlags AxisFlags { get; private set; } = AxisFlags.None;
        public static int NumTools { get; private set; } = 0;
        public static int NumFans { get; private set; } = 0;
        public static bool HasATC { get; private set; }
        // ATC is required (an ATC is configured) but its tc.macro is not present yet ($I [NEWOPT:...] "ATC=0").
        // Drives auto-provisioning of the ATC support macros; once installed the firmware reports ATC (=1).
        public static bool AtcMacrosRequired { get; private set; }
        public static bool HasEnums { get; private set; }
        public static bool HasSettingDescriptions { get; private set; }
        public static bool HasSimpleProbeProtect { get { return _probeProtect & IsGrblHAL && BuildAtLeast(20200924); } internal set { _probeProtect = value; } }
        public static bool ManualToolChange { get; private set; }
        public static bool UseLinenumbers { get; internal set; }
        public static bool HasFS { get; private set; }
        public static bool HasSDCard { get; private set; }
        public static string UploadProtocol { get; private set; } = string.Empty;
        public static bool HasYModem { get; private set; }   // "YM" advertised: can stream files to $CWD over the link
        public static string IpAddress { get; private set; } = string.Empty;
        public static bool HasPIDLog { get; private set; }
        public static bool HasProbe { get { return Probes.Count != 0; } }
        // True when the controller reports a tool-setter probe (Id 1) - i.e. there is a second probe input to
        // select between with G65 P5 Q<n>. Used to guard the "select the main probe" (Q0) preamble a 3D-probe
        // routine emits so a stale tool-setter selection can't send its G38.2 to the wrong input.
        public static bool HasToolSetter { get { return Probes.Any(p => p.Id == 1); } }
        public static bool HasRTC { get; private set; } = false;
        public static bool HasVariableSpindle { get; private set; } = false;
        public static bool HasReversableSpindle { get; private set; } = true;
        public static bool HomingEnabled { get; internal set; } = false;
        public static AxisFlags HomingDirection { get; internal set; } = AxisFlags.None;
        public static bool UseLegacyRTCommands { get; internal set; } = true;
        public static bool MPGMode { get; set; }
        public static bool HasFirmwareJog { get; internal set; } = false;
        public static bool LightBurnCluster { get; internal set; } = false;
        public static bool LatheModeEnabled
        {
            get { return GrblParserState.LatheMode != LatheMode.Disabled; }
            set
            {
                if (value && GrblParserState.LatheMode == LatheMode.Disabled)
                {
                    GrblParserState.LatheMode = LatheMode.Radius;
                }
            }
        }
        public static bool LatheUVWModeEnabled
        {
            get { return _latheUVWMode && GrblParserState.LatheMode != LatheMode.Disabled; }
            set
            {
                if ((_latheUVWMode = value))
                    AxisLetters = AxisLetters.Substring(0, 6) + (_numAxes == 2 ? "U-W" : "UVW");
                else
                    AxisLetters = AxisLetters.Substring(0, 6) + "---";
            }
        }
        public static bool THCMode { get; internal set; } = false;
        public static ObservableCollection<string> SystemInfo { get; private set; } = new ObservableCollection<string>();
        public static ObservableCollection<Axis> Axes { get; private set; } = new ObservableCollection<Axis>();
        public static ObservableCollection<Probe> Probes { get; private set; } = new ObservableCollection<Probe>();

        public static bool IsLoaded { get; private set; }

        #endregion

        public static string AxisIndexToLetter(int index)
        {
            return AxisLetters.Substring(index, 1);
        }

        public static int AxisLetterToIndex(string letter)
        {
            return string.IsNullOrEmpty(letter) ? -1 : AxisLetters.IndexOf(letter);
        }

        public static int AxisLetterToIndex(char letter)
        {
            return AxisLetters.IndexOf(letter);
        }

        public static AxisFlags AxisIndexToFlag(int index)
        {
            return (AxisFlags)(1 << index);
        }

        /// <summary>
        /// The furthest machine coordinate an axis can actually be commanded to, at the end given by
        /// <paramref name="towardsHome"/> - i.e. the soft-limit envelope, INCLUDING the homing pull-off.
        /// </summary>
        /// <remarks>
        /// Mirrors grblHAL's limits_set_work_envelope(). Exists because this arithmetic keeps getting
        /// re-derived and keeps getting the pull-off wrong: a generated G38.2 seek aimed at
        /// -(MaxTravel.Z) + 1 was refused at PLANNING with Alarm:2 on 2026-09-14 ($132=135, $27=6 =>
        /// the real floor is -129, not -134), and nothing moved, which reads like a dead probe rather
        /// than an out-of-range target. Raw $130-$132 is the travel, NOT the reachable range.
        ///
        /// JogBaseControl.ClampMachine holds an equivalent private copy (it clamps a position rather
        /// than reporting a bound, and takes a caller-supplied clearance). It is deliberately left
        /// alone for now - it governs live jogging - but it is the same formula and the two should be
        /// folded together rather than a third being written.
        /// </remarks>
        public static double ReachableLimit(int axis, bool towardsHome)
        {
            double maxTravel = MaxTravel.Values[axis];
            if (maxTravel <= 0d)
                return towardsHome ? 0d : double.NaN;   // travel unknown - caller must not invent a bound

            // NaN, not 0, when the pull-off cannot be read: treating an unknown clearance as zero reports a
            // LARGER envelope than the machine really has, which is the wrong direction to be wrong in. The
            // caller decides what to do about not knowing - it must not be handed a confident wrong number.
            double clearance = GrblSettings.GetDouble(GrblSetting.HomingPulloff);
            if (double.IsNaN(clearance))
                return double.NaN;

            // Homes to the POSITIVE end (that axis' $23 bit set, with $22 bit3): 0 .. +travel.
            bool positive = ForceSetOrigin && HomingDirection.HasFlag(AxisIndexToFlag(axis));

            // FORCE-SET-ORIGIN PUTS THE HOME END EXACTLY AT ZERO - no pull-off is applied there. Both
            // force_set_origin branches of the firmware's limits_set_work_envelope() write a literal 0.0f
            // to the home end and fold the pull-off into the far end only; it is the NON-force-set-origin
            // branch that backs the home end off by the pull-off (max = -pulloff). This returned -clearance
            // (or +clearance) at the home end regardless, i.e. 6 mm short of the truth on a $22=9 machine -
            // so the reachable top of Z read as -6 while G53 G0 Z0 demonstrably executes, which is the move
            // every corner probe makes to retract between corners. Confirmed against machine_limits.c and
            // against a wire log with three accepted G53 G0 Z0 moves, 2026-09-21.
            //
            // Only the home end was wrong; the far end was right in every case, which is why the existing
            // floor callers (towardsHome: false) were unaffected and this sat latent.
            if (ForceSetOrigin)
                return towardsHome ? 0d
                                   : (positive ? maxTravel - clearance : -(maxTravel - clearance));

            // No force-set-origin: the home end sits one pull-off short of zero, the far end at -travel.
            return towardsHome ? -clearance : -(maxTravel - clearance);
        }

        /// <summary>
        /// Wrap a g-code expression yielding a MACHINE Z coordinate so it can never exceed the top of the
        /// Z envelope. Returns a bracketed expression suitable for assigning to a parameter.
        /// </summary>
        /// <remarks>
        /// Every caller that hands pcorner.macro a travel height (#&lt;_ls_maxz&gt;) computes it the same way -
        /// a measured machine Z plus a clearance margin - and NONE of them clamped. pcorner then issues a
        /// bare "G53 G0 Z[maxz]", so any margin larger than the gap between that datum and machine top aims
        /// the rapid ABOVE the envelope and grblHAL refuses it at planning: Alarm:2, nothing moves, which
        /// reads like a dead probe rather than an out-of-range target.
        ///
        /// Hit on real hardware 2026-09-21: the toolsetter puck sits at machine Z -12.534 and the corner
        /// travel margin was 25, so Start Job asked for Z +12.466 on a machine whose envelope tops out at 0.
        /// Clamping DOWN to the machine top is never less safe than the value it replaces - the top of
        /// travel is the highest the tool can go, so it is the best available answer to "get clear".
        ///
        /// Emitted as arithmetic rather than an o-word IF, deliberately: o-word numbers are a shared
        /// namespace across the generated program and every macro it calls (pcorner alone uses o42/o43/o48),
        /// so handing out new ones from six call sites is a collision waiting to happen. The identity
        /// min(a,t) = t + [[a-t] - ABS[a-t]] / 2 is exact, branch-free and cannot collide with anything.
        /// ABS is a grblHAL unary operator (ngc_expr.c, NGCUnaryOp_ABS) and takes a bracketed argument.
        ///
        /// Returns the expression UNCHANGED when the envelope is unknown (travel or pull-off unreadable).
        /// That is the same fail-open contract <see cref="ReachableLimit"/> has and
        /// MacroRunner.StoredPositionUnreachable documents: a clamp against an invented bound would be a
        /// confident wrong number, and the caller is no worse off than before this existed.
        /// </remarks>
        public static string ClampToZTop(string expression)
        {
            double top = ReachableLimit(2, true);
            if (double.IsNaN(top))
                return expression;          // envelope unknown - fail open, exactly as ReachableLimit does

            // CLAMP TO JUST BELOW THE TOP, NEVER TO IT. pcorner reads 0 as "caller has no trusted safe
            // height" (#<maxz>, tested NE 0 in three places), and on a Z-homes-to-top machine the top IS 0 -
            // so a clamp landing exactly there would silently convert a trusted height into the sentinel.
            // That is not a harmless downgrade: the o43 fallback is a BARE G53 G0 to #<_approach_z>, derived
            // from #<_bottom>, which callers set to the machine floor. On the machine that prompted this
            // (bottom -142, thickness 19, plate 12) that is a rapid to Z-101 with nothing to catch it - the
            // same shape as the rapid that drove a tool into the touch plate on 2026-09-14. Clamping had to
            // make the move safer, not swap one unguarded rapid for another.
            //
            // -0.01 is the offset the wizards already use for this exact sentinel collision (see
            // AutoSquareProbeWizard / StepperCalibrationProbeWizard, both of which pass -0.01 rather than 0
            // to say "machine top, and I mean it"). The ugliness is pcorner's contract, not ours.
            const double sentinelClearance = 0.01;

            string t = (top - sentinelClearance).ToInvariantString("0.0###");

            // min(a, t) with a = the caller's expression. Every sub-expression is bracketed rather than
            // leaning on operator precedence - the division in particular must not be able to bind to the
            // wrong side of the sum, and a mis-parsed clamp here is a rapid at the wrong height.
            return string.Format(CultureInfo.InvariantCulture,
                                  "[{0} + [[[[{1}] - {0}] - ABS[[{1}] - {0}]] / 2]]", t, expression);
        }

        public static AxisFlags AxisLetterToFlag(string letter)
        {
            return (AxisFlags)(1 << AxisLetters.IndexOf(letter));
        }

        public static AxisFlags AxisLetterToFlag(char letter)
        {
            return (AxisFlags)(1 << AxisLetters.IndexOf(letter));
//          return (AxisFlags)(1 << GrblConstants.AXISLETTERS.IndexOf(letter));
        }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;
            bool getExtended = !GrblInfo.IsLegacyController && ExtendedProtocol; // && Build >= 20201109;
            CancellationToken cancellationToken = new CancellationToken();

            PollGrbl.Suspend();
            SystemInfo.Clear();

            // CLEARED PER $I, not left to be overwritten. A controller that does not report these lines
            // would otherwise leave the PREVIOUS controller's values standing - and switching between
            // the real machine and the simulator inside one session is routine here, which is exactly
            // the case where a stale driver version is read as the truth about what is connected.
            Driver = DriverVersion = NvsVersion = Board = string.Empty;
            // The build stamp gets the same treatment: a controller that doesn't emit [BUILD:...]
            // must not inherit the previous controller's stamp, or the firmware-update button offers
            // the wrong repo's builds against a board it can't flash.
            BuildStamp = DriverRef = DriverSha = MinSenderVersion = string.Empty;
            BuildDate = null;

            // Not Silent: the $I/$IE response is the controller's initial "who am I" reply at connect -
            // show it in the console rather than hiding it as boilerplate (was model.Silent = true; see
            // the [MSG:...] special-case comment below this method's call site for the prior rationale).
            Firmware = model.Firmware;
            target = SyncTarget.Capture();
            dataReceived += Process;

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                    cancellationToken,
                    response => dataReceived(response),
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    1000, () => Comms.com.WriteCommand(getExtended ? GrblConstants.CMD_GETINFO_EXTENDED : GrblConstants.CMD_GETINFO));
            });

            dataReceived -= Process;

            PollGrbl.Resume();

            model.NumAxes = NumAxes;
            model.AxisEnabledFlags = AxisFlags;
            model.LatheModeEnabled = LatheModeEnabled;
            model.OptionalSignals.Value = OptionalSignals;
            IsLoaded = res == true;

            if (IsGrblHAL) // For now...
                Firmware = "grblHAL";

            model.Firmware = Firmware;
            model.HasFans = NumFans > 0;
            model.Probe = model.Probe;
            model.MultiProbe = Probes.Count > 1;

            Axes.Clear();
            for (int i = 0; i < _numAxes; i++)
            {
                Axes.Add(new Axis(i, AxisIndexToLetter(_numAxes == 2 && i == 1 ? 2 : i)));
            }

            if (!GrblInfo.IsLegacyController)
                IsGrblHAL = IsGrblHAL || Firmware == "grblHAL";

            if (IsLoaded)
            {
                string identity = !string.IsNullOrEmpty(BuildStamp) ? BuildStamp : string.Format("{0} {1}", Version, Identity);
                if (!string.IsNullOrEmpty(LastKnownBuild) && LastKnownBuild != identity)
                    FirmwareChangedHook?.Invoke(LastKnownBuild, identity);
                if (LastKnownBuild != identity)
                {
                    LastKnownBuild = identity;
                    PersistHook?.Invoke(identity);
                }
            }

            return res == true;
        }

        internal static void OnSettingsLoaded(GrblViewModel model)
        {
            model.IsMetric = GrblSettings.GetInteger(GrblSetting.ReportInches) != 1;
            model.Keyboard.IsContinuousJoggingEnabled = IsGrblHAL;
            model.Keyboard.SoftLimits = GrblSettings.GetInteger(GrblSetting.SoftLimitsEnable) == 1;
            model.Keyboard.LimitSwitchesClearance = GrblSettings.GetDouble(GrblSetting.HomingPulloff);
            model.GrblState = model.GrblState; // Temporary hack to enable the Home button when homing is enabled

            HomingDirection = (AxisFlags)GrblSettings.GetInteger(GrblSetting.HomingDirMask);

            if (AxisFlags == AxisFlags.None)
            {
                int i = 0;
                double stepsmm;
                do
                {
                    // One axis per iteration: read THIS axis's resolution ($10x) and max travel ($13x), then
                    // advance. The old code did i++ on BOTH lines, so it skipped every other axis and read the
                    // wrong $13x - leaving MaxTravel.X and .Z at 0 (and .Y read from $132). That broke anything
                    // using MaxTravel (jog soft-limit clamp, Go To Centre, Load Stock's Z-floor probe guard).
                    stepsmm = GrblSettings.GetDouble(GrblSetting.TravelResolutionBase + i);
                    TravelResolution.Values[i] = 1d / stepsmm;
                    MaxTravel.Values[i] = GrblSettings.GetDouble(GrblSetting.MaxTravelBase + i);
                    i++;
                } while (!double.IsNaN(stepsmm) && i < TravelResolution.Values.Length);
            }
            else foreach (int i in AxisFlags.ToIndices())
                {
                    TravelResolution.Values[i] = 1d / GrblSettings.GetDouble(GrblSetting.TravelResolutionBase + i);
                    MaxTravel.Values[i] = GrblSettings.GetDouble(GrblSetting.MaxTravelBase + i);
                }

            if (HasFirmwareJog)
            {
                double val;
                if (!(val = GrblSettings.GetDouble(grblHALSetting.JogStepDistance)).Equals(double.NaN))
                    model.Keyboard.JogStepDistance = val;
                if (!(val = GrblSettings.GetDouble(grblHALSetting.JogSlowDistance)).Equals(double.NaN))
                    model.Keyboard.JogDistances[(int)JogMode.Slow] = val;
                if (!(val = GrblSettings.GetDouble(grblHALSetting.JogFastDistance)).Equals(double.NaN))
                    model.Keyboard.JogDistances[(int)JogMode.Fast] = val;
                if (!(val = GrblSettings.GetDouble(grblHALSetting.JogStepSpeed)).Equals(double.NaN))
                    model.Keyboard.JogFeedrates[(int)JogMode.Step] = val;
                if (!(val = GrblSettings.GetDouble(grblHALSetting.JogSlowSpeed)).Equals(double.NaN))
                    model.Keyboard.JogFeedrates[(int)JogMode.Slow] = val;
                if (!(val = GrblSettings.GetDouble(grblHALSetting.JogFastSpeed)).Equals(double.NaN))
                    model.Keyboard.JogFeedrates[(int)JogMode.Fast] = val;
            }
        }

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        // The status report THIS handshake matched, captured as it arrives (see OnStartup below).
        //
        // It cannot be read back off Comms.com.Reply afterwards: that field is assigned on the comms READ
        // THREAD for every line the controller sends (TelnetStream.ReadComplete and its siblings), so it
        // holds whatever arrived LAST, not what any WaitFor matched. Startup used to return it, and the few
        // statements between "the loop saw a <...>" and "return" were enough for the app's own follow-up
        // $G/$# acks to overwrite it with "ok".
        //
        // Restart() then tested response.StartsWith("<"), found "ok", and told the operator "Unexpected
        // response received from controller: ok" about a controller that had just answered a perfect status
        // report - and returned NoResponse, which skips InitSystem, which is why $I was never sent and every
        // capability read as absent. One race, both bugs. Captured on the wire 2026-08-12 06:16:
        //
        //   06:16:21.767  < <Idle|MPos:742.589,-820.001,0.000|...|FW:grblHAL>   the match
        //   06:16:22.211  < ok                                                   $G's ack, overwrites Reply
        //   06:16:22.239  < ok                                                   $#'s ack
        //   06:16:44.119  Restart() -> NoResponse
        private static string startupReport;

        /// <summary>
        /// Handshake with the controller, retrying <paramref name="retries"/> times at 250ms apart.
        ///
        /// The default is sized for a board that is already up: ten tries, two and a half seconds, and a
        /// grblHAL controller answers on the first. It is deliberately NOT sized for the slowest board that
        /// exists, because every connect would then pay for it.
        ///
        /// Cheap clone controllers reset when the serial port is opened and can take five or ten seconds to
        /// come back, which is longer than any default worth having. The caller offers to wait longer rather
        /// than this guessing - see Controller.Restart.
        /// </summary>
        public static string Startup(GrblViewModel model, int retries = 10)
        {
            bool? res = null;

            startupReport = string.Empty;
            PollGrbl.Suspend();
            CancellationToken cancellationToken = new CancellationToken();

            while (retries-- > 0)
            {
                res = null;

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    OnStartup,
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    250, () => Comms.com.WriteByte(GrblConstants.CMD_STATUS_REPORT_ALL));
                });

                // What WE matched, not what happened to arrive last - a status report from the poller or an
                // "ok" from someone else's command must neither end this loop nor prolong it.
                if (!string.IsNullOrEmpty(startupReport))
                    retries = 0;
            }

            if (!ExtendedProtocol)
            {
                res = null;
                Comms.com.PurgeQueue();

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    OnLegacyStartup,
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    1500, () => Comms.com.WriteByte((byte)GrblConstants.CMD_STATUS_REPORT_LEGACY[0]));
                });
            }
            else if (!GrblInfo.IsLegacyController)
                IsGrblHAL = model.Firmware == "grblHAL";

            PollGrbl.Resume();

            // Loud when it would have mattered: this is the exact condition that produced the false
            // "Unexpected response received from controller: ok" dialog, and reading it off a log beats
            // reproducing a thread race. Fall back to Comms.com.Reply only when nothing matched at all -
            // there the last line received IS the best evidence of what the controller is saying.
            if (DebugLog.Enabled)
            {
                if (string.IsNullOrEmpty(startupReport))
                    DebugLog.Write("connect", string.Format("Startup: no status report matched in {0} attempts - reporting the last line received: '{1}'",
                        10, Comms.com.Reply));
                else if (Comms.com.Reply != startupReport)
                    DebugLog.Write("connect", string.Format("Startup: matched '{0}', but the last line received is now '{1}' - returning the match (this is the race that used to fail the connect)",
                        startupReport, Comms.com.Reply));
            }

            return string.IsNullOrEmpty(startupReport) ? Comms.com.Reply : startupReport;
        }

        private static void DetectNumAxes(string rt_report)
        {
            var s = rt_report.Split('|');
            if (s.Length > 1)
            {
                var pos = s[1].Split(':');
                if ((pos[0] == "MPos" || pos[0] == "WPos") && NumAxes != pos[1].Split(',').Length)
                {
                    NumAxes = pos[1].Split(',').Length;
                    if (Grbl.GrblViewModel != null)
                    {
                        Grbl.GrblViewModel.NumAxes = NumAxes;
                        Grbl.GrblViewModel.AxisEnabledFlags = AxisFlags;
                        Grbl.GrblViewModel.ClearPosition();
                        Grbl.GrblViewModel.LatheModeEnabled = LatheModeEnabled;
                        Grbl.GrblViewModel.ParseStatus(rt_report);
                    }
                }
            }
        }

        private static void OnStartup(string data)
        {
            if ((ExtendedProtocol = data.StartsWith("<")))
            {
                startupReport = data;   // hold onto it HERE - Comms.com.Reply will not keep it
                DetectNumAxes(data);
            }
        }

        private static void OnLegacyStartup(string data)
        {
            if (data.StartsWith("<"))
            {
                startupReport = data;
                DetectNumAxes(data);
            }
        }

        // "2.0.0" -> 2.0.0; anything else -> null. DELIBERATELY STRICT: three or four all-numeric
        // dot-separated parts, nothing else. System.Version.TryParse alone would accept a bare "1.1",
        // and accepting that would read an ANCIENT classic-grbl controller as the new git-tag scheme
        // and switch every date gate below on for it. The old schemes - "1.1f" and "1.1f.20250901" -
        // fail on the letter; a two-part version fails on the part count.
        private static System.Version ParseSemanticVersion(string version)
        {
            if (string.IsNullOrEmpty(version))
                return null;

            string[] parts = version.Split('.');
            if (parts.Length < 3 || parts.Length > 4)
                return null;

            foreach (string part in parts)
            {
                if (part.Length == 0)
                    return null;
                foreach (char c in part)
                {
                    if (c < '0' || c > '9')
                        return null;
                }
            }

            System.Version parsed;
            return System.Version.TryParse(version, out parsed) ? parsed : null;
        }

        // Extract "drv:<branch>@<sha>" from the raw build stamp (see touch_build_stamp.py's ref() format).
        // Format: "<timestamp> drv:<ref> grbl:<ref> [ios:<version> [date:<ISO 8601>]]" - split on whitespace rather than ':' since the
        // timestamp and the branch name itself can both contain colons/slashes.
        private static void ParseBuildStamp(string stamp)
        {
            BuildStamp = stamp;
            DriverRef = DriverSha = MinSenderVersion = string.Empty;
            BuildDate = ParseBuildDate(stamp);

            foreach (string field in stamp.Split(' '))
            {
                if (field.StartsWith("ios:"))
                    MinSenderVersion = field.Substring(4);
                if (!field.StartsWith("drv:"))
                    continue;
                DriverRef = field.Substring(4);
                int at = DriverRef.LastIndexOf('@');
                DriverSha = at >= 0 ? DriverRef.Substring(at + 1) : string.Empty;
            }
        }

        // From a stamp as the board reports it or as it sits in an image - see BuildDate.
        public static DateTime? ParseBuildDate(string stamp)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var m = System.Text.RegularExpressions.Regex.Match(stamp, @" date:(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(Z|[+-]\d\d:\d\d))");
            DateTimeOffset at;
            if (m.Success && DateTimeOffset.TryParse(m.Groups[1].Value, inv, System.Globalization.DateTimeStyles.None, out at))
                return at.LocalDateTime;

            DateTime built;
            return stamp.Length >= 19 && DateTime.TryParseExact(stamp.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", inv, System.Globalization.DateTimeStyles.None, out built)
                ? built : (DateTime?)null;
        }

        private static void UpdateProbes(Probes probes)
        {
            if (probes.HasFlag(Core.Probes.Standard))
            {
                if (Probes.Where(p => p.Id == 0).FirstOrDefault() == null)
                    Probes.Add(new Probe(0, LibStrings.FindResource("ProbePrimary")));
            }
            else if (Probes.Where(p => p.Id == 0).FirstOrDefault() != null)
                Probes.Remove(Probes.Where(p => p.Id == 0).FirstOrDefault());

            if (probes.HasFlag(Core.Probes.Toolsetter) && Probes.Where(p => p.Id == 1).FirstOrDefault() == null)
                Probes.Add(new Probe(1, LibStrings.FindResource("ProbeToolSetter")));

            if (probes.HasFlag(Core.Probes.Probe2) && Probes.Where(p => p.Id == 2).FirstOrDefault() == null)
                Probes.Add(new Probe(2, LibStrings.FindResource("ProbeSecondary")));
        }

        private static void Process(string data)
        {
            Process(data, false);
        }

        // 'marshalled' makes the hop to the captured thread happen AT MOST ONCE, and it is load-bearing.
        // This guard used to re-raise the dataReceived multicast - which this method is itself the only
        // subscriber to - so the marshalled call re-entered here. That was safe under the
        // Dispatcher.Invoke it replaced, because a dispatcher can never run the callback inline on the
        // calling thread. SyncTarget.Send CAN: it deliberately runs inline when it has no context to
        // marshal through (a plain worker thread, or a headless host with no UI thread registered), and
        // the base SynchronizationContext.Send likewise invokes its delegate on the calling thread.
        // Inline means IsCurrent is still false on re-entry, so this recursed until the stack died -
        // a StackOverflowException, which no AppDomain handler can catch, so the process disappeared
        // with no crash log and no dialog. Running the body on the "wrong" thread when there is nothing
        // to marshal to is the correct headless behaviour; recursing is never correct.
        private static void Process(string data, bool marshalled)
        {
            if (!marshalled && !target.IsCurrent)
            {
                target.Send(() => Process(data, true));
                return;
            }

            if (data.StartsWith("["))
            {
                string[] valuepair = data.Substring(1).TrimEnd(']').Split(':');

                switch (valuepair[0])
                {
                    case "VER":
                        Version = valuepair[1];
                        if (valuepair.Count() > 2)
                            Identity = valuepair[2];
                        // Assigned on EVERY $I, both branches, so switching between a semver controller
                        // and a date-stamped one inside a session cannot leave the previous controller's
                        // scheme standing - the same stale-across-controllers trap the [DRIVER:] clear
                        // in Get() exists for, and here it would silently re-arm the spindle workaround.
                        Build = 0;
                        FirmwareVersion = ParseSemanticVersion(Version);
                        if (FirmwareVersion == null && Version.LastIndexOf('.') > 0)
                        {
                            int build = 0;
                            int.TryParse(Version.Substring(Version.LastIndexOf('.') + 1), out build);
                            Build = build;
                        }
                        break;

                    case "OPT":
                        Options = valuepair[1];
                        string[] s = Options.Split(',');
                        if (s[0].Contains('+'))
                            OptionalSignals |= Signals.SafetyDoor;
                        ForceSetOrigin = s[0].Contains('Z');
                        HasVariableSpindle = s[0].Contains('V');
                        HasReversableSpindle = !s[0].Contains('D');
                        if (s.Length > 1)
                            PlanBufferSize = int.Parse(s[1], CultureInfo.InvariantCulture);
                        if (s.Length > 2)
                            SerialBufferSize = int.Parse(s[2], CultureInfo.InvariantCulture);
                        if (s.Length > 3 && IsGrblHAL && NumAxes != int.Parse(s[3], CultureInfo.InvariantCulture))
                        {
                            NumAxes = int.Parse(s[3], CultureInfo.InvariantCulture);
                            if (Grbl.GrblViewModel != null)
                                Grbl.GrblViewModel.ClearPosition();
                        }
                        if (s.Length > 4)
                            NumTools = int.Parse(s[4], CultureInfo.InvariantCulture);
                        break;

                    case "AXS":
                        NumAxes = int.Parse(valuepair[1], CultureInfo.InvariantCulture);
                        AxisLetters = valuepair[2];
                        if (Grbl.GrblViewModel != null) {
                            Grbl.GrblViewModel.AxisLetter.Remap(AxisLetters);
                            AxisLetters = Grbl.GrblViewModel.AxisLetter.All;
                            SignalLetters = AxisLetters + SignalLetters.Substring(9);
                            Grbl.GrblViewModel.ClearSignals();
                            NumAxes = Grbl.GrblViewModel.NumAxes;
                        }
                        break;

                    case "NEWOPT":
                        NewOptions = valuepair[1];
                        HasATC = AtcMacrosRequired = HasYModem = RotationSupported = false;   // re-evaluated from this $I's flags below
                        LatheModeEnabled = false;   // re-evaluated below too - absent "LATHE" means the controller's lathe mode is off
                        string[] s2 = valuepair[1].Split(',');
                        foreach (string value in s2)
                        {
                            if (value.StartsWith("TMC="))
                                TrinamicDrivers = value.Substring(4);
                            else if (value.StartsWith("ATC="))
                            {
                                // ATC=1: tc.macro present, ATC functional. ATC=0: ATC needed but tc.macro
                                // missing - flag for provisioning rather than treating ATC as ready.
                                if (value.Substring(4) == "0")
                                    AtcMacrosRequired = true;
                                else
                                    HasATC = true;
                            }
                            else if (value.StartsWith("PROBES="))
                            {
                                UpdateProbes((Probes)int.Parse(value.Substring(7)));
                            }
                            else switch (value)
                                {
                                    case "ENUMS":
                                        HasEnums = true;
                                        break;

                                    case "EXPR":
                                        ExpressionsSupported = true;
                                        break;

                                    case "WCSROT":
                                        RotationSupported = true;
                                        break;

                                    case "TC":
                                        ManualToolChange = true;
                                        break;

                                    case "THC":
                                        THCMode = true;
                                        break;

                                    case "ATC":
                                        HasATC = true;
                                        break;

                                    case "RTC":
                                        HasRTC = true;
                                        break;

                                    case "ETH":
                                        break;

                                    case "HOME":
                                        HomingEnabled = true;
                                        break;

                                    case "FS":
                                        HasFS = true;
                                        break;

                                    case "SD":
                                        HasSDCard = HasFS = true;
                                        break;

                                    case "SED":
                                        HasSettingDescriptions = true;
                                        break;

                                    case "YM":
                                        HasYModem = true;
                                        if (UploadProtocol == string.Empty)
                                            UploadProtocol = "YModem";
                                        break;

                                    case "FTP":
                                        UploadProtocol = "FTP";
                                        break;

                                    case "PID":
                                        HasPIDLog = true;
                                        break;

                                    case "NOPROBE":
                                        Probes.Clear();
                                        break;

                                    case "LATHE":
                                        LatheModeEnabled = true;
                                        break;

                                    case "LATHEUVW":
                                        LatheUVWModeEnabled = true;
                                        break;

                                    case "BD":
                                        OptionalSignals |= Signals.BlockDelete;
                                        break;

                                    case "ES":
                                        OptionalSignals |= Signals.EStop;
                                        break;

                                    case "MW":
                                        OptionalSignals |= Signals.MotorWarning;
                                        break;

                                    case "OS":
                                        OptionalSignals |= Signals.OptionalStop;
                                        break;

                                    case "RT+":
                                    case "RT-":
                                        UseLegacyRTCommands = false;
                                        break;
                                }
                        }
                        // Push through the ViewModel instance property (not just the static one above) so
                        // PropertyChanged fires every time NEWOPT is (re-)parsed, whether lathe mode just
                        // turned on or off - mirrors DetectNumAxes' own instance-property push for the same
                        // reason. Lets a subscriber (MainWindow) auto-persist the controller's own lathe-mode
                        // setting instead of requiring a separate ioSender-side toggle.
                        if (Grbl.GrblViewModel != null)
                            Grbl.GrblViewModel.LatheModeEnabled = LatheModeEnabled;
                        break;

                    case "FIRMWARE":
                        Firmware = valuepair[1];
                        SystemInfo.Add(data);
                        break;

                    case "DRIVER":
                        Driver = valuepair[1];
                        SystemInfo.Add(data);
                        break;

                    case "BOARD":
                        Board = valuepair[1];
                        SystemInfo.Add(data);
                        break;

                    case "DRIVER VERSION":
                        // valuepair[1] only, which is why the simulator's build stamp is COLON-FREE:
                        // the split above is on every colon in the line, so a "15:46:18" would arrive
                        // here as "Oct 27 2026 15". grbl's own driver versions are colon-free too.
                        DriverVersion = valuepair[1];
                        SystemInfo.Add(data);
                        break;

                    case "SIGNALS":
                        int signals = 0;
                        foreach (char c in valuepair[1])
                        {
                            int i = GrblInfo.SignalLetters.IndexOf(c);
                            if (i >= 0)
                                signals |= (1 << i);
                        }
                        OptionalSignals = (Signals)signals;
                        break;

                    case "CLUSTER":
                        LightBurnCluster = true;
                        SystemInfo.Add(data);
                        break;

                    case "MSG":
                        // $I is queried at connect with model.Silent = true (the rest of this response
                        // is boilerplate, not worth showing) - but a [MSG:...] line here is the
                        // controller actively telling the user something (e.g. the hang-watchdog's
                        // "Restart after controller hang processing: ..." - see the iMXRT1062 driver),
                        // so surface it to the console regardless of Silent.
                        SystemInfo.Add(data);
                        if (Grbl.GrblViewModel != null)
                            Grbl.GrblViewModel.ResponseLog.Add(data);
                        if (data.StartsWith(HangRestartPrefix))
                            HangDetectedHook?.Invoke(data.Substring(HangRestartPrefix.Length).TrimEnd(']'));
                        break;

                    default:
                        SystemInfo.Add(data);
                        if (data.StartsWith("[AUX IO:"))
                            GrblAuxIO.ParseConfig(data);
                        else if (data.StartsWith("[FANS:"))
                            NumFans = int.Parse(data.Substring(6).TrimEnd(']'));
                        else if (data.StartsWith("[IP:") || data.StartsWith("[STA IP:") || data.StartsWith("[AP IP:"))
                            IpAddress = data.Substring(data.IndexOf(':') + 1).TrimEnd(']');
                        else if (data.StartsWith("[BUILD:"))
                            ParseBuildStamp(data.Substring(7).TrimEnd(']'));
                        else if (data.StartsWith("[NVSVER:"))
                            NvsVersion = data.Substring(8).TrimEnd(']');
                        break;
                }
            }
        }
    }

    public static class GrblParserState
    {
        private static string _tool = string.Empty;
        private static Dictionary<string, string> state = new Dictionary<string, string>();

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;
            CancellationToken cancellationToken = new CancellationToken();

            PollGrbl.Suspend();

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                    cancellationToken,
                    response => Process(response),
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    400, () => Comms.com.WriteCommand(GrblConstants.CMD_GETPARSERSTATE));
            });

            PollGrbl.Resume();

            return res == true;
        }

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        /* Vanilla grbl workaround */

        public static bool Get(bool addMissing)
        {
            if(addMissing && (addMissing = Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel) && GrblWorkParameters.Get()))
            {
                if (IsActive("G43.1") == null || IsActive("G49") == null)
                {
                    var isOffset = IsPositionOffset(GrblWorkParameters.ToolLengtOffset);
                    if((isOffset ? IsActive("G43.1") : IsActive("G49")) == null)
                        state.Add(isOffset ? "G43.1" : "G49", "");
                }

                if (IsActive("G92") == null)
                {
                    var g92 = GrblWorkParameters.GetCoordinateSystem("G92");
                    if (g92 != null && IsPositionOffset(g92))
                        state.Add("G92", "");
                }
            }

            return addMissing;
        }

        // "Does this position carry a real, non-zero offset on any axis?"
        //
        // The test was INVERTED and had been since it was written: !(IsNaN || != 0) reduces to
        // !IsNaN && == 0, i.e. it answered true when the value was exactly ZERO and false when a genuine
        // offset was present. Both callers above then did the opposite of what they meant - a machine
        // holding a real tool-length offset had G49 (offset cancelled) synthesised into the parser state,
        // one with none got G43.1, and a G92 of all zeros was reported as an active offset.
        //
        // Only reachable through Get(addMissing), the vanilla-grbl workaround for controllers that do not
        // report G43.1/G49/G92 in their $G reply, so grblHAL has never been affected. That is why it
        // survived: the machine this is developed against never takes this path.
        private static bool IsPositionOffset(Position pos)
        {
            bool isOffset = false;

            foreach (int i in GrblInfo.AxisFlags.ToIndices())
                isOffset |= !double.IsNaN(pos.Values[i]) && pos.Values[i] != 0d;

            return isOffset;
        }

        /* End vanilla grbl workaround */

        public static string Tool
        {
            get { return _tool; }
            set
            {
                _tool = value;
                if (GrblWorkParameters.Tools.Where(t => t.Code == _tool.ToString()).FirstOrDefault() == null)
                    GrblWorkParameters.Tools.Add(new Tool(_tool.ToString()));
            }
        }
        public static int Probe { get; set; }
        public static string WorkOffset { get; set; }
        public static bool IsLoaded { get { return state.Count > 0; } }

        public static SpindleState SpindleState { get; private set; } = SpindleState.Off;
        public static CoolantState CoolantState { get; private set; } = CoolantState.Off;
        public static MotionMode MotionMode { get; private set; } = MotionMode.G0;
        public static FeedRateMode FeedRateMode { get; private set; } = FeedRateMode.UnitsPerMin;
        public static DistanceMode DistanceMode { get; private set; } = DistanceMode.Absolute;
        public static LatheMode LatheMode { get; set; } = LatheMode.Disabled;
        public static IJKMode IJKMode { get; private set; } = IJKMode.Incremental;
        public static ToolLengthOffset ToolLengthOffset { get; private set; } = ToolLengthOffset.Cancel;
        public static Units Units { get; private set; } = Units.Metric;
        public static bool IsMetric { get { return Units == Units.Metric; } }
        public static Plane Plane { get; private set; } = Plane.XY;
        public static bool IsScalingActive { get; private set; } = false;

        public static string IsActive(string key) // returns null if not active, "" or parsed value if not
        {
            string value = null;

            state.TryGetValue(key, out value);

            return value;
        }

        public static bool Process(string data)
        {
            if (data.StartsWith("[GC:")) try
            {
                state.Clear();
                string[] s = data.Substring(4).TrimEnd(']').Split(' ');
                foreach (string val in s)
                {
                    if (val.StartsWith("G51"))
                        state.Add(val.Substring(0, 3), val.Substring(4));
                    else if (val.StartsWith("G5") && val.Length > 2 && "G54G55G56G57G58G59".Contains(val.Substring(0, 3)))
                        WorkOffset = val;
                    else if ("FST".Contains(val.Substring(0, 1)))
                    {
                        state.Add(val.Substring(0, 1), val.Substring(1));
                        if (val.Substring(0, 1) == "T")
                        {
                            _tool = val.Substring(1);

                            if (_tool == "0")
                                _tool = GrblConstants.NO_TOOL;
                        }
                    }
                    else {
                        state.Add(val, "");
                        switch (val)
                        {
                            case "G0":
                                MotionMode = MotionMode.G0;
                                break;

                            case "G1":
                                MotionMode = MotionMode.G1;
                                break;

                            case "G2":
                                MotionMode = MotionMode.G2;
                                break;

                            case "G3":
                                MotionMode = MotionMode.G3;
                                break;

                            case "G5":
                                MotionMode = MotionMode.G5;
                                break;

                            case "G7":
                                LatheMode = LatheMode.Diameter;
                                break;

                            case "G8":
                                LatheMode = LatheMode.Radius;
                                break;

                            case "G17":
                                Plane = Plane.XY;
                                break;

                            case "G18":
                                Plane = Plane.XZ;
                                break;

                            case "G19":
                                Plane = Plane.YZ;
                                break;

                            case "G20":
                                Units = Units.Imperial;
                                break;

                            case "G21":
                                Units = Units.Metric;
                                break;

                            case "G33":
                                MotionMode = MotionMode.G33;
                                break;

                            case "G38.2":
                                MotionMode = MotionMode.G38_2;
                                break;

                            case "G38.3":
                                MotionMode = MotionMode.G38_3;
                                break;

                            case "G38.4":
                                MotionMode = MotionMode.G38_4;
                                break;

                            case "G38.5":
                                MotionMode = MotionMode.G38_5;
                                break;

                            case "G43":
                                ToolLengthOffset = ToolLengthOffset.Enable;
                                break;

                            case "G43.1":
                                ToolLengthOffset = ToolLengthOffset.EnableDynamic;
                                break;

                            case "G43.2":
                                ToolLengthOffset = ToolLengthOffset.ApplyAdditional;
                                break;

                            case "G49":
                                ToolLengthOffset = ToolLengthOffset.Cancel;
                                break;

                            case "G50":
                            case "G51":
                                IsScalingActive = val == "G51";
                                break;

                            case "G73":
                                MotionMode = MotionMode.G73;
                                break;

                            case "G76":
                                MotionMode = MotionMode.G76;
                                break;

                            case "G80":
                                MotionMode = MotionMode.G80;
                                break;

                            case "G81":
                                MotionMode = MotionMode.G81;
                                break;

                            case "G82":
                                MotionMode = MotionMode.G82;
                                break;

                            case "G83":
                                MotionMode = MotionMode.G83;
                                break;

                            case "G84":
                                MotionMode = MotionMode.G84;
                                break;

                            case "G85":
                                MotionMode = MotionMode.G85;
                                break;

                            case "G86":
                                MotionMode = MotionMode.G86;
                                break;

                            case "G87":
                                MotionMode = MotionMode.G87;
                                break;

                            case "G88":
                                MotionMode = MotionMode.G88;
                                break;

                            case "G89":
                                MotionMode = MotionMode.G89;
                                break;

                            case "G90":
                                DistanceMode = DistanceMode.Absolute;
                                break;

                            case "G90.1": // not supported or reported by grbl
                                IJKMode = IJKMode.Absolute;
                                break;

                            case "G91":
                                DistanceMode = DistanceMode.Incremental;
                                break;

                            case "G91.1": // not reported by grbl, default state
                                IJKMode = IJKMode.Incremental;
                                break;

                            case "G93":
                                FeedRateMode = FeedRateMode.InverseTime;
                                break;

                            case "G94":
                                FeedRateMode = FeedRateMode.UnitsPerMin;
                                break;

                            case "G95":
                                FeedRateMode = FeedRateMode.UnitsPerRev;
                                break;

                            case "M3":
                                SpindleState = SpindleState.CW;
                                break;

                            case "M4":
                                SpindleState = SpindleState.CCW;
                                break;

                            case "M5":
                                SpindleState = SpindleState.Off;
                                break;

                            case "M7":
                                CoolantState |= CoolantState.Mist;
                                break;

                            case "M8":
                                CoolantState |= CoolantState.Flood;
                                break;

                            case "M9":
                                CoolantState = CoolantState.Off;
                                break;
                        }
                    }
                }
                return true;
            }
            catch { }
            return false;
        }
    }

    public class GrblWorkParameters
    {
        private static SyncTarget target;   // thread that began the request; responses may arrive on a comms/worker thread
        public static bool IsLoaded { get { return CoordinateSystems.Count > 0; } }
        public static LatheMode LatheMode { get; private set; }
        public static double ToolLengthOffsetReference { get; private set; } = double.NaN;
        public static ObservableCollection<CoordinateSystem> CoordinateSystems { get; private set; } = new ObservableCollection<CoordinateSystem>();
        public static ObservableCollection<Tool> Tools { get; private set; } = new ObservableCollection<Tool>();
        public static CoordinateSystem ToolLengtOffset { get; private set; } = new CoordinateSystem("TLO", "");
        public static CoordinateSystem ProbePosition { get; private set; } = new CoordinateSystem("PRB", "");
        public static bool ProbeSuccesful { get; private set; } = false;
        public static int HomedMask { get; private set; } = -1;   // grblHAL sys.homed.mask from the $# [HOME:...] line; -1 = unknown / not fetched

        // Staging for the above. HomedMask used to be cleared to -1 on ENTRY to Get() and set directly by the
        // [HOME:] parse, which opened a window - from that clear until the report's [HOME:] line was consumed -
        // in which ANY other reader saw "unknown". Every reader of this field treats -1 as "can't know" and
        // fails open, so the window silently disabled them. MacroRunner.StoredPositionUnreachable read it
        // inside that window on every run it ever made (4 for 4 across the whole log history: the soft-limit
        // guard never once actually evaluated, and a G59.3 taught ON the envelope boundary went through to a
        // mid-run Alarm:2 on 2026-09-02). Staging here and publishing once the report has been consumed means
        // a concurrent reader gets the PREVIOUS mask - slightly stale, but a real answer - instead of "unknown",
        // and -1 goes back to meaning only what it says: the read genuinely failed.
        private static int homedMaskStaged = -1;

        private static Action<string> dataReceived;

        public static CoordinateSystem GetCoordinateSystem(string gCode)
        {
            return CoordinateSystems.Where(x => x.Code == gCode).FirstOrDefault();
        }

        public static double ConvertX(LatheMode source, LatheMode target, double value)
        {
            if (source != target) switch (target)
            {
                case LatheMode.Radius:
                    value /= 2.0d;
                    break;

                case LatheMode.Diameter:
                    value *= 2.0d;
                    break;
            }

            return value;
        }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;
            CancellationToken cancellationToken = new CancellationToken();

            if (Tools.Count == 0)
                Tools.Add(new Tool(GrblConstants.NO_TOOL));

            if (!GrblParserState.IsLoaded)
                GrblParserState.Get(model);

            target = SyncTarget.Capture();
            dataReceived += process;
            LatheMode = GrblParserState.LatheMode;
            homedMaskStaged = -1;   // only a fresh [HOME:...] line fills this; published below once consumed

            model.Silent = true;

            PollGrbl.Suspend();

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                    cancellationToken,
                    response => dataReceived(response),
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    // $# can be a long report (every WCS + G28/G30/G92/TLO/PRB/HOME, and more with rotation) and
                    // [HOME:..] is one of the LAST lines - too short a timeout truncates it and HomedMask never gets
                    // set. 1500 ms is ample on USB/serial and harmless when the report returns quickly.
                    1500, () => Comms.com.WriteCommand(GrblConstants.CMD_GETNGCPARAMETERS));
            });

            PollGrbl.Resume();

            model.Silent = false;
            dataReceived -= process;

            // Publish the freshly-read mask (see homedMaskStaged). Logged because the whole point of this
            // field is to be read by guards that fail OPEN when it is -1: if it ever reads -1 here with
            // res=True, the [HOME:] line is being missed or arriving after the ack, and every one of those
            // guards is silently off. That is exactly what was happening before this change.
            int homedWas = HomedMask;
            HomedMask = homedMaskStaged;
            if (DebugLog.Enabled)
                DebugLog.Write("run", string.Format("GrblWorkParameters.Get: res={0} HomedMask {1} -> {2}{3}",
                    res, homedWas, HomedMask,
                    res == true && HomedMask < 0 ? "  (NO [HOME:] IN A COMPLETED $# REPORT - guards that need it will fail open)" : ""));

            if (Tools.Count == 1)
            {
                Tools.Add(new Tool("1"));
                Tools.Add(new Tool("2"));
                Tools.Add(new Tool("3"));
                Tools.Add(new Tool("4"));
            }

//            GrblParserState.Tool = GrblParserState.Tool;    // Add tool to Tools if not in list
            model.Tool = model.Tool;                        // Force UI update
            model.ToolOffset.Z = ToolLengtOffset.Z;

            return res == true;
        }

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        private static string extractValues(string data, out string parameters)
        {
            int sep = data.IndexOf(":");
            if (sep > 0)
            {
                parameters = data.Substring(sep + 1).TrimEnd(']');
                return data.Substring(1, sep - 1);
            }
            parameters = "";
            return "";
        }

        public static void RemoveNoTool()
        {
            Tool tool = Tools.Where(x => x.Code == GrblConstants.NO_TOOL).FirstOrDefault();
            if (tool != null)
                Tools.Remove(tool);
        }

        private static void AddOrUpdateTool(string gCode, string data)
        {
            string[] s1 = data.Split('|');
            string[] s2 = s1[1].Split(',');

            Tool tool = Tools.Where(x => x.Code == s1[0]).FirstOrDefault();
            if (tool == null)
            {
                tool = new Tool(s1[0], s1[1], s1.Length > 4 ? s1[4] : string.Empty);
                Tools.Add(tool);

            }
            else
                tool.Parse(s1[1]);

            if (s1.Length > 2)
            {
                s2 = s1[2].Split(',');
                tool.R = dbl.Parse(s2[0]);
            }
        }

        private static CoordinateSystem AddOrUpdateCS(string gCode, string data)
        {
            CoordinateSystem cs = CoordinateSystems.Where(x => x.Code == gCode).FirstOrDefault();
            if (cs == null)
                CoordinateSystems.Add(cs = new CoordinateSystem(gCode, data));
            else
            {
                cs.Parse(data);
                cs.ParseRotation(data);   // Parse keeps only the coordinates - see ParseRotation
            }

            return cs;
        }

        private static void process(string data)
        {
            process(data, false);
        }

        // See GrblParserState.Process for why the marshal must not re-raise dataReceived: SyncTarget.Send
        // can run inline, and re-entering this guard then recurses to a StackOverflowException. This is the
        // site that actually crashed - loading a large program while $# was in flight.
        private static void process(string data, bool marshalled)
        {
            if (!marshalled && !target.IsCurrent)
            {
                target.Send(() => process(data, true));
                return;
            }

            if (data.StartsWith("["))
            {
                string parameters, gCode = extractValues(data, out parameters);
                switch (gCode)
                {
                    case "G28":
                    case "G30":
                    case "G54":
                    case "G55":
                    case "G56":
                    case "G57":
                    case "G58":
                    case "G59":
                    case "G59.1":
                    case "G59.2":
                    case "G59.3":
                    case "G92":
                        AddOrUpdateCS(gCode, parameters);
                        break;

                    case "T":
                        AddOrUpdateTool(gCode, parameters);
                        break;

                    case "TLO":
                        // Workaround for legacy grbl, it reports only one offset...
                        ToolLengtOffset.SuspendNotifications = true;
                        ToolLengtOffset.Z = double.NaN;
                        ToolLengtOffset.SuspendNotifications = false;
                        // End workaround   

                        ToolLengtOffset.Parse(parameters);

                        // Workaround for legacy grbl, copy X offset to Z (there is no info available for which axis...)
                        if (double.IsNaN(ToolLengtOffset.Z))
                        {
                            ToolLengtOffset.Z = ToolLengtOffset.X;
                            ToolLengtOffset.X = ToolLengtOffset.Y = 0d;
                        }
                        // End workaround

                        //AddOrUpdateCS("G43.1", parameters);
                        break;

                    case "TLR":
                        double tlr;
                        if(double.TryParse(parameters, out tlr))
                            ToolLengthOffsetReference = tlr;
                        break;

                    case "PRB":
                        {
                            var p = parameters.Split(':');
                            if (p.Length == 2) {
                                ProbePosition.Parse(p[0]);
                                ProbeSuccesful = p[1] == "1";
                            }
                        }
                        break;

                    case "HOME":    // [HOME:<x>,<y>,<z>:<homed mask>] - grblHAL sys.homed.mask
                        {
                            int c = parameters.LastIndexOf(':');
                            int mask;
                            if (c >= 0 && int.TryParse(parameters.Substring(c + 1), out mask))
                                homedMaskStaged = mask;   // published by Get() once the report is consumed
                        }
                        break;
                }
            }
        }

        private static List<string> Export()
        {
            bool warned = false;
            List<string> exp = new List<string>();

            if (GrblInfo.IsGrblHAL)
                exp.Add("%");

            exp.Add(";");
            exp.Add("; " + DateTime.Now.ToString("yyyy-MM-ddTHH:mm"));
            exp.Add(";");
            exp.Add("; " + GrblInfo.Firmware + (GrblInfo.Identity != string.Empty ? ":" + GrblInfo.Identity : ""));
            exp.Add("; " + GrblInfo.Version);
            exp.Add(";");

            if (GrblInfo.NumTools > 0)
            {
                exp.Add("; Tools:");
                foreach (var tool in Tools)
                {
                    if (tool.Code != "None")
                        exp.Add(string.Format("G90G10L1{0}", tool.ToString(GrblInfo.AxisFlags)));
                }
            }

            exp.Add("; Offsets:");
            foreach (var coordinateSystem in CoordinateSystems)
            {
                if (coordinateSystem.Id > 0)
                {
                    // The R word, or the restore silently zeroes the rotation. ToString here is Position's -
                    // axis words only - and CoordinateSystem.Rotation is not part of it, so every export
                    // before this wrote a rotated WCS back as square. On this machine G54 carries 0.0951 deg
                    // and the probing/ATC workflow is built on it; a "successful" restore left the work frame
                    // wrong with nothing on screen to say so.
                    //
                    // FOUR decimals, not the default three: a consumer reconstructing the work frame rotates
                    // about MACHINE zero, so the rounding becomes a position error of (rounding in radians) x
                    // (distance from machine zero). Measured - 2 dp alone was 0.055 mm at 631 mm out. The
                    // controller now reports $# at 4 dp (grbl 0aaf5ae), so the precision is there to keep.
                    //
                    // Only when non-zero: firmware built without ROTATION_ENABLE answers error:20 to any R
                    // word and would halt the restore. A zero rotation has nothing to say, so it says nothing.
                    exp.Add(string.Format("G90G10L2P{0}{1}{2}", coordinateSystem.Id,
                                          coordinateSystem.ToString(GrblInfo.AxisFlags),
                                          coordinateSystem.Rotation == 0d || double.IsNaN(coordinateSystem.Rotation)
                                            ? string.Empty
                                            : "R" + Math.Round(coordinateSystem.Rotation, 4).ToInvariantString()));
                }
                else
                {
                    if (!warned)
                    {
                        warned = true;
                        exp.Add(";");
                        // Through SafeCommentText, and note what came out: this line used to end "abort!",
                        // and that exclamation mark is the legacy FEED HOLD character. grblHAL lifts realtime
                        // characters out of the stream before parsing, so it acted on it from inside a
                        // comment - the controller went to Hold:0 within 174 ms of the line being sent, and
                        // the operator met a hold that no M0 accounts for. Never hand-write punctuation into
                        // a (MSG,...) again; run it through here.
                        exp.Add("(MSG," + GrblConstants.SafeCommentText(
                            "WARNING: axes will be moved to the G28 and G30 positions below, ensure the machine is homed or abort") + ")");
                        exp.Add("M0");
                    }
                    if (coordinateSystem.Code != "G92")
                    {
                        exp.Add(string.Format("G0G53{0}", coordinateSystem.ToString(GrblInfo.AxisFlags)));
                        exp.Add(string.Format("{0}.1", coordinateSystem.Code));
                    }
                }
            }

            exp.Add("M30");

            if (GrblInfo.IsGrblHAL)
                exp.Add("%");

            return exp;
        }

        public static bool Backup(string filename)
        {
            bool ok = false;

            List<string> data = Export();

            if (data.Count > 0) try
                {
                    StreamWriter file = new StreamWriter(filename);
                    if ((ok = file != null))
                    {
                        foreach (string s in data)
                            file.WriteLine(s);

                        file.Close();
                    }
                }
                catch (Exception e)
                {
                    UserPrompt.Show(e.Message, "ioSender", PromptButtons.OK, PromptIcon.Warning);
                }

            return ok;
        }

        // Timestamped restore point of the work offsets, beside the Grbl_*.txt settings snapshot and the
        // App.config_* one, so a moment can carry all three. Same RotatingFileStore scheme, same folder.
        //
        // This exists because a controller NVS wipe took the work offsets with it and there was nothing to
        // put back: the manual Backup button writes offsets.nc to the config root under a FIXED name with no
        // history, the automatic on-connect backup did not write it at all, and RestorePoint had never heard
        // of it. The settings came back from Backups\Saturday\Grbl_*.txt; the offsets had to be read out of
        // wire.log by hand.
        public static string SnapshotFolder { get { return Resources.BackupsFolder; } }

        // Write a restore point of the work offsets just read from the controller; best-effort, never blocks
        // connect.
        //
        // MUST be called AFTER GrblWorkParameters.Get(). It cannot go beside GrblSettings.WriteSnapshot(),
        // which runs three lines earlier in JobView.InitSystem, before $# has been asked for - it would
        // capture whatever the previous connection left behind, or nothing. The two land a second or so
        // apart, comfortably inside RestorePoint's 90 s pairing window.
        public static void WriteSnapshot()
        {
            // Never manufacture an empty restore point. The first connect after a wipe reads a controller
            // holding nothing, and that capture would become the NEWEST one - which the restore dialog sorts
            // to the top and preselects. A snapshot with nothing in it is worse than no snapshot, because it
            // looks like a way back.
            if (!HasOffsetsWorthSaving())
                return;

            try
            {
                string dayDir = RotatingFileStore.PrepareDayDirectory(SnapshotFolder, "Offsets", retentionCount: 10);
                string path = System.IO.Path.Combine(dayDir, "Offsets_" + RotatingFileStore.Stamp() + ".nc");

                using (var sw = new StreamWriter(path))
                {
                    foreach (string s in Export())
                        sw.WriteLine(s);
                }

                RotatingFileStore.UpdateLatestLink(SnapshotFolder, "latest_Offsets.nc", path);
            }
            catch { }   // snapshots are a convenience; failure must not affect connect
        }

        /// <summary>
        /// Is there anything here a restore could put back? A machine that genuinely holds all zeros has
        /// nothing to lose, and a wiped one must not be allowed to look like a restore point.
        /// </summary>
        private static bool HasOffsetsWorthSaving()
        {
            if (CoordinateSystems.Count == 0)
                return false;

            foreach (var cs in CoordinateSystems)
            {
                if (cs.Code == "G92")
                    continue;   // deliberately not exported - see Export()
                if (cs.Id > 0 && cs.Rotation != 0d && !double.IsNaN(cs.Rotation))
                    return true;
                foreach (int i in GrblInfo.AxisFlags.ToIndices())
                {
                    if (!double.IsNaN(cs.Values[i]) && cs.Values[i] != 0d)
                        return true;
                }
            }

            foreach (var tool in Tools)
            {
                if (tool.Code != "None")
                    return true;
            }

            return false;
        }
    }

    public class SpindleDirection
    {
        public SpindleState Dir { get; private set; }
        public string Name { get; private set; }
        public string Command { get; private set; }

        public SpindleDirection(SpindleState dir, string name)
        {
            Dir = dir;
            Name = name;
            Command = dir == SpindleState.CW ? "M3" : "M4";
        }
    }

    public class Spindle
    {
        public int SpindleId { get; set; }
        public int SpindleNum { get; set; }
        public string Name { get; set; }
        public bool Variable { get; set; }
        public bool LaserEnabled { get; set; }
        public bool Direction { get; set; }
        public bool IsCurrent { get; set; }

        //public IEnumerable<GrblSpindles> Settings
        //{
        //    get { return GrblSpindles.Spindles.Where(x => x.SpindleId == Id); }
        //}

        public static ObservableCollection<SpindleDirection> Directions { get; private set; } = new ObservableCollection<SpindleDirection>();

        static Spindle ()
        {
            Directions.Add(new SpindleDirection(SpindleState.CW, "CW"));
            Directions.Add(new SpindleDirection(SpindleState.CCW, "CCW"));
        }

        public Spindle(string data)
        {
            string[] values = data.Split('|');
            if (GrblInfo.IsGrblHAL && !GrblInfo.BuildAtLeast(20240812)) // Workaround for controller bug
            {
                SpindleId = int.Parse(values[1]);
                SpindleNum = int.Parse(values[0]);
            }
            else
            {
                SpindleId = int.Parse(values[0]);
                SpindleNum = int.Parse(values[1]);
            }
            Name = values[4];
            Variable = values[3].Contains('V');
            LaserEnabled = values[3].Contains('L');
            Direction = LaserEnabled || values[3].Contains('D');
            IsCurrent = values[3].Contains('*');
        }
    }

    public static class GrblSpindles
    {
        private static SyncTarget target;   // thread that began the request; responses may arrive on a comms/worker thread
        public static ObservableCollection<Spindle> Spindles { get; private set; } = new ObservableCollection<Spindle>();

        private static Action<string> dataReceived;

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;

            if (GrblInfo.IsGrblHAL && GrblInfo.BuildAtLeast(20240307) && Spindles.Count == 0)
            {
                target = SyncTarget.Capture();
                dataReceived += process;

                PollGrbl.Suspend();
                // Do not issue into the tail of the previous query's reply - see GrblHandshake.
                GrblHandshake.DrainToQuiet(model);
                CancellationToken cancellationToken = new CancellationToken();

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.AckResponse<string>(
                        cancellationToken,
                        response => dataReceived(response),
                        a => model.OnResponseReceived += a,
                        a => model.OnResponseReceived -= a,
                        400, () => Comms.com.WriteCommand(GrblConstants.CMD_GETSPINDLES));
                });

                PollGrbl.Resume();
                dataReceived -= process;
            }

            AddDefault();

            var current = Spindles.Where(x => x.IsCurrent == true).FirstOrDefault();

            model.SpindleNum = (current == null ? Spindles[0] : current).SpindleNum;

            return Spindles.Count > 0;
        }

        public static void AddDefault ()
        {
            if (Spindles.Count == 0)
                Spindles.Add(new Spindle("0|0|0|*" + ((GrblMode)GrblSettings.GetInteger(GrblSetting.Mode) == GrblMode.Laser ? "L" : "") + (GrblInfo.HasReversableSpindle ? "D" : "") + (GrblInfo.HasVariableSpindle ? "V" : "") + "|Default|0.0|1000.0"));
        }

        private static void process(string data)
        {
            process(data, false);
        }

        // Same one-hop guard as the other two handshakes - see GrblParserState.Process.
        private static void process(string data, bool marshalled)
        {
            if (!marshalled && !target.IsCurrent)
            {
                target.Send(() => process(data, true));
                return;
            }

            if (data != "ok")
            {
                string[] valuepair = data.TrimEnd(']').Split(':');
                if (valuepair.Length == 2 && valuepair[0] == "[SPINDLE" && valuepair[1].Split('|')[1] != "-")
                    Spindles.Add(new Spindle(valuepair[1]));
            }
        }
    }

    /// <summary>
    /// Barrier for the connect-time query chain.
    ///
    /// WaitFor.AckResponse returns on the FIRST literal "ok" it sees, and it subscribes before writing its
    /// command - so if the PREVIOUS query's reply is still streaming, it harvests that command's "ok" and
    /// returns having collected nothing of its own. The whole handshake then runs one command behind
    /// itself, and every query reports success. Confirmed on real hardware 2026-08-24:
    ///
    ///     09:52:34.053  > $EE          sent while $EA's ALARMCODE stream was still running
    ///     09:52:34.056  < ok           $EA's ok - GrblErrors.Get() takes it and returns
    ///     09:52:34.061  < [ERRORCODE:0||]      $EE's real answer, now unwatched
    ///     09:52:34.064  > $ES          GrblSettings.Load() fires into it
    ///     09:52:34.099  < ok           $EE's ok - ends ProcessDetail's wait
    ///     09:52:34.099  < [SETTING:0|...]      $ES's real answer, ONE LINE too late
    ///
    /// so Settings came out EMPTY while Load() returned ack=True. Downstream, GrblInfo.MaxTravel derives
    /// from that collection and became 0, StartJobView emitted its "#<_bottom> = -9999" sentinel, and
    /// pcorner.macro turned it into "G38.2 Z-9998" - caught only by soft limits, as ALARM:2.
    ///
    /// Pure timing, which is why it is intermittent: 90 ms between $EE and $ES collected 104 settings, 11 ms
    /// collected none - same build, same machine, minutes apart. Possible since the chained $EA/$EE/$ES
    /// connect sequence landed upstream in e097540b (2021-12-26).
    ///
    /// This does not make AckResponse correct - it still cannot tell whose "ok" it is reading. It removes
    /// the condition that lets it read the wrong one, at the one place the chain is issued back-to-back.
    /// </summary>
    public static class GrblHandshake
    {
        /// <summary>
        /// Pump until the link has produced nothing for <paramref name="quietMs"/>, giving up after
        /// <paramref name="maxMs"/>. Call before issuing a connect-time query whose reply is terminated by
        /// a bare "ok". Costs quietMs per call by design - a handshake is not a hot path, and the
        /// alternative is a machine that silently does not know its own travel limits.
        /// </summary>
        public static void DrainToQuiet(GrblViewModel model, int quietMs = 40, int maxMs = 1000)
        {
            if (model == null || Comms.com == null || !Comms.com.IsOpen)
                return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastSeen = 0;
            Action<string> seen = _ => lastSeen = sw.ElapsedMilliseconds;

            model.OnResponseReceived += seen;
            try
            {
                bool quiet = EventUtils.WaitWhile(() => sw.ElapsedMilliseconds - lastSeen < quietMs, maxMs);
                if (DebugLog.Enabled && !quiet)
                    DebugLog.Write("connect", string.Format(
                        "DrainToQuiet: link still talking after {0} ms - issuing the next query anyway", maxMs));
            }
            finally { model.OnResponseReceived -= seen; }
        }
    }

    public class GrblErrors
    {
        private static Dictionary<int, string> messages = new Dictionary<int, string>();

        public static Dictionary<int, string> List { get { return messages; } }

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;
            bool noload;

            if (GrblInfo.HasEnums && messages.Count == 0)
            {
                PollGrbl.Suspend();
                // Do not issue into the tail of the previous query's reply - see GrblHandshake.
                GrblHandshake.DrainToQuiet(model);
                CancellationToken cancellationToken = new CancellationToken();

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.AckResponse<string>(
                        cancellationToken,
                        response => Process(response),
                        a => model.OnResponseReceived += a,
                        a => model.OnResponseReceived -= a,
                        1000, () => Comms.com.WriteCommand(GrblConstants.CMD_GETERRORCODES));
                });

                PollGrbl.Resume();
            }

            if ((noload = messages.Count == 0 ) || Resources.Locale != "en-US")
            {
                try
                {
                    StreamReader file = FileUtils.OpenFile(string.Format("{0}error_codes_{1}.csv", Resources.Path, Resources.Locale == "en-US" ? "en_US" : Resources.Locale));

                    if (file == null && Resources.Locale != "en-US")
                        file = FileUtils.OpenFile(string.Format("{0}error_codes_en_US.csv", Resources.Path));

                    if (file != null)
                    {
                        string msg, line = file.ReadLine(); // Skip header  

                        line = file.ReadLine();

                        while (line != null)
                        {
                            int key;
                            string[] columns = line.Split(',');

                            columns[0].Replace("\"", "");

                            if (columns.Length == 3 && int.TryParse(columns[0], out key))
                            {
                                if (!noload && messages.TryGetValue(key, out msg))
                                    messages.Remove(key);

                                messages.Add(key, columns[1] + ": " + columns[2]);
                            }

                            line = file.ReadLine();
                        }

                        file.Close();   // only when actually opened (OpenFile can return null)
                    }
                }
                catch
                {
                }
            }

            return messages.Count > 0;
        }

        private static void Process(string data)
        {
            if (data.StartsWith("[ERRORCODE:"))
            {
                var details = data.Substring(11).TrimEnd(']').Split('|');
                try
                {
                    if (details.Length == 3)
                        messages.Add(int.Parse(details[0]), details[2] == string.Empty ? details[1] : details[2]);
                    else
                        messages.Add(int.Parse(details[0]), details[1]);
                }
                catch
                {
                }
            }
        }

        static GrblErrors()
        {

        }

        public static string GetMessage(string code)
        {
            string message = null;

            try
            {
                if (messages != null)
                    messages.TryGetValue(int.Parse(code), out message);
            }
            catch
            {
            }

            return message == null ? string.Format("error:{0}", code) : message;
        }
    }

    public class GrblAlarms
    {
        private static Dictionary<int, string> messages = new Dictionary<int, string>();

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        public static Dictionary<int, string> List { get { return messages; } }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;
            bool noload;

            if (GrblInfo.HasEnums && messages.Count == 0)
            {
                PollGrbl.Suspend();
                // Do not issue into the tail of the previous query's reply - see GrblHandshake.
                GrblHandshake.DrainToQuiet(model);
                CancellationToken cancellationToken = new CancellationToken();

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.AckResponse<string>(
                        cancellationToken,
                        response => Process(response),
                        a => model.OnResponseReceived += a,
                        a => model.OnResponseReceived -= a,
                        1000, () => Comms.com.WriteCommand(GrblConstants.CMD_GETALARMCODES));
                });

                PollGrbl.Resume();
            }

            if ((noload = messages.Count == 0) || Resources.Locale != "en-US")
            {
                try
                {
                    StreamReader file = FileUtils.OpenFile(string.Format("{0}alarm_codes_{1}.csv", Resources.Path, Resources.Locale == "en-US" ? "en_US" : Resources.Locale));

                    if (file == null && Resources.Locale != "en-US")
                        file = FileUtils.OpenFile(string.Format("{0}alarm_codes_en_US.csv", Resources.Path));

                    if (file != null)
                    {
                        string msg, line = file.ReadLine(); // Skip header

                        line = file.ReadLine();

                        while (line != null)
                        {
                            int key;
                            string[] columns = line.Split(',');

                            columns[0] = columns[0].Replace("\"", "");
                            if (columns.Length == 3 && int.TryParse(columns[0], out key))
                            {
                                if (!noload && messages.TryGetValue(key, out msg))
                                    messages.Remove(key);

                                messages.Add(key, columns[1].Trim('"') + ": " + columns[2].Trim('"'));
                            }

                            line = file.ReadLine();
                        }

                        file.Close();   // only when actually opened - OpenFile returns null when the csv is
                    }                   // missing (and no en-US fallback), which NRE'd here (caught, but the
                }                       // debugger breaks on it at startup).
                catch
                {
                }
            }

            return messages.Count > 0;
        }

        private static void Process(string data)
        {
            if (data.StartsWith("[ALARMCODE:"))
            {
                var details = data.Substring(11).TrimEnd(']').Split('|');
                try
                {
                    if (details.Length == 3)
                        messages.Add(int.Parse(details[0]), details[1] == string.Empty ? details[2] : details[1] + ": " + details[2]);
                    else
                        messages.Add(int.Parse(details[0]), details[1]);
                }
                catch
                {
                }
            }
        }

        public static string GetMessage(string code)
        {
            string message = "";

            try
            {
                if (messages != null)
                    messages.TryGetValue(int.Parse(code), out message);
            }
            catch
            {
            }

            return message == "" ? string.Format("Alarm {0}", code) : message;
        }
    }

    public class GrblSettingGroup : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public int Id { get; set; }
        public int ParentId { get; set; }
        public string Name { get; set; }
        public IEnumerable<GrblSettingDetails> Settings
        {
            get { return GrblSettings.Settings.Where(x => x.GroupId == Id); }
        }

        // Group-level highlight states, mirroring the per-setting ones: IsEdited (any unsaved edit) takes
        // precedence over IsSavedModified (any saved-but-changed-from-startup). Re-raised via
        // RaiseModifiedChanged() by the settings as they change.
        public bool IsEdited { get { return Settings.Any(x => x.IsEdited); } }
        public bool IsSavedModified { get { return !IsEdited && Settings.Any(x => x.IsSavedModified); } }
        public bool IsModified { get { return Settings.Any(x => x.IsModified); } }

        internal void RaiseModifiedChanged()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEdited)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSavedModified)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsModified)));
        }

        public GrblSettingGroup (string data)
        {
            string[] values = data.Split('|');

            Id = int.Parse(values[0]);
            ParentId = int.Parse(values[1]);
            Name = values[2];
        }
    }

    public static class GrblSettingGroups
    {
        public static List<GrblSettingGroup> Groups { get; private set; } = new List<GrblSettingGroup>();

        public static GrblSettingGroup Get(int key)
        {
            return Groups.Where(x => x.Id == key).FirstOrDefault();
        }

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;

            if (GrblInfo.HasEnums && Groups.Count == 0)
            {
                PollGrbl.Suspend();
                // Do not issue into the tail of the previous query's reply - see GrblHandshake.
                GrblHandshake.DrainToQuiet(model);
                CancellationToken cancellationToken = new CancellationToken();

                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.AckResponse<string>(
                        cancellationToken,
                        response => Process(response),
                        a => model.OnResponseReceived += a,
                        a => model.OnResponseReceived -= a,
                        400, () => Comms.com.WriteCommand(GrblConstants.CMD_GETSETTINGSGROUPS));
                });

                PollGrbl.Resume();
            }

            if (Resources.Locale != "en-US")
            {
                try
                {
                    StreamReader file = new StreamReader(string.Format("{0}setting_groups_{1}.csv", Resources.Path, Resources.Locale));

                    if (file != null)
                    {
                        string line = file.ReadLine(); // Skip header

                        line = file.ReadLine();

                        while (line != null)
                        {
                            string[] columns = line.Split('\t');
                            
                            if (columns.Length == 3)
                            {
                                var group = Groups.Where(x => x.Id == int.Parse(columns[0])).FirstOrDefault();
                                if (group != null)
                                    group.Name = columns[1];
                            }

                            line = file.ReadLine();
                        }

                        file.Close();   // only when actually opened (OpenFile can return null)
                    }
                }
                catch
                {
                }
            }

            return Groups.Count > 0;
        }

        public static void RemoveUnused()
        {
            List<GrblSettingGroup> remove = new List<GrblSettingGroup>();

            foreach(var group in Groups)
            {
                if (GrblSettings.Settings.Where(x => x.GroupId == group.Id).FirstOrDefault() == null)
                    remove.Add(group);
            }

            foreach (var group in remove)
            {
                Groups.Remove(group);
            }
        }

        private static void Process(string data)
        {
            if (data != "ok")
            {
                string[] valuepair = data.TrimEnd(']').Split(':');
                if (valuepair.Length == 2 && valuepair[0] == "[SETTINGGROUP")
                {
                    Groups.Add(new GrblSettingGroup(valuepair[1]));
                }
            }
        }
    }

    public static class GrblStartupLines
    {
        public static List<string> Lines { get; private set; } = new List<string>();

        public static bool Get()
        {
            return Grbl.GrblViewModel != null && Get(Grbl.GrblViewModel);
        }

        public static bool Get(GrblViewModel model)
        {
            bool? res = null;

            Lines.Clear();

            PollGrbl.Suspend();
            CancellationToken cancellationToken = new CancellationToken();

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                    cancellationToken,
                    response => Process(response),
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    400, () => Comms.com.WriteCommand(GrblConstants.CMD_GETSTARTUPLINES));
            });

            PollGrbl.Resume();

            return Lines.Count > 0;
        }

        private static void Process(string data)
        {
            if (data.StartsWith(GrblConstants.CMD_GETSTARTUPLINES))
            {
                string[] valuepair = data.Split('=');
                if (valuepair.Length == 2)
                {
                    Lines.Add(valuepair[1]);
                }
            }
        }
    }

    public class GrblSettingDetails : ViewModelBase
    {
        public enum DataTypes
        {
            BOOL = 0,
            BITFIELD,
            XBITFIELD,
            RADIOBUTTONS,
            AXISMASK,
            INTEGER,
            FLOAT,
            TEXT,
            PASSWORD,
            IP4
        };

        private string _value, _description = null;
        private string _startup = null;
        private string _loaded = null;
        internal bool Silent = true;

        public GrblSettingDetails(string data)
        {
            string[] values = data.Split('|');

            Id = int.Parse(values[0]);
            GroupId = int.Parse(values[1]);
            Name = values[2];
            Unit = values[3];
            DataType = values[4] == string.Empty ? DataTypes.TEXT : (DataTypes)int.Parse(values[4]);
            Format = values[5];
            Min = values[6] == string.Empty ? double.NaN : dbl.Parse(values[6]);
            Max = values[7] == string.Empty ? double.NaN : dbl.Parse(values[7]);
            if (values.Length > 8)
                RebootRequired = values[8] == "1";
            if (values.Length > 9)
                AllowNull = values[9] == "1";
        }

        public int Id { get; internal set; }
        public int GroupId { get; internal set; }
        public string Name { get; internal set; }
        public string Value {
            get { return _value; }
            set
            {
                if (DataType == DataTypes.FLOAT)
                    value = GrblSettings.FormatFloat(value, Format);
                else if (DataType == DataTypes.BOOL && !string.IsNullOrEmpty(value))
                    value = value.Trim() != "0" ? "1" : "0";  // canonicalise so editor/compare/highlight agree
                if (_value != value)
                {
                    _value = value;
                    if (!Silent)
                    {
                        // Dirty means "differs from the value on the controller" (needs a write),
                        // not merely "changed" - so reverting an edit back to the controller value
                        // (e.g. RevertToStartup with no intervening Save) clears dirty and won't
                        // trigger a spurious "settings changed, save now?" prompt.
                        IsDirty = _loaded == null || _value != _loaded;
                        OnPropertyChanged();
                        OnPropertyChanged(nameof(EditValue));
                        OnPropertyChanged(nameof(FormattedValue));
                        OnPropertyChanged(nameof(BitfieldLabels));
                        OnPropertyChanged(nameof(IsEdited));
                        OnPropertyChanged(nameof(IsSavedModified));
                        OnPropertyChanged(nameof(IsModified));
                        NotifyGroup();
                    }
                }
            }
        }

        // The value to display/edit: the pending (unsaved) editor edit if one exists, otherwise the
        // controller value. Edits are staged in GrblSettings.PendingEdits rather than mutating Value,
        // so the rest of the app keeps seeing the controller value until Save. See NotifyEdited().
        public string EditValue
        {
            get { return GrblSettings.PendingEdits.TryGetValue(Id, out string v) ? v : _value; }
        }

        // Re-raise the bindings that depend on EditValue when a pending edit is added/changed/cleared.
        internal void NotifyEdited()
        {
            OnPropertyChanged(nameof(EditValue));
            OnPropertyChanged(nameof(FormattedValue));
            OnPropertyChanged(nameof(BitfieldLabels));
            OnPropertyChanged(nameof(IsEdited));
            OnPropertyChanged(nameof(IsSavedModified));
            OnPropertyChanged(nameof(IsModified));
            NotifyGroup();
        }

        public string FormattedValue
        {
            get
            {
                string val = EditValue;

                if (val == null)
                    return "n/a";

                switch(DataType)
                {
                    case DataTypes.BOOL:
                        return val == "0" ? "false" : "true";

                    case DataTypes.BITFIELD:
                        return val == "0" ? "no" : val;

                    case DataTypes.XBITFIELD:
                        return val == "0" ? "disabled" : string.Format("enabled ({0})", val);

                    case DataTypes.AXISMASK:
                        if(val != "0")
                        {
                            int axes = int.Parse(val), idx = 0;
                            string res = string.Empty;
                            while(axes != 0)
                            {
                                if ((axes & 0x01) != 0)
                                    res += GrblInfo.AxisIndexToLetter(idx);
                                axes >>= 1; idx++;
                            }
                            return res;
                        }
                        return "no";

                    case DataTypes.RADIOBUTTONS:
                        return Format.Split(',')[int.Parse(val)];
                }

                return val;
            }
        }

        // For BITFIELD/XBITFIELD settings, the set flags decoded to their labels (one per line) for use as a
        // tooltip - the display value stays numeric. Null for other data types or when nothing is set, so the
        // binding leaves the tooltip off. Bit i maps to Format.Split(',')[i], matching the settings editor
        // (Widget.cs, Tag = 1 << i, "N/A" entries skipped).
        public string BitfieldLabels
        {
            get
            {
                string val = EditValue;

                if (val == null || (DataType != DataTypes.BITFIELD && DataType != DataTypes.XBITFIELD))
                    return null;

                if (!int.TryParse(val, out int mask) || mask == 0)
                    return null;

                string[] labels = Format.Split(',');
                string res = string.Empty;

                for (int i = 0; i < labels.Length; i++)
                {
                    if ((mask & (1 << i)) != 0 && labels[i] != "N/A")
                        res += (res.Length == 0 ? string.Empty : "\n") + labels[i].Trim();
                }

                return res == string.Empty ? null : res;
            }
        }

        public string Unit { get; internal set; } = string.Empty;
        public string Format { get; internal set; } = string.Empty;
        public DataTypes DataType { get; internal set; }
        public double Min { get; internal set; }
        public double Max { get; internal set; }
        public bool AllowNull { get; internal set; }
        public bool RebootRequired { get; internal set; }

        // Search highlight: set true by the settings-search box for every setting matching the current query
        // (id / id-prefix / name+value substring), cleared before each new search. Drives a tree DataTrigger.
        private bool _isMatch = false;
        public bool IsMatch
        {
            get { return _isMatch; }
            set { if (_isMatch != value) { _isMatch = value; OnPropertyChanged(); } }
        }

        public string Description {
            get
            {
                if(_description == null)
                {
                    if (Grbl.GrblViewModel == null)
                        _description = String.Empty;
                    else
                    {
                        bool? res = null;
                        CancellationToken cancellationToken = new CancellationToken();

                        PollGrbl.Suspend();
                        Grbl.GrblViewModel.Silent = true;

                        EventUtils.RunPumped(() =>
                        {
                            res = WaitFor.AckResponse<string>(
                                cancellationToken,
                                response => ProcessDetail(response),
                                a => Grbl.GrblViewModel.OnResponseReceived += a,
                                a => Grbl.GrblViewModel.OnResponseReceived -= a,
                                400, () => Comms.com.WriteCommand("$SED=" + Id.ToString()));
                        });

                        if (_description == null)
                            _description = String.Empty;

                        Grbl.GrblViewModel.Silent = false;
                        PollGrbl.Resume();
                    }
                }

                return _description;
            }
            internal set
            {
                _description = value;
            }
        }

        private void ProcessDetail(string data)
        {
            if (data != "ok" && data.StartsWith("[SETTINGDESCR:"))
            {
                int pos = data.IndexOf('|');
                _description = data.Substring(pos + 1).TrimEnd(']').Replace("\\n", "\r\n"); ;
            }
        }

        public bool IsDirty { get; internal set; } = false;

        // Value read from the controller at session startup (first load), frozen.
        // Not updated by Save or Reload, so RevertToStartup() restores the session-start value.
        public string StartupValue { get { return _startup; } }

        // Controller (loaded) baseline - the value last read from or written to the controller. Used to
        // capture the old value when logging what a Save changed.
        internal string LoadedValue { get { return _loaded; } }

        // True when there is an unsaved editor edit staged for this setting (the edited value differs
        // from the controller value). Drives the primary "unsaved edit" highlight.
        public bool IsEdited { get { return GrblSettings.PendingEdits.ContainsKey(Id); } }

        // True when the saved (controller) value differs from the session-startup value and there is no
        // pending edit - i.e. a change already written to the controller this session. Drives the
        // secondary "saved but changed from startup" highlight.
        public bool IsSavedModified { get { return !IsEdited && _startup != null && _value != _startup; } }

        // True when the effective value (including any pending edit) differs from the startup value.
        // Independent of IsDirty (which tracks unsaved-since-last-write); drives "revert to startup".
        public bool IsModified { get { return _startup != null && EditValue != _startup; } }

        // Captures the current value as the startup baseline. Called once on first load.
        internal void SetStartupBaseline()
        {
            _startup = _value;
            OnPropertyChanged(nameof(IsModified));
            NotifyGroup();
        }

        // Captures the current value as the controller baseline - the value known to be on the
        // controller. Set on every (re)load and after a successful Save; drives the IsDirty
        // (needs-write) comparison in the Value setter.
        internal void SetLoadedBaseline()
        {
            _loaded = _value;
        }

        // Restores the value to the session-start value, staged as a pending edit so it is written to
        // the controller on the next Save - matching manual-edit behaviour. If startup equals the
        // controller value the pending edit is dropped (SetPendingEdit handles the equality).
        public void RevertToStartup()
        {
            if (IsModified)
                GrblSettings.SetPendingEdit(this, _startup);
        }

        private void NotifyGroup()
        {
            GrblSettingGroups.Get(GroupId)?.RaiseModifiedChanged();
        }
    }

    public static class GrblSettings
    {
        private static List<string> responses = new List<string>();

        public static ObservableCollection<GrblSettingDetails> Settings { get; private set; } = new ObservableCollection<GrblSettingDetails>();

        /// <summary>
        /// Serialises access to <see cref="Settings"/>. It has TWO writers on DIFFERENT threads: the
        /// $$ parser adds directly from the comms worker, and the missing-setting path posts an Add
        /// to the UI thread so bindings see a fully populated entry. Meanwhile the parser enumerates
        /// the collection for every line it processes.
        ///
        /// That combination crashed a real connect (2026-08-10, "Collection was modified; enumeration
        /// operation may not execute" out of GrblSettings.Process): connecting to a controller whose
        /// settings are not already loaded queues an Add for nearly every line, so the window where a
        /// posted Add lands mid-enumeration is wide open.
        /// </summary>
        private static readonly object settingsLock = new object();

        // Edits made in the settings editor but not yet written to the controller, keyed by setting Id.
        // The left-hand list reads these (via GrblSettingDetails.EditValue) so changes show immediately
        // without mutating Value. Applied to Value and cleared on Save (see ApplyPendingEdits/Save).
        public static readonly Dictionary<int, string> PendingEdits = new Dictionary<int, string>();

        public static bool HasPendingEdits { get { return PendingEdits.Count > 0; } }

        // Stage (or, if the value matches the controller value, drop) a pending editor edit and refresh
        // the affected setting's bindings. Float values are normalised to match the Value setter so a
        // formatting-only difference is not treated as a change.
        public static void SetPendingEdit(GrblSettingDetails setting, string value)
        {
            if (setting == null)
                return;

            if (setting.DataType == GrblSettingDetails.DataTypes.FLOAT)
                value = FormatFloat(value, setting.Format);

            bool had = PendingEdits.TryGetValue(setting.Id, out string current);

            if (value == setting.Value)
            {
                if (!had)
                    return;                 // already at controller value, nothing staged
                PendingEdits.Remove(setting.Id);
            }
            else
            {
                if (had && current == value)
                    return;                 // unchanged
                PendingEdits[setting.Id] = value;
            }

            setting.NotifyEdited();
        }

        // Discard all pending editor edits (e.g. on Reload) and refresh the affected settings.
        public static void ClearPendingEdits()
        {
            if (PendingEdits.Count == 0)
                return;

            var ids = PendingEdits.Keys.ToList();
            PendingEdits.Clear();

            foreach (var id in ids)
                Settings.FirstOrDefault(x => x.Id == id)?.NotifyEdited();
        }

        // Flush pending editor edits into the settings' Value (marking them dirty for the write below)
        // and clear the pending map. Called from Save.
        private static void ApplyPendingEdits()
        {
            if (PendingEdits.Count == 0)
                return;

            var edits = PendingEdits.ToList();
            PendingEdits.Clear();   // clear first so IsEdited reads false when the Value setter notifies

            foreach (var edit in edits)
            {
                var setting = Settings.FirstOrDefault(x => x.Id == edit.Key);
                if (setting != null)
                {
                    setting.Value = edit.Value;
                    setting.NotifyEdited();     // refresh IsEdited/IsSavedModified even if Value was unchanged
                }
            }
        }

        public static bool IsLoaded { get { return Settings.Count > 0; } }
        public static bool ReportProbeCoordinates { get; private set; }

        // Raised after the settings collection has been (re)read from the controller, or written back to it -
        // i.e. whenever "what the controller holds" has changed underneath anything that took a copy.
        //
        // Added 2026-08-12 for the Machine Setup wizard, which read $130-$132 once on activation and then
        // showed those numbers indefinitely. That is not merely cosmetic there: its Apply diffs the on-screen
        // values against the LIVE settings, so a stale table turns into a pending change that writes the old
        // value back - a travel envelope corrected from the MDI was one Apply away from being un-corrected.
        //
        // Fires on whatever thread completed the load; subscribers that touch UI must marshal.
        public static event EventHandler SettingsReloaded;

        private static void RaiseSettingsReloaded()
        {
            var handler = SettingsReloaded;
            if (handler != null)
                handler(null, EventArgs.Empty);
        }

        /// <summary>
        /// Record a "$n=value" the controller has just accepted from OUTSIDE the settings UI - the MDI, the
        /// console, a macro. Those never go through Save() or a $$ reload, so before this nothing here knew
        /// the machine had changed: the cached value stayed at whatever the last $$ said, for the rest of the
        /// session, and every consumer of it was quietly wrong.
        ///
        /// Observed 2026-08-12: "$132=120" typed at the MDI, acked ok, and Machine Setup went on showing 152
        /// - correctly, because that IS what this collection still held. GrblInfo.MaxTravel is derived from
        /// here too, so the jog envelope clamp was working from the old number as well.
        ///
        /// Called from the MDI dispatcher's ack path, which is the one place that sees both the command and
        /// its reply. Only an "ok" counts - a rejected write changed nothing.
        /// </summary>
        public static void NoteExternalWrite(string command, string reply)
        {
            if (string.IsNullOrWhiteSpace(command) || reply == null ||
                 !reply.Trim().Equals("ok", StringComparison.OrdinalIgnoreCase))
                return;

            var m = System.Text.RegularExpressions.Regex.Match(command.Trim(), @"^\$(\d+)\s*=\s*(\S.*?)\s*$");
            if (!m.Success)
                return;   // a query ("$132"), a jog, a command - not a setting write

            int id;
            if (!int.TryParse(m.Groups[1].Value, out id))
                return;
            string value = m.Groups[2].Value;

            // The ack arrives on the pacer thread; these are view models with UI-affine notifications, and
            // GrblInfo re-derivation touches the view model. Post, never Send - a context Send can run
            // inline (see UiContext), and this is called from inside reply handling.
            UiContext.Post(() =>
            {
                var detail = Settings.FirstOrDefault(s => s.Id == id);
                if (detail == null || detail.Value == value)
                    return;

                // Logged for the same reason Save() logs: this is a real change to the machine's
                // configuration. It matters MORE here - a $131 typed at the MDI leaves no dialog, no
                // Apply, and no trace anywhere else, so nothing but this line will ever say it happened.
                Grbl.GrblViewModel?.LogDetail(string.Format("Controller setting changed from the console - ${0} {1}: {2} -> {3}",
                                                            id, detail.Name, detail.Value, value));

                detail.Value = value;
                detail.SetLoadedBaseline();   // the controller holds this now - not a pending local edit

                // Re-derive the cached projections (MaxTravel, homing direction, step resolution). The jog
                // clamp and the 3D machine frame read those, not the collection.
                if (Grbl.GrblViewModel != null)
                    GrblInfo.OnSettingsLoaded(Grbl.GrblViewModel);

                RaiseSettingsReloaded();
            });
        }

        public static GrblSettingDetails Get(GrblSetting key)
        {
            return Settings.Where(x => x.Id == ((int)key)).FirstOrDefault();
        }
        public static GrblSettingDetails Get(grblHALSetting key)
        {
            return Settings.Where(x => x.Id == ((int)key)).FirstOrDefault();
        }
        public static bool HasSetting(GrblSetting key)
        {
            return GetString(key) != null;
        }
        public static bool HasSetting(grblHALSetting key)
        {
            return GetString(key) != null;
        }

        public static string GetString(grblHALSetting key)
        {
            var setting = Settings.Where(x => x.Id == ((int)key)).FirstOrDefault();

            return setting != null ? setting.Value : null;
        }

        public static string GetString(GrblSetting key)
        {
            var setting = Settings.Where(x => x.Id == ((int)key)).FirstOrDefault();

            return setting != null ? setting.Value : null;
        }

        public static double GetDouble(GrblSetting key)
        {
            return dbl.Parse(GetString(key));
        }

        public static double GetDouble(grblHALSetting key)
        {
            return dbl.Parse(GetString(key));
        }

        public static int GetInteger(GrblSetting key)
        {
            int res = -1;
            var v = GetString(key);

            if (v != null)
                int.TryParse(v, out res);

            return res;
        }

        public static int GetInteger(grblHALSetting key)
        {
            int res = -1;
            var v = GetString(key);

            if (v != null)
                int.TryParse(v, out res);

            return res;
        }

        public static bool Load(GrblViewModel model)
        {
            bool? res = null;
            bool load, getExtended = !GrblInfo.IsLegacyController && GrblInfo.IsGrblHAL && GrblInfo.BuildAtLeast(20200716);
            CancellationToken cancellationToken = new CancellationToken();

            PollGrbl.Suspend();
            // Do not issue into the tail of the previous query's reply - see GrblHandshake. This is the
            // one that hurt: $ES landing behind $EE's ok collected ZERO settings and still reported success.
            GrblHandshake.DrainToQuiet(model);
            model.Silent = true;

            // The grblHAL setting-enum metadata (per-setting name/type/group + the group tree) is fetched only on
            // the initial load. If the settings were first loaded before the controller's enum support was known -
            // e.g. the Settings tab is activated during startup connect, after $$ is answered but before $I sets
            // HasEnums - Settings gets populated group-less via the plain $$ path and the tree never builds. So also
            // take the details path whenever HasEnums is now true but the group tree hasn't been built yet, dropping
            // those stale group-less settings first so the details query rebuilds them with metadata (no duplicates).
            bool needMeta = GrblInfo.HasEnums && GrblSettingGroups.Groups.Count == 0;
            if (needMeta && Settings.Count > 0)
                lock (settingsLock)
                    Settings.Clear();

            if ((load = Settings.Count == 0 || needMeta) && GrblInfo.HasEnums)
            {
                EventUtils.RunPumped(() =>
                {
                    res = WaitFor.AckResponse<string>(
                        cancellationToken,
                        response => ProcessDetail(response),
                        a => model.OnResponseReceived += a,
                        a => model.OnResponseReceived -= a,
                        1000, () => Comms.com.WriteCommand(GrblConstants.CMD_GETSETTINGSDETAILS));
                });

                GrblSettingGroups.Get(model);
            }

            // Load() can complete "successfully" and leave Settings EMPTY, and nothing downstream can tell:
            // GetInteger then answers -1 for every id (a MISS, not a value) and GetDouble parses null, so
            // GrblInfo.MaxTravel derives as 0. Observed on hardware 2026-08-24 - $ES/$EG/$+ all went out at
            // connect, the controller answered, and Settings.Count was still 0 a minute later. Downstream:
            // the stored-position guard skipped silently, the jog clamp and the program-fit check switched
            // off, and StartJobView emitted its "#<_bottom> = -9999" sentinel into pcorner.macro, which
            // turned it into "G38.2 Z-9998" and alarmed. Log each stage so the one that drops it is named.
            if (DebugLog.Enabled)
                DebugLog.Write("settings", string.Format(
                    "Load: detailsPath={0} HasEnums={1} needMeta={2} getExtended={3} -> detail responses={4}, Settings={5}",
                    load, GrblInfo.HasEnums, needMeta, getExtended, responses.Count, Settings.Count));

            foreach (var response in responses)
                lock (settingsLock)
                    Settings.Add(new GrblSettingDetails(response));

            if (DebugLog.Enabled)
                DebugLog.Write("settings", "Load: after adding details, Settings=" + Settings.Count);

            res = null;
            responses.Clear();

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.AckResponse<string>(
                    cancellationToken,
                    response => Process(response),
                    a => model.OnResponseReceived += a,
                    a => model.OnResponseReceived -= a,
                    1000, () => Comms.com.WriteCommand(getExtended ? GrblConstants.CMD_GETSETTINGS_ALL : GrblConstants.CMD_GETSETTINGS));
            });

            // Process() creates a missing entry and queues the Add through UiContext.Post, so the count here
            // can legitimately lag - which is itself worth seeing. res is WaitFor's verdict: false/null means
            // the dump was never acked inside the 1000 ms window.
            if (DebugLog.Enabled)
                DebugLog.Write("settings", string.Format("Load: after $+/$$ dump, ack={0}, Settings={1}",
                    res == null ? "(null)" : res.ToString(), Settings.Count));

            model.Silent = false;
            PollGrbl.Resume();

            if (load)
            {
                GrblSettingGroups.RemoveUnused();

                if(!GrblInfo.IsGrblHAL || !GrblInfo.HasSettingDescriptions || Resources.Locale != "en-US") try
                {
                    StreamReader file;
                    string filename = string.Format("{0}{1}setting_codes_{2}.txt",
                                                    Resources.Path,
                                                    GrblInfo.IsGrblHAL ? "hal_" : string.Empty,
                                                    Resources.Locale == "en-US" ? "en_US" : Resources.Locale);

                    file = FileUtils.OpenFile(filename);

                    if(file == null && Resources.Locale != "en-US")
                        file = FileUtils.OpenFile(filename.Replace(Resources.Locale, "en_US"));

                    if (file != null)
                    {
                        string line = file.ReadLine();

                        line = file.ReadLine(); // Skip header  

                        while (line != null)
                        {
                            string[] values = line.Split('\t');

                            if (values.Length >= 6)
                            {
                                var setting = Settings.Where(x => x.Id == int.Parse(values[0])).FirstOrDefault();

                                if (setting != null) {

                                    if(setting.Name == string.Empty)
                                    {
                                        try
                                        {
                                            setting.DataType = (GrblSettingDetails.DataTypes)Enum.Parse(typeof(GrblSettingDetails.DataTypes), values[3].ToUpperInvariant());
                                        }
                                        catch
                                        {
                                            setting.DataType = GrblSettingDetails.DataTypes.TEXT;
                                        }
                                        
                                        setting.Name = values[1];
                                        setting.Format = values[4];

                                        if (setting.DataType == GrblSettingDetails.DataTypes.INTEGER || setting.DataType == GrblSettingDetails.DataTypes.FLOAT)
                                            setting.Unit = values[2];

                                        if(values.Length > 6)
                                            setting.Min = values[6] == string.Empty ? double.NaN : dbl.Parse(values[6]);

                                        if (values.Length > 7)
                                            setting.Max = values[7] == string.Empty ? double.NaN : dbl.Parse(values[7]);
                                    }
                                    else if(Resources.Locale != "en-US")
                                    {
                                        setting.Name = values[1];

                                        if (setting.DataType == GrblSettingDetails.DataTypes.INTEGER || setting.DataType == GrblSettingDetails.DataTypes.FLOAT)
                                            setting.Unit = values[2];
                                    }

                                    setting.Description = values[5].Replace("\\n", "\r\n");
                                }
                            }
                            line = file.ReadLine();
                        }
                        file.Close();
                        file.Dispose();
                    }
                }
                catch (Exception ex)
                {
                }
            }

            if(!GrblInfo.IsGrblHAL)
                ReportProbeCoordinates = true;

            GrblInfo.OnSettingsLoaded(model);
            RaiseSettingsReloaded();

            return IsLoaded;
        }

        public static bool Load()
        {
            return Grbl.GrblViewModel != null && Load(Grbl.GrblViewModel);
        }

        public static bool HasChanges()
        {
            return PendingEdits.Count > 0 || Settings.Any(x => x.IsDirty);
        }

#if USE_ASYNC
        public static async void Save()
#else
        public static bool Save()
#endif
        {
            bool ok = true;

            ApplyPendingEdits();    // flush editor edits into Value (marks dirty) and clear the pending map

            var changed = Settings.Where(x => x.IsDirty).ToList();

            // Captured BEFORE the writes: SetLoadedBaseline() in the loop moves LoadedValue on to the new
            // value as each ack arrives, so reading it afterwards would report "845.000 -> 845.000".
            var wasValue = new Dictionary<int, string>();
            foreach (var s in changed)
                wasValue[s.Id] = s.LoadedValue;

            if (changed.Count > 0)
            {
                // Suspend status polling for the duration. This is not tidiness - without it the ack wait
                // below cannot reliably see its own ok, and a write the controller ACCEPTED is reported as
                // a failure.
                //
                // AwaitAck waits while the stream state is AwaitAck OR DataReceived. Every reply reclassifies
                // that state (TelnetStream ~392, SerialStream ~519): "ok" -> ACK, "error" -> NAK, anything
                // else -> DataReceived. A status report is "anything else". So with the poller running at
                // ~200 ms there is exactly ONE window - between this command's ok and the next status report -
                // in which the predicate is false, and if the waiter's sampling misses it there is no second
                // chance: every later reply is another status report. Over Telnet it is worse still, because
                // the receive handler classifies a BATCH and the last reply wins, so an ok arriving in the
                // same socket read as a status report is erased before anything can observe it.
                //
                // Observed 2026-09-16: "$171=0.319" was acked in 9 ms and Save still returned false 5.035 s
                // later on the ack timeout ("[TelnetStream] AwaitAck: no ok/error within 5000ms"). The
                // operator was told the write had failed while the controller was holding the new value.
                //
                // Same remedy the other synchronous exchanges in the app already use (TrinamicView's M122
                // read, ProbingViewModel) - and in a finally, which those predate: a stuck suspend leaves the
                // app blind for the rest of the SESSION.
                bool polling = Grbl.GrblViewModel != null && Grbl.GrblViewModel.Poller.IsEnabled;
                if (polling)
                    PollGrbl.Suspend();
                try
                {
                foreach (var setting in changed)
                {
                    bool acked;
#if USE_ASYNC
                    var task = Task.Run(() => Comms.com.AwaitAck(string.Format("${0}={1}", Setting.Id, Setting.Value)));
                    acked = await await Task.WhenAny(task, Task.Delay(2500).ContinueWith(_ => false));
#else
                    Comms.com.WriteCommand(string.Format("${0}={1}", setting.Id, setting.Value));
                    acked = Comms.com.AwaitAck();
#endif
                    setting.ClearErrors();
                    if (!acked)
                    {
                        // Neither ok nor error came back. Do NOT fall through to the Reply check below:
                        // Comms.com.Reply is a last-writer-wins global that still holds some earlier
                        // exchange's line, so it would report THAT one's outcome as this setting's - the
                        // same defect as the connect handshake's. The setting stays dirty and unbaselined,
                        // because we do not know whether the controller took it.
                        // Unreachable before 2026-08-13: the wait was unbounded, so it hung here instead.
                        ok = false;
                        setting.SetError("No response from controller");
                    }
                    else if (Comms.com.Reply.StartsWith("error:"))
                    {
                        ok = false;
                        setting.SetError(GrblErrors.GetMessage(Comms.com.Reply.Substring(6)));
                    }

                    setting.IsDirty = setting.HasErrors;
                    if (!setting.HasErrors)
                        setting.SetLoadedBaseline();    // controller now holds this value
                }
                }
                finally
                {
                    // Only if we stopped it. A caller that had deliberately stopped polling (a probing
                    // sequence, a file transfer) must not have it started underneath them.
                    if (polling)
                        PollGrbl.Resume();
                }

                // Re-derive GrblInfo from the now-current settings (max travel, homing direction, step
                // resolution, ...) so consumers that cache them - the 3D-view machine frame and the
                // click-to-jog soft-limit clamp - reflect changes made here (e.g. by the Machine Setup
                // Wizard) instead of the values read at connect.
                if (Grbl.GrblViewModel != null)
                    GrblInfo.OnSettingsLoaded(Grbl.GrblViewModel);

                // Also on the WRITE path, not just the read: this is where the wizard's own Apply lands, and
                // where any other view that saves a setting lands. Anything holding a copy is out of date the
                // moment this returns, whoever did the writing.
                RaiseSettingsReloaded();

                LogSaved(changed, wasValue);
            }

            return ok;
        }

        /// <summary>
        /// Record a settings write in status.log - the count, then one line per setting with its OLD and
        /// NEW value.
        ///
        /// A controller setting is the most consequential thing an operator can change from in here: $131
        /// decides the travel envelope, $20 whether soft limits exist at all, $27 the pull-off that
        /// determines whether a taught G30/G59.3 is still reachable. Until now none of it was recorded, so
        /// "it used to work" had nothing to check against - and $131 840 -> 845, made mid-session on
        /// 2026-08-24, is exactly the kind of change that explains the next day's symptom.
        ///
        /// Failures are named individually rather than folded into a count: a partial save leaves the
        /// controller holding SOME of what was asked for, which is the state most likely to be
        /// misremembered as "I changed that".
        /// </summary>
        private static void LogSaved(List<GrblSettingDetails> changed, Dictionary<int, string> wasValue)
        {
            var model = Grbl.GrblViewModel;
            if (model == null || changed == null || changed.Count == 0)
                return;

            int failed = changed.Count(s => s.HasErrors);
            model.LogDetail(failed == 0
                ? string.Format("Controller settings saved - {0} changed", changed.Count)
                : string.Format("Controller settings saved - {0} of {1} changed, {2} FAILED",
                                changed.Count - failed, changed.Count, failed), failed > 0);

            foreach (var s in changed)
            {
                string was;
                if (!wasValue.TryGetValue(s.Id, out was) || was == null)
                    was = "(unset)";

                model.LogDetail(string.Format("  ${0} {1}: {2} -> {3}{4}",
                    s.Id, s.Name, was, s.Value,
                    s.HasErrors ? "  FAILED - not written" : string.Empty), s.HasErrors);
            }
        }

        private static List<string> Export ()
        {
            List<string> exp = new List<string>();

            if (GrblInfo.IsGrblHAL)
                exp.Add("%");

            exp.Add(";");
            exp.Add("; " + DateTime.Now.ToString("yyyy-MM-ddTHH:mm"));
            exp.Add(";");
            exp.Add("; " + GrblInfo.Firmware + (GrblInfo.Identity != string.Empty ? ":" + GrblInfo.Identity : ""));
            exp.Add("; " + GrblInfo.Version);
            exp.Add("; [OPT:" + GrblInfo.Options + "]");

            if (GrblInfo.NewOptions != string.Empty)
                exp.Add("; [NEWOPT:" + GrblInfo.NewOptions + "]");

            foreach (string opt in GrblInfo.SystemInfo)
                exp.Add("; " + opt);

            exp.Add(";");

            if (GrblInfo.Identity != string.Empty)
                exp.Add(string.Format("{0}={1}", GrblConstants.CMD_GETINFO, GrblInfo.Identity));

            if (GrblStartupLines.Get())
            {
                int id = 0;
                foreach (var line in GrblStartupLines.Lines)
                {
                    exp.Add(string.Format("{0}{1}={2}", GrblConstants.CMD_GETSTARTUPLINES, id++, line));
                }
            }

            foreach (GrblSettingDetails setting in Settings)
            {
                if(!string.IsNullOrEmpty(setting.Name))
                    exp.Add(string.Format("; {0} - {1}", setting.Id, setting.Name));
                exp.Add(string.Format("${0}={1}", setting.Id, setting.Value));
            }

            if (GrblInfo.IsGrblHAL)
                exp.Add("%");

            return exp;
        }

        /// <summary>
        /// The exported settings as a single block of text, or null when there is nothing to export.
        /// Was CopyToClipboard(), which wrote to the WPF clipboard - an OS/UI facility with no server
        /// equivalent, so the caller now owns that step (see About.xaml.cs).
        /// </summary>
        public static string ExportText()
        {
            return Settings.Count > 0 ? string.Join("\r\n", Export().ToArray()) : null;
        }

        public static bool Backup(string filename)
        {
            bool ok = false;

            if (Settings.Count > 0) try
            {
                StreamWriter file = new StreamWriter(filename);
                if ((ok = file != null))
                {
                    List<string> settings = Export();

                    foreach (string s in settings)
                        file.WriteLine(s);

                    file.Close();
                }
            }
            catch (Exception e)
            {
                UserPrompt.Show(e.Message, "ioSender", PromptButtons.OK, PromptIcon.Warning);
            }

            return ok;
        }

        // Timestamped restore point of the settings as read at connect - one per successful connect,
        // shared Backups folder with the App.config startup backups; full settings dump in the Backup
        // format so Restore reuses LoadFile(). Folder placement and per-folder retention are handled by
        // RotatingFileStore - the same scheme the debug/console/crash logs use.
        public static string SnapshotFolder { get { return Resources.BackupsFolder; } }

        // Write a restore point of the settings just read from the controller; best-effort, never blocks connect.
        public static void WriteSnapshot()
        {
            if (Settings.Count == 0)
                return;

            try
            {
                string dayDir = RotatingFileStore.PrepareDayDirectory(SnapshotFolder, "Grbl", retentionCount: 10);
                string path = System.IO.Path.Combine(dayDir, "Grbl_" + RotatingFileStore.Stamp() + ".txt");

                using (var sw = new StreamWriter(path))
                {
                    foreach (string s in Export())
                        sw.WriteLine(s);
                }

                RotatingFileStore.UpdateLatestLink(SnapshotFolder, "latest_Grbl.txt", path);
            }
            catch { }   // snapshots are a convenience; failure must not affect connect
        }

        // Restore points are built by CNC.Controls.RestorePoint.All(), which pairs these Grbl_*.txt
        // snapshots with the App.config_* ones written beside them. There was a second, Grbl-only listing
        // here (GetSnapshots); it is gone rather than left alongside, because two independent scans of the
        // same folder is how the two kinds came to be treated as unrelated in the first place.

        public static string FormatFloat(string value, string format)
        {
            float fval;
            if (float.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out fval))
                value = fval.ToString(format.StartsWith(NumberFormatInfo.CurrentInfo.NegativeSign) ? format.Substring(1) : format, CultureInfo.InvariantCulture);
            return value;
        }

        private static void ProcessDetail(string data)
        {
            if (data != "ok")
            {
                string[] valuepair = data.TrimEnd(']').Split(':');

                if (valuepair.Length == 2 && valuepair[0] == "[SETTING")
                    responses.Add(valuepair[1]);
            }
        }

        private static void Process(string data)
        {
            if (data != "ok")
            {
                int id;
                string[] valuepair = data.Split('=');

                if (valuepair.Length == 2 && int.TryParse(valuepair[0].Substring(1), out id))
                {
                    switch ((GrblSetting)id)
                    {
                        case GrblSetting.HomingEnable: // TODO: remove?
                            GrblInfo.HomingEnabled = valuepair[1] != "0";
                            break;

                        case (GrblSetting)grblHALSetting.EnableLegacyRTCommands: // TODO: remove!
                            GrblInfo.UseLegacyRTCommands = valuepair[1] != "0";
                            break;

                        case (GrblSetting)grblHALSetting.JogStepDistance:
                            GrblInfo.HasFirmwareJog = true;
                            break;

                        case GrblSetting.StatusReportMask:
                            {
                                if (String.IsNullOrEmpty(valuepair[1])) // FluidNC workaround
                                    valuepair[1] = "0";                 // for missing parameter value
                                int value;
                                if (int.TryParse(valuepair[1], out value))
                                {
                                    Grbl.GrblViewModel.IsParserStateLive = (value & (1 << 9)) != 0;
                                    GrblInfo.UseLinenumbers = (value & (1 << 2)) != 0;
                                    GrblInfo.ReportProbeResult = ReportProbeCoordinates = (value & (1 << 7)) != 0;
                                    GrblInfo.HasSimpleProbeProtect = (value & (1 << 11)) != 0;
                                }
                            }
                            break;
                    }

                    GrblSettingDetails setting;
                    lock (settingsLock)
                        setting = Settings.Where(x => x.Id == id).FirstOrDefault();

                    if (setting == null)
                    {
                        setting = new GrblSettingDetails(id.ToString() + "|0||||||");
                        var added = setting;
                        // Queued, not inline, even when already on the UI thread: the caller configures
                        // `setting` immediately below, and the original BeginInvoke meant the collection
                        // (and anything bound to it) saw a fully populated entry. The lock is what stops
                        // that queued Add landing while this thread is enumerating - see settingsLock.
                        UiContext.Post(() => { lock (settingsLock) Settings.Add(added); });
                    }

                    setting.Value = valuepair[1];
                    setting.Silent = setting.IsDirty = false;
                    setting.SetLoadedBaseline();
                    if (setting.StartupValue == null)
                        setting.SetStartupBaseline();
                }
            }
        }
    }

    public class PollGrbl
    {
        System.Timers.Timer pollTimer = null;

        private byte RTCommand = GrblConstants.CMD_STATUS_REPORT_ALL;

        internal static bool suspend = false;

        // An EXCLUSIVE claim on the link, held for as long as a raw transfer owns it - see ClaimLink.
        // Deliberately NOT the `suspend` flag above.
        internal static bool linkBusy = false;

        internal static void Suspend()
        {
            suspend = true;
            Comms.com?.PurgeQueue();   // no-op if no connection (queries may run before connect)
        }

        /// <summary>
        /// Claim the link exclusively for a raw synchronous transfer (YModem). Nothing else may write to
        /// the port until <see cref="ReleaseLink"/>.
        /// </summary>
        /// <remarks>
        /// Why this is not just Suspend(). `suspend` is a plain bool shared by ~13 short query helpers in
        /// this file ($I, $$, $ES, the handshake...), which nest inside one another and none of which
        /// restores it in a finally. That is survivable for THEM - the next Resume(), or SetState, un-sticks
        /// it - and fatal for a file transfer, because an inner Resume() clears the outer Suspend() and the
        /// poller comes straight back. YModem.Upload pumps the UI once per packet while waiting for its ACK,
        /// so those helpers really do run inside a transfer.
        ///
        /// Measured 2026-09-14 over ethernet: an ATC macro install took 56.4 s with 261 status polls
        /// injected into it and packets pacing at exactly the 210 ms poll interval - the transfer was
        /// running at one packet per poll. The same '?' -into-a-packet corruption was fixed once already in
        /// 8d1f8230; this is the flag that made the fix undoable from the outside.
        ///
        /// A nesting COUNTER would be the textbook answer and is the wrong trade here: those 13 pairs are
        /// not exception-safe, so an orphaned Suspend would leave the count above zero and kill polling for
        /// the session. A separate flag, set and cleared by the one caller that DOES have a finally, cannot
        /// be orphaned by them and cannot be cleared by them either.
        /// </remarks>
        internal static void ClaimLink()
        {
            linkBusy = true;
            Comms.com?.PurgeQueue();
        }

        /// <summary>Release the exclusive claim - see <see cref="ClaimLink"/>. Call it from a finally.</summary>
        internal static void ReleaseLink()
        {
            linkBusy = false;
            // Same reason Resume() does it: LinkMonitor.Rx() only stamps in Comms.PostTo, so a raw transfer
            // shows zero RX by construction and would be reported as a lost link the moment polling resumes.
            LinkMonitor.Reset();
        }

        internal static void Resume()
        {
            suspend = false;
            // No polls went out while suspended, so that silence is not evidence of anything - start the
            // starvation clock fresh rather than immediately tripping on a long blocking handshake.
            LinkMonitor.Reset();
        }

        public void Run()
        {
            pollTimer = new System.Timers.Timer();
            pollTimer.Elapsed += new System.Timers.ElapsedEventHandler(pollTimer_Elapsed);
            //  this.pollTimer.SynchronizingObject = this;
        }

        public bool IsEnabled { get { return pollTimer.Enabled; } }

        public void SetState(int PollInterval)
        {
            if (PollInterval != 0)
            {
                suspend = false;
                if(pollTimer.Enabled)
                    pollTimer.Stop();
                pollTimer.Interval = PollInterval;
                pollTimer.Start();
                RTCommand = GrblConstants.CMD_STATUS_REPORT_ALL;
                LinkMonitor.Reset();   // polling starts now - don't judge the link on time before it
            }
            else
                pollTimer.Stop();
        }

        void pollTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            // This runs on a ThreadPool timer thread - an unhandled exception here terminates
            // the whole process. The write path now handles a vanished device (and triggers
            // auto-reconnect), but keep a catch-all here as a last line of defence.
            try
            {
                // linkBusy as well as suspend: a raw transfer owns the port outright, and a '?' written
                // into the middle of one of its packets corrupts that packet. See ClaimLink.
                if(!suspend && !linkBusy)
                {
                    // Timed so a late status report can be attributed: a normal interval here with slow
                    // reports downstream clears the poller entirely. See PollDiag's header.
                    if (PollDiag.Enabled)
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        Comms.com.WriteByte(RTCommand);
                        PollDiag.PollSent(sw.Elapsed.TotalMilliseconds);
                    }
                    else
                        Comms.com.WriteByte(RTCommand);

                    // The write above "succeeded" - which on a half-open socket proves nothing at all.
                    // The only real evidence the link is two-way is that replies keep arriving, so check
                    // that here, on the one timer that is running whenever we expect traffic. Reported
                    // once per outage; the transport's existing Reconnector takes it from here.
                    // EventMode false = somebody is doing a raw synchronous exchange on this link and
                    // consuming replies with Comms.com.ReadByte() instead of letting them through
                    // Comms.PostTo - a YModem file transfer is the one that matters. LinkMonitor.Rx() only
                    // stamps in PostTo, so during such a transfer it sees zero RX BY CONSTRUCTION and
                    // starves on a link that is working perfectly.
                    // Not hypothetical: this tore down a tc.macro upload 10.06s after it started
                    // (2026-08-06) - NotifyLinkLost mid-YModem, socket reopened under the transfer, the
                    // controller left mid-protocol and mute until the app was restarted and the machine
                    // re-homed. A watchdog that kills the thing it is watching is worse than none.
                    // IsReconnecting first: Starved() consumes its report-once token, and burning that
                    // while a reconnect is already in flight would swallow the NEXT real outage.
                    // Widen the window for states where grblHAL legitimately stops answering. Homing is not
                    // a theory: '$H' at 15:36:44.114 on 2026-08-06 drew a single '<Home|...>' and then total
                    // silence, and the 10s window then in force declared the link lost and tore it down
                    // mid-home on a moving machine. The state is read fresh each tick rather than latched on
                    // entry, so nothing has to remember to clear it; if the link genuinely dies while homing
                    // the state stays Home and the longer backstop still reports it.
                    var state = Grbl.GrblViewModel == null ? GrblStates.Unknown : Grbl.GrblViewModel.GrblState.State;
                    bool quiet = state == GrblStates.Home || state == GrblStates.Sleep;

                    if (Comms.com.EventMode && !Comms.com.IsReconnecting &&
                         LinkMonitor.Starved(quiet ? LinkMonitor.QuietStateTimeoutMs : LinkMonitor.TimeoutMs))
                    {
                        DebugLog.Write("link", string.Format("no reply for {0}ms while polling (state {1}) - reporting the link lost",
                                                              LinkMonitor.SilentMs, state));
                        Comms.com.NotifyLinkLost();
                    }
                }

                if (RTCommand == GrblConstants.CMD_STATUS_REPORT_ALL)
                    RTCommand = GrblLegacy.ConvertRTCommand(GrblConstants.CMD_STATUS_REPORT);
            }
            catch
            {
            }
        }
    }

    public static class GrblLegacy
    {
        public static byte ConvertRTCommand(byte cmd)
        {
            if (GrblInfo.UseLegacyRTCommands) switch (cmd)
            {
                case GrblConstants.CMD_STATUS_REPORT_ALL:
                    cmd = (byte)GrblConstants.CMD_STATUS_REPORT_LEGACY[0];
                    break;

                case GrblConstants.CMD_STATUS_REPORT:
                    cmd = (byte)GrblConstants.CMD_STATUS_REPORT_LEGACY[0];
                    break;

                case GrblConstants.CMD_CYCLE_START:
                    cmd = (byte)GrblConstants.CMD_CYCLE_START_LEGACY[0];
                    break;

                case GrblConstants.CMD_FEED_HOLD:
                    cmd = (byte)GrblConstants.CMD_FEED_HOLD_LEGACY[0];
                    break;
            }

            return cmd;
        }
    }

    public static class JobTimer
    {
        private static bool paused = false;
        private static Stopwatch stopWatch = new Stopwatch();

        public static bool IsRunning { get { return stopWatch.IsRunning || paused; } }

        public static bool IsPaused { get { return paused; } }

        public static bool Pause
        {
            get
            {
                return paused;
            }
            set
            {
                if (IsRunning)
                {
                    if ((paused = value))
                        stopWatch.Stop();
                    else
                        stopWatch.Start();
                }
            }
        }

        public static string RunTime
        {
            get
            {
                return IsRunning ? string.Format("{0:00}:{1:00}:{2:00}", stopWatch.Elapsed.Hours, stopWatch.Elapsed.Minutes, stopWatch.Elapsed.Seconds)
                                 : "00:00:00";
            }
        }

        public static void Start()
        {
            paused = false;
            stopWatch.Reset();
            stopWatch.Start();
        }

        public static void Stop()
        {
            paused = false;
            stopWatch.Stop();
        }
    }
}
