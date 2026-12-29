/*
 * FirmwareArchive.cs - part of CNC Controls library
 *
 * A copy of every firmware image ioSender flashes, so an earlier build can be put back. Neither source of
 * updates keeps one: a dev machine's build output is overwritten by the next build, and a download goes to
 * the temp folder.
 *
 * Kept in the config folder, Firmware\<board>\, as an image plus a .txt of the same name holding key=value
 * lines. Newest Keep per board.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CNC.Controls
{
    public static class FirmwareArchive
    {
        public const int Keep = 5;

        public class Entry
        {
            public string ImagePath;
            public string DriverRef;
            public string DriverSha;
            // $I's NVSVER for this build: the settings layout it expects. Known once it has run on the
            // board, empty until then.
            public string NvsVersion;
            public DateTime Installed;

            public string BuildText { get { return DriverRef; } }
            public string InstalledText { get { return Installed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); } }
        }

        private static string Folder(string board)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                board = board.Replace(c, '_');
            return Path.Combine(CNC.Core.Resources.ConfigPath, "Firmware", board);
        }

        /// <summary>The kept builds for a board, newest first.</summary>
        public static List<Entry> List(string board)
        {
            var list = new List<Entry>();
            if (string.IsNullOrEmpty(board) || !Directory.Exists(Folder(board)))
                return list;

            foreach (string info in Directory.GetFiles(Folder(board), "*.txt"))
            {
                try
                {
                    var values = File.ReadAllLines(info).Select(l => l.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
                                     .ToDictionary(p => p[0], p => p[1]);
                    var entry = new Entry
                    {
                        ImagePath = Path.Combine(Folder(board), values["image"]),
                        DriverRef = values["ref"],
                        DriverSha = values["sha"],
                        NvsVersion = values["nvs"],
                        Installed = DateTime.Parse(values["installed"], CultureInfo.InvariantCulture)
                    };
                    if (File.Exists(entry.ImagePath))
                        list.Add(entry);
                }
                catch (Exception ex) { CNC.Core.DebugLog.Write("fs", "FirmwareArchive: skipped " + info + " - " + ex.Message); }
            }

            return list.OrderByDescending(e => e.Installed).ToList();
        }

        /// <summary>Keep a copy of an image that has just been flashed. Never throws: the flash itself is done.</summary>
        public static void Add(string board, string driverRef, string driverSha, string imagePath)
        {
            try
            {
                Directory.CreateDirectory(Folder(board));
                byte[] image = File.ReadAllBytes(imagePath);

                // The same image again (a roll back) only moves to the top. Compared by content: two builds
                // from uncommitted changes carry the same build number.
                var entry = List(board).FirstOrDefault(e => e.DriverRef == driverRef && File.ReadAllBytes(e.ImagePath).SequenceEqual(image));
                if (entry == null)
                {
                    entry = new Entry { DriverRef = driverRef, DriverSha = driverSha, NvsVersion = string.Empty };
                    entry.ImagePath = Path.Combine(Folder(board), DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) +
                                                                  "-" + driverSha + Path.GetExtension(imagePath));
                    File.WriteAllBytes(entry.ImagePath, image);
                }
                entry.Installed = DateTime.Now;
                Write(entry);

                foreach (var old in List(board).Skip(Keep))
                {
                    File.Delete(Path.ChangeExtension(old.ImagePath, ".txt"));
                    File.Delete(old.ImagePath);
                }
            }
            catch (Exception ex) { CNC.Core.DebugLog.Write("fs", "FirmwareArchive: could not keep " + imagePath + " - " + ex.Message); }
        }

        /// <summary>Record the settings layout of the build now running, the one flashed last.</summary>
        public static void SetNvsVersion(string board, string driverSha, string nvsVersion)
        {
            try
            {
                var entry = List(board).FirstOrDefault();
                if (entry != null && entry.DriverSha == driverSha && entry.NvsVersion != nvsVersion)
                {
                    entry.NvsVersion = nvsVersion;
                    Write(entry);
                }
            }
            catch (Exception ex) { CNC.Core.DebugLog.Write("fs", "FirmwareArchive: could not record the settings layout - " + ex.Message); }
        }

        private static void Write(Entry entry)
        {
            File.WriteAllLines(Path.ChangeExtension(entry.ImagePath, ".txt"), new[]
            {
                "image=" + Path.GetFileName(entry.ImagePath),
                "ref=" + entry.DriverRef,
                "sha=" + entry.DriverSha,
                "nvs=" + entry.NvsVersion,
                "installed=" + entry.Installed.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            });
        }
    }
}
