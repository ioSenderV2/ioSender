using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CNC.Controls
{
    // Firmware-update checking for the connected grblHAL board against the SRW fork's CI builds.
    // Two boards, two repos, two flash transports:
    //   - T41U5XBB (Teensy 4.1): ioSenderV2/iMXRT1062 @ srw/local-build-config, .hex asset, flashed
    //     over the HalfKay HID bootloader via the bundled teensy_loader_cli (physical button press).
    //   - RP23U5XBB (RP2350): ioSenderV2/RP2040, .uf2 asset, flashed by sending $UF2 (the driver's
    //     Bootloader Entry command) and copying the .uf2 onto the RP2350 mass-storage drive that
    //     appears - no tool, no button; the board auto-resets into the new firmware.
    // Mirrors SimulatorManager's release-download pattern (public GitHub release asset, no token
    // needed for reads) - see the release published per build by each repo's firmware CI.
    public static class FirmwareUpdateManager
    {
        public const string FirmwareRepo = "ioSenderV2/iMXRT1062";
        public const string RP23FirmwareRepo = "ioSenderV2/RP2040";
        // Each build publishes its own immutable release (tag fw-<short-sha>), so there is no shared,
        // overwritten-in-place tag to race or accumulate stale assets on.
        private const string TeensyLoaderExeName = "teensy_loader_cli.exe";
        private const string TeensyMcu = "TEENSY41";   // the only board the iMXRT fork builds for (BOARD_T41U5XBB)

        // The connected controller flashes over the RP2350 UF2 bootloader rather than the Teensy
        // loader. Keyed on the $I [BOARD:...] name, NOT on "driver is RP2040": the driver builds for
        // many Pico boards, but the UF2-update path has only been exercised against the RP23U5XBB.
        public static bool IsRP23Board
        {
            get { return CNC.Core.GrblInfo.Board.IndexOf("RP23U5XBB", StringComparison.OrdinalIgnoreCase) >= 0; }
        }

        // True when this ioSender is a local dev build (BuildInfo.Version == "dev" - set from
        // MainWindow, which owns BuildInfo). A dev build checks the LOCAL firmware repo's build
        // output for the RP23 instead of GitHub releases: on the dev machine the fresh build IS the
        // update, same reasoning as the app's own CheckForUpdatesDevBuild. An installed release
        // binary keeps the GitHub releases path.
        public static bool IsDevHost { get; set; }

        // Beta and dev copies of ioSender are offered pre-release firmware as well; a released copy sees
        // full releases only. Set from MainWindow alongside IsDevHost.
        public static bool IncludePrereleases { get; set; }

        // This ioSender's own version, set from MainWindow. Betas and dev copies of 3.0 count as 3.0.
        public static string SenderVersion { get; set; } = string.Empty;

        /// <summary>Is this ioSender new enough for firmware that asks for minVersion? Yes when either is unknown.</summary>
        public static bool SenderIsNewEnough(string minVersion)
        {
            var need = LeadingVersion.Match(minVersion ?? string.Empty);
            var have = LeadingVersion.Match(SenderVersion);
            return !need.Success || !have.Success || new Version(have.Value) >= new Version(need.Value);
        }

        /// <summary>
        /// May firmware built for the machine offered go on a board running firmware for the machine running?
        /// False, with why, when both are known and differ: it would replace the board's own options (axes,
        /// inputs, spindle, network) with somebody else's. True with a caution when only one is known.
        /// Neither being known is firmware from before the name existed, and says nothing.
        /// </summary>
        public static bool MachineMatches(string running, string offered, out string text)
        {
            text = null;
            bool haveRunning = !string.IsNullOrEmpty(running), haveOffered = !string.IsNullOrEmpty(offered);

            if (haveRunning && haveOffered)
            {
                if (string.Equals(running, offered, StringComparison.OrdinalIgnoreCase))
                    return true;
                text = string.Format("It is built for the machine \"{0}\", and this controller runs firmware built for \"{1}\". " +
                                     "Installing it would replace the board and options you chose with those of the other machine.", offered, running);
                return false;
            }

            if (haveOffered)
                text = string.Format("It is built for the machine \"{0}\". The firmware on this controller does not say which machine it " +
                                     "is for. Go on only if this is that machine.", offered);
            else if (haveRunning)
                text = string.Format("It does not say which machine it is built for. This controller runs firmware for \"{0}\". " +
                                     "Go on only if you know that build is for the same machine.", running);
            return true;
        }

        private static readonly Regex LeadingVersion = new Regex(@"^\d+\.\d+", RegexOptions.Compiled);

        // Where the dev machine's RP2040 driver repo drops its build. Solo-user constant, same
        // spirit as the repo names above; when the file doesn't exist the check falls back to
        // GitHub releases, so this costs nothing on a machine without the repo.
        public const string RP23LocalUf2Path = @"C:\github\RP2040\build\grblHAL.uf2";

        public class ReleaseInfo
        {
            // "<branch>@<short-sha>" parsed from the release body, e.g. "srw/local-build-config@abc1234" -
            // same format as GrblInfo.DriverRef, so the two compare directly.
            public string DriverRef;
            public string DriverSha;
            public string AssetUrl;
            public string AssetName;
            // Everything in the release body AFTER the "drv:..." line (the "Changes since the last
            // published build:" list firmware.yml's "Compute changelog" step generates) - null/empty for
            // an older release published before that step existed, or a first-ever release with nothing
            // to diff against.
            public string Changelog;
            // AssetUrl is a local file path (a dev machine's own build output), not a download URL -
            // flashing uses it directly, no download. See GetLocalUf2Info.
            public bool LocalFile;
            public bool Prerelease;
            // The oldest ioSender it works with, null when it does not say.
            public string MinSender;
            // The machine file it was built from, null when it does not say.
            public string Machine;
            // When the commit it was built from was made, not when it was published: publishing an old
            // build today does not make it the newest.
            public DateTime Created;
        }

        // Inspect a locally built .uf2 and pull its drv:<branch>@<sha> build stamp out of the image,
        // so a dev build of ioSender can compare the repo's fresh firmware against the board without
        // any GitHub release existing. The stamp is the same string the firmware prints in $I's
        // [BUILD:...] line (gen_build_stamp.cmake bakes it into the binary), so it is IN the image -
        // but a UF2 is 512-byte blocks each carrying its payload length, and a string can straddle
        // two blocks' payloads, so the blocks are reassembled into the flat image before searching
        // rather than scanning the container bytes raw.
        public static ReleaseInfo GetLocalUf2Info(string path, out string error)
        {
            error = null;
            try
            {
                byte[] raw = System.IO.File.ReadAllBytes(path);
                var img = new System.IO.MemoryStream();
                for (int off = 0; off + 512 <= raw.Length; off += 512)
                {
                    if (BitConverter.ToUInt32(raw, off) != 0x0A324655u        // "UF2\n"
                     || BitConverter.ToUInt32(raw, off + 4) != 0x9E5D5157u)
                        continue;
                    int payload = BitConverter.ToInt32(raw, off + 16);
                    if (payload < 1 || payload > 476)
                        continue;
                    img.Write(raw, off + 32, payload);
                }
                if (img.Length == 0)
                {
                    error = System.IO.Path.GetFileName(path) + " has no valid UF2 blocks - not a UF2 image.";
                    return null;
                }

                // Lossy ASCII view is fine: the stamp is plain ASCII, and the regex's \S tokens stop
                // at the real space that follows the sha in the image's "...drv:x@sha grbl:..." text.
                string text = System.Text.Encoding.ASCII.GetString(img.ToArray());
                var m = StampPattern.Match(text);
                if (!m.Success)
                {
                    error = "no drv: build stamp found inside " + System.IO.Path.GetFileName(path) +
                            " - built before the build-stamp generator existed?";
                    return null;
                }

                return new ReleaseInfo
                {
                    DriverRef = m.Groups["ref"].Value,
                    DriverSha = m.Groups["sha"].Value,
                    MinSender = m.Groups["ios"].Success ? m.Groups["ios"].Value : null,
                    Machine = m.Groups["mch"].Success ? m.Groups["mch"].Value : null,
                    AssetUrl = path,
                    AssetName = System.IO.Path.GetFileName(path),
                    Changelog = "Local build output, written " +
                                System.IO.File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm") + ".",
                    LocalFile = true
                };
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        // The newest release this copy of ioSender may offer. Null with an error when there is none.
        public static ReleaseInfo GetLatestRelease(string repo, string assetExtension, out string error)
        {
            var releases = GetReleases(repo, assetExtension, out error);
            if (releases.Count == 0 && error == null)
                error = "no published firmware release found - the firmware CI may not have run yet.";
            return releases.FirstOrDefault();
        }

        // Every release this copy of ioSender may offer, newest build first: those with a driver ref in the
        // body and an asset of the given extension (".hex" for the Teensy, ".uf2" for the RP23). Empty with
        // an error when GitHub could not be read. Blocking network I/O - call from a background thread.
        public static List<ReleaseInfo> GetReleases(string repo, string assetExtension, out string error)
        {
            error = null;
            try
            {
                // GitHub requires TLS 1.2; .NET Framework 4.6.2 does not enable it by default.
                try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("https://api.github.com/repos/" + repo + "/releases?per_page=30");
                req.Method = "GET";
                req.UserAgent = "ioSender";
                req.Accept = "application/vnd.github+json";
                req.Timeout = req.ReadWriteTimeout = 15 * 1000;

                using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                using (var stream = resp.GetResponseStream())
                using (var reader = new System.IO.StreamReader(stream))
                    return ParseReleases(reader.ReadToEnd(), assetExtension, IncludePrereleases);
            }
            catch (System.Net.WebException ex) { error = "could not reach GitHub: " + ex.Message; }
            catch (Exception ex) { error = ex.Message; }

            return new List<ReleaseInfo>();
        }

        public static List<ReleaseInfo> ParseReleases(string json, string assetExtension, bool includePrereleases)
        {
            var list = new List<ReleaseInfo>();
            using (var doc = JsonDocument.Parse(json))
                foreach (var release in doc.RootElement.EnumerateArray())
                {
                    bool prerelease = release.GetProperty("prerelease").GetBoolean();
                    if (release.GetProperty("draft").GetBoolean() || (prerelease && !includePrereleases))
                        continue;

                    string body = release.GetProperty("body").GetString();
                    var drv = DriverRefPattern.Match(body ?? "");
                    var minSender = MinSenderPattern.Match(body ?? "");
                    var machine = MachinePattern.Match(body ?? "");
                    string url = release.GetProperty("assets").EnumerateArray()
                                        .Select(a => a.GetProperty("browser_download_url").GetString())
                                        .FirstOrDefault(u => u.EndsWith(assetExtension, StringComparison.OrdinalIgnoreCase));
                    if (!drv.Success || url == null)
                        continue;

                    list.Add(new ReleaseInfo
                    {
                        DriverRef = drv.Groups["ref"].Value,
                        DriverSha = drv.Groups["sha"].Value,
                        AssetUrl = url,
                        AssetName = System.IO.Path.GetFileName(new Uri(url).LocalPath),
                        MinSender = minSender.Success ? minSender.Groups[1].Value : null,
                        Machine = machine.Success ? machine.Groups[1].Value : null,
                        Changelog = ExtractChangelog(body),
                        Prerelease = prerelease,
                        Created = release.GetProperty("created_at").GetDateTime().ToLocalTime()
                    });
                }
            return list.OrderByDescending(r => r.Created).ToList();
        }

        // GET the firmware asset bytes (public, no token). Blocking network I/O - call from a background thread.
        public static byte[] DownloadAsset(string url, out string error)
        {
            error = null;
            try
            {
                try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = "ioSender";
                req.Timeout = req.ReadWriteTimeout = 2 * 60 * 1000;

                using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                using (var src = resp.GetResponseStream())
                using (var ms = new System.IO.MemoryStream())
                {
                    src.CopyTo(ms);
                    byte[] bytes = ms.ToArray();
                    if (bytes.Length < 10)
                    {
                        error = "the downloaded file was empty or too small.";
                        return null;
                    }
                    return bytes;
                }
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        // Locate the bundled teensy_loader_cli.exe (see tools\teensy_loader_cli\build.ps1 and the
        // CopyFirmwareTools MSBuild target).
        public static string FindTeensyLoaderCli()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var c in new[] {
                System.IO.Path.Combine(baseDir, "firmware-tools", TeensyLoaderExeName),
                System.IO.Path.Combine(baseDir, TeensyLoaderExeName)
            })
            {
                if (System.IO.File.Exists(c))
                    return c;
            }
            return null;
        }

        // Flash a .hex file to the board via teensy_loader_cli. -w waits for the HalfKay bootloader to
        // appear and uploads as soon as it does; -v is verbose (captured into the returned log either
        // way). NOTE: upstream teensy_loader_cli does NOT implement -s (soft/auto reboot) on Windows -
        // confirmed via its own "Soft reboot is not implemented for Win32" message - so on this platform
        // the board must be rebooted into the bootloader by pressing its physical RESET/PROGRAM button;
        // the caller's confirmation prompt must tell the user this. waitSeconds should give them time to
        // walk over and press it. Blocking - call from a background thread.
        public static bool FlashHex(string exePath, string hexPath, int waitSeconds, out string log, out string error)
        {
            log = string.Empty;
            error = null;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--mcu=" + TeensyMcu + " -w -v \"" + hexPath + "\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using (var p = new System.Diagnostics.Process { StartInfo = psi })
                {
                    var sb = new System.Text.StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(waitSeconds * 1000))
                    {
                        try { p.Kill(); } catch { }
                        log = sb.ToString();
                        error = "teensy_loader_cli did not finish within " + waitSeconds + " seconds - " +
                                "was the board's RESET/PROGRAM button pressed?";
                        return false;
                    }

                    log = sb.ToString();
                    if (p.ExitCode != 0)
                    {
                        error = "teensy_loader_cli exited with code " + p.ExitCode + ".";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // Flash a .uf2 to an RP2350 board that has been rebooted into its ROM UF2 bootloader (the caller
        // sends $UF2 and closes the connection first). The bootloader enumerates as a removable USB drive
        // whose root holds INFO_UF2.TXT; copying a .uf2 there programs the flash, and the board resets
        // into the new firmware the moment the last block lands. That reset severs the file handle, so an
        // I/O error at the TAIL of the copy with the drive gone is the normal success signature, not a
        // failure - the drive VANISHING is the real "flash accepted" signal, and it is what this returns
        // on. A drive still present after the copy means the bootloader did not accept the image.
        // USB-only: the ROM bootloader is a USB device, so the board's USB cable must be on this PC
        // regardless of how the g-code session was connected. Blocking - call from a background thread.
        public static bool FlashUf2(string uf2Path, int waitSeconds, out string log, out string error)
        {
            var sb = new System.Text.StringBuilder();
            error = null;

            try
            {
                // 1 - wait for the bootloader drive to enumerate ($UF2 was just sent; re-enumeration
                // typically takes a second or two).
                string root = null;
                var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
                while (root == null && DateTime.UtcNow < deadline)
                {
                    root = FindUf2Drive();
                    if (root == null)
                        System.Threading.Thread.Sleep(500);
                }
                if (root == null)
                {
                    log = sb.ToString();
                    error = "no UF2 bootloader drive appeared within " + waitSeconds + " seconds - " +
                            "is the board's USB cable connected to this PC?";
                    return false;
                }
                sb.AppendLine("UF2 bootloader drive found at " + root);

                // 2 - copy the image. Plain buffered copy; the board resets as the final block is
                // written, so trap the severed-handle error and let the drive-vanish check below decide.
                string dest = System.IO.Path.Combine(root, System.IO.Path.GetFileName(uf2Path));
                try
                {
                    System.IO.File.Copy(uf2Path, dest, true);
                    sb.AppendLine("Copied " + System.IO.Path.GetFileName(uf2Path));
                }
                catch (System.IO.IOException ioex)
                {
                    sb.AppendLine("Copy ended with: " + ioex.Message + " (expected if the board reset mid-write)");
                }

                // 3 - the drive disappearing is the flash-accepted signal (the bootloader resets into
                // the new firmware). Give it a generous window; a drive still sitting there afterward
                // means the image was not accepted.
                var vanishDeadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < vanishDeadline)
                {
                    if (FindUf2Drive() == null)
                    {
                        sb.AppendLine("Bootloader drive gone - board is rebooting into the new firmware.");
                        log = sb.ToString();
                        return true;
                    }
                    System.Threading.Thread.Sleep(500);
                }

                log = sb.ToString();
                error = "the bootloader drive is still present after the copy - the image was not accepted.";
                return false;
            }
            catch (Exception ex)
            {
                log = sb.ToString();
                error = ex.Message;
                return false;
            }
        }

        // MainWindow's side of a flash, registered at startup (CNC Controls cannot reference it). The first
        // sends the given command, or none for null, and closes the connection; the second connects to the
        // target again and returns true once it is up. Both on the UI thread.
        public static Action<string> DisconnectForFlash { get; set; }
        public static Func<string, bool> Reconnect { get; set; }

        /// <summary>Wait for the board to come back on a connection target (COMx:..., host:port, ws://...).</summary>
        public static bool WaitForController(string target, int timeoutMs)
        {
            bool ws = target.StartsWith("ws://", StringComparison.OrdinalIgnoreCase);
            string[] part = (ws ? target.Substring(5) : target).Split(':');
            bool serial = !ws && target.StartsWith("com", StringComparison.OrdinalIgnoreCase);
            int port;
            if (part.Length < 2 || !int.TryParse(part[1].TrimEnd('/'), out port))
                port = ws ? 80 : 23;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                if (serial)
                {
                    if (Array.Exists(System.IO.Ports.SerialPort.GetPortNames(), n => n.Equals(part[0], StringComparison.OrdinalIgnoreCase)))
                    {
                        System.Threading.Thread.Sleep(2000);   // the port shows up before the firmware is ready
                        return true;
                    }
                }
                else if (ws ? ProbeTcp(part[0], port, 1500) : ProbeGrblTelnet(part[0], port, 1500))
                {
                    System.Threading.Thread.Sleep(500);        // let the board drop the probe's session
                    return true;
                }
                System.Threading.Thread.Sleep(500);
            }
            return false;
        }

        private static bool ProbeTcp(string host, int port, int timeoutMs)
        {
            try
            {
                using (var client = new System.Net.Sockets.TcpClient())
                    return client.ConnectAsync(host, port).Wait(timeoutMs) && client.Connected;
            }
            catch { return false; }
        }

        /// <summary>
        /// Is there a grblHAL on host:port that actually TALKS - not merely something that accepts a socket?
        /// </summary>
        /// <remarks>
        /// This used to be a TCP reachability check: connect, and if the handshake completed call it good.
        /// That is not the question being asked. The caller is about to THROW AWAY A WORKING SERIAL LINK on
        /// the strength of this answer, so the bar has to be "the controller responds", not "a port is open".
        ///
        /// 2026-09-15: during a network fault the controller had an IP and something completed the TCP
        /// handshake on 23, but nothing answered g-code. The migration duly dropped serial, connected to a
        /// mute socket, and the connect handshake's $I went unanswered five times - which raises the
        /// "could not read capabilities" prompt, whose "stay connected" option sends $C. That is how the
        /// machine ended up in CHECK MODE after a network outage.
        ///
        /// So: send '?' and require a status report back. '?' is a realtime command answered from the
        /// controller's own input handler rather than the g-code queue, so it replies even on a machine
        /// that is running, held or alarmed - there is no state in which a live grblHAL stays silent to it.
        /// A report is anything between '&lt;' and '&gt;', which is cheap to recognise and impossible to
        /// fake by a port merely being open.
        /// </remarks>
        public static bool ProbeGrblTelnet(string host, int port, int timeoutMs)
        {
            try
            {
                using (var client = new System.Net.Sockets.TcpClient())
                {
                    var ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                        return false;
                    client.EndConnect(ar);
                    if (!client.Connected)
                        return false;

                    var stream = client.GetStream();
                    stream.WriteByte(0x3F);   // '?' - realtime status request
                    stream.Flush();

                    var buf = new byte[256];
                    var sb = new System.Text.StringBuilder();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < timeoutMs)
                    {
                        if (!stream.DataAvailable)
                        {
                            System.Threading.Thread.Sleep(20);
                            continue;
                        }
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n <= 0)
                            break;
                        sb.Append(System.Text.Encoding.ASCII.GetString(buf, 0, n));
                        string seen = sb.ToString();
                        int lt = seen.IndexOf('<');
                        if (lt >= 0 && seen.IndexOf('>', lt) > lt)
                            return true;   // a real status report - this is a grblHAL and it is listening
                    }
                    return false;   // accepted the socket and said nothing: NOT worth losing serial for
                }
            }
            catch
            {
                return false;
            }
        }

        // The RP2350 ROM bootloader's mass-storage drive: a ready removable drive with INFO_UF2.TXT in
        // its root. Checked per call (no caching) - enumeration state is exactly what's being polled.
        private static string FindUf2Drive()
        {
            try
            {
                foreach (var d in System.IO.DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType == System.IO.DriveType.Removable && d.IsReady
                             && System.IO.File.Exists(System.IO.Path.Combine(d.RootDirectory.FullName, "INFO_UF2.TXT")))
                            return d.RootDirectory.FullName;
                    }
                    catch { }   // a drive mid-enumeration can throw on IsReady/root access - skip it this poll
                }
            }
            catch { }
            return null;
        }

        // "drv:<branch>@<short-sha>" - the driver-ref token firmware.yml stamps as the first line of the
        // release body (also mirrored into the firmware's own [BUILD:...] line via touch_build_stamp.py,
        // so GrblInfo.DriverRef/DriverSha use the identical shape and compare directly against this).
        private static readonly Regex DriverRefPattern =
            new Regex(@"drv:(?<ref>\S*@(?<sha>[0-9a-fA-F]{4,40}))", RegexOptions.Compiled);

        // The whole stamp as it sits in an image, where ios: and then mch: follow drv: and grbl: when they are there.
        private static readonly Regex StampPattern =
            new Regex(@"drv:(?<ref>\S*@(?<sha>[0-9a-fA-F]{4,40}))( grbl:\S+ ios:(?<ios>\d+\.\d+)( mch:(?<mch>[A-Za-z0-9._-]+))?)?", RegexOptions.Compiled);

        // The same things in a release body, on the lines after drv:.
        private static readonly Regex MinSenderPattern = new Regex(@"Needs ioSender (\d+\.\d+)", RegexOptions.Compiled);
        private static readonly Regex MachinePattern =
            new Regex(@"^Built for machine ([A-Za-z0-9._-]*[A-Za-z0-9_-])", RegexOptions.Multiline | RegexOptions.Compiled);

        // Everything after the "drv:..." line (and any blank line right after it) is the changelog
        // firmware.yml's "Compute changelog" step wrote. RegexOptions.Singleline so "." spans newlines,
        // letting the changelog capture run to the end of the body in one match.
        private static readonly Regex ChangelogPattern =
            new Regex(@"drv:\S+[ \t]*\r?\n[ \t]*\r?\n?(?<changelog>.*)", RegexOptions.Singleline | RegexOptions.Compiled);

        // Returns null if there's nothing beyond the drv: line (older release, or nothing to diff against).
        private static string ExtractChangelog(string body)
        {
            if (string.IsNullOrEmpty(body))
                return null;
            var m = ChangelogPattern.Match(body);
            if (!m.Success)
                return null;
            string changelog = m.Groups["changelog"].Value.Trim();
            return changelog.Length > 0 ? changelog : null;
        }
    }
}
