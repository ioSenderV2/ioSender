/*
 * JogButton.cs - part of CNC Controls library
 *
 * v0.47 / 2026-02-11 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2026, Io Engineering (Terje Io)
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CNC.Core;

namespace CNC.Controls
{
    /// <summary>Tells a jog button's owner how the press ended.</summary>
    class JogEndEventArgs : EventArgs
    {
        /// <summary>
        /// True when the finger/mouse button was lifted. False when contact was lost some other way (slid
        /// off, a dialog opened, the window lost focus): stop what is moving, but never start anything.
        /// </summary>
        public bool Released { get; private set; }

        public JogEndEventArgs(bool released) { Released = released; }
    }

    /// <summary>
    /// A press-and-hold button that moves the machine. One contact is one press: exactly one JogStart,
    /// always followed by exactly one JogEnd.
    /// </summary>
    /// <remarks>
    /// It used to raise JogStart/JogEnd for touch AND for the mouse events Windows makes up from that
    /// touch, for any mouse button. Held for about a second, a touch also produces a RIGHT button press
    /// (the press-and-hold gesture). That arrived as a second JogStart, which forgot that a continuous jog
    /// was running - so lifting the finger sent another move instead of the stop, and the axis ran to the
    /// end of its travel (2026-12-28). Losing the touch altogether raised nothing at all.
    /// </remarks>
    class JogButton : Button
    {
        // While held, how often to check that the contact is really still there. The events below are the
        // normal way a press ends; this is for the times they never come.
        private const int WatchMs = 50;
        // A finger rolls while it presses, so leaving the button only counts from this far out.
        private const double Slop = 15d;

        private TouchDevice touch;      // the finger that owns the press, null when the mouse does
        private bool held, wasActive;
        private Window window;
        private readonly DispatcherTimer watch;

        public event EventHandler JogStart;
        public event EventHandler<JogEndEventArgs> JogEnd;

        public JogButton() :base()
        {
            Width = 60;
            Height = 60;
            Focusable = false;
            Stylus.SetIsPressAndHoldEnabled(this, false);   // holding is what this button is for, not a right-click
            watch = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(WatchMs) };
            watch.Tick += (s, e) => CheckContact();
        }

        /// <summary>Is the contact that started the press still on the button? Ends the press if it is not.</summary>
        public bool CheckContact()
        {
            if (!held)
                return false;

            if (window != null && window.IsActive)
                wasActive = true;               // a touch can land before it has activated the window

            if (touch != null ? !touch.IsActive : Mouse.LeftButton != MouseButtonState.Pressed)
                End(true, "lifted (seen by the check)");
            else if (!IsEnabled || !IsVisible)
                End(false, "button disabled or hidden");
            else if (window != null && wasActive && !window.IsActive)
                End(false, "window lost focus");
            else if (!Over(touch != null ? touch.GetTouchPoint(this).Position : Mouse.GetPosition(this)))
                End(false, "slid off");

            return held;
        }

        private bool Over(Point p)
        {
            return p.X >= -Slop && p.Y >= -Slop && p.X <= ActualWidth + Slop && p.Y <= ActualHeight + Slop;
        }

        private void Begin(TouchDevice device)
        {
            if (held)       // a second finger on the same button changes nothing
                return;

            held = true;
            touch = device;
            window = Window.GetWindow(this);
            wasActive = window != null && window.IsActive;
            if (window != null)
                window.Deactivated += Window_Deactivated;
            watch.Start();

            Log("down", device != null ? "touch " + device.Id : "mouse");
            JogStart?.Invoke(this, EventArgs.Empty);
        }

        private void End(bool released, string how)
        {
            if (!held)
                return;

            held = false;
            touch = null;
            watch.Stop();
            if (window != null)
                window.Deactivated -= Window_Deactivated;
            window = null;

            Log(released ? "up" : "lost", how);
            JogEnd?.Invoke(this, new JogEndEventArgs(released));
        }

        private void Log(string what, string how)
        {
            if (DebugLog.Enabled)
                DebugLog.Write("jog", string.Format("button {0} {1}: {2}", Content, what, how));
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            End(false, "window lost focus");
        }

        protected override void OnTouchDown(TouchEventArgs e)
        {
            base.OnTouchDown(e);
            Begin(e.TouchDevice);
        }

        protected override void OnTouchUp(TouchEventArgs e)
        {
            base.OnTouchUp(e);
            if (touch != null && e.TouchDevice == touch)
                End(true, "lifted");
        }

        // Checks the position rather than ending outright: within the slop it is still a press.
        protected override void OnTouchLeave(TouchEventArgs e)
        {
            base.OnTouchLeave(e);
            if (touch != null && e.TouchDevice == touch)
                CheckContact();
        }

        // Mouse events made up from a touch are ignored - the touch itself has already been dealt with.
        private static bool IsFromTouch(MouseEventArgs e)
        {
            return e.StylusDevice != null && e.StylusDevice.TabletDevice != null && e.StylusDevice.TabletDevice.Type == TabletDeviceType.Touch;
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.ChangedButton == MouseButton.Left && !IsFromTouch(e))
                Begin(null);
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.ChangedButton == MouseButton.Left && touch == null && !IsFromTouch(e))
                End(true, "lifted");
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (touch == null)
                CheckContact();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (touch == null)
                End(Mouse.LeftButton != MouseButtonState.Pressed, "mouse capture lost");
        }
    }
}
