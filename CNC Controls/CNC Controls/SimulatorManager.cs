using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using CNC.Core;
using Action = System.Action;

namespace CNC.Controls
{
    // The bundled grblHAL simulator: always there to connect to, and always set up like the machine.
    //
    // There is nothing for the user to build, pick or copy. Every connection to a real controller records what
    // it is (RememberMachine), and every connection to the simulator first calls Prepare, which downloads the
    // matching ready-made simulator when it is missing or a newer one is published, and writes the machine's
    // settings into its EEPROM when they have changed since last time. MachineOffsets does the same for the
    // coordinate systems and reference points.
    public static class SimulatorManager
    {
        private static Process started = null;

        // Hooks into MainWindow's connection-switch machinery for the Job tab's Run dropdown "Simulate"
        // mode (JobControl.xaml.cs) - CNC Controls cannot reference the app project directly (MainWindow
        // lives there, and the dependency runs the other way), so MainWindow registers these once at
        // startup, same pattern as AppConfig.DeviceEnumerator. SwitchToSimulatorForRun disconnects from
        // whatever's currently live and connects to the bundled simulator, returning false (and leaving the
        // connection as it found it) if the simulator isn't available; RestoreConnectionAfterSimulate
        // reconnects to whatever was live before, called once the simulated run ends (finish, error, or
        // abort - see JobControl.ResetRunModeAfterJob).
        public static Func<bool> SwitchToSimulatorForRun { get; set; }
        public static Action RestoreConnectionAfterSimulate { get; set; }

        public const string SimulatorExeName = "grblHAL_sim.exe";

        // Fixture setup file (-setup): defines the simulated spoilboard/stock/toolsetter/tool-change geometry
        // and drives the controller's G28/G30/G59.3 offsets. Kept next to the simulator exe.
        public const string SimSetupName = "sim_setup.cfg";

        // Repo holding the sim-<sig> releases (ioSender V2 org). Its build-common-sims workflow publishes every
        // combination Signature can name, and republishes them all whenever the simulator changes.
        public const string SimulatorRepo = "ioSenderCNC/Simulator";

        // grblHAL's own default NVRAM file name - the simulator uses it when started without -e.
        private const string EepromName = "EEPROM.DAT";
        private const string MachineName = "machine.txt";
        private const string StateName = "installed.txt";

        // %AppData%\ioSender\Simulator: writable without elevation under an all-users install.
        public static string SimulatorDir()
        {
            return Path.Combine(Resources.ConfigPath, "Simulator");
        }

        public static string SimulatorExePath()
        {
            return Path.Combine(SimulatorDir(), SimulatorExeName);
        }

        // True when the active connection is the bundled simulator, however it was reached.
        public static bool IsSimulatorConnection()
        {
            return CNC.Core.Comms.com != null && CNC.Core.Comms.com.IsOpen && AppConfig.Settings.Base.StartSimulator;
        }

        // True if a process matching the exe's name is running, regardless of who started it (a prior ioSender
        // session, or the user by hand). Used to decide whether a fresh launch is needed at all.
        public static bool IsProcessRunningByExe(string exePath)
        {
            try { return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)).Length > 0; }
            catch { return false; }
        }

        #region The machine to simulate

        // Record the connected real controller - the options that decide which simulator matches it, and its
        // settings - so the simulator can be set up like it later, including with the machine switched off.
        // No-op on any simulator, whatever address it was reached at.
        public static void RememberMachine()
        {
            if (AppConfig.Settings.Base.StartSimulator || !GrblInfo.IsGrblHAL || !GrblSettings.IsLoaded ||
                 string.Equals(GrblInfo.Driver, "Simulator", StringComparison.OrdinalIgnoreCase))
                return;

            var lines = new List<string>
            {
                "AXES=" + GrblInfo.NumAxes.ToString(CultureInfo.InvariantCulture),
                "ROTATION=" + (GrblInfo.RotationSupported ? "1" : "0"),
                "LATHE=" + (GrblInfo.LatheUVWModeEnabled ? "1" : "0")
            };
            lines.AddRange(GrblSettings.Settings.Where(s => s.DataType != GrblSettingDetails.DataTypes.PASSWORD)
                                                .Select(s => "$" + s.Id + "=" + s.Value));
            try
            {
                Directory.CreateDirectory(SimulatorDir());
                File.WriteAllLines(Path.Combine(SimulatorDir(), MachineName), lines);
            }
            catch (Exception ex) { DebugLog.Write("fs", "SimulatorManager: could not record the machine - " + ex.Message); }
        }

        #endregion

        #region Prepare

        // The compile symbols for a simulator, and the signature its sim-<sig> release is named by. Only options
        // that change the compiled program belong here: axis count, rotation and lathe words. The simulator's own
        // driver always has a probe, a toolsetter and a safety door, and compiles to identical code whatever
        // the E-stop, ganging and auto-square symbols say. PROBE_ENABLE is constant, kept because the names
        // of the published releases are hashes that include it. Must match the Simulator repo's
        // tools/build_common.py.
        private static string Signature(int axes, bool rotation, bool latheUvw)
        {
            var symbols = new List<string> { "N_AXIS=" + axes.ToString(CultureInfo.InvariantCulture), "PROBE_ENABLE=1" };
            if (rotation) symbols.Add("ROTATION_ENABLE=1");
            if (latheUvw) symbols.Add("LATHE_UVW_OPTION=1");
            symbols.Sort(StringComparer.Ordinal);   // canonical order -> stable signature
            return ShortHash(Encoding.UTF8.GetBytes(string.Join(" ", symbols)));
        }

        private static string ShortHash(byte[] data)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] h = sha.ComputeHash(data);
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++)
                    sb.Append(h[i].ToString("x2"));   // 12 hex chars - short but collision-safe here
                return sb.ToString();
            }
        }

        // KEY=value lines; empty when the file is missing or unreadable.
        private static Dictionary<string, string> ReadPairs(string name)
        {
            var pairs = new Dictionary<string, string>();
            try
            {
                string path = Path.Combine(SimulatorDir(), name);
                if (File.Exists(path))
                    foreach (string line in File.ReadAllLines(path))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                            pairs[line.Substring(0, eq)] = line.Substring(eq + 1);
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return pairs;
        }

        private static string Get(Dictionary<string, string> pairs, string key, string fallback)
        {
            string value;
            return pairs.TryGetValue(key, out value) ? value : fallback;
        }

        /// <summary>
        /// Make the installed simulator match the last machine ioSender was connected to: the right program, with
        /// that machine's settings. Normally there is nothing to do and it returns at once.
        /// Blocks on network and process I/O - call it off the UI thread.
        /// </summary>
        /// <param name="progress">Told what is happening, only when something has to be done.</param>
        /// <param name="problem">Why it failed, or - with a true result - what is not as it should be. Else null.</param>
        /// <returns>False when there is no simulator to start.</returns>
        public static bool Prepare(Action<string> progress, out string problem)
        {
            problem = null;

            var machine = ReadPairs(MachineName);
            var state = ReadPairs(StateName);
            string exe = SimulatorExePath(), eeprom = Path.Combine(SimulatorDir(), EepromName);

            // Never connected to a machine yet: three axes with rotation, the common router.
            int axes;
            if (!int.TryParse(Get(machine, "AXES", "3"), out axes))
                axes = 3;
            string signature = Signature(axes, Get(machine, "ROTATION", "1") == "1", Get(machine, "LATHE", "0") == "1");

            try
            {
                Directory.CreateDirectory(SimulatorDir());

                // No recorded signature: installed by an older ioSender, whose EEPROM is worth keeping.
                bool present = File.Exists(exe), known = state.ContainsKey("SIGNATURE"), matches = present && Get(state, "SIGNATURE", "") == signature;
                string today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                // A release is rebuilt under the same signature when the simulator itself changes, so look again
                // once a day - briefly, since the one that is here will do.
                if (!matches || Get(state, "CHECKED", "") != today)
                {
                    if (!matches)
                        progress("Downloading the simulator...");

                    string error;
                    byte[] bytes = DownloadReleaseBytes(signature, matches ? 4000 : 60000, out error);
                    if (bytes != null)
                    {
                        // Compared with the last download, not with the exe: a locally built one put there on
                        // purpose (build.ps1 -PreloadSim) stays until something newer is published.
                        string release = ShortHash(bytes);
                        if (!matches || Get(state, "RELEASE", "") != release)
                        {
                            StopSimulator(exe);   // a running one locks the file
                            File.WriteAllBytes(exe, bytes);
                            if (!matches && known)
                            {
                                File.Delete(eeprom);   // laid out for a different axis count or option set
                                state.Remove("SETTINGS");
                            }
                        }
                        state["SIGNATURE"] = signature;
                        state["RELEASE"] = release;
                        state["CHECKED"] = today;
                        WriteState(state);
                    }
                    else if (!present)
                    {
                        problem = "The simulator could not be downloaded: " + error;
                        return false;
                    }
                    else if (!matches)
                        problem = "Using the simulator already installed, which does not match your machine. The right one could not be downloaded: " + error;
                }

                var settings = machine.Where(kv => kv.Key.StartsWith("$")).Select(kv => kv.Key + "=" + kv.Value).ToList();
                string wanted = ShortHash(Encoding.UTF8.GetBytes(string.Join("\n", settings)));
                if (settings.Count > 0 && (!File.Exists(eeprom) || Get(state, "SETTINGS", "") != wanted))
                {
                    progress("Copying your machine's settings to the simulator...");
                    StopSimulator(exe);   // it holds the EEPROM in memory and would write its own back
                    string error;
                    if (WriteSettings(exe, eeprom, settings, out error))
                    {
                        state["SETTINGS"] = wanted;
                        WriteState(state);
                    }
                    else
                        problem = "The simulator does not have your machine's settings: " + error;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                problem = "The simulator could not be set up: " + ex.Message;
                return File.Exists(exe);
            }
        }

        private static void WriteState(Dictionary<string, string> state)
        {
            File.WriteAllLines(Path.Combine(SimulatorDir(), StateName), state.Select(kv => kv.Key + "=" + kv.Value));
        }

        // GET the sim-<sig> release (public, no login). Null, with a reason, on any failure.
        private static byte[] DownloadReleaseBytes(string sig, int timeout, out string error)
        {
            // GitHub now and then closes the connection without answering, and the same request then succeeds.
            for (int attempt = 1; ; attempt++)
            {
                bool dropped;
                byte[] bytes = TryDownloadReleaseBytes(sig, timeout, out dropped, out error);
                if (!dropped || attempt == 3)
                    return bytes;
                System.Threading.Thread.Sleep(500);
            }
        }

        private static byte[] TryDownloadReleaseBytes(string sig, int timeout, out bool dropped, out string error)
        {
            dropped = false;
            error = null;
            string url = "https://github.com/" + SimulatorRepo + "/releases/download/sim-" + sig + "/" + SimulatorExeName;
            try
            {
                try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = "ioSender";
                req.Timeout = req.ReadWriteTimeout = timeout;

                using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != System.Net.HttpStatusCode.OK)
                    {
                        error = "the release server returned " + (int)resp.StatusCode + ".";
                        return null;
                    }
                    byte[] bytes;
                    using (var src = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        src.CopyTo(ms);
                        bytes = ms.ToArray();
                    }
                    if (bytes.Length < 2 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
                    {
                        error = "the release asset was not an executable.";
                        return null;
                    }
                    return bytes;
                }
            }
            catch (System.Net.WebException wex)
            {
                var resp = wex.Response as System.Net.HttpWebResponse;
                bool missing = resp != null && resp.StatusCode == System.Net.HttpStatusCode.NotFound;
                dropped = wex.Status == System.Net.WebExceptionStatus.ConnectionClosed ||
                          wex.Status == System.Net.WebExceptionStatus.KeepAliveFailure ||
                          wex.Status == System.Net.WebExceptionStatus.ReceiveFailure;
                error = missing ? "none has been published for this machine's options (build " + sig + ")." : wex.Message;
                return null;
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        // Send "$id=value" settings to a throwaway instance of the simulator, which stores them in its EEPROM
        // file exactly as the real controller would. Settings the simulator does not have are rejected and
        // skipped. Everything else in the file - offsets, tool table - is left as it was.
        private static bool WriteSettings(string exePath, string eeprom, IList<string> settings, out string error)
        {
            error = null;
            Process sim = null;
            try
            {
                int port = FreeTcpPort();
                sim = Process.Start(new ProcessStartInfo(exePath, string.Format("-headless -e \"{0}\" -p {1}", eeprom, port))
                {
                    WorkingDirectory = Path.GetDirectoryName(exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                TcpClient client = null;
                for (int i = 0; i < 50 && client == null; i++)
                {
                    try { client = new TcpClient("127.0.0.1", port); }
                    catch (SocketException) { System.Threading.Thread.Sleep(100); }   // wait for it to start listening
                }
                if (client == null) { error = "it did not start."; return false; }

                using (client)
                using (var stream = client.GetStream())
                {
                    ReadReply(stream, 400, false);   // the startup banner
                    foreach (string setting in settings)
                    {
                        byte[] line = Encoding.ASCII.GetBytes(setting + "\r\n");
                        stream.Write(line, 0, line.Length);
                        ReadReply(stream, 1000, true);
                    }
                    System.Threading.Thread.Sleep(250);   // let the final write reach the file
                }
                return File.Exists(eeprom);
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally
            {
                try { if (sim != null && !sim.HasExited) { sim.Kill(); sim.WaitForExit(2000); } } catch { }
            }
        }

        // Discard input until a command's ok/error arrives (or, without untilAnswer, for the whole time).
        private static void ReadReply(NetworkStream stream, int ms, bool untilAnswer)
        {
            var text = new StringBuilder();
            var buf = new byte[4096];
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms)
            {
                if (!stream.DataAvailable)
                {
                    System.Threading.Thread.Sleep(2);
                    continue;
                }
                text.Append(Encoding.ASCII.GetString(buf, 0, stream.Read(buf, 0, buf.Length)));
                string all = text.ToString();
                if (untilAnswer && (all.Contains("ok\r\n") || (all.Contains("error:") && all.EndsWith("\r\n"))))
                    return;
            }
        }

        private static int FreeTcpPort()
        {
            var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        #endregion

        #region Start and stop

        public static bool StartSimulator(string path, string args, bool autoKill)
        {
            try
            {
                if (started != null && !started.HasExited)
                    return true;

                string name = Path.GetFileNameWithoutExtension(path);

                // Reap stale instances of the managed simulator before launching. Our normal cleanup
                // (KillStarted via Application.Exit / ProcessExit) does NOT run when the VS debugger is
                // stopped, so a previous debug session leaves the simulator alive - and it still holds
                // the listen port. A fresh launch then cannot bind, and the connect lands on that zombie,
                // which has already served its single client and never responds, hanging startup. Killing
                // leftover copies of our own bundled exe first guarantees a clean single instance.
                if (autoKill)
                {
                    foreach (var p in Process.GetProcessesByName(name))
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                }

                // Snapshot existing instances so we can identify the one we launch below.
                var existing = new HashSet<int>();
                foreach (var p in Process.GetProcessesByName(name))
                    existing.Add(p.Id);

                // Launch via cmd's "start" so the console window gets a useful title (the file name,
                // shown on the taskbar) and starts minimized. "start" detaches the child, so we then
                // locate it for Stop / auto-kill. Format: start "<title>" /min "<exe>" <args>
                string startArgs = string.Format("/c start \"{0}\" /min \"{1}\" {2}",
                    name, path, args);   // window/taskbar title = file name without extension
                var psi = new ProcessStartInfo("cmd.exe", startArgs)
                {
                    WorkingDirectory = Path.GetDirectoryName(path),
                    UseShellExecute = false,
                    CreateNoWindow = true   // hide the transient cmd window
                };
                Process.Start(psi); // cmd runs hidden and exits once "start" has launched the simulator

                // Find the simulator process just spawned (usually within a few hundred ms).
                started = null;
                for (int i = 0; i < 40 && started == null; i++)
                {
                    foreach (var p in Process.GetProcessesByName(name))
                        if (!existing.Contains(p.Id)) { started = p; break; }
                    if (started == null)
                        System.Threading.Thread.Sleep(50);
                }

                if (started == null)
                    return false;

                if (autoKill)
                {
                    // Attach once - remove first so repeated start/stop cycles don't stack duplicate handlers.
                    AppDomain.CurrentDomain.ProcessExit -= CurrentDomain_ProcessExit;
                    AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
                    try
                    {
                        System.Windows.Application.Current.Exit -= Current_Exit;
                        System.Windows.Application.Current.Exit += Current_Exit;
                    }
                    catch { }
                }

                return true;
            }
            catch { return false; }
        }

        private static void Current_Exit(object sender, System.Windows.ExitEventArgs e)
        {
            KillStarted();
        }

        private static void CurrentDomain_ProcessExit(object sender, EventArgs e)
        {
            KillStarted();
        }

        /// <summary>
        /// Stop the simulator so the next launch re-reads its boot-time configuration. The sim loads
        /// sim_setup.cfg (and its EEPROM) exactly once, at startup - so a geometry change written while
        /// one is running has no effect at all until it is restarted. Kills the instance we started AND
        /// any other copy of the same exe, since the one holding the listen port may be a leftover from
        /// a previous session (see StartSimulator's own reaping comment).
        /// </summary>
        public static void StopSimulator(string exePath)
        {
            KillStarted();

            try
            {
                foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
            }
            catch { }
        }

        private static void KillStarted()
        {
            try
            {
                if (started != null && !started.HasExited)
                {
                    try { started.Kill(); } catch { }
                    started = null;
                }
            }
            catch { }
        }

        #endregion
    }
}
