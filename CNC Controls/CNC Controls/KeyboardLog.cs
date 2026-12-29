/*
 * KeyboardLog.cs - part of CNC Controls library for Grbl
 *
 * Writes a [keyboard] line to the debug log each time the Windows touch keyboard or the number pad comes up
 * or goes away, with what had the focus and what was touched last - so one that came up uninvited can be
 * traced to what asked for it (Steve, 2026-12-28).
 *
 */

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CNC.Core;

namespace CNC.Controls
{
    public static class KeyboardLog
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [ComImport, Guid("5752238B-24F0-495A-82F1-2FD593056796"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFrameworkInputPane
        {
            void Advise([MarshalAs(UnmanagedType.IUnknown)] object window, [MarshalAs(UnmanagedType.IUnknown)] object handler, out int cookie);
            void AdviseWithHWND(IntPtr hwnd, [MarshalAs(UnmanagedType.IUnknown)] object handler, out int cookie);
            void Unadvise(int cookie);
            void Location(out RECT location);
        }

        private static readonly Guid FrameworkInputPane = new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72");

        private static IFrameworkInputPane pane;
        private static DispatcherTimer watch;
        private static bool shown = false;

        /// <summary>Start watching for the Windows keyboard. Does nothing unless the debug log is on.</summary>
        public static void Start()
        {
            if (watch != null || !DebugLog.Enabled)
                return;

            try
            {
                pane = (IFrameworkInputPane)Activator.CreateInstance(Type.GetTypeFromCLSID(FrameworkInputPane));
                shown = IsShown();
            }
            catch (Exception ex)    // say so: an empty log must not read as "it never came up"
            {
                DebugLog.Write("keyboard", "cannot watch for the Windows keyboard: " + ex.Message);
                return;
            }

            // Asked for rather than notified of: Windows only notifies about one window, and dialogs count too.
            watch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            watch.Tick += (s, e) =>
            {
                try
                {
                    bool now = IsShown();
                    if (now != shown)
                    {
                        shown = now;
                        Write("Windows keyboard " + (now ? "UP" : "down"));
                    }
                }
                catch (Exception ex)
                {
                    watch.Stop();
                    DebugLog.Write("keyboard", "stopped watching for the Windows keyboard: " + ex.Message);
                }
            };
            watch.Start();

            DebugLog.Write("keyboard", "watching for the Windows keyboard, now " + (shown ? "UP" : "down"));
        }

        private static bool IsShown()
        {
            RECT r;
            pane.Location(out r);
            return r.Right > r.Left && r.Bottom > r.Top;
        }

        public static void Write(string what)
        {
            if (!DebugLog.Enabled)
                return;

            var touched = TouchHoldMenu.LastTouched;
            bool active = false;
            if (Application.Current != null)
                foreach (Window w in Application.Current.Windows)
                    active |= w.IsActive;

            DebugLog.Write("keyboard", string.Format("{0} | focus: {1} | last touch: {2} | ioSender in front: {3}", what,
                                Describe(Keyboard.FocusedElement as DependencyObject),
                                touched == null ? "none" : string.Format("{0}, {1:0.0} s ago", Describe(touched), TouchHoldMenu.SinceLastTouch.TotalSeconds),
                                active ? "yes" : "no"));
        }

        // The element, then the panels it is in: "TextBox data in NumericField fld_depth in StartJobView".
        public static string Describe(DependencyObject o)
        {
            if (o == null)
                return "nothing";

            var parts = new List<string>();
            for (bool first = true; o != null && parts.Count < 4; first = false)
            {
                string name = (o as FrameworkElement)?.Name;
                if (string.IsNullOrEmpty(name))
                    name = (o as UIElement)?.Uid;
                if (first || o is UserControl || o is GroupBox || o is Window)
                    parts.Add(o.GetType().Name + (string.IsNullOrEmpty(name) ? string.Empty : " " + name));
                o = (o is Visual ? VisualTreeHelper.GetParent(o) : null) ?? LogicalTreeHelper.GetParent(o);
            }

            return string.Join(" in ", parts);
        }
    }
}
