using System;
using System.Text.RegularExpressions;

namespace CNC.Controls
{
    // Firmware-update checking for the connected grblHAL board against the SRW fork's CI builds.
    // Two boards, two repos, two flash transports:
    //   - T41U5XBB (Teensy 4.1): stevenrwood/iMXRT1062 @ srw/local-build-config, .hex asset, flashed
    //     over the HalfKay HID bootloader via the bundled teensy_loader_cli (physical button press).
    //   - RP23U5XBB (RP2350): stevenrwood/RP2040, .uf2 asset, flashed by sending $UF2 (the driver's
    //     Bootloader Entry command) and copying the .uf2 onto the RP2350 mass-storage drive that
    //     appears - no tool, no button; the board auto-resets into the new firmware.
    // Mirrors SimulatorManager's release-download pattern (public GitHub release asset, no token
    // needed for reads) - see the release published per build by each repo's firmware CI.
    public static class FirmwareUpdateManager
    {
        public const string FirmwareRepo = "stevenrwood/iMXRT1062";
        public const string RP23FirmwareRepo = "stevenrwood/RP2040";
        // Each build publishes its own immutable release (tag fw-<short-sha>) - GitHub's own "latest
        // release" resolution (excludes prereleases/drafts) picks the newest one, the same pattern
        // ioSender's own app releases already use (see MainWindow.checkForUpdates_Click). No shared,
        // overwritten-in-place tag to race or accumulate stale assets on.
        public const string ReleasePageUrl = "https://github.com/" + FirmwareRepo + "/releases/latest";
        private const string TeensyLoaderExeName = "teensy_loader_cli.exe";
        private const string TeensyMcu = "TEENSY41";   // the only board the iMXRT fork builds for (BOARD_T41U5XBB)

        // The connected controller flashes over the RP2350 UF2 bootloader rather than the Teensy
        // loader. Keyed on the $I [BOARD:...] name, NOT on "driver is RP2040": the driver builds for
        // many Pico boards, but the UF2-update path has only been exercised against the RP23U5XBB.
        public static bool IsRP23Board
        {
            get { return CNC.Core.GrblInfo.Board.IndexOf("RP23U5XBB", StringComparison.OrdinalIgnoreCase) >= 0; }
        }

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
        }

        // Query the latest published release of the given repo (public, no token) and parse out its
        // driver ref + the first asset with the given extension (".hex" for the Teensy, ".uf2" for the
        // RP23). Blocking network I/O - call from a background thread.
        public static ReleaseInfo GetLatestRelease(string repo, string assetExtension, out string error)
        {
            error = null;
            string url = "https://api.github.com/repos/" + repo + "/releases/latest";
            try
            {
                // GitHub requires TLS 1.2; .NET Framework 4.6.2 does not enable it by default.
                try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = "ioSender";
                req.Accept = "application/vnd.github+json";
                req.Timeout = req.ReadWriteTimeout = 15 * 1000;

                string json;
                using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
                using (var s = resp.GetResponseStream())
                using (var r = new System.IO.StreamReader(s))
                    json = r.ReadToEnd();

                string body = JsonStringField(json, "\"body\"");
                string driverRef = null, driverSha = null;
                var drvMatch = DriverRefPattern.Match(body ?? "");
                if (drvMatch.Success)
                {
                    driverRef = drvMatch.Groups["ref"].Value;
                    driverSha = drvMatch.Groups["sha"].Value;
                }

                string assetUrl = FindAssetUrl(json, assetExtension);
                if (assetUrl == null)
                {
                    error = "no " + assetExtension + " asset found in the latest firmware release.";
                    return null;
                }

                return new ReleaseInfo
                {
                    DriverRef = driverRef,
                    DriverSha = driverSha,
                    AssetUrl = assetUrl,
                    AssetName = System.IO.Path.GetFileName(new Uri(assetUrl).LocalPath),
                    Changelog = ExtractChangelog(body)
                };
            }
            catch (System.Net.WebException wex)
            {
                var resp = wex.Response as System.Net.HttpWebResponse;
                error = resp != null && resp.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "no published firmware release found - the firmware CI may not have run yet."
                    : "could not reach GitHub: " + wex.Message;
                return null;
            }
            catch (Exception ex) { error = ex.Message; return null; }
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
        // CopyFirmwareTools MSBuild target) - same lookup shape as SimulatorManager.FindExecutable.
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

        // Find the first "browser_download_url" ending in the given extension in a GitHub release JSON payload.
        private static string FindAssetUrl(string json, string extension)
        {
            const string key = "\"browser_download_url\"";
            int idx = json.IndexOf(key);
            while (idx >= 0)
            {
                string u = JsonStringValueAt(json, idx + key.Length);
                if (u != null && u.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return u;
                idx = json.IndexOf(key, idx + key.Length);
            }
            return null;
        }

        // Read a top-level "key": "value" string field from a flat-ish JSON blob (values assumed to contain
        // no unescaped quotes, true for our own release body/asset URLs). Minimal parsing to avoid adding a
        // JSON library dependency - same idiom as MainWindow's ParseGitHubReleaseTag.
        private static string JsonStringField(string json, string key)
        {
            int idx = json.IndexOf(key);
            if (idx < 0)
                return null;
            return JsonStringValueAt(json, idx + key.Length);
        }

        // Given a position just after a JSON key (or at/after a ':'), extract the following quoted string value.
        private static string JsonStringValueAt(string json, int afterKey)
        {
            int colon = json.IndexOf(':', afterKey);
            if (colon < 0)
                return null;
            int start = json.IndexOf('"', colon + 1);
            if (start < 0)
                return null;
            int end = start + 1;
            while (end < json.Length && json[end] != '"')
            {
                if (json[end] == '\\')
                    end++;
                end++;
            }
            if (end >= json.Length)
                return null;
            return json.Substring(start + 1, end - start - 1)
                       .Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
    }
}
