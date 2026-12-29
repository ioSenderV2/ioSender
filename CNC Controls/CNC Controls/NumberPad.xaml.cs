/*
 * NumberPad.xaml.cs - part of CNC Controls library
 *
 * Touch number entry that pops up beside the field it is for, in place of the Windows touch keyboard.
 */

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CNC.Controls
{
    public partial class NumberPad : UserControl
    {
        private const int MaxLength = 10;

        private static Popup popup;

        private readonly string current;
        private readonly Action<double> commit;
        private string entry = string.Empty;

        // What to do when a box is touched. Kept on the box so a second Attach replaces the first: every
        // NumericTextBox attaches itself, and an owner that needs its own commit (the DRO) attaches again.
        private class Options
        {
            public Func<string> Label;
            public Func<bool> AllowNegative, AllowDecimal, CanOpen;
            public Action<double> Commit;
        }

        private static readonly DependencyProperty OptionsProperty =
            DependencyProperty.RegisterAttached("Options", typeof(Options), typeof(NumberPad), new PropertyMetadata(null));

        private NumberPad(string label, string current, bool allowNegative, bool allowDecimal, Action<double> commit)
        {
            InitializeComponent();

            txtLabel.Text = label;
            if (label.Length > 5)
            {
                // A field's name does not fit beside the number the way "X" or "RPM" does.
                DockPanel.SetDock(txtLabel, Dock.Top);
                txtLabel.FontSize = 14;
            }
            btnSign.IsEnabled = allowNegative;
            btnDot.IsEnabled = allowDecimal;
            this.current = current;
            this.commit = commit;
            Update();
        }

        /// <summary>
        /// Make a touch on <paramref name="box"/> open the pad. The box is never focused by the touch: focus would
        /// raise the Windows keyboard, which covers the run strip. A real mouse still edits in place.
        /// <paramref name="canOpen"/> is asked again at Set, since a job can start while the pad is open.
        /// </summary>
        public static void Attach(TextBox box, string label, bool allowNegative, Func<bool> canOpen, Action<double> commit)
        {
            Attach(box, () => label, () => allowNegative, () => true, canOpen, commit);
        }

        public static void Attach(TextBox box, Func<string> label, Func<bool> allowNegative, Func<bool> allowDecimal, Func<bool> canOpen, Action<double> commit)
        {
            bool attached = box.GetValue(OptionsProperty) != null;
            box.SetValue(OptionsProperty, new Options { Label = label, AllowNegative = allowNegative, AllowDecimal = allowDecimal, CanOpen = canOpen, Commit = commit });
            if (attached)
                return;

            bool touched = false;

            box.PreviewTouchDown += (s, e) => touched = !box.IsKeyboardFocusWithin;

            box.PreviewMouseLeftButtonDown += (s, e) =>
            {
                touched = e.StylusDevice != null && !box.IsKeyboardFocusWithin;
                if (touched)
                    e.Handled = true;
            };

            // The mouse-down above is not enough on its own: with a pad already open its popup holds the capture
            // and takes the PREVIEW event, while the box still gets the MouseDown that follows and focuses itself.
            box.PreviewGotKeyboardFocus += (s, e) =>
            {
                if (touched)
                    e.Handled = true;
            };

            box.PreviewMouseLeftButtonUp += (s, e) =>
            {
                if (!touched)
                    return;

                touched = false;
                e.Handled = true;
                box.ReleaseMouseCapture();

                var o = (Options)box.GetValue(OptionsProperty);
                if (o.CanOpen())
                    Show(box, new NumberPad(o.Label() ?? string.Empty, box.Text, o.AllowNegative(), o.AllowDecimal(), value => { if (o.CanOpen()) o.Commit(value); }));
            };
        }

        // Above the box; WPF moves it below when there is no room. The current value is shown greyed until
        // something is typed. Only Set calls commit: Cancel, or a tap anywhere else, just closes the pad.
        private static void Show(UIElement target, NumberPad pad)
        {
            Close();

            popup = new Popup
            {
                Child = pad,
                PlacementTarget = target,
                Placement = PlacementMode.Top,
                AllowsTransparency = true,
                StaysOpen = false,
                IsOpen = true
            };
            popup.Closed += (s, e) => KeyboardLog.Write("number pad closed");
            KeyboardLog.Write("number pad opened for " + KeyboardLog.Describe(target));
        }

        private static void Close()
        {
            if (popup != null)
                popup.IsOpen = false;
            popup = null;
        }

        private bool TryGetValue(out double value)
        {
            return double.TryParse(entry, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private void Update()
        {
            double value;

            txtEntry.Text = entry == string.Empty ? current : entry;
            txtEntry.Foreground = entry == string.Empty ? Brushes.DarkGray : Brushes.Black;
            btnSet.IsEnabled = TryGetValue(out value);
        }

        private void Key_Click(object sender, RoutedEventArgs e)
        {
            var key = e.OriginalSource as Button;

            if (key == btnCancel)
                Close();
            else if (key == btnSet)
            {
                double value;
                if (TryGetValue(out value))
                {
                    Close();
                    commit(value);
                }
            }
            else
            {
                if (key == btnBack)
                    entry = entry.Length > 0 ? entry.Substring(0, entry.Length - 1) : entry;
                else if (key == btnSign)
                    entry = entry.StartsWith("-") ? entry.Substring(1) : "-" + entry;
                else if (key != null)
                {
                    string s = (string)key.Content;
                    if (entry.Length + s.Length <= MaxLength && !(s == "." && entry.Contains(".")))
                        entry += s;
                }

                Update();
            }
        }
    }
}
