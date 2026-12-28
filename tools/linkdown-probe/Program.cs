/*
 * Program.cs - a move asked for while the link is down must never reach the controller.
 *
 * 2026-12-27, on the tablet: "Connection lost" at 21:41, then "Go to centre" pressed at 03:22. The Z
 * retract was written to the dead link and the XY traverse was left queued behind it. On reconnect the
 * first "ok" for ANYTHING retired the lost Z jog and sent the traverse - with Z never having moved.
 *
 * See linkdown-probe.csproj. Run: dotnet run --project tools/linkdown-probe
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using CNC.Core;

namespace LinkdownProbe
{
    class Program
    {
        const string JogZ = "$J=G53G21Z-4F4570";
        const string JogXY = "$J=G53G21X410Y-407F7600";

        static int failures = 0;

        static void Main()
        {
            Console.WriteLine("Motion requested while the link is down\n");

            var controller = new LoopbackController();
            controller.Start();

            var stream = new TelnetStream("127.0.0.1:" + controller.Port, null);
            var model = new GrblViewModel();
            var mdi = new MdiDispatcher();

            // The two lines of JobControl's property handler this depends on, verbatim in effect.
            model.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(GrblViewModel.MDI) && model.MDI.Length > 1)
                    mdi.Send(model.MDI);
                else if (e.PropertyName == nameof(GrblViewModel.IsConnectionLost) && model.IsConnectionLost)
                    mdi.Abort();
            };
            stream.ConnectionLost += model.OnConnectionLost;
            stream.Reconnected += model.OnReconnected;

            Check("connected", WaitFor(() => stream.IsOpen && controller.Connected, 5000));

            // Control: with the link up both jogs go out, in order. Without this the checks below could
            // pass because nothing is ever sent.
            model.ExecuteCommand(JogZ);
            model.ExecuteCommand(JogXY);
            Check("link up: both jogs are sent, Z first", WaitFor(() => controller.Lines().Length == 2, 2000)
                  && controller.Lines()[0] == JogZ && controller.Lines()[1] == JogXY, controller.Dump());

            // 1. Pressed AFTER the loss.
            Drop(controller, model);
            model.Message = string.Empty;
            model.ExecuteCommand(JogZ);
            model.ExecuteCommand(JogXY);
            Thread.Sleep(200);
            Check("link down: nothing is left queued", mdi.Queued == 0, "queued=" + mdi.Queued);
            Check("link down: the operator is told", !string.IsNullOrEmpty(model.Message), model.Message);
            Reconnect(controller, model, stream);
            Check("after reconnect: no stale move is sent", !controller.Lines().Any(l => l.StartsWith("$J")), controller.Dump());

            // 2. Pressed BEFORE the loss, traverse still queued behind an unanswered Z retract.
            controller.Mute = true;
            model.ExecuteCommand(JogZ);
            model.ExecuteCommand(JogXY);
            WaitFor(() => controller.Lines().Length == 1, 2000);
            Check("(setup) traverse is waiting on the retract", mdi.Queued == 1, "queued=" + mdi.Queued);
            Drop(controller, model);
            Check("loss drops the queued move", mdi.Queued == 0, "queued=" + mdi.Queued);
            Reconnect(controller, model, stream);
            Check("after reconnect: the queued move is not sent", !controller.Lines().Any(l => l.StartsWith("$J")), controller.Dump());

            // 3. The dispatcher by itself, for a caller that does not come through the model.
            Drop(controller, model);
            mdi.Send(JogZ);
            mdi.Send(JogXY);
            Thread.Sleep(200);
            Check("dispatcher alone refuses while down", mdi.Queued == 0, "queued=" + mdi.Queued);
            Reconnect(controller, model, stream);
            Check("after reconnect: dispatcher sends nothing stale", !controller.Lines().Any(l => l.StartsWith("$J")), controller.Dump());

            // The refusal must not outlive the outage.
            controller.ClearLines();
            model.ExecuteCommand(JogZ);
            model.ExecuteCommand(JogXY);
            Check("link back: jogs work again", WaitFor(() => controller.Lines().Length == 2, 2000), controller.Dump());

            stream.Close();
            controller.Stop();
            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : failures + " CHECK(S) FAILED");
            Environment.Exit(failures == 0 ? 0 : 1);
        }

        static void Drop(LoopbackController controller, GrblViewModel model)
        {
            controller.Drop();
            if (!WaitFor(() => model.IsConnectionLost, 5000))
                Check("(setup) loss detected", false);
        }

        // Come back, then do what the app's reconnect handshake does: ask something that is answered "ok".
        static void Reconnect(LoopbackController controller, GrblViewModel model, TelnetStream stream)
        {
            controller.ClearLines();
            controller.Mute = false;
            controller.Accept();
            if (!WaitFor(() => !model.IsConnectionLost && controller.Connected, 10000))
                Check("(setup) reconnected", false);
            stream.WriteCommand("$I");
            WaitFor(() => controller.Lines().Contains("$I"), 2000);
            Thread.Sleep(300);
        }

        static void Check(string what, bool ok, string detail = null)
        {
            if (!ok)
                failures++;
            Console.WriteLine("  {0} {1}{2}", ok ? "PASS" : "FAIL", what, detail == null ? "" : "   [" + detail + "]");
        }

        static bool WaitFor(Func<bool> condition, int timeoutMs)
        {
            for (int waited = 0; waited < timeoutMs; waited += 10)
            {
                if (condition())
                    return true;
                Thread.Sleep(10);
            }
            return condition();
        }
    }

    // Answers "ok" to every line and records it.
    sealed class LoopbackController
    {
        private readonly List<string> lines = new List<string>();
        private TcpListener listener;
        private volatile TcpClient client;

        public int Port { get; private set; }
        public volatile bool Mute;
        public bool Connected { get { return client != null; } }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            BeginAccept();
        }

        public void Accept()
        {
            listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            BeginAccept();
        }

        public void Drop()
        {
            listener.Stop();
            var c = client;
            client = null;
            c?.Close();
        }

        public void Stop() { Drop(); }

        private void BeginAccept()
        {
            var l = listener;
            new Thread(() =>
            {
                try
                {
                    var c = l.AcceptTcpClient();
                    client = c;
                    Serve(c);
                }
                catch { }
            }) { IsBackground = true }.Start();
        }

        private void Serve(TcpClient c)
        {
            var s = c.GetStream();
            var sb = new StringBuilder();
            int b;
            while ((b = s.ReadByte()) != -1)
            {
                if (b != '\r')
                {
                    if (b != '\n')
                        sb.Append((char)b);
                    continue;
                }
                lock (lines) lines.Add(sb.ToString());
                sb.Clear();
                if (!Mute)
                    s.Write(Encoding.ASCII.GetBytes("ok\r\n"), 0, 4);
            }
        }

        public string[] Lines() { lock (lines) return lines.ToArray(); }
        public void ClearLines() { lock (lines) lines.Clear(); }
        public string Dump() { return string.Join(" | ", Lines()); }
    }
}
