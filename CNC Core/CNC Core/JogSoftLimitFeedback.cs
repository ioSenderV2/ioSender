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

using System.Globalization;
using System.Media;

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

        // Below this, a clamped move is "no move" for announcement purposes (2 microns).
        public const double NoMoveEps = 0.002d;

        private static int lastAxis = -1;
        private static int lastDir = 0;

        /// <summary>Clear the announce latch (call on jog cancel).</summary>
        public static void Reset()
        {
            lastAxis = -1;
            lastDir = 0;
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
                    Reset();
                return;
            }

            if (lastAxis == axis && lastDir == dir)
                return;   // same wall, already announced

            lastAxis = axis;
            lastDir = dir;

            string msg = string.Format(CultureInfo.InvariantCulture,
                outcome == Outcome.Refused
                    ? "Jog {0}{1} refused: {0} is at its soft limit (machine {2:0.###})"
                    : "Jog {0}{1} clamped at the {0} soft limit (machine {2:0.###})",
                GrblInfo.AxisIndexToLetter(axis), dir < 0 ? "-" : "+", boundary);

            model.ResponseLog.Add(msg);
            model.SetErrorMessage(msg);
            SystemSounds.Beep.Play();
        }

        /// <summary>
        /// Predict what grblHAL's own jog clamping ($40=1) will do with an incremental jog and
        /// report it - the firmware clamps silently, so this is the only feedback path. The move is
        /// still sent unchanged; nothing here alters motion. Continuous jogs only announce the
        /// refused case (stopping AT the limit is a continuous jog's normal ending, not noise).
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

            if (room <= NoMoveEps)
                Report(model, axis, dir, Outcome.Refused, bound);
            else if (!continuous && distance > room + NoMoveEps)
                Report(model, axis, dir, Outcome.Clamped, bound);
            else
                Report(model, axis, dir, Outcome.Free, 0d);
        }
    }
}
