/*
 * SessionLog.cs - part of CNC Core library
 *
 * Keeps simulator sessions out of the machine's logs. While connected to a simulator the wire, console,
 * status and debug logs go to logs\simulator, which has its own day folders, "latest_*" links and
 * retention; back on the machine they resume the file they left.
 *
 * Not tidiness: retention is a file COUNT per day folder, so simulator runs used to delete the machine's
 * logs. On 2026-12-28 five test launches removed four real wire logs and most of a live one.
 *
 * Crash logs are not routed (App.xaml.cs opens those itself) - there is one place to look for a crash.
 */

using System;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Linq;

namespace CNC.Core
{
    /// <summary>One log's machine file and simulator file, and which of them is being written.</summary>
    /// <remarks>Not thread safe: each log calls it from its own writer thread, or under its own lock.</remarks>
    public sealed class SessionLog
    {
        private readonly string baseName, latestLinkName, title, root;
        private readonly long maxBytes;
        private readonly int retentionCount;
        private LogFile machine, simulator;
        private bool onSimulator;

        public SessionLog(string baseName, string latestLinkName, string title, long maxBytes = 8 * 1024 * 1024, int retentionCount = 10)
        {
            this.baseName = baseName;
            this.latestLinkName = latestLinkName;
            this.title = title;
            this.maxBytes = maxBytes;
            this.retentionCount = retentionCount;
            // Fixed here, not when a file is opened: -configpath is applied after the logs start, and a
            // file opened later would land in a different logs folder from the ones already open.
            root = Resources.ResolveLogsDirectory();
        }

        /// <summary>Full path of the file being written, or empty if it has not been created.</summary>
        public string Path { get { return (onSimulator ? simulator : machine)?.Path ?? string.Empty; } }

        /// <summary>Create the current file if need be. False if it could not be created.</summary>
        public bool Open()
        {
            if ((onSimulator ? simulator : machine) != null)
                return true;

            var log = LogFile.Open(baseName, maxBytes, retentionCount, latestLinkName, onSimulator ? System.IO.Path.Combine(root, LogRouting.SimulatorFolder) : root);
            if (log == null)
                return false;

            if (onSimulator)
                simulator = log;
            else
                machine = log;

            log.Write(string.Format(CultureInfo.InvariantCulture, "{0}\r\n===== ioSender {1} - {2} started {3} =====\r\n",
                new string('=', 72), title, onSimulator ? "simulator session" : "run",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));

            return true;
        }

        /// <summary>Append text, creating the file on first use.</summary>
        public bool Write(string text)
        {
            return Open() && (onSimulator ? simulator : machine).Write(text);
        }

        /// <summary>Switch files. Each one is told where the log went, so neither just stops.</summary>
        public void Route(bool toSimulator)
        {
            if (toSimulator == onSimulator)
                return;

            var from = onSimulator ? simulator : machine;
            onSimulator = toSimulator;

            if (!Open())
            {
                onSimulator = !toSimulator;     // a log in the wrong folder beats no log
                return;
            }

            string at = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            from?.Write(string.Format("{0}  ===== connecting to the {1} - continues in {2} =====\r\n", at, toSimulator ? "simulator" : "machine", Path));
            if (from != null)
                Write(string.Format("{0}  ===== continued from {1} =====\r\n", at, from.Path));
        }
    }

    public static class LogRouting
    {
        public const string SimulatorFolder = "simulator";

        // Queue markers for the logs that write on a background thread: the switch has to take its turn
        // behind the lines already waiting, or the tail of one session is filed under the other.
        internal const string ToSimulator = "\0simulator";
        internal const string ToMachine = "\0machine";

        /// <summary>Send every session log to the simulator folder, or back. Call before opening the link.</summary>
        public static void Route(bool simulator)
        {
            DebugLog.Route(simulator);
            ConsoleLog.Route(simulator);
            StatusLog.Route(simulator);
            WireLog.Route(simulator);
        }

        /// <summary>
        /// Whether a connection target (host:port, ws://host:port or a serial port) is this computer. No
        /// controller lives here, so such a target is a simulator whoever started it.
        /// </summary>
        public static bool IsLocalTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                return false;

            string host = target.Trim();
            int scheme = host.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                host = host.Substring(scheme + 3);
            else if (host.IndexOf(':') < 0 || host.StartsWith("com", StringComparison.OrdinalIgnoreCase) && host.Length > 3 && char.IsDigit(host[3]))
                return false;       // serial port, possibly with ":baud,..." after it

            host = host.Split('/')[0].Split(':')[0];

            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return true;

            IPAddress address;
            if (!IPAddress.TryParse(host, out address))
                return false;
            if (IPAddress.IsLoopback(address))
                return true;

            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Any(a => a.Address.Equals(address));
            }
            catch (NetworkInformationException) { return false; }
        }
    }
}
