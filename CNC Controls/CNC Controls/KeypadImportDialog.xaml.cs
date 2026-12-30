/*
 * KeypadImportDialog.xaml.cs - part of CNC Controls library
 *
 * Add a keypad or edit one: press its keys, name them, choose what they do. When adding, the first press
 * picks the device. See Keypads.cs.
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Speech.Recognition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CNC.Core;

namespace CNC.Controls
{
    /// <summary>Something a keypad key can be assigned to.</summary>
    public class KeypadFunction
    {
        public string Action { get; set; }      // empty for "nothing"
        public string Name { get; set; }
        public string Group { get; set; }
        public string Text { get { return string.IsNullOrEmpty(Group) ? Name : Group + ": " + Name; } }
    }

    public partial class KeypadImportDialog : Window
    {
        public class Row : INotifyPropertyChanged
        {
            public KeypadKey Key;
            public string Label { get { return Key.Label; } set { Key.Label = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label))); } }
            public string Sends { get { return Key.Sends; } }
            public string Action { get { return Key.Action ?? string.Empty; } set { Key.Action = string.IsNullOrEmpty(value) ? null : value; } }
            public event PropertyChangedEventHandler PropertyChanged;
        }

        private const double HeardEnough = 0.6;

        private readonly ObservableCollection<Row> rows = new ObservableCollection<Row>();
        private readonly Keypad editing;
        private readonly string waitingText;
        private string deviceId;
        private Row current;
        private SpeechRecognitionEngine ear;

        /// <summary>What the "Assigned to" dropdowns offer.</summary>
        public List<KeypadFunction> Functions { get; private set; }

        /// <param name="editing">The keypad to edit; null to add one.</param>
        /// <param name="functions">What its keys can be assigned to.</param>
        public KeypadImportDialog(Keypad editing, IEnumerable<KeypadFunction> functions)
        {
            Functions = new[] { new KeypadFunction { Action = string.Empty, Name = "-" } }.Concat(functions).ToList();
            // An assignment whose function is gone (a deleted macro) still shows as what it is.
            foreach (var k in Keypads.Items.SelectMany(p => p.Keys).Where(k => k.IsAssigned))
                if (!Functions.Any(f => f.Action == k.Action))
                    Functions.Add(new KeypadFunction { Action = k.Action, Name = k.Action + " (missing)" });

            InitializeComponent();
            DialogScaling.Apply(this);
            this.editing = editing;
            waitingText = editing == null ? txtLast.Text : "Press a key to find it.";
            grid.ItemsSource = rows;

            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width * Math.Max(1d, AppConfig.Settings.Base.UiScale), area.Width * 0.95);
            Height = Math.Min(Height * Math.Max(1d, AppConfig.Settings.Base.UiScale), area.Height * 0.95);

            if (editing != null)
            {
                Title = "Edit keypad";
                txtHelp.Text = "Tap a name to change it, and choose what each key does. Press a key on the keypad to jump to it, or to add one that is missing.";
                btnRestart.Visibility = Visibility.Collapsed;
                deviceId = editing.Id;
                LoadKeys(editing);
                btnDone.IsEnabled = true;
                ShowLast(string.Empty);
            }

            Loaded += (s, e) =>
            {
                Keypads.CaptureDevice = deviceId;       // an edited keypad is the only one listened to
                Keypads.Capture = OnPress;
                Keypads.CaptureBlocked = OnBlocked;
                Keypads.Update();
            };
            Closed += (s, e) =>
            {
                StopVoice();
                Keypads.Capture = null;
                Keypads.CaptureBlocked = null;
                Keypads.CaptureDevice = null;
                Keypads.Update();
            };
        }

        private void OnPress(KeypadPress press)
        {
            if (deviceId == null)
                Begin(press);

            var row = rows.FirstOrDefault(r => r.Key.Code == press.Code);
            bool isNew = row == null;
            if (isNew)
            {
                row = new Row { Key = new KeypadKey { Code = press.Code, Label = press.Suggested, Sends = press.Sends } };
                rows.Add(row);
            }
            current = row;
            btnDone.IsEnabled = true;
            grid.SelectedItem = row;
            grid.ScrollIntoView(row);
            ShowLast(isNew ? string.Empty : "   (already in the list)");
        }

        private void ShowLast(string note)
        {
            txtLast.Text = (current == null ? waitingText : current.Label + note) + (rows.Count == 0 ? string.Empty : string.Format("   -   {0} keys", rows.Count));
        }

        private void Begin(KeypadPress press)
        {
            deviceId = press.DeviceId;
            var known = Keypads.Items.FirstOrDefault(p => p.Id == deviceId);
            if (known != null)
                LoadKeys(known);
            else
            {
                string name = RemoteDevices.ProductName(press.DevicePath);
                txtName.Text = string.IsNullOrWhiteSpace(name) || name.Length > 24 ? "Keypad" + (Keypads.Items.Count == 0 ? string.Empty : " " + (Keypads.Items.Count + 1)) : name.Trim();
            }
            btnRestart.IsEnabled = true;
        }

        private void LoadKeys(Keypad pad)
        {
            txtName.Text = pad.Name;
            foreach (var k in pad.Keys)
                rows.Add(new Row { Key = k.Clone() });
        }

        // Windows' name for the special key just pressed, a moment behind the press itself.
        private void OnBlocked(int vk)
        {
            if (current != null && current.Key.Code.StartsWith("h:", StringComparison.Ordinal))
                current.Key.Vk = vk;
        }

        private void Done_Click(object sender, RoutedEventArgs e)
        {
            if (deviceId == null)
                return;

            string name = string.IsNullOrWhiteSpace(txtName.Text) ? "Keypad" : txtName.Text.Trim();
            foreach (var r in rows.Where(r => string.IsNullOrWhiteSpace(r.Key.Label)))
                r.Key.Label = r.Key.Sends;

            var list = Keypads.Items.ToList();
            var pad = new Keypad { Id = deviceId, Name = name, Keys = rows.Select(r => r.Key).ToList() };
            int at = list.FindIndex(p => p.Id == deviceId);
            if (at < 0)
                list.Add(pad);
            else
                list[at] = pad;
            Keypads.Items = list;
            AppConfig.Settings.Save();
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            deviceId = null;
            Keypads.CaptureDevice = null;
            current = null;
            rows.Clear();
            txtName.Text = string.Empty;
            btnDone.IsEnabled = btnRestart.IsEnabled = false;
            ShowLast(string.Empty);
        }

        private void Drop_Click(object sender, RoutedEventArgs e)
        {
            var row = (sender as FrameworkElement)?.Tag as Row;
            if (row == null)
                return;
            rows.Remove(row);
            if (current == row)
                current = null;
            btnDone.IsEnabled = rows.Count > 0;
            ShowLast(string.Empty);
        }

        // Written back in code: a two-way binding has failed to write from inside a read-only grid before
        // (KeyMapEditor.ChoiceCombo_SelectionChanged).
        private void Name_TextChanged(object sender, TextChangedEventArgs e)
        {
            var box = (TextBox)sender;
            var row = box.DataContext as Row;
            if (row != null && box.IsKeyboardFocusWithin)
                row.Key.Label = box.Text;
        }

        private void Function_Closed(object sender, EventArgs e)
        {
            var box = (ComboBox)sender;
            var row = box.DataContext as Row;
            if (row != null && box.SelectedValue != null)
                row.Action = (string)box.SelectedValue;
            grid.Focus();
        }

        // The wheel scrolls the list. On a closed dropdown it would change the assignment instead.
        private void Function_Wheel(object sender, MouseWheelEventArgs e)
        {
            if (((ComboBox)sender).IsDropDownOpen)
                return;
            e.Handled = true;
            (System.Windows.Media.VisualTreeHelper.GetParent((ComboBox)sender) as UIElement)?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        }

        private void Name_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            var box = (TextBox)sender;
            box.Dispatcher.BeginInvoke((System.Action)box.SelectAll);
        }

        private void Name_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                grid.Focus();
                e.Handled = true;
            }
        }

        // ---- say it --------------------------------------------------------------------------------------

        private static readonly string[] words =
        {
            "zero", "double zero", "triple zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
            "plus", "minus", "star", "slash", "equals", "dot", "enter", "backspace", "delete", "insert", "home", "end", "page up", "page down",
            "up", "down", "left", "right", "escape", "tab", "space", "print screen", "calculator", "search",
            "volume up", "volume down", "mute", "start", "stop", "hold", "pause", "resume", "run", "reset", "unlock", "console", "macro",
            "probe", "setup", "job", "tool change", "faster", "slower", "park", "red", "green", "blue", "yellow", "orange",
            "button one", "button two", "button three", "button four", "button five", "button six"
        };

        private void Voice_Click(object sender, RoutedEventArgs e)
        {
            StopVoice();
            if (chkVoice.IsChecked != true)
                return;

            try
            {
                // Letters, digits and spaces only: the recogniser refuses some punctuation.
                var phrases = words.Concat(Functions.Select(f => f.Name).Select(n => new string(n.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())))
                                   .Select(p => string.Join(" ", p.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant())
                                   .Where(p => p.Length > 0).Distinct().ToArray();
                ear = new SpeechRecognitionEngine();
                ear.LoadGrammar(new Grammar(new GrammarBuilder(new Choices(phrases)) { Culture = ear.RecognizerInfo.Culture }));
                ear.SetInputToDefaultAudioDevice();
                ear.SpeechRecognized += Heard;
                ear.RecognizeAsync(RecognizeMode.Multiple);
            }
            catch (Exception ex)
            {
                StopVoice();
                chkVoice.IsChecked = false;
                AppDialogs.Show(this, "Windows speech recognition isn't available: " + ex.Message, "Keypad", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK, "KeypadVoice");
            }
        }

        private void Heard(object sender, SpeechRecognizedEventArgs e)
        {
            Dispatcher.BeginInvoke((System.Action)(() =>
            {
                if (ear == null || current == null)
                    return;
                if (e.Result.Confidence < HeardEnough)
                {
                    ShowLast("   (didn't catch that, say it again)");
                    return;
                }
                current.Label = char.ToUpper(e.Result.Text[0]) + e.Result.Text.Substring(1);
                ShowLast(string.Empty);
            }));
        }

        private void StopVoice()
        {
            var was = ear;
            ear = null;
            if (was != null)
                try { was.RecognizeAsyncCancel(); was.Dispose(); } catch { }
        }
    }
}
