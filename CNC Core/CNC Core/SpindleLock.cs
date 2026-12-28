/*
 * SpindleLock.cs - part of CNC Core
 *
 * Refuses to start the spindle, for a machine that must not run it yet (a water cooled spindle with no
 * coolant in it, a drive that is not wired up, ...). Settings > Application > Main, "Block spindle starts".
 *
 * A command that would start it is refused where it is asked for, never stripped from a program: a job
 * that went on without its spindle would drive a stationary cutter into the work.
 *
 * What it cannot see: a file or macro stored on the controller, and anything not sent by ioSender. Files
 * on the controller are refused outright, a macro called by a program or MDI (G65, O<name> CALL, M6) is not.
 */

using System;
using System.Text.RegularExpressions;

namespace CNC.Core
{
    public static class SpindleLock
    {
        private static bool onSimulator;

        /// <summary>Is the setting ticked? Read through a hook because the app's settings live in the client.</summary>
        public static Func<bool> IsConfigured { get; set; }

        /// <summary>Set before each connection is opened. A simulator has no spindle to protect.</summary>
        public static bool OnSimulator
        {
            get { return onSimulator; }
            set { onSimulator = value; NotifyChanged(); }
        }

        public static bool IsActive { get { return !onSimulator && IsConfigured != null && IsConfigured(); } }

        /// <summary>IsActive may have changed. Can arrive on any thread.</summary>
        public static event System.Action Changed;
        public static void NotifyChanged() { Changed?.Invoke(); }

        public const string Hint = "Spindle starts are blocked in Settings > Application > Main.";

        private static readonly Regex
            comment = new Regex(@"\([^)]*\)|;.*|\s", RegexOptions.Compiled),
            name = new Regex(@"<[^>]*>", RegexOptions.Compiled),        // #<m3> and O<m3> are names, not commands
            // An M number worked out by the controller (M#1, M[..]) could be anything, so it counts.
            start = new Regex(@"M(?:0*[34](?![\d.])|0*[34]\.0*(?!\d)|[\[#])", RegexOptions.Compiled),
            speed = new Regex(@"S(?!0*\.?0*(?:[A-Z]|$))", RegexOptions.Compiled);

        private static string Bare(string line)
        {
            return string.IsNullOrEmpty(line) ? string.Empty : name.Replace(comment.Replace(line.ToUpperInvariant(), string.Empty), string.Empty);
        }

        /// <summary>Does this line of g-code start the spindle?</summary>
        public static bool Starts(string line)
        {
            if (line == null || line.IndexOfAny(mWord) < 0)      // most of a long program, cheaply
                return false;

            string s = Bare(line);
            // $N holds g-code that the controller runs when it starts up; no other $ command does.
            return (s.Length > 0 && s[0] != '$' || s.StartsWith("$N")) && start.IsMatch(s);
        }

        private static readonly char[] mWord = { 'M', 'm' };

        /// <summary>
        /// Must this typed or programmatic command be refused? Also refuses a speed for a spindle that is
        /// already switched on: at S0 it is standing still, and the speed is what would set it turning.
        /// </summary>
        public static bool Blocks(string command, bool spindleIsOn)
        {
            if (!IsActive || command == null || command.Length < 2)
                return false;

            string s = Bare(command);
            return Starts(command) || s.StartsWith(GrblConstants.CMD_SDCARD_RUN) ||
                    (spindleIsOn && s.Length > 0 && s[0] != '$' && speed.IsMatch(s));
        }
    }
}
