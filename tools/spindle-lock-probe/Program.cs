/*
 * Program.cs - "Block spindle starts": which lines count as starting the spindle, and what is let through.
 * No controller, no UI. Run: dotnet run --project tools/spindle-lock-probe
 */

using System;
using CNC.Core;

namespace SpindleLockProbe
{
    class Program
    {
        static int failures = 0;

        static void Check(string what, bool ok)
        {
            if (!ok) failures++;
            Console.WriteLine("{0}  {1}", ok ? "PASS" : "FAIL", what);
        }

        static int Main()
        {
            foreach (var l in new[] { "M3", "m3", "M03", "M003", "M4", "M04S1000", "S1000M3", "S1000 M 3", "N10 G0 X1 M3", "G1X1M4F100",
                                      "(on) M3 ; go", "/M3", "M3.0", "$N0=M3S1000", "$N1 = G21 M4", "M#1", "M#<m>", "M[1+2]", "M3$1", "M3(x)M8" })
                Check("starts:      " + l, SpindleLock.Starts(l));

            foreach (var l in new[] { null, "", "M5", "M30", "M33", "M40", "M3.1", "M05", "M6 T3", "M8", "M13", "M300", "(M3)", "; M3", "(PROMPT, use M3?)",
                                      "G1 X1 (M3) Y2", "#<m3>=1", "G1 X#<m3>", "O<m3> CALL", "$F=/M3.nc", "$J=G91G21X10F500", "$$", "G53 G0 Z0", "S1000", "%", "#1=[#2 MOD 3]" })
                Check("not a start: " + (l ?? "null"), !SpindleLock.Starts(l));

            bool ticked = false;
            SpindleLock.IsConfigured = () => ticked;
            Check("setting off: M3 allowed", !SpindleLock.Blocks("M3", false) && !SpindleLock.IsActive);
            ticked = true;
            Check("setting on: M3 blocked", SpindleLock.Blocks("M3", false));
            Check("setting on: a file on the controller is blocked", SpindleLock.Blocks("$F=/job.nc", false));
            foreach (var l in new[] { "M5", "$H", "$X", "$J=G91X1F100", "S1000", "\u0085", "\u0018", "!", "?", "G0 X1", "M30" })
                Check("setting on: allowed " + (l.Length == 1 ? ((int)l[0]).ToString("X2") : l), !SpindleLock.Blocks(l, false));
            Check("spindle already on: a speed is blocked", SpindleLock.Blocks("S1000", true) && SpindleLock.Blocks("G1X1S0.5", true));
            Check("spindle already on: S0, M5 and a jog are allowed", !SpindleLock.Blocks("S0", true) && !SpindleLock.Blocks("M5S0", true) && !SpindleLock.Blocks("$J=G91X1F100", true));

            SpindleLock.OnSimulator = true;
            Check("simulator: M3 allowed", !SpindleLock.Blocks("M3", false));
            SpindleLock.OnSimulator = false;

            var model = new GrblViewModel();
            string sent = null;
            model.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(GrblViewModel.MDI)) sent = model.MDI; };
            model.ExecuteCommand("M3");
            Check("model refuses M3, and says so", string.IsNullOrEmpty(sent) && model.Message.Contains("M3"));
            model.ExecuteCommand("M5");
            Check("model still sends M5", sent == "M5");

            Console.WriteLine(failures == 0 ? "\nAll passed" : "\n" + failures + " FAILED");
            return failures;
        }
    }
}
