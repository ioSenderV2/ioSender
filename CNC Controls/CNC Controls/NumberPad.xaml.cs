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

        private NumberPad(string label, string current, bool allowNegative, Action<double> commit)
        {
            InitializeComponent();

            txtLabel.Text = label;
            btnSign.IsEnabled = allowNegative;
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

                if (canOpen())
                    Show(box, label, box.Text, allowNegative, value => { if (canOpen()) commit(value); });
            };
        }

        // Above the box; WPF moves it below when there is no room. The current value is shown greyed until
        // something is typed. Only Set calls commit: Cancel, or a tap anywhere else, just closes the pad.
        private static void Show(UIElement target, string label, string current, bool allowNegative, Action<double> commit)
        {
            Close();

            popup = new Popup
            {
                Child = new NumberPad(label, current, allowNegative, commit),
                PlacementTarget = target,
                Placement = PlacementMode.Top,
                AllowsTransparency = true,
                StaysOpen = false,
                IsOpen = true
            };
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
