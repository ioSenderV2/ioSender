/*
 * KeypadImportDialog.xaml.cs - part of CNC Controls library
 *
 * Import a keypad: press its keys, name them. The first press picks the device. See Keypads.cs.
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
    public partial class KeypadImportDialog : Window
    {
        public class Row : INotifyPropertyChanged
        {
            public KeypadKey Key;
            public string Label { get { return Key.Label; } set { Key.Label = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label))); } }
            public string Sends { get { return Key.Sends; } }
            public string Does { get; set; }
            public event PropertyChangedEventHandler PropertyChanged;
        }

        private const double HeardEnough = 0.6;

        private readonly ObservableCollection<Row> rows = new ObservableCollection<Row>();
        private readonly Func<string, string> describe;
        private readonly List<string> functionNames;
        private readonly string waitingText;
        private string deviceId;
        private Row current;
        private SpeechRecognitionEngine ear;

        /// <param name="describe">Action identity to its name in the list of bindings.</param>
        /// <param name="functionNames">Those names, so they can be spoken.</param>
        public KeypadImportDialog(Func<string, string> describe, IEnumerable<string> functionNames)
        {
            InitializeComponent();
            DialogScaling.Apply(this);
            this.describe = describe;
            this.functionNames = functionNames.ToList();
            waitingText = txtLast.Text;
            grid.ItemsSource = rows;

            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width * Math.Max(1d, AppConfig.Settings.Base.UiScale), area.Width * 0.95);
            Height = Math.Min(Height * Math.Max(1d, AppConfig.Settings.Base.UiScale), area.Height * 0.95);

            Loaded += (s, e) =>
            {
                Keypads.CaptureDevice = null;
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
            {
                txtName.Text = known.Name;
                foreach (var k in known.Keys)
                    rows.Add(new Row { Key = k.Clone(), Does = k.IsAssigned ? describe(k.Action) : null });
            }
            else
            {
                string name = RemoteDevices.ProductName(press.DevicePath);
                txtName.Text = string.IsNullOrWhiteSpace(name) || name.Length > 24 ? "Keypad" + (Keypads.Items.Count == 0 ? string.Empty : " " + (Keypads.Items.Count + 1)) : name.Trim();
            }
            btnRestart.IsEnabled = true;
            btnRemove.IsEnabled = known != null;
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

            var list = Keypads.Items.Where(p => p.Id != deviceId).ToList();
            list.Add(new Keypad { Id = deviceId, Name = name, Keys = rows.Select(r => r.Key).ToList() });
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
            btnDone.IsEnabled = btnRestart.IsEnabled = btnRemove.IsEnabled = false;
            ShowLast(string.Empty);
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (AppDialogs.Show(this, "Remove " + txtName.Text + " and everything assigned to its keys?", "Import keypad",
                                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, "RemoveKeypad") != MessageBoxResult.Yes)
                return;
            Keypads.Items = Keypads.Items.Where(p => p.Id != deviceId).ToList();
            AppConfig.Settings.Save();
            DialogResult = true;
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
                var phrases = words.Concat(functionNames.Select(n => new string(n.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())))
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
                AppDialogs.Show(this, "Windows speech recognition isn't available: " + ex.Message, "Import keypad", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK, "KeypadVoice");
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
