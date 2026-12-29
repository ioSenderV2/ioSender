/*
 * TouchHoldMenu.cs - part of CNC Controls library for Grbl
 *
 * Press and hold opens the right-click menu ABOVE the finger, while it is still held.
 *
 * What it replaces is Windows' own press and hold: an empty square drawn under the finger, then the menu
 * where a mouse click would put it - and on a tablet Windows drops menus to the left and down, which is
 * where the hand is, so it could not be read until the finger was lifted (Steve, 2026-12-28).
 *
 */

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CNC.Core;

namespace CNC.Controls
{
    public class TouchHoldMenu
    {
        private const double HoldMs = 500d;         // as long as Windows' own press and hold, roughly
        private const double MoveTolerance = 12d;   // a finger is never still; past this it is a drag
        private const double FingerClearance = 40d; // gap between the touch point and the menu

        private readonly FrameworkElement root;
        private readonly DispatcherTimer hold;
        private readonly Action<DependencyObject> opening;
        private DependencyObject pressed;
        private Point pressedAt;

        // Finger state is app-wide: once a menu is open the finger's events no longer come through root.
        private static bool hooked = false, fingerDown = false, swallowClicks = false;
        private static DispatcherTimer release;

        public static bool IsFingerDown { get { return fingerDown; } }

        /// <param name="root">Every ContextMenu on this element or inside it opens this way.</param>
        /// <param name="opening">Called with the element being held, just before the menu opens.</param>
        public TouchHoldMenu(FrameworkElement root, Action<DependencyObject> opening = null)
        {
            this.root = root;
            this.opening = opening;

            Stylus.SetIsPressAndHoldEnabled(root, false);   // no Windows square; inherited by everything inside

            hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldMs) };
            hold.Tick += (s, e) => { hold.Stop(); Open(); };

            root.AddHandler(Stylus.PreviewStylusDownEvent, new StylusDownEventHandler((s, e) =>
            {
                pressed = e.OriginalSource as DependencyObject;
                pressedAt = e.GetPosition(root);
                hold.Stop();
                hold.Start();
            }), true);
            root.AddHandler(Stylus.PreviewStylusMoveEvent, new StylusEventHandler((s, e) =>
            {
                if (hold.IsEnabled && (e.GetPosition(root) - pressedAt).Length > MoveTolerance)
                    hold.Stop();
            }), true);
            root.AddHandler(Stylus.PreviewStylusUpEvent, new StylusEventHandler((s, e) => hold.Stop()), true);
            root.Unloaded += (s, e) => hold.Stop();

            if (!hooked)
            {
                hooked = true;
                release = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                release.Tick += (s, e) => { release.Stop(); swallowClicks = false; };
                InputManager.Current.PreProcessInput += OnInput;
            }
        }

        // WPF turns the finger into mouse clicks as well. Lifting it after the menu has opened would land one
        // outside the menu and close it again, so those are dropped until just after the finger is up.
        private static void OnInput(object sender, PreProcessInputEventArgs e)
        {
            var input = e.StagingItem.Input;

            if (input.RoutedEvent == Stylus.PreviewStylusDownEvent)
            {
                fingerDown = true;
                swallowClicks = false;
                release.Stop();
            }
            else if (input.RoutedEvent == Stylus.PreviewStylusUpEvent)
            {
                fingerDown = false;
                if (swallowClicks)
                {
                    release.Stop();
                    release.Start();
                }
            }
            else if (swallowClicks && input is MouseButtonEventArgs && ((MouseButtonEventArgs)input).StylusDevice != null)
                e.Cancel();
        }

        private void Open()
        {
            FrameworkElement owner = null;
            for (var o = pressed; o != null; o = ParentOf(o))
            {
                owner = o as FrameworkElement;
                if (owner?.ContextMenu != null || o == root)
                    break;
            }

            if (owner?.ContextMenu == null || !ContextMenuService.GetIsEnabled(owner))
                return;

            swallowClicks = true;
            Mouse.Capture(null);    // or a held section heading would open or close when the finger lifts
            opening?.Invoke(pressed);
            OpenAbove(owner, root.TranslatePoint(pressedAt, owner));
        }

        private static void OpenAbove(FrameworkElement owner, Point at)
        {
            var menu = owner.ContextMenu;

            menu.PlacementTarget = owner;
            menu.PlacementRectangle = new Rect(at.X - FingerClearance, at.Y - FingerClearance, FingerClearance * 2d, FingerClearance * 2d);
            menu.Placement = PlacementMode.Top;     // goes below the finger by itself when there is no room above

            RoutedEventHandler closed = null;
            closed = (s, e) =>
            {
                menu.Closed -= closed;
                menu.ClearValue(ContextMenu.PlacementProperty);             // a mouse right-click still opens at the pointer
                menu.ClearValue(ContextMenu.PlacementRectangleProperty);
            };
            menu.Closed += closed;
            menu.IsOpen = true;

            if (DebugLog.Enabled)
                DebugLog.Write("touch", string.Format("hold: menu on {0} at {1:0},{2:0}, open={3}, finger down={4}",
                                                      owner.GetType().Name, at.X, at.Y, menu.IsOpen, fingerDown));
        }

        private static DependencyObject ParentOf(DependencyObject o)
        {
            return o is Visual || o is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(o)
                    : LogicalTreeHelper.GetParent(o);
        }
    }
}
