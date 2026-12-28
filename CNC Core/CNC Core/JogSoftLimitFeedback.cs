/*
 * JogSoftLimitFeedback.cs - part of CNC Core library
 *
 * Operator feedback when a jog runs into a soft limit. Before this, hitting a soft limit while
 * jogging was completely silent everywhere: the sender-side clamps (JogBaseControl's accumulator,
 * JogController's non-grblHAL branch) truncated or dropped the move without a word, and on grblHAL
 * with $40=1 the firmware clamps the jog target itself and reports nothing back - so the only
 * indication was "it doesn't move any more".
 *
 * One line to the console log + the status message, and the system ding, the first time a jog is
 * clamped or refused at a limit. Deduplicated per (axis, direction) so keyboard auto-repeat and
 * repeated sends while parked against the wall don't spam; the latch clears when a jog on that axis
 * goes through unclamped, or on jog cancel (each fresh press at the wall announces again).
 *
 * All callers are on the UI thread (jog buttons, keyboard handlers, gamepad D-pad via the
 * dispatcher timer) - the analog-stick jog loop runs on a background thread and deliberately does
 * NOT call in here (ResponseLog is a UI-bound collection).
 */

using System;
using System.ComponentModel;
using System.Globalization;

namespace CNC.Core
{
    public static class JogSoftLimitFeedback
    {
        public enum Outcome
        {
            Free,      // jog not limited - clears the announce latch for the axis
            Clamped,   // target truncated; motion will stop at the soft limit
            Refused    // no motion possible - already at (or within epsilon of) the limit
        }

        /// <summary>
        /// Plays the system ding. Installed by the host (CNC.Controls.UiPump.Register): SystemSounds does
        /// not exist on net8.0, where Core also has to compile. Null in a headless host - nobody to ding.
        /// </summary>
        public static System.Action Ding;

        // Below this, a clamped move is "no move" for announcement purposes (2 microns).
        public const double NoMoveEps = 0.002d;

        // How close the final position must be to the armed boundary to count as "arrived at the
        // wall" (positions report in microns; the stop lands exactly on the clamped target).
        private const double ArrivalTol = 0.01d;

        private static int lastAxis = -1;
        private static int lastDir = 0;

        // Arrival watch for a continuous jog whose clamped target IS the soft limit: announce when
        // the jog ends on its own (Jog -> Idle with the key still held) at that boundary. A release
        // sends jog-cancel first, which calls Reset() and disarms - so a normal let-go stays quiet.
        private static GrblViewModel attachedModel = null;
        private static int armedAxis = -1;
        private static int armedDir = 0;
        private static double armedBoundary = 0d;

        /// <summary>Clear the announce latch and the arrival watch (call on jog cancel).</summary>
        public static void Reset()
        {
            lastAxis = -1;
            lastDir = 0;
            armedAxis = -1;
        }

        /// <summary>
        /// Report the outcome of one jog request on one axis. Clamped/Refused logs a console line,
        /// sets the status message and plays the system ding - once per arrival at that limit.
        /// </summary>
        public static void Report(GrblViewModel model, int axis, int dir, Outcome outcome, double boundary)
        {
            if (outcome == Outcome.Free)
            {
                if (lastAxis == axis)
                {
                    lastAxis = -1;
                    lastDir = 0;
                }
                return;
            }

            Announce(model, axis, dir,
                outcome == Outcome.Refused
                    ? "Jog {0}{1} refused: {0} is at its soft limit (machine {2:0.###})"
                    : "Jog {0}{1} clamped at the {0} soft limit (machine {2:0.###})",
                boundary);
        }

        /// <summary>
        /// Watch for a continuous jog, clamped to end exactly at the soft limit, actually getting
        /// there: when the Jog state ends by itself at the boundary (operator still holding), that
        /// is "hit the wall" and is announced. Cancelled jogs disarm via Reset() before Idle lands.
        /// </summary>
        public static void Arm(GrblViewModel model, int axis, int dir, double boundary)
        {
            if (attachedModel != model)
            {
                if (attachedModel != null)
                    attachedModel.PropertyChanged -= OnModelPropertyChanged;
                attachedModel = model;
                model.PropertyChanged += OnModelPropertyChanged;
            }

            armedAxis = axis;
            armedDir = dir;
            armedBoundary = boundary;

            if (DebugLog.Enabled)
                DebugLog.Write("jog", string.Format(CultureInfo.InvariantCulture,
                    "JogSoftLimitFeedback armed: axis={0} dir={1} boundary={2:0.###}", axis, dir, boundary));
        }

        private static void OnModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (armedAxis < 0)
                return;

            // State and position arrive in the same status report; react to either event so the
            // check isn't sensitive to which property the parser raises first.
            if (e.PropertyName != nameof(GrblViewModel.GrblState) && e.PropertyName != nameof(GrblViewModel.MachinePosition))
                return;

            var model = sender as GrblViewModel;
            var state = model.GrblState.State;

            if (state == GrblStates.Jog)
                return;

            if (state == GrblStates.Idle)
            {
                if (Math.Abs(model.MachinePosition.Values[armedAxis] - armedBoundary) <= ArrivalTol)
                {
                    int axis = armedAxis, dir = armedDir;
                    double boundary = armedBoundary;
                    armedAxis = -1;
                    Announce(model, axis, dir, "Jog {0}{1} stopped at the {0} soft limit (machine {2:0.###})", boundary);
                }
                // Idle but not at the boundary: leave armed - the position event of the same report
                // may not have landed yet; Reset() on the operator's release disarms regardless.
            }
            else
                armedAxis = -1;   // alarm / hold / anything else is not an arrival
        }

        private static void Announce(GrblViewModel model, int axis, int dir, string format, double boundary)
        {
            if (lastAxis == axis && lastDir == dir)
                return;   // same wall, already announced

            lastAxis = axis;
            lastDir = dir;

            string msg = string.Format(CultureInfo.InvariantCulture, format,
                GrblInfo.AxisIndexToLetter(axis), dir < 0 ? "-" : "+", boundary);

            if (DebugLog.Enabled)
                DebugLog.Write("jog", "JogSoftLimitFeedback announce: " + msg);

            // Ding FIRST: this is information, not an error - SetErrorMessage would route it into
            // the error message box (modal, so the ding only sounded after it was dismissed).
            // A plain Message shows in the status line and stays out of dialogs.
            Ding?.Invoke();
            model.ResponseLog.Add(msg);
            model.Message = msg;
        }

        /// <summary>
        /// Predict what grblHAL's own jog clamping ($40=1) will do with an incremental jog and
        /// report it - the firmware clamps silently, so this is the only feedback path. The move is
        /// still sent unchanged; nothing here alters motion. Continuous jogs announce refused sends
        /// immediately and arm the arrival watch for the wall they are heading into.
        /// Unknown envelope (travel or pull-off not readable) stays unknown: say nothing.
        /// </summary>
        public static void PredictFirmwareClamp(GrblViewModel model, int axis, int dir, double distance, bool continuous)
        {
            if (GrblInfo.MaxTravel.Values[axis] <= 0d)
                return;

            // ReachableLimit's towardsHome maps to jog direction per frame: positive-frame machines
            // (force-set-origin, homed to the positive end) have home at 0 and travel upward.
            bool positiveFrame = GrblInfo.ForceSetOrigin && GrblInfo.HomingDirection.HasFlag(GrblInfo.AxisIndexToFlag(axis));
            double bound = GrblInfo.ReachableLimit(axis, positiveFrame ? dir < 0 : dir > 0);
            if (double.IsNaN(bound))
                return;

            double room = dir > 0 ? bound - model.MachinePosition.Values[axis]
                                  : model.MachinePosition.Values[axis] - bound;

            if (DebugLog.Enabled)
                DebugLog.Write("jog", string.Format(CultureInfo.InvariantCulture,
                    "JogSoftLimitFeedback predict: axis={0} dir={1} bound={2:0.###} room={3:0.###} distance={4:0.###} continuous={5}",
                    axis, dir, bound, room, distance, continuous));

            if (room <= NoMoveEps)
                Report(model, axis, dir, Outcome.Refused, bound);
            else if (!continuous && distance > room + NoMoveEps)
                Report(model, axis, dir, Outcome.Clamped, bound);
            else
            {
                Report(model, axis, dir, Outcome.Free, 0d);

                // A continuous jog aimed past the wall WILL end there if held - watch for arrival.
                if (continuous && distance > room + NoMoveEps)
                    Arm(model, axis, dir, bound);
            }
        }
    }
}
