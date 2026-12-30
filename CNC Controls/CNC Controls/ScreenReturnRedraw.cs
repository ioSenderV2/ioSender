/*
 * ScreenReturnRedraw.cs - part of CNC Controls library
 *
 * Redraws a window that opened while the screen saver or the lock screen was up.
 *
 */

/*

The symptom, 2026-12-30: an E-Stop alarm raised its message box 28 minutes into a screen saver. The
operator came back to a box with a title bar and nothing in it - no text, no buttons.

The screen saver and the lock screen run on a desktop of their own. Measured with AppMessageBox behind
Ribbons.scr: a window first shown then has no picture at all (5 of 5), while one that was already open
keeps its own. When the screen saver ends Windows usually gets the picture after all, but not always
(1 of 5 stayed blank until something touched it), and the alarm box is the one it must not happen to.

So every window that loads while our desktop is not the one on screen is redrawn once it is: a changed
render mode makes WPF build a new render target and draw everything into it.

*/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CNC.Controls
{
    public static class ScreenReturnRedraw
    {
        private const int SPI_GETSCREENSAVERRUNNING = 0x72;
        private const uint DESKTOP_READOBJECTS = 0x1;
        private const int UOI_NAME = 2;
        private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfo(int action, int param, ref bool value, int winIni);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr obj, int index, System.Text.StringBuilder info, int size, out int needed);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        private static bool installed;
        private static readonly List<Window> waiting = new List<Window>();
        private static DispatcherTimer timer;

        /// <summary>Watch every window this application opens from now on. Call once, before the first is shown.</summary>
        public static void Install()
        {
            if (installed)
                return;
            installed = true;

            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                                              new RoutedEventHandler((s, e) => OnLoaded(s as Window)));
        }

        private static void OnLoaded(Window window)
        {
            if (window == null || waiting.Contains(window) || OnScreen())
                return;

            waiting.Add(window);
            window.Closed += (s, e) => waiting.Remove(window);
            CNC.Core.DebugLog.Write("ui", string.Format("\"{0}\" opened behind the screen saver or lock screen", window.Title));

            if (timer == null)
            {
                // Normal, not the default Background: a busy status poll must not hold the redraw back.
                timer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
                timer.Tick += (s, e) => OnTick();
            }
            timer.Start();
        }

        private static void OnTick()
        {
            if (waiting.Count > 0 && !OnScreen())
                return;

            timer.Stop();
            foreach (var window in waiting.ToArray())
                Redraw(window);
            waiting.Clear();
        }

        private static void Redraw(Window window)
        {
            var target = (PresentationSource.FromVisual(window) as HwndSource)?.CompositionTarget;
            if (target == null)
                return;

            CNC.Core.DebugLog.Write("ui", string.Format("\"{0}\" redrawn, the screen is back", window.Title));

            var mode = target.RenderMode;
            target.RenderMode = mode == RenderMode.SoftwareOnly ? RenderMode.Default : RenderMode.SoftwareOnly;
            Repaint(window);

            // Back to the mode it had, once the first redraw is on screen - which draws it all a second time.
            var back = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            back.Tick += (s, e) =>
            {
                back.Stop();
                if (PresentationSource.FromVisual(window) == null)
                    return;     // closed meanwhile
                target.RenderMode = mode;
                Repaint(window);
            };
            back.Start();
        }

        private static void Repaint(Window window)
        {
            (window.Content as UIElement)?.InvalidateVisual();
            SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, 0, 0, 0, 0,
                         SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        /// <summary>False while the screen saver, the lock screen or a Windows security prompt has the screen.</summary>
        private static bool OnScreen()
        {
            bool saver = false;
            if (SystemParametersInfo(SPI_GETSCREENSAVERRUNNING, 0, ref saver, 0) && saver)
                return false;

            IntPtr input = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (input == IntPtr.Zero)
                return false;   // the lock screen's desktop refuses us
            try
            {
                return DesktopName(input) == DesktopName(GetThreadDesktop(GetCurrentThreadId()));
            }
            finally
            {
                CloseDesktop(input);
            }
        }

        private static string DesktopName(IntPtr desktop)
        {
            var name = new System.Text.StringBuilder(256);
            int needed;
            return GetUserObjectInformation(desktop, UOI_NAME, name, name.Capacity * 2, out needed) ? name.ToString() : string.Empty;
        }
    }
}
