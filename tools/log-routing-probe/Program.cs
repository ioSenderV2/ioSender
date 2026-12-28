/*
 * Program.cs - simulator sessions must stay out of the machine's logs. See log-routing-probe.csproj.
 * Run: dotnet run --project tools/log-routing-probe
 */

using System;
using System.IO;
using System.Linq;
using System.Threading;
using CNC.Core;

namespace LogRoutingProbe
{
    class Program
    {
        static int failures = 0;

        static void Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "log-routing-probe-" + Guid.NewGuid().ToString("N"));
            string day = DateTime.Now.DayOfWeek.ToString();
            string machine = Path.Combine(root, "logs"), sim = Path.Combine(machine, "simulator");
            Directory.CreateDirectory(root);

            try
            {
                Resources.ConfigPath = root + Path.DirectorySeparatorChar;

                // A full set of earlier machine wire logs, which simulator runs used to push out.
                Directory.CreateDirectory(Path.Combine(machine, day));
                for (int i = 0; i < 10; i++)
                    File.WriteAllText(Path.Combine(machine, day, "wire_2020-01-01_00-00-0" + i + ".log"), "old");

                DebugLog.Init(true);
                ConsoleLog.Init();
                StatusLog.Init();
                WireLog.Init(true);
                Thread.Sleep(200);
                Check("no wire log until there is traffic", Files(machine, day, "wire").Length == 10 && WireLog.LogPath == "");

                LogRouting.Route(true);
                Burst("SIM-ONE");
                Check("simulator-only session leaves machine wire logs alone",
                      Settle(() => Read(sim, day, "wire").Contains("SIM-ONE-499")) && Files(machine, day, "wire").Length == 10);

                LogRouting.Route(false);
                Burst("MACHINE-ONE");
                LogRouting.Route(true);
                Burst("SIM-TWO");
                LogRouting.Route(false);
                Burst("MACHINE-TWO");

                foreach (string log in new[] { "wire", "console", "status", "ioSender.debug" })
                {
                    Settle(() => Newest(machine, day, log).Contains("MACHINE-TWO-499"));
                    string m = Newest(machine, day, log), s = Read(sim, day, log);
                    Check(log + ": all machine lines, no simulator lines, in the machine file",
                          Lines(m, "MACHINE-ONE") == 500 && Lines(m, "MACHINE-TWO") == 500 && Lines(m, "SIM-") == 0);
                    Check(log + ": all simulator lines, no machine lines, in the simulator file",
                          Lines(s, "SIM-ONE") == 500 && Lines(s, "SIM-TWO") == 500 && Lines(s, "MACHINE-") == 0);
                    Check(log + ": one file each, resumed rather than restarted",
                          Files(sim, day, log).Length == 1 && Files(machine, day, log).Count(f => !f.Contains("_2020-")) == 1);
                    string latest = "latest_" + log.Replace("ioSender.", "") + ".log";
                    Check(log + ": each folder's latest link is its own",
                          Shared(Path.Combine(machine, latest)) == m && Shared(Path.Combine(sim, latest)) == s);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }

            foreach (string t in new[] { "127.0.0.1:23", "localhost:23900", "ws://127.0.0.1:81/", Environment.MachineName + ":23" })
                Check("local: " + t, LogRouting.IsLocalTarget(t));
            foreach (string t in new[] { "192.0.2.77:23", "ws://192.0.2.77:81/", "COM3:115200,N,8,1", "com12", "127.0.0.1", "grblhal.local:23", "", null })
                Check("not local: " + (t ?? "null"), !LogRouting.IsLocalTarget(t));

            Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : "\n" + failures + " CHECK(S) FAILED");
            Environment.Exit(failures == 0 ? 0 : 1);
        }

        static void Burst(string tag)
        {
            for (int i = 0; i < 500; i++)
            {
                string line = tag + "-" + i;
                WireLog.Rx(line);
                ConsoleLog.Write(line);
                StatusLog.Write("info", "app", line);
                DebugLog.Write("probe", line);
            }
        }

        static int Lines(string text, string tag) { return text.Split('\n').Count(l => l.Contains(tag)); }
        static string[] Files(string root, string day, string log)
        {
            string dir = Path.Combine(root, day);
            return Directory.Exists(dir) ? Directory.GetFiles(dir, log + "_*").OrderBy(f => f).ToArray() : new string[0];
        }
        static string Read(string root, string day, string log) { return string.Concat(Files(root, day, log).Select(Shared)); }
        static string Newest(string root, string day, string log) { return Shared(Files(root, day, log).LastOrDefault()); }
        static string Shared(string path)
        {
            if (path == null || !File.Exists(path))
                return "";
            using (var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                return r.ReadToEnd();
        }
        static bool Settle(Func<bool> done)
        {
            for (int i = 0; i < 200 && !done(); i++)
                Thread.Sleep(50);
            return done();
        }
        static void Check(string what, bool ok)
        {
            if (!ok)
                failures++;
            Console.WriteLine("  {0} {1}", ok ? "PASS" : "FAIL", what);
        }
    }
}
