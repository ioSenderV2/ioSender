/*
 * DebugLog.cs - part of Grbl Code Sender
 *
 * Lightweight, opt-in diagnostic trace log. OFF by default; turned on with the
 * "-debuglog" command-line flag (or the IOSENDER_DEBUGLOG env var) so normal runs
 * write nothing and pay next to nothing (a single bool test per call site).
 *
 * The point is to be able to drop CNC.Core.DebugLog.Write(...) anywhere - in
 * CNC.Core, CNC.Controls or the app - and get a timestamped flow trace on the next
 * flagged run, WITHOUT hand-rolling a throwaway logger and tearing it down again.
 *
 * Companion to the crash log (App.xaml.cs) and the serial-wire Console verbose log;
 * this one is for app-internal state/flow, not the wire protocol. A fresh, timestamped file is
 * created per run in a day-of-week subfolder, with "latest_debug.log" (hard-)linked in the
 * top-level logs folder - file creation, folder placement, size-based rotation and per-folder
 * retention are all handled by LogFile - the same primitive ConsoleLog and the crash logger use;
 * this class just owns the enable flag, the category filter, and line formatting.
 */

using System;
using System.Globalization;

namespace CNC.Core
{
    /// <summary>
    /// Static, thread-safe, opt-in diagnostic trace log. No-op (early bool return)
    /// when disabled. Enable once at startup via <see cref="Init"/>.
    /// </summary>
    public static class DebugLog
    {
        private static readonly object _sync = new object();
        private static SessionLog _log;
        private static System.Collections.Generic.HashSet<string> _categories; // null = all categories

        /// <summary>True when tracing is on. Callers may test this to skip building an expensive message.</summary>
        public static bool Enabled { get; private set; }

        /// <summary>Full path of the active log file, or empty when disabled.</summary>
        public static string LogPath { get { return _log?.Path ?? string.Empty; } }

        /// <summary>
        /// Turn tracing on. <paramref name="enabled"/> is normally the result of the "-debuglog" flag /
        /// IOSENDER_DEBUGLOG env test done at startup. <paramref name="categories"/> is an optional
        /// comma-separated allow-list (e.g. "settings,comms"); null/empty means log every category.
        /// Safe to call more than once (last call wins); never throws.
        /// </summary>
        public static void Init(bool enabled, string categories = null)
        {
            lock (_sync)
            {
#if DEBUG
                // Debug builds log EVERY category with no flag needed. Two reasons, and "poll" is only the
                // first: the status-report latency instrument (see PollDiag) catches a fault that only shows
                // after HOURS of uptime, so it has to be running in every ordinary development session or it
                // is never on when the symptom appears - and the same is true of every other instrument here,
                // because a development session IS the session where something unexpected happens and nobody
                // gets to re-run it with the right flag afterwards. Volume is the price; a debug build is not
                // where that is worth optimising.
                //
                // An explicit -debuglog=<cats> still narrows to exactly what it asked for (plus poll), for
                // when a specific trace would otherwise drown. Release builds are unaffected and stay opt-in,
                // so an end user's normal run still writes nothing.
                if (!enabled)
                {
                    enabled = true;
                    // ALL categories, not just "poll". This used to set categories = "poll", which reads as
                    // additive next to the comment above but is the opposite: a null filter means "everything",
                    // so replacing it with one category SUBTRACTS the other twenty. The effect was a debug build
                    // that looked like it was logging - a growing file, a [poll] line every second - while every
                    // instrument anyone actually reaches for was silently filtered out.
                    //
                    // It cost a diagnosis on 2026-09-16: a false "program does not fit" warning, whose cause is
                    // recorded by two DebugLog lines written specifically to tell a bogus box from a real one,
                    // and neither was in the file. A log that is on but empty is worse than one that is off,
                    // because it answers "did we instrument this?" with a confident no.
                    categories = null;
                }
                else if (!string.IsNullOrWhiteSpace(categories))
                    categories += ",poll";
                // enabled with no category filter already means "log everything", which includes poll.
#endif
                Enabled = enabled;
                if (!enabled)
                    return;

                if (string.IsNullOrWhiteSpace(categories))
                    _categories = null;
                else
                {
                    _categories = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in categories.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        _categories.Add(c.Trim());
                }

                // The link gate lives in CNC.Common, which cannot reference this - hand it a sink. It only
                // reports contention, i.e. the case that used to corrupt a reply silently.
                WaitFor.Log = message => Write("link", message);

                // Run-start banner so multiple runs appended to the same file stay separable.
                string ver = "?";
                try { ver = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "?"; }
                catch { }

                var log = new SessionLog("ioSender.debug", "latest_debug.log", string.Format("debug log (v{0}){1}", ver,
                    _categories == null ? "" : " categories=[" + string.Join(",", _categories) + "]"));
                if (log.Open())
                    _log = log;
                else
                    Enabled = false;
            }
        }

        /// <summary>Write to the simulator folder, or back to the machine's file - see <see cref="LogRouting"/>.</summary>
        public static void Route(bool simulator)
        {
            lock (_sync)
            {
                if (Enabled)
                    _log?.Route(simulator);
            }
        }

        /// <summary>Log a line (no category). No-op when disabled.</summary>
        public static void Write(string message)
        {
            if (!Enabled)
                return;
            Emit(null, message);
        }

        /// <summary>
        /// Log a line under a category (e.g. "settings"). No-op when disabled, or when a category
        /// allow-list is set and does not include this one.
        /// </summary>
        public static void Write(string category, string message)
        {
            if (!Enabled)
                return;
            if (_categories != null && category != null && !_categories.Contains(category))
                return;
            Emit(category, message);
        }

        private static void Emit(string category, string message)
        {
            string line = string.Format(CultureInfo.InvariantCulture, "{0}  {1}{2}\r\n",
                DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                string.IsNullOrEmpty(category) ? "" : "[" + category + "]  ",
                message);
            WriteRaw(line);
        }

        private static void WriteRaw(string text)
        {
            lock (_sync)
            {
                _log?.Write(text);
            }
        }
    }
}
