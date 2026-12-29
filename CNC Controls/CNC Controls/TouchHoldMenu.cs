/*
 * TouchHoldMenu.cs - part of CNC Controls library for Grbl
 *
 * Press and hold opens the right-click menu ABOVE the finger (or beside it), while it is still held.
 *
 * What it replaces is Windows' own press and hold: an empty square drawn under the finger, then the menu
 * where a mouse click would put it - and on a tablet Windows drops menus to the left and down, which is
 * where the hand is, so it could not be read until the finger was lifted (Steve, 2026-12-28).
 *
 * It covers the whole app from here: anything given a ContextMenu - in XAML, by a style or in code - gets it
 * by itself (see Enable). Nothing needs to be added where the menu is declared.
 *
 */

using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CNC.Core;

namespace CNC.Controls
{
    public static class TouchHoldMenu
    {
        private const double HoldMs = 500d;         // as long as Windows' own press and hold, roughly
        private const double MoveTolerance = 12d;   // a finger is never still; past this it is a drag
        private const double FingerClearance = 40d; // gap between the touch point and the menu

        private static DispatcherTimer hold, release;
        private static UIElement pressed;
        private static DateTime pressedTime;
        private static Window window;
        private static Point pressedAt, heldAt;     // in the window; on the screen, in pixels

        // Holding: from the moment the hold is recognized until just after the finger is up.
        private static bool enabled = false, fingerDown = false, holding = false;

        public static bool IsFingerDown { get { return fingerDown; } }
        public static UIElement LastTouched { get { return pressed; } }
        public static TimeSpan SinceLastTouch { get { return DateTime.UtcNow - pressedTime; } }

        /// <summary>The place being held, relative to an element. Null when the menu was not opened by a hold.</summary>
        public static Point? HeldPoint(UIElement relativeTo)
        {
            return holding ? relativeTo.PointFromScreen(heldAt) : (Point?)null;
        }

        /// <summary>Call once, before any window is created.</summary>
        public static void Enable()
        {
            if (enabled)
                return;
            enabled = true;

            // Turn Windows' press and hold off on whatever is given a menu. That is also what marks a place as
            // ours: it is inherited by everything inside, and everywhere else a hold stays Windows' business.
            foreach (var type in new[] { typeof(Control), typeof(Panel), typeof(Decorator), typeof(TextBlock), typeof(Image) })
                FrameworkElement.ContextMenuProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(null, (d, e) =>
                {
                    if (e.NewValue != null)
                        Stylus.SetIsPressAndHoldEnabled(d, false);
                }));

            hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldMs) };
            hold.Tick += (s, e) => { hold.Stop(); Open(); };
            release = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            release.Tick += (s, e) => { release.Stop(); holding = false; };

            EventManager.RegisterClassHandler(typeof(Window), Stylus.PreviewStylusDownEvent, new StylusDownEventHandler((s, e) =>
            {
                hold.Stop();
                window = (Window)s;
                pressed = ElementOf(e.OriginalSource as DependencyObject);
                pressedAt = e.GetPosition(window);
                pressedTime = DateTime.UtcNow;
                if (CanHold(pressed))
                    hold.Start();
                else if (DebugLog.Enabled)
                    DebugLog.Write("touch", string.Format("touch on {0}: no menu there, a hold is left to Windows", pressed?.GetType().Name));
            }), true);
            EventManager.RegisterClassHandler(typeof(Window), Stylus.PreviewStylusMoveEvent, new StylusEventHandler((s, e) =>
            {
                if (hold.IsEnabled && (e.GetPosition(window) - pressedAt).Length > MoveTolerance)
                    hold.Stop();
            }), true);

            // Several menus are opened by the screen they belong to, so the placing is done as any of them opens.
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, e) =>
            {
                if (holding)
                    PlaceClearOfFinger((ContextMenu)s);
            }), true);

            InputManager.Current.PreProcessInput += OnInput;
        }

        // Holding a jog button moves the machine, and the others repeat or drag for as long as they are held.
        private static bool CanHold(UIElement element)
        {
            if (element == null || Stylus.GetIsPressAndHoldEnabled(element))
                return false;

            for (DependencyObject o = element; o != null; o = ParentOf(o))
                if (o is JogButton || o is RepeatButton || o is Thumb || o is ScrollBar)
                    return false;

            return true;
        }

        // WPF turns the finger into mouse clicks as well. Lifting it after the menu has opened would land one
        // outside the menu and close it again, so those are dropped until just after the finger is up.
        private static void OnInput(object sender, PreProcessInputEventArgs e)
        {
            var input = e.StagingItem.Input;

            if (input.RoutedEvent == Stylus.PreviewStylusDownEvent)
            {
                fingerDown = true;
                holding = false;
                release.Stop();
            }
            else if (input.RoutedEvent == Stylus.PreviewStylusUpEvent)
            {
                fingerDown = false;
                hold.Stop();
                if (holding)
                {
                    release.Stop();
                    release.Start();
                }
            }
            else if (holding && input is MouseButtonEventArgs && ((MouseButtonEventArgs)input).StylusDevice != null)
                e.Cancel();
        }

        // Do what a right-click there would do.
        private static void Open()
        {
            if (!pressed.IsVisible || PresentationSource.FromVisual(window) == null)
                return;

            holding = true;
            heldAt = window.PointToScreen(pressedAt);

            if (!(Mouse.Captured is MenuBase))  // which would close the menu being held
                Mouse.Capture(null);            // or a held button or section heading would act when the finger lifts

            // The menu is about the selected row, so it must be this one.
            var row = FindParent<DataGridRow>(pressed);
            var grid = FindParent<DataGrid>(row);
            if (grid != null && !row.IsSelected && grid.SelectionUnit != DataGridSelectionUnit.Cell)
                grid.SelectedItem = row.Item;

            // Some screens open their menu from the button itself. If one took the click, it has seen to it.
            bool taken = RaiseRightButton(Mouse.PreviewMouseDownEvent);
            taken |= RaiseRightButton(Mouse.PreviewMouseUpEvent);

            if (!taken && !OpenContextMenu())
                holding = false;                // no menu here: the finger is just a finger

            if (DebugLog.Enabled)
                DebugLog.Write("touch", string.Format("hold on {0}: {1}", pressed.GetType().Name,
                                                      taken ? "taken by the screen" : holding ? "menu opened" : "no menu"));
        }

        private static bool RaiseRightButton(RoutedEvent what)
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right) { RoutedEvent = what };
            pressed.RaiseEvent(args);
            return args.Handled;
        }

        private static bool OpenContextMenu()
        {
            var owner = pressed as FrameworkElement;
            for (DependencyObject o = pressed; o != null && owner?.ContextMenu == null; o = ParentOf(o))
                owner = o as FrameworkElement;

            if (owner?.ContextMenu == null || !ContextMenuService.GetIsEnabled(owner))
                return false;

            // Screens fill in or refuse their menu in ContextMenuOpening. WPF has no public way to make its
            // arguments; .NET Framework is frozen, so the constructor is not going to move.
            var args = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs),
                            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { pressed, true }, null);
            // Raised at the element held - unless a text box is in between, which would put up its own cut and
            // paste menu instead of the one around it.
            var box = FindParent<TextBoxBase>(pressed);
            (box != null && box != owner && box.IsDescendantOf(owner) ? owner : pressed).RaiseEvent(args);
            if (args.Handled)
                return false;

            var menu = owner.ContextMenu;
            bool any = false;
            foreach (var item in menu.Items)
                any |= !(item is UIElement) || ((UIElement)item).Visibility == Visibility.Visible;
            if (!any)
                return false;

            menu.PlacementTarget = owner;
            PlaceClearOfFinger(menu);
            menu.IsOpen = true;

            return true;
        }

        private static void PlaceClearOfFinger(ContextMenu menu)
        {
            if (menu.Placement == PlacementMode.Custom)
                return;

            var target = menu.PlacementTarget;
            if (target == null || PresentationSource.FromVisual(target) == null)
                menu.PlacementTarget = target = pressed;

            var finger = heldAt;
            menu.CustomPopupPlacementCallback = (popup, targetSize, offset) => new[] { new CustomPopupPlacement(ClearOf(finger, target, popup), PopupPrimaryAxis.None) };
            menu.Placement = PlacementMode.Custom;

            RoutedEventHandler closed = null;
            closed = (s, e) =>
            {
                menu.Closed -= closed;
                menu.ClearValue(ContextMenu.PlacementProperty);             // a mouse right-click still opens at the pointer
                menu.ClearValue(ContextMenu.CustomPopupPlacementCallbackProperty);
            };
            menu.Closed += closed;
        }

        // Where the menu goes, in screen pixels from the target's top left corner. Above the finger if it fits.
        // If not, beside it and as high as the screen allows - below is where the hand is. The side is the one
        // Windows' handedness setting gives, menus drop to the left for a right-handed user, unless the finger
        // is near that edge of the screen: the open side is easier to read.
        private static Point ClearOf(Point finger, UIElement target, Size popup)
        {
            var source = PresentationSource.FromVisual(target);
            if (source == null)
                return new Point();

            Point origin = target.PointToScreen(new Point());
            double gap = FingerClearance * source.CompositionTarget.TransformToDevice.M22;
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)finger.X, (int)finger.Y)).WorkingArea;
            bool left = SystemParameters.MenuDropAlignment;
            if (left ? finger.X - screen.Left < screen.Width / 4d : screen.Right - finger.X < screen.Width / 4d)
                left = !left;
            double x, y = finger.Y - gap - popup.Height;

            if (y >= screen.Top)
            {
                x = left ? finger.X + gap - popup.Width : finger.X - gap;
                x = Math.Max(screen.Left, Math.Min(x, screen.Right - popup.Width));
            }
            else
            {
                y = screen.Top;
                if (left ? finger.X - gap - popup.Width < screen.Left : finger.X + gap + popup.Width > screen.Right)
                    left = !left;       // no room on that side
                x = left ? finger.X - gap - popup.Width : finger.X + gap;
            }

            return new Point(x - origin.X, y - origin.Y);
        }

        private static UIElement ElementOf(DependencyObject o)
        {
            while (o != null && !(o is UIElement))
                o = ParentOf(o);
            return (UIElement)o;
        }

        private static T FindParent<T>(DependencyObject o) where T : class
        {
            while (o != null && !(o is T))
                o = ParentOf(o);
            return o as T;
        }

        private static DependencyObject ParentOf(DependencyObject o)
        {
            return (o is Visual || o is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(o) : null)
                    ?? LogicalTreeHelper.GetParent(o);
        }
    }
}
