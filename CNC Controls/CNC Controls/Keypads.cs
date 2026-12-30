/*
 * Keypads.cs - part of CNC Controls library
 *
 * A second, cheap keyboard - a $20 Bluetooth or USB number pad - used as a box of buttons. Its keys are
 * NOT the keys Windows says they are: the pad's Esc is a button with whatever name and job the operator
 * gave it, and the main keyboard's Esc is untouched. Imported in KeypadImportDialog, assigned in Key
 * Mappings by pressing them, run from here.
 *
 * ---- What a pad really sends (measured 2026-12-29 on a 34-key Bluetooth pad) ----
 *
 *   - One press is several codes. Every key is wrapped in Num Lock presses, the navigation keys in a fake
 *     Shift as well, and "=" is typed as Alt+61. So a key is identified by the SEQUENCE of its key-downs
 *     (Code), with Num Lock and the fake shift left out.
 *   - The "00" key types 0 twice, 10 ms apart - far faster than a finger. So "0" is known only once that
 *     moment has passed (AgainMs), on a pad that has such a key.
 *   - Search and Calculator are not keyboard keys but consumer-control reports ("h:..." codes).
 *   - The same physical pad is several devices to Windows. DeviceId strips what differs between them.
 *
 * ---- Taking a key without Windows acting on it ----
 *
 *   - Ordinary keys: raw input names the device and arrives before the key message, so a key that is ours
 *     is remembered here and its message dropped in ThreadFilterMessage. That works per DEVICE.
 *   - Print Screen and the like: RIDEV_NOHOTKEYS (RemoteDevices).
 *   - Search, Calculator: only a low-level hook stops these, and Windows does not call a hook in a process
 *     that also reads raw keyboard input - so KeyBlocker runs as a second, tiny ioSender process.
 *     It cannot tell devices apart, so it blocks that key from every keyboard - only while an ioSender
 *     window is in front, and only for keys actually in use.
 *
 * Nothing works while ioSender is in the background, on purpose: a bumped key must not move the machine
 * while the operator is looking at something else.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Xml.Serialization;
using CNC.Core;

namespace CNC.Controls
{
    /// <summary>One key of an imported keypad.</summary>
    public class KeypadKey
    {
        /// <summary>What the key sends, as an identity: scan codes in order ("38+4D+4F"), "e" for an extended
        /// one, or "h:" and the bytes of a special key's report.</summary>
        [XmlAttribute] public string Code { get; set; }
        /// <summary>The operator's name for it.</summary>
        [XmlAttribute] public string Label { get; set; }
        /// <summary>What Windows would call it. For display only.</summary>
        [XmlAttribute] public string Sends { get; set; }
        /// <summary>The Windows key a special key turns into, which KeyBlocker has to stop. 0 = none.</summary>
        [XmlAttribute] public int Vk { get; set; }
        /// <summary>What it does - see Keypads.Run. Empty = nothing, and the key types normally.</summary>
        [XmlAttribute] public string Action { get; set; }

        [XmlIgnore] public bool IsAssigned { get { return !string.IsNullOrEmpty(Action); } }
        public KeypadKey Clone() { return (KeypadKey)MemberwiseClone(); }
    }

    public class Keypad
    {
        [XmlAttribute] public string Id { get; set; }
        [XmlAttribute] public string Name { get; set; }
        public List<KeypadKey> Keys { get; set; } = new List<KeypadKey>();
    }

    /// <summary>A key press seen by the import window: a whole key, already merged.</summary>
    public class KeypadPress
    {
        public string DeviceId;
        public string DevicePath;
        public string Code;
        public string Sends;
        public string Suggested;
    }

    public static class Keypads
    {
        private static List<Keypad> items = new List<Keypad>();

        /// <summary>The imported pads. The "Keypads" section of App.config.</summary>
        public static List<Keypad> Items
        {
            get { return items; }
            set { items = value ?? new List<Keypad>(); }
        }

        /// <summary>Show a view by its Tab.* id - supplied by the main window, which owns the views.</summary>
        public static Func<string, bool> ShowView;

        /// <summary>Set by Key Mappings while it is on screen: a pad key finds or sets a binding there instead
        /// of running its function.</summary>
        public static Action<Keypad, KeypadKey> PressIntercept;

        /// <summary>Set by the import window: gets every finished key press, from any device.</summary>
        public static Action<KeypadPress> Capture;
        /// <summary>The device the import window has settled on; null while it waits for the first press.</summary>
        public static string CaptureDevice;
        /// <summary>The Windows key KeyBlocker stopped for the last special key, while capturing.</summary>
        public static Action<int> CaptureBlocked;

        // ---- what a key is ---------------------------------------------------------------------------

        /// <summary>The same physical pad shows up as several devices (Col01, Col03...). This is what they share.</summary>
        public static string DeviceId(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "?")
                return null;
            var parts = path.Split('#');
            if (parts.Length < 3)
                return null;
            return Regex.Replace(parts[1], @"&(MI_|Col)[0-9A-F]+", string.Empty, RegexOptions.IgnoreCase).ToUpperInvariant();
        }

        private static string KeyCode(int scan, bool ext, int vk)
        {
            return scan == 0 ? "v" + vk.ToString("X2") : scan.ToString("X2") + (ext ? "e" : string.Empty);
        }

        // Num Lock wraps other keys, and FF / extended 2A,36 is the padding the keyboard protocol puts round
        // the navigation keys. Neither says which key was pressed.
        private static bool IsNoise(int scan, bool ext, int vk)
        {
            return vk == 0xFF || scan == 0x45 || (ext && (scan == 0x2A || scan == 0x36));
        }

        private static readonly Dictionary<string, string> scanNames = new Dictionary<string, string>
        {
            { "37e", "Print Screen" }, { "52e", "Insert" }, { "47e", "Home" }, { "49e", "Page Up" }, { "53e", "Delete" },
            { "4Fe", "End" }, { "51e", "Page Down" }, { "4Be", "Left" }, { "50e", "Down" }, { "4De", "Right" }, { "48e", "Up" },
            { "01", "Esc" }, { "0F", "Tab" }, { "0E", "Backspace" }, { "1C", "Enter" }, { "1Ce", "Enter" }, { "39", "Space" },
            { "35e", "/" }, { "37", "*" }, { "4A", "-" }, { "4E", "+" }, { "53", "." },
            { "52", "0" }, { "4F", "1" }, { "50", "2" }, { "51", "3" }, { "4B", "4" }, { "4C", "5" }, { "4D", "6" },
            { "47", "7" }, { "48", "8" }, { "49", "9" }, { "3A", "Caps Lock" }, { "46", "Scroll Lock" },
            { "2A", "Shift" }, { "36", "Right Shift" }, { "1D", "Ctrl" }, { "1De", "Right Ctrl" }, { "38", "Alt" }, { "38e", "Right Alt" },
            { "5Be", "Windows" }, { "5Ce", "Windows" }, { "5De", "Menu" }
        };

        private static readonly Dictionary<int, string> usageNames = new Dictionary<int, string>
        {
            { 0x221, "Search" }, { 0x192, "Calculator" }, { 0x18A, "Mail" }, { 0x223, "Web home" }, { 0x194, "My computer" },
            { 0x183, "Media player" }, { 0xE9, "Volume up" }, { 0xEA, "Volume down" }, { 0xE2, "Mute" }, { 0xCD, "Play/Pause" },
            { 0xB5, "Next track" }, { 0xB6, "Previous track" }, { 0xB7, "Stop media" }, { 0x224, "Web back" }, { 0x225, "Web forward" },
            { 0x227, "Refresh" }, { 0x22A, "Favorites" }, { 0x6F, "Brightness up" }, { 0x70, "Brightness down" }
        };

        private static string NameOf(string code, int vk)
        {
            string n;
            if (scanNames.TryGetValue(code, out n))
                return n;

            // A symbol typed as Alt and its number on the keypad.
            var parts = code.Split('+');
            if (parts.Length > 1 && parts[0] == "38")
            {
                string digits = string.Concat(parts.Skip(1).Select(p => scanNames.TryGetValue(p, out n) && n.Length == 1 && char.IsDigit(n[0]) ? n : "?"));
                int ch;
                if (int.TryParse(digits, out ch) && ch > 32 && ch < 127)
                    return ((char)ch).ToString();
            }
            if (parts.Length > 1 && parts.All(p => p == parts[0]) && scanNames.TryGetValue(parts[0], out n))
                return n.Length == 1 ? string.Concat(parts.Select(p => n)) : n + " x" + parts.Length;
            if (parts.Length > 1)
                return string.Join(" + ", parts.Select(p => scanNames.TryGetValue(p, out n) ? n : p));

            var key = System.Windows.Input.KeyInterop.KeyFromVirtualKey(vk);
            return key == System.Windows.Input.Key.None ? "Key " + code : ShortcutKey.ToDisplayString(key, System.Windows.Input.ModifierKeys.None);
        }

        // ---- the raw events, from RemoteDevices --------------------------------------------------------

        private class Expected { public int Scan; public bool Ext, Up; public double At; }

        private static readonly List<Expected> expected = new List<Expected>();
        private static readonly HashSet<string> down = new HashSet<string>();
        private static readonly HashSet<string> taken = new HashSet<string>();   // downs whose message was dropped: drop the up too
        private static readonly List<string> sequence = new List<string>();
        private static string sequenceDevice, sequencePath;
        private static KeypadKey waiting;            // a whole key that is also the start of a longer one
        private static Keypad waitingPad;
        private static double upAt;
        private const double AgainMs = 40d;
        private static DispatcherTimer againTimer;
        private static double quietAfter = double.NegativeInfinity;
        private static int lastVk;
        private static string lastReport;

        public static bool InUse { get { return Capture != null || PressIntercept != null && items.Count > 0 || items.Any(p => p.Keys.Any(k => k.IsAssigned)); } }

        /// <summary>Print Screen opens the Snipping Tool through a hotkey, which has to be off for the pad to have it.</summary>
        public static bool BlockHotkeys
        {
            get { return Capture != null || items.Any(p => p.Keys.Any(k => k.IsAssigned && k.Code == "37e")); }
        }

        // Everything is up. Nearly always that is the end of the key - unless it is about to type itself again.
        private static void AllUp(double at)
        {
            upAt = at;
            if (againTimer == null)
            {
                againTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AgainMs + 5d) };
                againTimer.Tick += (s, e) => Settle(double.PositiveInfinity);
            }
            againTimer.Stop();
            againTimer.Start();
        }

        // The key that just ended really has ended: report it.
        private static void Settle(double at)
        {
            if (down.Count > 0 || sequence.Count == 0 || at - upAt < AgainMs)
                return;

            againTimer?.Stop();
            string whole = string.Join("+", sequence);
            string id = sequenceDevice, path = sequencePath;
            var key = waiting;
            var pad = waitingPad;
            sequence.Clear();
            waiting = null;

            if (Capture != null)
            {
                quietAfter = upAt + StrayMs;
                Captured(id, path, whole, NameOf(whole, lastVk));
            }
            else if (key != null)
                Fire(pad, key);
        }

        private static void Forget()
        {
            againTimer?.Stop();
            down.Clear();
            taken.Clear();
            sequence.Clear();
            waiting = null;
            sequenceDevice = null;
            quietAfter = double.NegativeInfinity;
        }

        internal static void OnKeyboard(string path, int scan, bool ext, int vk, bool up, double at)
        {
            if (!InUse)
                return;

            string id = DeviceId(path);
            if (id == null)
                return;

            var pad = items.FirstOrDefault(p => p.Id == id);
            bool capturing = Capture != null;
            if (!capturing && pad == null)
                return;
            if (capturing && CaptureDevice != null && CaptureDevice != id)
                return;                       // another keyboard: it types as usual, so a name can be typed on it

            if (!windowIsActive())
            {
                Forget();
                return;
            }

            if (sequenceDevice != id)
            {
                Forget();
                sequenceDevice = id;
                sequencePath = path;
            }
            Settle(at);

            // Num Lock is let through when running (the pad presses it twice, so nothing changes).
            if (IsNoise(scan, ext, vk))
            {
                if (capturing)
                    Expect(scan, ext, up, at);
                return;
            }

            string code = KeyCode(scan, ext, vk);
            if (capturing)
            {
                Expect(scan, ext, up, at);
                CaptureKey(id, path, code, vk, up, at);
                return;
            }

            if (up)
            {
                down.Remove(code);
                if (taken.Remove(code))
                    Expect(scan, ext, true, at);
                if (down.Count == 0)
                {
                    if (waiting != null)
                        AllUp(at);
                    else
                        sequence.Clear();
                }
                return;
            }

            if (!down.Add(code))              // held: one press, not a stream of them
            {
                if (taken.Contains(code))
                    Expect(scan, ext, false, at);
                return;
            }

            if (down.Count == 1 && sequence.Count > 0 && sequence[0] != code)
            {
                // Another key inside the moment the last one was still waiting out.
                if (waiting != null)
                    Fire(waitingPad, waiting);
                waiting = null;
                sequence.Clear();
            }

            sequence.Add(code);
            var hits = Match(pad, string.Join("+", sequence));
            if (hits.Count == 0 && sequence.Count > 1)
            {
                // A second key pressed before the first was let go.
                sequence.Clear();
                sequence.Add(code);
                hits = Match(pad, code);
            }

            string now = string.Join("+", sequence);
            var exact = hits.FirstOrDefault(k => k.Code == now);

            // An unassigned 0 goes on typing even when 00 is assigned.
            if (PressIntercept != null ? hits.Count > 0 : exact != null ? exact.IsAssigned : hits.Any(k => k.IsAssigned))
            {
                taken.Add(code);
                Expect(scan, ext, false, at);
            }

            waiting = null;
            if (exact != null)
            {
                if (hits.Count > 1)
                {
                    waiting = exact;
                    waitingPad = pad;
                }
                else
                    Fire(pad, exact);
            }
        }

        private static List<KeypadKey> Match(Keypad pad, string code)
        {
            return pad.Keys.Where(k => k.Code == code || k.Code != null && k.Code.StartsWith(code + "+", StringComparison.Ordinal)).ToList();
        }

        // While importing, a key is known once everything is up again. The pad sometimes adds a stray Shift and
        // Ctrl right behind a key, so a little quiet is required before the next one counts.
        private const double StrayMs = 120d;

        private static void CaptureKey(string id, string path, string code, int vk, bool up, double at)
        {
            if (up)
            {
                down.Remove(code);
                if (down.Count > 0 || sequence.Count == 0)
                    return;
                AllUp(at);
                return;
            }

            if (sequence.Count > 0 && down.Count == 0 && code != sequence[0])
            {
                quietAfter = upAt + StrayMs;
                string ended = string.Join("+", sequence);
                sequence.Clear();
                Captured(id, path, ended, NameOf(ended, lastVk));
            }

            if (sequence.Count == 0 && at < quietAfter)
            {
                quietAfter = at + StrayMs;
                return;
            }

            if (down.Add(code))
            {
                // The next key before this one was let go. Only a key that starts with Shift, Ctrl, Alt or
                // Windows is really several codes.
                if (down.Count > 1 && !modifiers.Contains(sequence[0]))
                {
                    string first = string.Join("+", sequence);
                    sequence.Clear();
                    Captured(id, path, first, NameOf(first, lastVk));
                }
                lastVk = vk;
                sequence.Add(code);
            }
        }

        private static readonly HashSet<string> modifiers = new HashSet<string> { "2A", "36", "1D", "1De", "38", "38e", "5Be", "5Ce" };

        private static void Captured(string id, string path, string code, string name)
        {
            CaptureDevice = id;
            var press = new KeypadPress { DeviceId = id, DevicePath = path, Code = code, Sends = name, Suggested = name };
            Later(() => { var c = Capture; if (c != null) c(press); });
        }

        internal static void OnReport(string path, byte[] report, double at)
        {
            if (!InUse || report.Length < 2)
                return;

            string id = DeviceId(path);
            if (id == null || Capture != null && CaptureDevice != null && CaptureDevice != id)
                return;

            Settle(at);
            var pad = items.FirstOrDefault(p => p.Id == id);
            if (Capture == null && pad == null)
                return;

            if (report.Skip(1).All(b => b == 0))
            {
                lastReport = null;
                return;
            }

            string code = "h:" + string.Join(" ", report.Select(b => b.ToString("X2")));
            if (code == lastReport || !windowIsActive())
                return;
            lastReport = code;

            if (Capture != null)
            {
                string name;
                int usage = report.Length >= 3 ? report[1] | report[2] << 8 : report[1];
                if (!usageNames.TryGetValue(usage, out name))
                    name = "Special key " + usage.ToString("X");
                Captured(id, path, code, name);
                return;
            }

            var key = pad.Keys.FirstOrDefault(k => k.Code == code);
            if (key != null)
                Fire(pad, key);
        }

        internal static void OnBlocked(int vk, bool up)
        {
            if (!up && CaptureBlocked != null)
                Later(() => { var c = CaptureBlocked; if (c != null) c(vk); });
        }

        private static void Later(System.Action action)
        {
            Application.Current?.Dispatcher.BeginInvoke(action);
        }

        // ---- dropping the key message --------------------------------------------------------------------

        private const int WM_INPUT = 0x00FF;
        private const int PM_REMOVE = 1;
        private const double ExpectedMs = 500d;
        private static bool filtering, importing;

        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, int min, int max, int remove);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);

        // A WPF window of ours, not merely our process: a file dialog has its own message loop, which the filter
        // below does not see, and a pad key there should type.
        private static Func<bool> windowIsActive = OurWindowIsActive;   // replaced by the replay test

        private static bool OurWindowIsActive()
        {
            var h = GetForegroundWindow();
            return h != IntPtr.Zero && HwndSource.FromHwnd(h) != null;
        }

        private static void Expect(int scan, bool ext, bool up, double at)
        {
            expected.Add(new Expected { Scan = scan, Ext = ext, Up = up, At = at });
        }

        private static bool TakeExpected(int scan, bool ext, bool up)
        {
            double now = RemoteDevices.ElapsedMs;
            // Num Lock and right Shift are "extended" in the key message but not in the raw event (measured).
            expected.RemoveAll(e => now - e.At > ExpectedMs);
            int i = expected.FindIndex(e => e.Scan == scan && e.Up == up && (e.Ext == ext || scan == 0x45 || scan == 0x36));
            if (i < 0)
                return false;
            expected.RemoveAt(i);
            return true;
        }

        private static void FilterMessage(ref MSG msg, ref bool handled)
        {
            // WM_KEYDOWN, WM_KEYUP, WM_SYSKEYDOWN, WM_SYSKEYUP
            if (handled || msg.message != 0x100 && msg.message != 0x101 && msg.message != 0x104 && msg.message != 0x105)
                return;

            long l = msg.lParam.ToInt64();
            int scan = (int)(l >> 16 & 0xFF);
            bool ext = (l >> 24 & 1) != 0, up = (msg.message & 1) != 0;

            if (!TakeExpected(scan, ext, up))
            {
                // The raw event normally comes first. If it is still in the queue, read it now rather than let a
                // pad's arrow key through to jog the machine.
                MSG raw;
                while (PeekMessage(out raw, IntPtr.Zero, WM_INPUT, WM_INPUT, PM_REMOVE))
                    DispatchMessage(ref raw);
                if (!TakeExpected(scan, ext, up))
                    return;
            }
            handled = true;
        }

        /// <summary>Make the machinery match what is imported and assigned. Call after any change; idempotent.</summary>
        public static void Update()
        {
            bool on = InUse;
            if (on != filtering)
            {
                filtering = on;
                if (on)
                    ComponentDispatcher.ThreadFilterMessage += FilterMessage;
                else
                    ComponentDispatcher.ThreadFilterMessage -= FilterMessage;
                Forget();
                expected.Clear();
            }
            if (importing != (Capture != null))
            {
                importing = Capture != null;
                Forget();
            }
            RemoteDevices.SetKeypads(on, BlockHotkeys);

            IEnumerable<int> block =
                Capture != null ? Enumerable.Range(0xA6, 0xB7 - 0xA6 + 1)
                : items.SelectMany(p => p.Keys).Where(k => k.Vk != 0 && (k.IsAssigned || PressIntercept != null)).Select(k => k.Vk);
            KeyBlocker.Want(on ? block.Distinct().OrderBy(v => v).ToArray() : new int[0]);
        }

        // ---- doing it ------------------------------------------------------------------------------------

        public const string MacroPrefix = "Macro:";

        private static void Fire(Keypad pad, KeypadKey key)
        {
            Later(() =>
            {
                var intercept = PressIntercept;
                if (intercept != null)
                {
                    intercept(pad, key);
                    return;
                }
                if (!key.IsAssigned)
                    return;

                string refused;
                try { refused = Run(key.Action); }
                catch (Exception ex) { refused = ex.Message; }

                DebugLog.Write("keypad", string.Format("{0}: {1} -> {2}{3}", pad.Name, key.Label, key.Action, refused == null ? string.Empty : "  REFUSED: " + refused));
                if (refused != null && Grbl.GrblViewModel != null)
                    Grbl.GrblViewModel.Message = string.Format("{0}: {1}", key.Label, refused);
            });
        }

        /// <summary>Run an action by its Key Mappings identity. Null when it ran, otherwise why it did not.</summary>
        private static string Run(string action)
        {
            var model = Grbl.GrblViewModel;
            if (model == null)
                return "not ready yet.";

            if (action.StartsWith(MacroPrefix, StringComparison.Ordinal))
            {
                int id;
                var macro = int.TryParse(action.Substring(MacroPrefix.Length), out id) ? AppConfig.Settings.Macros?.FirstOrDefault(m => m.Id == id) : null;
                if (macro == null)
                    return "that macro no longer exists.";
                if (model.IsJobRunning)
                    return "macros can't run during a job.";
                if (MacroProcessor.Run(model, macro.Name, macro.Code, macro.ConfirmOnExecute))
                    AppConfig.Settings.RecordMacroRun(macro.Id);
                return null;
            }

            if (action.StartsWith("Tab.", StringComparison.Ordinal))
                return ShowView != null && ShowView(action) ? null : "that view isn't available.";

            if (ActionKeyBinder.CanInvoke(action))
                return ActionKeyBinder.Invoke(action) ? null : "not available right now.";

            var keyboard = model.Keyboard as KeypressHandler;
            return keyboard == null ? "not ready yet." : keyboard.InvokeBinding(action, IsUsable);
        }

        // Something tied to a view (Start job, Start probe) runs only while that view is on screen and no dialog
        // is in front of it - the same reach its keyboard shortcut has.
        private static bool IsUsable(FrameworkElement view)
        {
            if (view == null || !view.IsVisible)
                return false;
            var window = Window.GetWindow(view);
            return window != null && IsWindowEnabled(new WindowInteropHelper(window).Handle);
        }

        /// <summary>The pad keys that do this, for display ("Numpad: Home").</summary>
        public static string KeysFor(string action)
        {
            if (string.IsNullOrEmpty(action))
                return null;
            var keys = items.SelectMany(p => p.Keys.Where(k => k.Action == action).Select(k => p.Name + ": " + k.Label)).ToList();
            return keys.Count == 0 ? null : string.Join(", ", keys);
        }

        public static void ClearAction(string action)
        {
            foreach (var k in items.SelectMany(p => p.Keys).Where(k => k.Action == action))
                k.Action = null;
        }
    }

    /// <summary>
    /// The second process that stops Windows acting on a special key. Started as "ioSender.exe -keyblocker ..."
    /// and handled in App's static constructor, before any of the application exists. It ends with ioSender.
    /// </summary>
    public static class KeyBlocker
    {
        public const string Argument = "-keyblocker";

        private delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, int min, int max);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);

        /// <summary>Posted to the main window for each key stopped: wParam the key, lParam 1 when released.</summary>
        public static readonly int Message = RegisterWindowMessage("ioSender.KeyBlocker");

        private static Process process;
        private static string running = string.Empty;

        /// <summary>Block exactly these Windows keys; none ends the second process.</summary>
        public static void Want(int[] keys)
        {
            string want = string.Join(",", keys);
            bool alive = false;
            try { alive = process != null && !process.HasExited; } catch { }
            if (want == running && (alive || want.Length == 0))
                return;

            IntPtr owner = Application.Current?.MainWindow == null ? IntPtr.Zero : new WindowInteropHelper(Application.Current.MainWindow).Handle;
            if (want.Length > 0 && owner == IntPtr.Zero)
                return;      // too early; Update is called again once the window is up

            if (alive)
                try { process.Kill(); } catch { }
            process = null;
            running = want;
            if (want.Length == 0)
                return;

            try
            {
                process = Process.Start(new ProcessStartInfo
                {
                    FileName = Process.GetCurrentProcess().MainModule.FileName,
                    Arguments = string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3}", Argument, Process.GetCurrentProcess().Id, owner.ToInt64(), want),
                    UseShellExecute = false
                });
                DebugLog.Write("keypad", "key blocker started for " + want);
            }
            catch (Exception ex)
            {
                running = string.Empty;
                DebugLog.Write("keypad", "key blocker did NOT start: " + ex.Message);
            }
        }

        /// <summary>The second process's whole life. Returns false when this is an ordinary launch.</summary>
        public static bool RunIfAsked(string[] args)
        {
            if (args.Length < 5 || args[1] != Argument)
                return false;

            int pid = int.Parse(args[2], CultureInfo.InvariantCulture);
            var owner = new IntPtr(long.Parse(args[3], CultureInfo.InvariantCulture));
            var keys = new HashSet<int>(args[4].Split(',').Select(k => int.Parse(k, CultureInfo.InvariantCulture)));

            Process parent;
            try { parent = Process.GetProcessById(pid); }
            catch { return true; }
            new System.Threading.Thread(() =>
            {
                try { parent.WaitForExit(); } catch { }
                Environment.Exit(0);
            }) { IsBackground = true }.Start();

            IntPtr hook = IntPtr.Zero;
            HookProc proc = (code, w, l) =>
            {
                if (code >= 0)
                {
                    int vk = Marshal.ReadInt32(l), front;
                    if (keys.Contains(vk) && GetWindowThreadProcessId(GetForegroundWindow(), out front) != 0 && front == pid)
                    {
                        PostMessage(owner, Message, new IntPtr(vk), new IntPtr((Marshal.ReadInt32(l, 8) & 0x80) != 0 ? 1 : 0));
                        return new IntPtr(1);
                    }
                }
                return CallNextHookEx(hook, code, w, l);
            };
            hook = SetWindowsHookEx(13, proc, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                return true;

            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
            GC.KeepAlive(proc);
            return true;
        }
    }
}
