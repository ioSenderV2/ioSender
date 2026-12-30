/*
 * KeyMapEditor.xaml.cs - part of CNC Controls library for Grbl
 *
 * Modal editor for keyboard mappings: jog keys and action shortcuts (including the
 * console-toggle shortcut), presented as one list grouped (outline) by function.
 * Edits the live KeypressHandler; the caller persists.
 *
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CNC.Core;

namespace CNC.Controls
{
    public partial class KeyMapEditor : UserControl, ISettingsEditorTab, ISettingsResettable, ISettingsPageProvider
    {
        // The editor's Keyboard/Controller tab strip becomes two nav pages. The editor itself stays the
        // content of BOTH pages - it is not taken apart - because its behaviour is hooked on the control:
        // PreviewKeyDown drives shortcut capture, and Loaded/Unloaded pause controller dispatch so testing
        // a gamepad button in here cannot move the machine. Handing out the two tab bodies on their own
        // would have left the editor outside the visual tree and silently killed both.
        // Its tab strip is templated away (see the XAML), so ShowPage just switches the selected item.
        public IEnumerable<SettingsSubPage> GetPages()
        {
            return tabs.Items.OfType<TabItem>()
                       .Select((item, i) => new SettingsSubPage(
                            i == 0 ? "Tab.Settings.Keyboard" : "Tab.Settings.Controller",
                            item.Header as string ?? string.Empty, this)
                            { IndexRoot = item.Content as FrameworkElement })
                       .ToList();
        }

        public void ShowPage(string key)
        {
            tabs.SelectedIndex = key == "Tab.Settings.Controller" ? 1 : 0;
        }

        private readonly KeypressHandler keyboard;
        private readonly GrblViewModel model;
        private readonly ObservableCollection<BindingRow> rows = new ObservableCollection<BindingRow>();
        private readonly ObservableCollection<ControllerRow> controllerRows = new ObservableCollection<ControllerRow>();
        private readonly Dictionary<string, GroupRowState> groupStates = new Dictionary<string, GroupRowState>();
        private KeyMapGroupStateConverter groupStateConverter;
        private BindingRow _capturing = null;
        private BindingRow capturing { get { return _capturing; } set { _capturing = value; IsCapturing = value != null; } }

        // True while any row is waiting to capture a keypress. The main-window tab-switch dispatcher checks this
        // so an already-bound tab hotkey doesn't switch tabs (stealing the key) while you are rebinding it here.
        public static bool IsCapturing { get; private set; }
        private bool _controllerHooked = false;   // controller dispatch paused + live events hooked (while tab visible)

        /// <summary>Action choices for the Controller tab dropdowns (bound from XAML).</summary>
        public List<ActionItem> ActionItems { get; private set; }

        public KeyMapEditor(GrblViewModel model)
        {
            InitializeComponent();

            this.model = model;
            keyboard = model.Keyboard as KeypressHandler;
            DataContext = this;
            groupStateConverter = Resources["GroupState"] as KeyMapGroupStateConverter;

            LoadRows();
            LoadController();   // builds the row data only; the live dispatch-pause + controller event hooks
                                // happen in KeyMapEditor_Loaded/_Unloaded so they apply only while this tab is shown.

            ShowKeypads(null);
            PreviewKeyDown += KeyMapEditor_PreviewKeyDown;
            Loaded += KeyMapEditor_Loaded;
            Unloaded += KeyMapEditor_Unloaded;
        }

        // Save-on-leave: apply the edited bindings to the live keyboard handler + controller map, persist the
        // key mappings and app settings, and re-register the console hotkey. This is the former Ok_Click plus the
        // work the AppConfigView caller used to do after the modal returned OK. Called by the host on tab-leave.
        public void Commit()
        {
            keyboard.ApplyJogBindings(rows.Where(r => r.IsJog).Select(r => r.Model));
            keyboard.ApplyActionBindings(rows.Where(r => !r.IsJog).Select(r => r.Model));

            // Rebuild the saved tab-switch list from the bound rows only (unbound tabs are simply absent).
            AppConfig.Settings.Base.TabShortcuts = rows
                .Where(r => r.IsTabSwitch && r.Model.Key != Key.None)
                .Select(r => new TabShortcut { Id = r.Model.Method, Key = ShortcutKey.ToStorageString(r.Model.Key, r.Model.Modifiers) })
                .ToList();

            // UI-zoom shortcuts: unlike tab shortcuts these ship with defaults, so a row cleared to Key.None
            // is kept (with an empty Key) rather than dropped - ActionKeyBinder.SeedDefaults must see the Id
            // is present to know not to silently reinstate the default on the next run.
            AppConfig.Settings.Base.ActionShortcuts = rows
                .Where(r => r.IsZoomAction)
                .Select(r => new TabShortcut { Id = r.Model.Method, Key = r.Model.Key == Key.None ? string.Empty : ShortcutKey.ToStorageString(r.Model.Key, r.Model.Modifiers) })
                .ToList();

            if (GamepadInput.Mapper != null)
            {
                var m = GamepadInput.Mapper;
                foreach (var r in controllerRows)
                    m.SetAction(r.Button, r.Action);

                m.AnalogJogEnabled = chkAnalogEnabled.IsChecked == true;
                int dz;
                if (int.TryParse(txtDeadzone.Text, out dz))
                    m.DeadzonePercent = Math.Max(0, Math.Min(95, dz));
                double fs;
                if (double.TryParse(txtFeedScale.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out fs))
                    m.FeedScale = Math.Max(0.1d, Math.Min(10d, fs));
                m.InvertX = chkInvertX.IsChecked == true;
                m.InvertY = chkInvertY.IsChecked == true;
                m.InvertZ = chkInvertZ.IsChecked == true;

                m.SaveMap();
            }

            keyboard.SaveMappings();   // persists into the App.config "KeyMap" section
            AppConfig.Settings.Save();
            AppConfig.NotifyTabShortcutsChanged();
        }

        private void LoadRows()
        {
            capturing = null;
            rows.Clear();

            foreach (var b in keyboard.GetJogBindings())
                Add(new BindingRow(b, "Jog " + b.AxisLabel) { Description = JogDescription(b.AxisLabel) });

            foreach (var b in keyboard.GetActionBindings())
            {
                if (IsHidden(b.Method))
                    continue; // internal jog plumbing - jog axis keys are remapped in the Jog group
                Add(new BindingRow(b, Label(b.Method)) { Description = Description(b.Method) });
            }

            // ("Toggle console window" was removed 2026-08-13. The run strip's MDI button is bindable now -
            //  ActionKeyBinder "Program.Mdi", in this same Program group - which reaches the console without
            //  needing a second store and a second dispatch path of its own. Esc still closes the console.)

            // Tab-switch shortcuts. Unbound by default (DefaultKey = None); persisted in Base.TabShortcuts and
            // dispatched at the main-window level, so they fire regardless of focus.
            var saved = AppConfig.Settings.Base.TabShortcuts;
            foreach (var t in TabTargets)
            {
                var b = new KeypressHandler.KeyBinding { Method = t.Id, Context = "null", DefaultKey = Key.None };
                var s = saved?.FirstOrDefault(x => x.Id == t.Id);
                if (s != null)
                    ShortcutKey.TryParse(s.Key, out b.Key, out b.Modifiers);
                Add(new BindingRow(b, t.Label) { IsTabSwitch = true, Description = t.Description });
            }

            // UI-zoom shortcuts (Settings:App's UI scale). Dispatched at the main-window level like the
            // console toggle and tab switches (ActionKeyBinder), not through ProcessKeypress - these ship
            // with real defaults, unlike tab shortcuts, so an entirely-absent row falls back to the catalog
            // default rather than showing unbound.
            var savedActions = AppConfig.Settings.Base.ActionShortcuts;
            foreach (var z in ActionKeyBinder.Catalog)
            {
                var b = new KeypressHandler.KeyBinding { Method = z.Id, Context = "null", DefaultKey = z.DefaultKey, DefaultModifiers = z.DefaultModifiers, Key = z.DefaultKey, Modifiers = z.DefaultModifiers };
                var s = savedActions?.FirstOrDefault(x => x.Id == z.Id);
                if (s != null)
                    ShortcutKey.TryParse(s.Key, out b.Key, out b.Modifiers);   // TryParse leaves Key.None on an explicit empty (cleared) row
                Add(new BindingRow(b, z.Label) { IsZoomAction = true, ActionGroup = z.Group, Description = z.Description ?? z.Label });
            }

            // Macros have F1-F12 of their own (set in the macro editor); here they can go on a keypad key.
            if (Keypads.Items.Count > 0 && AppConfig.Settings.Macros != null)
                foreach (var m in AppConfig.Settings.Macros.Where(m => !m.IsSession))
                    Add(new BindingRow(new KeypressHandler.KeyBinding { Method = Keypads.MacroPrefix + m.Id, Context = "null" }, m.Name)
                        { IsMacro = true, FixedKey = m.FKey > 0 ? "F" + m.FKey : null, Description = "Run this macro. Press a keypad key to assign it; F1-F12 are set in the macro editor." });

            AddJogPresetRow();
            AddCarveMouseRows();

            BuildGroupStates();

            var view = new ListCollectionView(rows);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(BindingRow.Category)));
            view.SortDescriptions.Add(new SortDescription(nameof(BindingRow.CategoryOrder), ListSortDirection.Ascending));
            view.SortDescriptions.Add(new SortDescription(nameof(BindingRow.SortKey), ListSortDirection.Ascending));
            grid.ItemsSource = view;

            UpdateJogPresetRadios();
            UpdateConflicts();
        }

        // ---- in-group choice rows -------------------------------------------------------------
        // These used to be controls in the strip ABOVE the grid, where nobody found them ("they're
        // buried in the middle of a bunch of text", 2026-12-15). Each now sits at the top of the
        // group it governs, so picking a preset visibly rewrites the rows directly beneath it.

        private const string JogPresetNumpad = "Numeric keypad";
        private const string JogPresetTopRow = "Top-row numbers";
        private const string ChoiceCustom = "Custom";

        private BindingRow jogPresetRow;

        private void AddJogPresetRow()
        {
            jogPresetRow = new BindingRow("Presets",
                new List<string> { JogPresetNumpad, JogPresetTopRow, ChoiceCustom },
                () =>
                {
                    var row = rows.FirstOrDefault(r => r.Model.Method == "JogBaseControl.JogStep0");
                    Key k = row == null ? Key.None : row.Model.Key;
                    return k >= Key.NumPad0 && k <= Key.NumPad9 ? JogPresetNumpad
                         : k >= Key.D1 && k <= Key.D9 ? JogPresetTopRow
                         : ChoiceCustom;
                },
                v =>
                {
                    if (v == ChoiceCustom)
                        return;   // "Custom" is a readout, not a command - rebinding any row below produces it
                    SetJogPreset(v == JogPresetTopRow);
                    UpdateConflicts();
                })
            {
                Description = "Set all the jog step/feed keys below at once: the numeric keypad layout, or top-row numbers for keyboards without a keypad. Rebinding any single key below shows as Custom.",
                SortKey = "0|0"
            };
            jogPresetRow.Set("Jog speed & step", 1);
            rows.Add(jogPresetRow);
        }

        // The 3D view's mouse gestures, assigned here like keys. Tokens ("Right", "Shift+Middle",
        // "None") live in CarveViewConfig; rows show them as "Right drag" etc. CarveView re-applies
        // the gestures through its own PropertyChanged subscription the moment one changes.
        private static readonly string[] mouseTokens = { "Left", "Middle", "Right", "Shift+Left", "Shift+Middle", "Shift+Right", "Ctrl+Left", "Ctrl+Middle", "Ctrl+Right" };

        private static string MouseDisplay(string token) { return token == "None" ? "None" : token + " drag"; }
        private static string MouseToken(string display) { return display == "None" ? "None" : display.Substring(0, display.Length - " drag".Length); }

        private static List<string> MouseChoices(bool withNone)
        {
            var list = new List<string>();
            if (withNone)
                list.Add("None");
            foreach (var t in mouseTokens)
                list.Add(MouseDisplay(t));
            return list;
        }

        // Preset definitions: Classic is Helix's stock set (measured off the vendored DLL,
        // 2026-12-15); Fusion 360 is the operator's muscle memory. Order: orbit, orbit2, pan, pan2, zoom.
        private static readonly string[] presetClassic = { "Right", "None", "Shift+Right", "Middle", "Ctrl+Right" };
        private static readonly string[] presetFusion = { "Right", "Shift+Middle", "Middle", "Shift+Right", "Ctrl+Right" };

        private readonly List<BindingRow> carveMouseRows = new List<BindingRow>();

        private void AddCarveMouseRows()
        {
            var cfg = AppConfig.Settings.CarveView;

            Func<string[]> current = () => new[] { cfg.OrbitMouse, cfg.OrbitMouse2, cfg.PanMouse, cfg.PanMouse2, cfg.ZoomMouse };
            Action<string[]> apply = p => { cfg.OrbitMouse = p[0]; cfg.OrbitMouse2 = p[1]; cfg.PanMouse = p[2]; cfg.PanMouse2 = p[3]; cfg.ZoomMouse = p[4]; };

            var preset = new BindingRow("Presets",
                new List<string> { "Classic", "Fusion 360", ChoiceCustom },
                () => current().SequenceEqual(presetClassic) ? "Classic"
                    : current().SequenceEqual(presetFusion) ? "Fusion 360"
                    : ChoiceCustom,
                v =>
                {
                    if (v == ChoiceCustom)
                        return;
                    apply(v == "Fusion 360" ? presetFusion : presetClassic);
                    CNC.Core.DebugLog.Write("keymap", "carve mouse preset '" + v + "' applied: " + string.Join(",", current()));
                    AppConfig.Settings.Save();
                    foreach (var r in carveMouseRows)
                        r.RefreshChoice();
                })
            {
                Description = "Set all five mouse assignments below at once. Classic: right-drag orbits, middle or Shift+right pans. Fusion 360: middle pans, Shift+middle orbits, right-drag still orbits. Changing any row below shows as Custom.",
                SortKey = "0|0"
            };
            preset.Set(ActionKeyBinder.CarveGroup, 9);
            rows.Add(preset);

            Action<string, string, int, Func<string>, Action<string>, bool> add = (label, desc, order, get, set, withNone) =>
            {
                var row = new BindingRow(label, MouseChoices(withNone),
                    () => MouseDisplay(get()),
                    v =>
                    {
                        set(MouseToken(v));
                        AppConfig.Settings.Save();
                        preset.RefreshChoice();
                    })
                {
                    Description = desc,
                    SortKey = "0|" + order
                };
                row.Set(ActionKeyBinder.CarveGroup, 9);
                rows.Add(row);
                carveMouseRows.Add(row);
            };

            carveMouseRows.Clear();
            add("Orbit (mouse)", "Rotate the camera around the scene. The drag that orbits.", 1, () => cfg.OrbitMouse, v => cfg.OrbitMouse = v, false);
            add("Orbit alternate (mouse)", "A second drag that also orbits - None to have just one.", 2, () => cfg.OrbitMouse2, v => cfg.OrbitMouse2 = v, true);
            add("Pan (mouse)", "Slide the camera sideways. The drag that pans.", 3, () => cfg.PanMouse, v => cfg.PanMouse = v, false);
            add("Pan alternate (mouse)", "A second drag that also pans - None to have just one.", 4, () => cfg.PanMouse2, v => cfg.PanMouse2 = v, true);
            add("Zoom (mouse)", "A drag that zooms. The scroll wheel always zooms regardless.", 5, () => cfg.ZoomMouse, v => cfg.ZoomMouse = v, true);
        }

        private void Add(BindingRow row)
        {
            Categorize(row);
            rows.Add(row);
        }

        // Pull each tab-switch row's key back from Config.TabShortcuts (the store the tab right-click menu writes)
        // and refresh any that changed, so the editor stays in step with out-of-editor binds. Cheap; no rebuild.
        private void SyncTabRows()
        {
            var saved = AppConfig.Settings.Base.TabShortcuts;
            foreach (var row in rows.Where(r => r.IsTabSwitch))
            {
                Key k = Key.None;
                ModifierKeys m = ModifierKeys.None;
                var s = saved?.FirstOrDefault(x => x.Id == row.Model.Method);
                if (s != null)
                    ShortcutKey.TryParse(s.Key, out k, out m);

                if (row.Model.Key != k || row.Model.Modifiers != m)
                {
                    row.Model.Key = k;
                    row.Model.Modifiers = m;
                    row.Refresh();
                }
            }
            UpdateConflicts();
        }

        private static readonly HashSet<Key> modifierKeys = new HashSet<Key>
        {
            Key.LeftCtrl, Key.RightCtrl, Key.LeftShift, Key.RightShift,
            Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin, Key.System, Key.None
        };

        // Keys mean something else in here - see FindByShortcut - so nothing upstream may act on them.
        // Set on the control's own Loaded/Unloaded, the same lifecycle the controller dispatch-pause uses,
        // so it is raised exactly while this tab is actually on screen.
        private void SuspendGlobalKeys(bool suspend)
        {
            GlobalKeys.Intercept = suspend ? (Func<KeyEventArgs, bool>)InterceptKey : null;
        }

        /// <summary>
        /// Every key-down while this panel is up, routed from GlobalKeys because that is the only handler
        /// that runs regardless of where focus happens to be (see GlobalKeys.Intercept). Returns true when
        /// it used the key.
        /// </summary>
        private bool InterceptKey(KeyEventArgs e)
        {
            // Mid-capture: the editor's own PreviewKeyDown is waiting for exactly this key, and it can
            // only get it if the event carries on tunnelling. Stand aside.
            if (capturing != null)
                return false;

            return FindByShortcut(e);
        }

        private void KeyMapEditor_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (capturing == null)
                return;   // the find-by-shortcut route comes through GlobalKeys.Intercept, not here

            if (capturing.IsMacro)
            {
                e.Handled = true;
                ShowKeypads("Press a keypad key for a macro. F1-F12 are set in the macro editor.");
                return;
            }

            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (modifierKeys.Contains(key))
                return; // wait for a non-modifier key

            e.Handled = true; // consume so IsDefault/IsCancel buttons don't fire while capturing

            capturing.Model.Key = key;
            capturing.Model.Modifiers = capturing.IsJog ? ModifierKeys.None : Keyboard.Modifiers;
            capturing.Capturing = false;
            CancelKeypadNote();
            capturing.Refresh();   // update changed-state + group indicator
            capturing = null;

            UpdateConflicts();
        }

        /// <summary>
        /// Not capturing, and a key was pressed with the list focused: JUMP TO THE ROW that shortcut is
        /// bound to, rather than running it.
        ///
        /// Two things this is for. A bindings list is the one place you want to ask "what does this key
        /// already do?", and answering it by pressing the key is the obvious way - scrolling a grouped
        /// list of a hundred rows hunting for a combo is not. And running the real thing from in here was
        /// never anybody's intent: press a bound key while editing bindings and the machine started,
        /// peeked, or ran a macro. Gamepad dispatch has been paused while this tab is visible since it was
        /// written, for exactly that reason (see the class header); the keyboard never got the same care.
        ///
        /// WHAT IT DELIBERATELY DOES NOT TOUCH: any key that is not bound and carries no modifier. Tab,
        /// the arrows, Enter, Space, Home/End, PageUp/Down are how this list is navigated without a mouse,
        /// and on the jog tab the arrows and numpad ARE the bindings - so swallowing everything would make
        /// the panel mouse-only and the jog tab unusable. Unbound bare keys therefore fall straight
        /// through and behave exactly as they always did.
        ///
        /// An unbound combo that DOES carry a modifier (or is a function key) beeps: those are never
        /// navigation, so saying "nothing is bound to that" costs nothing and answers the question.
        /// </summary>
        private bool FindByShortcut(KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (modifierKeys.Contains(key))
                return false;                 // a modifier on its own is not a shortcut yet

            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
                return false;                 // typing in a field, not asking a question

            ModifierKeys mods = Keyboard.Modifiers;

            // Jog rows bind an unmodified key, so match them on the key alone - the same asymmetry the
            // capture above applies when it stores one (Modifiers = None for a jog row).
            var hit = rows.FirstOrDefault(r => r.Model.Key == key &&
                                                (r.IsJog ? mods == ModifierKeys.None : r.Model.Modifiers == mods));

            if (hit != null)
            {
                ShowRow(hit);
                return true;
            }

            // Nothing bound. Only say so for something that could not possibly be navigation.
            bool couldNotBeNavigation = mods != ModifierKeys.None || (key >= Key.F1 && key <= Key.F24);
            if (couldNotBeNavigation)
            {
                try { System.Media.SystemSounds.Beep.Play(); } catch { }
                return true;
            }

            return false;   // an unbound bare key: navigation, and none of our business
        }

        /// <summary>
        /// Bring a row into view and select it, so the answer is visible at once.
        ///
        /// EXPANDING ITS GROUP IS THE WHOLE JOB. Groups default to collapsed here, and a row inside a
        /// collapsed Expander is not realised - so ScrollIntoView finds nothing to scroll to and does
        /// nothing at all, silently. The lookup worked from the first build; it just pointed at a row
        /// nobody could see, and only looked broken because the operator had to open "Top Level Tabs" by
        /// hand before the scroll had anywhere to land.
        ///
        /// Everything below the expand is therefore deferred to Loaded: expanding is a layout change, and
        /// the rows it reveals do not exist until that pass has run.
        /// </summary>
        private void ShowRow(BindingRow row)
        {
            // The keyboard grid only - rows holds the keyboard bindings, and the Controller tab's entries
            // are gamepad buttons, which no keypress can match anyway.
            string group = row.Group?.Name;

            foreach (var ex in FindVisualChildren<Expander>(grid))
            {
                string name = (ex.DataContext as CollectionViewGroup)?.Name as string;
                if (name != null && name == group && !ex.IsExpanded)
                    ex.IsExpanded = true;     // raises Group_Expanded, so the choice is remembered too
            }

            Dispatcher.BeginInvoke((System.Action)(() =>
            {
                grid.SelectedItem = row;
                grid.ScrollIntoView(row);
                grid.Focus();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        // ---- imported keypads ---------------------------------------------------------------------
        // A pad key is a binding OF ITS OWN, beside the keyboard shortcut rather than instead of it: the
        // assignment is stored on the pad's key, so it saves at once like the dropdown rows.

        /// <summary>One line of the keypad list.</summary>
        public class KeypadRow
        {
            public Keypad Pad { get; set; }
            public string Name { get { return Pad.Name; } }
            public string Summary
            {
                get { return string.Format("{0} keys, {1} assigned", Pad.Keys.Count, Pad.Keys.Count(k => k.IsAssigned)); }
            }
        }

        private void AddKeypad_Click(object sender, RoutedEventArgs e)
        {
            OpenKeypad(null);
        }

        private void EditKeypad_Click(object sender, RoutedEventArgs e)
        {
            OpenKeypad((sender as FrameworkElement)?.Tag as Keypad);
        }

        private void OpenKeypad(Keypad pad)
        {
            StopCapturing();

            var functions = rows.Where(r => r.ActionId != null)
                                .OrderBy(r => r.CategoryOrder).ThenBy(r => r.Category).ThenBy(r => r.SortKey).ThenBy(r => r.Label)
                                .Select(r => new KeypadFunction { Action = r.ActionId, Name = r.Label, Group = r.Category });

            if (new KeypadImportDialog(pad, functions) { Owner = Window.GetWindow(this) }.ShowDialog() == true)
                KeypadsChanged();
            else
            {
                Keypads.Update();
                ShowKeypads(null);
            }
        }

        private void RemoveKeypad_Click(object sender, RoutedEventArgs e)
        {
            var pad = (sender as FrameworkElement)?.Tag as Keypad;
            if (pad == null)
                return;

            StopCapturing();
            if (AppDialogs.Show("Remove " + pad.Name + " and everything assigned to its keys?", "Remove keypad",
                                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, "RemoveKeypad") != MessageBoxResult.Yes)
                return;

            Keypads.Items = Keypads.Items.Where(p => p.Id != pad.Id).ToList();
            AppConfig.Settings.Save();
            KeypadsChanged();
        }

        private void StopCapturing()
        {
            if (capturing != null)
            {
                capturing.Capturing = false;
                capturing = null;
            }
        }

        private void KeypadsChanged()
        {
            Commit();       // LoadRows starts over from the saved bindings
            LoadRows();
            Keypads.Update();
            ShowKeypads(null);
        }

        private void KeypadPressed(Keypad pad, KeypadKey key)
        {
            string name = pad.Name + ": " + key.Label;

            if (capturing != null)
            {
                var row = capturing;
                row.Capturing = false;
                capturing = null;
                string before = key.Action;
                key.Action = row.ActionId;
                AppConfig.Settings.Save();
                Keypads.Update();
                row.Refresh();
                var moved = before == null || before == row.ActionId ? null : rows.FirstOrDefault(r => r.ActionId == before);
                moved?.Refresh();
                ShowKeypads(name + " is now " + row.Label + (moved == null ? "." : ", no longer " + moved.Label + "."));
                return;
            }

            var hit = key.IsAssigned ? rows.FirstOrDefault(r => r.ActionId == key.Action) : null;
            if (hit != null)
                ShowRow(hit);
            ShowKeypads(hit != null ? name + " is " + hit.Label + "." : name + " isn't assigned. Click a binding, then press the key.");
        }

        private bool keypadNote;

        private void CancelKeypadNote()
        {
            if (keypadNote)
                ShowKeypads(null);
        }

        private void ShowKeypads(string note)
        {
            keypadNote = note != null;
            lblKeypads.Text = note ?? string.Empty;
            lstKeypads.ItemsSource = Keypads.Items.Select(p => new KeypadRow { Pad = p }).ToList();
            txtNoKeypads.Visibility = Keypads.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Binding_Click(object sender, RoutedEventArgs e)
        {
            var row = (sender as Button)?.Tag as BindingRow;
            if (row == null)
                return;

            if (row.Capturing)
            {
                row.Capturing = false;
                capturing = null;
                return;
            }

            if (capturing != null)
                capturing.Capturing = false;

            capturing = row;
            row.Capturing = true;
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            var row = (fe?.Tag as BindingRow) ?? (fe?.DataContext as BindingRow);   // button Tag or menu-item DataContext
            if (row == null)
                return;

            if (capturing == row)
                capturing = null;

            row.Capturing = false;
            row.Model.Key = Key.None;
            row.Model.Modifiers = ModifierKeys.None;
            if (row.ActionId != null && Keypads.KeysFor(row.ActionId) != null)
            {
                Keypads.ClearAction(row.ActionId);
                AppConfig.Settings.Save();
                Keypads.Update();
                ShowKeypads(null);
            }
            row.Refresh();

            UpdateConflicts();
        }

        // Reset every keyboard binding (and controller button) to its factory default. Invoked by the shared
        // Settings footer's "Reset to Default" (this tab has no in-tab reset button of its own).
        public void ResetToDefaults()
        {
            foreach (var row in rows)
                row.ResetToDefault();

            if (GamepadInput.Mapper != null)
                foreach (var r in controllerRows)
                    r.Action = ControllerMapper.DefaultAction(r.Button);

            UpdateJogPresetRadios();
            UpdateConflicts();
        }

        private void BuildGroupStates()
        {
            groupStates.Clear();
            foreach (var row in rows)
            {
                GroupRowState gs;
                if (!groupStates.TryGetValue(row.Category, out gs))
                {
                    gs = new GroupRowState(row.Category, GroupDescription(row.Category));
                    groupStates[row.Category] = gs;
                }
                gs.Rows.Add(row);
                row.Group = gs;
            }
            foreach (var gs in groupStates.Values)
                gs.Recompute();

            if (groupStateConverter != null)
                groupStateConverter.Lookup = groupStates;
        }

        // Reset a single binding to its factory default (row context menu).
        private void ResetRow_Click(object sender, RoutedEventArgs e)
        {
            var row = (sender as FrameworkElement)?.DataContext as BindingRow;
            if (row == null)
                return;
            row.ResetToDefault();
            UpdateConflicts();
        }

        // Reset every binding in a group to its factory default (group-header context menu).
        private void ResetGroup_Click(object sender, RoutedEventArgs e)
        {
            var gs = (sender as FrameworkElement)?.DataContext as GroupRowState;
            if (gs == null)
                return;
            foreach (var row in gs.Rows)
                row.ResetToDefault();
            UpdateConflicts();
        }

        // The choice dropdowns write their row IN CODE, like the key-capture button beside them: the
        // TwoWay SelectedItem binding never wrote back from inside this grouped, read-only grid
        // (traced 2026-12-15 - zero setter hits for a session of flipping). The property setter
        // no-ops on an unchanged value, so the initial OneWay sync passing through here is harmless.
        private void ChoiceCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            var combo = sender as System.Windows.Controls.ComboBox;
            var row = combo?.DataContext as BindingRow;
            CNC.Core.DebugLog.Write("keymap", string.Format("combo changed: row='{0}' item='{1}'",
                row?.Label ?? "(no row)", combo?.SelectedItem ?? "(null)"));
            if (row != null && combo.SelectedItem is string choice)
                row.SelectedChoice = choice;
        }

        // The "Presets" rows are readouts of the rows under them, so any binding change may flip one
        // to/from Custom - recomputed here, the one path every change funnels through.
        private void UpdateJogPresetRadios()
        {
            jogPresetRow?.RefreshChoice();
            foreach (var r in carveMouseRows)
                r.RefreshChoice();
        }

        private void SetJogPreset(bool topRow)
        {
            int applied = 0;
            foreach (var row in rows)
            {
                Key key;
                ModifierKeys mods;
                if (JogPresetKey(row.Model.Method, topRow, out key, out mods))
                {
                    row.Model.Key = key;
                    row.Model.Modifiers = mods;
                    row.Refresh();
                    applied++;
                }
            }
            CNC.Core.DebugLog.Write("keymap", string.Format("SetJogPreset(topRow={0}): {1} rows rewritten", topRow, applied));
        }

        // The NumPad-bound jog actions and their top-row equivalents (for keyboards without a keypad).
        private static bool JogPresetKey(string method, bool topRow, out Key key, out ModifierKeys mods)
        {
            mods = ModifierKeys.None;
            key = Key.None;

            switch (method)
            {
                case "JogBaseControl.JogStep0": key = topRow ? Key.D1 : Key.NumPad0; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogStep1": key = topRow ? Key.D2 : Key.NumPad1; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogStep2": key = topRow ? Key.D3 : Key.NumPad2; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogStep3": key = topRow ? Key.D4 : Key.NumPad3; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogFeed0": key = topRow ? Key.D5 : Key.NumPad4; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogFeed1": key = topRow ? Key.D6 : Key.NumPad5; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogFeed2": key = topRow ? Key.D7 : Key.NumPad6; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.JogFeed3": key = topRow ? Key.D8 : Key.NumPad7; mods = ModifierKeys.Control; return true;
                case "JogBaseControl.StepDec": key = topRow ? Key.OemOpenBrackets : Key.NumPad4; return true;
                case "JogBaseControl.StepInc": key = topRow ? Key.OemCloseBrackets : Key.NumPad6; return true;
                case "JogBaseControl.FeedDec": key = topRow ? Key.OemMinus : Key.NumPad2; return true;
                case "JogBaseControl.FeedInc": key = topRow ? Key.OemPlus : Key.NumPad8; return true;
                default: return false;
            }
        }

        // ---- Controller tab ------------------------------------------------------------------

        // Build the controller-tab row data. The live parts (pausing machine dispatch, hooking connect/poll
        // events) are deferred to KeyMapEditor_Loaded so they engage only while this tab is actually visible -
        // otherwise merely having the settings view open would freeze controller dispatch.
        private void LoadController()
        {
            ActionItems = BuildActionItems();

            if (GamepadInput.Service == null || GamepadInput.Mapper == null)
            {
                lblController.Text = "Controller support is not available.";
                return;
            }

            GamepadInput.Mapper.EnsureLoaded();   // show the saved map, not just defaults

            foreach (var b in ControllerMapper.MappableButtons)
            {
                var def = ControllerMapper.DefaultAction(b);
                var choices = ActionItems.Select(a => a.Action == def ? new ActionItem(a.Action, "* " + a.Label, a.Description) : a).ToList();
                controllerRows.Add(new ControllerRow(b, ButtonName(b), GamepadInput.Mapper.GetAction(b), choices));
            }

            gridController.ItemsSource = controllerRows;

            foreach (var r in controllerRows)
                r.PropertyChanged += ControllerRow_Changed;
            UpdateRestoreDefaultsButton();

            // Analog jog settings
            var m = GamepadInput.Mapper;
            chkAnalogEnabled.IsChecked = m.AnalogJogEnabled;
            txtDeadzone.Text = m.DeadzonePercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
            txtFeedScale.Text = m.FeedScale.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            chkInvertX.IsChecked = m.InvertX;
            chkInvertY.IsChecked = m.InvertY;
            chkInvertZ.IsChecked = m.InvertZ;

            UpdateControllerStatus();
        }

        // Tab shown: pause machine dispatch (so testing controller buttons here can't move the machine) and hook
        // live controller status/poll events. Paired with _Unloaded; guarded so re-entry doesn't double-hook.
        private void KeyMapEditor_Loaded(object sender, RoutedEventArgs e)
        {
            // FIRST, and above the early return below: without it a shortcut never reaches this control at
            // all. GlobalKeys is a CLASS handler on Window.PreviewKeyDown, so it sees Ctrl+M before this
            // editor does and switches tabs - which is exactly what happened.
            SuspendGlobalKeys(true);
            Keypads.PressIntercept = KeypadPressed;
            Keypads.Update();
            ShowKeypads(null);

            // Re-sync every time the tab is shown so bindings made via a tab's right-click "Bind to Key" (which
            // write straight to Config.TabShortcuts) are reflected here, even though this editor is built once.
            SyncTabRows();

            // The choice rows may be stale against settings changed elsewhere (a preset load, the
            // view-options dialog) - they are readouts, so recompute on every show.
            UpdateJogPresetRadios();

            if (_controllerHooked || GamepadInput.Service == null || GamepadInput.Mapper == null)
                return;

            _controllerHooked = true;
            GamepadInput.Mapper.Enabled = false;
            UpdateControllerStatus();
            GamepadInput.Service.Connected += Controller_StatusChanged;
            GamepadInput.Service.Disconnected += Controller_StatusChanged;
            GamepadInput.Service.Polled += Controller_Polled;
        }

        // Tab hidden / view left: unhook and resume machine dispatch.
        private void KeyMapEditor_Unloaded(object sender, RoutedEventArgs e)
        {
            // Also above the early return, and unconditional: leaving this set would silently kill every
            // jog key, macro and shortcut in the whole application for the rest of the session.
            SuspendGlobalKeys(false);
            Keypads.PressIntercept = null;
            Keypads.Update();

            if (!_controllerHooked)
                return;

            _controllerHooked = false;
            if (GamepadInput.Service != null)
            {
                GamepadInput.Service.Connected -= Controller_StatusChanged;
                GamepadInput.Service.Disconnected -= Controller_StatusChanged;
                GamepadInput.Service.Polled -= Controller_Polled;
            }
            if (GamepadInput.Mapper != null)
                GamepadInput.Mapper.Enabled = true;   // resume machine dispatch
        }

        private void UpdateControllerStatus()
        {
            lblController.Text = GamepadInput.Service != null && GamepadInput.Service.IsConnected
                ? "Controller connected (slot " + GamepadInput.Service.ControllerIndex + ")."
                : "No controller detected.";
        }

        private void Controller_StatusChanged(object sender, EventArgs e)
        {
            UpdateControllerStatus();
        }

        // Drive the press indicators straight from the raw XInput state every poll - the definitive
        // check of what the controller actually reports (D-pad lights here = input is getting through).
        private void Controller_Polled(object sender, EventArgs e)
        {
            ushort buttons = GamepadInput.Service.State.wButtons;
            foreach (var r in controllerRows)
                r.Pressed = (buttons & (ushort)r.Button) != 0;
        }

        private void ControllerDefaults_Click(object sender, RoutedEventArgs e)
        {
            foreach (var r in controllerRows)
                r.Action = ControllerMapper.DefaultAction(r.Button);
        }

        private void ControllerRow_Changed(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ControllerRow.Action))
                UpdateRestoreDefaultsButton();
        }

        private void UpdateRestoreDefaultsButton()
        {
            if (btnRestoreDefaults != null)
                btnRestoreDefaults.IsEnabled = controllerRows.Any(r => r.Action != ControllerMapper.DefaultAction(r.Button));
        }

        private static List<ActionItem> BuildActionItems()
        {
            const string jogNote = " by the distance and feed rate currently selected in the Jog panel.";

            // Use the conventional mill directions (X+ right, Y+ away, Z+ up) - same as the on-screen jog
            // arrows. In lathe mode the convention differs, so fall back to plain axis +/-.
            bool lathe = GrblInfo.LatheModeEnabled;
            string xp = lathe ? "" : " (right)", xm = lathe ? "" : " (left)";
            string yp = lathe ? "" : " (away)", ym = lathe ? "" : " (toward you)";
            string zp = lathe ? "" : " (up)", zm = lathe ? "" : " (down)";

            return new List<ActionItem>
            {
                new ActionItem(ControllerAction.None, "(none)", "No action assigned to this button."),
                new ActionItem(ControllerAction.CycleStart, RunLabels.CycleStart + " / Resume", string.Format("Start the loaded program, or resume after a {0}.", RunLabels.FeedHold)),
                new ActionItem(ControllerAction.FeedHold, RunLabels.FeedHold, "Pause motion."),
                new ActionItem(ControllerAction.Reset, "Reset (soft-reset)", "Soft-reset the controller (Ctrl-X)."),
                new ActionItem(ControllerAction.Unlock, "Unlock", "Clear an alarm / unlock the controller ($X)."),
                new ActionItem(ControllerAction.Home, "Home", "Run the homing cycle ($H)."),
                new ActionItem(ControllerAction.SpindleStop, "Spindle stop", string.Format("Stop the spindle (during a {0}).", RunLabels.FeedHold)),
                new ActionItem(ControllerAction.JogXPlus, "Jog X +", "Jog the X axis +" + xp + jogNote),
                new ActionItem(ControllerAction.JogXMinus, "Jog X −", "Jog the X axis −" + xm + jogNote),
                new ActionItem(ControllerAction.JogYPlus, "Jog Y +", "Jog the Y axis +" + yp + jogNote),
                new ActionItem(ControllerAction.JogYMinus, "Jog Y −", "Jog the Y axis −" + ym + jogNote),
                new ActionItem(ControllerAction.JogZPlus, "Jog Z +", "Jog the Z axis +" + zp + jogNote),
                new ActionItem(ControllerAction.JogZMinus, "Jog Z −", "Jog the Z axis −" + zm + jogNote),
                new ActionItem(ControllerAction.JogStepIncrease, "Jog speed +", "Select the next-faster UI jog speed preset (2×4 grid)."),
                new ActionItem(ControllerAction.JogStepDecrease, "Jog speed −", "Select the next-slower UI jog speed preset (2×4 grid)."),
                new ActionItem(ControllerAction.JogDistanceIncrease, "Jog distance +", "Select the next-larger UI jog distance preset (2×4 grid)."),
                new ActionItem(ControllerAction.JogDistanceDecrease, "Jog distance −", "Select the next-smaller UI jog distance preset (2×4 grid).")
            };
        }

        private static string ButtonName(XInputButton b)
        {
            switch (b)
            {
                case XInputButton.DPadUp: return "D-pad ↑";
                case XInputButton.DPadDown: return "D-pad ↓";
                case XInputButton.DPadLeft: return "D-pad ←";
                case XInputButton.DPadRight: return "D-pad →";
                case XInputButton.LeftShoulder: return "Left bumper (LB)";
                case XInputButton.RightShoulder: return "Right bumper (RB)";
                case XInputButton.Back: return "Back / View";
                case XInputButton.Start: return "Start / Menu";
                case XInputButton.LeftThumb: return "Left stick click (L3)";
                case XInputButton.RightThumb: return "Right stick click (R3)";
                default: return b.ToString();
            }
        }

        private void ExpandAll_Click(object sender, RoutedEventArgs e)
        {
            SetExpanded(true);
        }

        private void CollapseAll_Click(object sender, RoutedEventArgs e)
        {
            SetExpanded(false);
        }

        private void SetExpanded(bool expanded)
        {
            foreach (var ex in FindVisualChildren<Expander>(grid))
                ex.IsExpanded = expanded;
        }

        // Remembers which outline groups are collapsed, so the dialog looks the same next time
        // it is opened within this session. Default (unseen group) is expanded.
        private static readonly Dictionary<string, bool> groupExpanded = new Dictionary<string, bool>();

        public static bool IsGroupExpanded(string name)
        {
            // Default collapsed (like the program-list toolpath outline); remembered once toggled this session.
            bool v;
            return name != null && groupExpanded.TryGetValue(name, out v) && v;
        }

        private void Group_Expanded(object sender, RoutedEventArgs e)
        {
            RecordGroup(sender, true);
        }

        private void Group_Collapsed(object sender, RoutedEventArgs e)
        {
            RecordGroup(sender, false);
        }

        private static void RecordGroup(object sender, bool expanded)
        {
            var name = ((sender as FrameworkElement)?.DataContext as CollectionViewGroup)?.Name as string;
            if (name != null)
                groupExpanded[name] = expanded;
        }

        private static bool IsHidden(string method)
        {
            if (string.IsNullOrEmpty(method))
                return false;
            // Directional jog handlers and jog cancel are internal plumbing for the Jog group keys.
            return method.Contains("CursorJog") || method.Contains("KeyJog") || method.Contains("EndJog");
        }

        private void UpdateConflicts()
        {
            // Same key+modifiers only conflicts within the same control context - actions bound to
            // the same key in different contexts (e.g. Start job vs Start probe on Alt+R) are fine.
            var dups = rows
                .Where(r => r.Model.Key != Key.None)
                .GroupBy(r => ShortcutKey.ToDisplayString(r.Model.Key, r.Model.Modifiers) + "\0" + (r.Model.Context ?? "null"))
                .Where(g => g.Count() > 1)
                .Select(g => ShortcutKey.ToDisplayString(g.First().Model.Key, g.First().Model.Modifiers))
                .Distinct()
                .ToList();

            lblConflict.Text = dups.Count == 0 ? string.Empty : "Duplicate: " + string.Join(", ", dups);

            // Every binding change funnels through here, and a change to a jog key may flip the
            // group's Presets readout to Custom. Re-entry safe: RefreshChoice only notifies, and the
            // choice setter no-ops when the value is unchanged.
            UpdateJogPresetRadios();
        }

        internal static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null)
                yield break;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t)
                    yield return t;
                foreach (var d in FindVisualChildren<T>(child))
                    yield return d;
            }
        }

        // ---- tab-switch targets ---------------------------------------------------------------

        /// <summary>A main-page tab or Settings sub-tab that can be bound to a key.</summary>
        public class TabTarget
        {
            public readonly string Id;          // stable stored/dispatch identity - NEVER rename (saved bindings key on it)
            public readonly string Label;
            public readonly string Description;
            public TabTarget(string id, string label, string description) { Id = id; Label = label; Description = description; }
        }

        // The bindable views, in display order within their group. Id is "Tab.<Name>" for a top-level view and
        // "Tab.<Parent>.<Sub>" for a second-level tab inside one. This is the source of truth for the editor
        // rows; the matching id -> view dispatch lives in MainWindow.registerTabShortcuts / dispatchTabShortcut.
        //
        // An id names a VIEW, not a place. Since 2026-08-03 a top-level view may sit on the main tab bar OR in
        // the File/Tools menus (its own window), and the user can move it either way in Settings > Main Page -
        // so the same binding has to work from wherever the view currently lives, and the ids deliberately did
        // NOT get renamed when the views moved (a saved binding keys on the id; renaming would silently orphan
        // every one of them). Hence the labels say "Settings", not "Settings tab".
        public static readonly TabTarget[] TabTargets = new[]
        {
            new TabTarget("Tab.Settings",     "Settings",       "Show Settings, wherever it lives - main tab or File menu."),
            new TabTarget("Tab.FeedsSpeeds",  "Feeds & Speeds", "Show Feeds & Speeds, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.StartJob",     "Setup",          "Show Setup, wherever it lives - main tab or menu."),
            new TabTarget("Tab.Job",          "Job",            "Show the Job view, wherever it lives - main tab or menu."),
            new TabTarget("Tab.Offsets",      "Offsets",        "Show Offsets, wherever it lives - main tab or menu."),
            new TabTarget("Tab.SDCard",       "SD Card",        "Show SD Card, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.Probing",      "Probing",        "Show Probing, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.WorkOrder",    "Work Order",     "Show Work Order, wherever it lives - main tab or menu."),
            new TabTarget("Tab.MachineSetup", "Machine Setup",  "Show Machine Setup, wherever it lives - main tab or File menu."),
            new TabTarget("Tab.HeightMap",    "Height Map",     "Show Height Map, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.LatheWizard",  "Lathe Tools",    "Show Lathe Tools, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.Calibration",  "Calibration",    "Show Calibration (stepper calibration and squareness), wherever it lives - main tab or Tools menu."),

            // The three tools the dissolved Tools tab used to carry. Their ids keep the old "Tab.Tools." prefix
            // so bindings made while they were sub-tabs still work; each is now a view in its own right (a
            // Tools menu window by default), not a sub-tab of anything - so they sit in this group, not their
            // own. The retired "Tab.Tools" container id itself is gone (AppConfig.ApplyOneTimeFixups strips it).
            new TabTarget("Tab.Tools.ToolTable", "Tool table",     "Show the tool table, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.Tools.Trinamic",  "Trinamic tuner", "Show the Trinamic tuner, wherever it lives - main tab or Tools menu."),
            new TabTarget("Tab.Tools.PID",       "PID tuner",      "Show the PID tuner, wherever it lives - main tab or Tools menu."),

            // NOTHING BELOW THE TOP LEVEL. Every second-level target - Settings pages, Machine Setup steps,
            // Probing / Lathe Tools / Odd Jobs tabs - was removed on 2026-08-03 at the user's direction: this
            // list is the top-level tab strip and the menus, one flat set, and nothing else. Adding a sub-page
            // target back would also reintroduce the group-per-parent clutter that motivated the removal.
            // AppConfig.ApplyOneTimeFixups strips any that were already saved - a binding that still fires
            // while being invisible here is worse than one that is gone.
        };

        // ---- categories (outline groups) ------------------------------------------------------

        /// <summary>The top-level VIEWS - what can sit on the tab strip (or be reached from the menu that
        /// hosts it when it is not on the bar). Tab.* ids.</summary>
        public const string TopLevelGroup = "Top Level Tabs";

        /// <summary>The built-in main-menu COMMANDS - Connect, File &gt; ..., Help &gt; ... - which are not
        /// views at all and cannot be placed on the tab strip.
        ///
        /// These used to share TopLevelGroup, on the reasoning that to the operator both are just
        /// "destinations". In practice it read as clutter: a list of tabs you can rearrange, with fifteen
        /// menu commands you cannot, interleaved alphabetically among them. Ordered immediately BEFORE the
        /// tabs so the two stay adjacent - they are related, just not the same thing.</summary>
        public const string MenuGroup = "Top Level Menu Items";

        private const int MenuOrder = 13;
        private const int TopLevelOrder = 14;

        /// <summary>Sort order for a group an ActionKeyBinder row named for itself. Anything unrecognised
        /// keeps the historical "UI zoom" slot, which is where these rows sat before the field existed.</summary>
        private static int GroupOrder(string group)
        {
            if (group == MenuGroup) return MenuOrder;
            if (group == TopLevelGroup) return TopLevelOrder;
            return 9;
        }

        private static void Categorize(BindingRow r)
        {
            if (r.IsJog) { r.Set("Jog", 0); return; }
            if (r.IsMacro) { r.Set("Macros", 11); return; }
            // ActionKeyBinder rows carry their own group where they want one (the main-menu commands name
            // TopLevelGroup); the original zoom/OBS entries predate that field and default to "UI zoom".
            // An ActionKeyBinder row carries its own group where it wants one (the main-menu commands name
            // MenuGroup); the original zoom/OBS entries predate that field and default to "UI zoom".
            if (r.IsZoomAction) { r.Set(r.ActionGroup ?? "UI zoom", GroupOrder(r.ActionGroup)); return; }
            // The top-level VIEWS. The main-menu commands are handled above and land in MenuGroup, which
            // sorts immediately before this one - adjacent, because they are related, but distinct, because
            // a tab can be moved on and off the strip and a File/Help command cannot.
            if (r.IsTabSwitch) { r.Set(TopLevelGroup, TopLevelOrder); return; }

            string m = r.Model.Method ?? string.Empty;

            if (m.StartsWith("DROControl.Zero")) r.Set("Zeroing", 8);
            else if (m.StartsWith("ProbingView.")) r.Set("Probing", 10);
            else if (m.Contains("JogStep") || m.Contains("JogFeed") ||
                     m.EndsWith("FeedInc") || m.EndsWith("FeedDec") ||
                     m.EndsWith("StepInc") || m.EndsWith("StepDec")) r.Set("Jog speed & step", 1);
            else if (m.Contains("Rapids")) r.Set("Rapids override", 5);
            else if (m.Contains("FeedOverride")) r.Set("Feed override", 4);
            else if (m.Contains("SpindleOverride")) r.Set("Spindle override", 6);
            else if (m.Contains("Flood") || m.Contains("Mist") || m.Contains("Fan")) r.Set("Coolant & aux", 7);
            else if (m.Contains("FeedRate")) r.Set("Feed rate", 3);
            else if (m.Contains("StartJob") || m.Contains("StopJob") || m.Contains("Home") ||
                     m.Contains("Unlock") || m.Contains("Reset") || m.Contains("FeedHold")) r.Set("Job control", 2);
            else if (m.Contains("OptionalStop") || m.Contains("SingleBlock") || m.Contains("ProbeConnected")) r.Set("Program", 9);
            else r.Set("Other", 12);
        }

        // ---- descriptions (tooltips) ----------------------------------------------------------

        private static readonly Dictionary<string, string> groupDescriptions = new Dictionary<string, string>
        {
            { "Jog", "Keys that jog each axis. Hold Ctrl for a single step, Shift for fast jog." },
            { "Jog speed & step", "Select or nudge the jog step size and jog feed rate." },
            { "Job control", "Run, stop and recover the current job." },
            { "Feed rate", "Nudge the programmed feed rate up or down." },
            { "Feed override", "Real-time feed rate override, as a percentage of the programmed feed." },
            { "Rapids override", "Real-time override of rapid (G0) traverse speed." },
            { "Spindle override", "Real-time override of spindle speed." },
            { "Coolant & aux", "Toggle coolant outputs and the auxiliary fan." },
            { "Zeroing", "Set the work-coordinate zero for an axis (or all axes)." },
            { "Program", "Program-level toggles (optional stop, single block, probe state), the console window, and the run strip's MDI and Status buttons." },
            { "Probing", "Start or stop probing and toggle the probe-connected state." },
            { ActionKeyBinder.CarveGroup, "The 3D view: mouse assignments for orbit/pan/zoom (with a Presets row - Classic or Fusion 360 - that sets all five), camera view keys, playback (Play/Pause/Stop - the keyboard's media keys are natural choices, if yours arrive as key presses) and draw toggles. Keys all unbound by default. Reset view and View options stay buttons on the view itself." },
            { MenuGroup, "The built-in main-menu commands - Connect, File and Help. These are not views and cannot be placed on the tab strip. All unbound by default; a menu command that is greyed out does nothing when its key is pressed." },
            { TopLevelGroup, "The views that can sit on the top-level tab strip. A key reaches its target wherever that target currently lives - as a tab, or on the menu that hosts it when it is off the bar - so moving something in Settings > Top-level tabs never costs it its shortcut. All unbound by default." },
            { "Macros", "Your macros, for a key on an imported keypad." },
            { "Other", "Additional actions." }
        };

        public static string GroupDescription(string name)
        {
            string d;
            return name != null && groupDescriptions.TryGetValue(name, out d) ? d : null;
        }

        private static readonly Dictionary<string, string> descriptions = new Dictionary<string, string>
        {
            { "JobControl.StartJob", string.Format("Start the loaded job, or resume after a {0}.", RunLabels.FeedHold) },
            { "JobControl.StopJob", "Stop the running job." },
            { "JobControl.Home", "Run the homing cycle." },
            { "JobControl.Unlock", "Clear an alarm / unlock the controller ($X)." },
            { "JobControl.Reset", "Soft-reset the controller (Ctrl-X)." },
            { "JobControl.ResetAndUnlock", "Soft-reset the controller, then clear the alarm ($X) once it restarts." },
            { "JobControl.FeedHold", "Pause motion." },
            { "JobControl.FeedRateUp", "Increase the programmed feed rate." },
            { "JobControl.FeedRateDown", "Decrease the programmed feed rate." },
            { "JobControl.FeedRateUpFine", "Increase the feed rate in a small step." },
            { "JobControl.FeedRateDownFine", "Decrease the feed rate in a small step." },
            { "DROControl.ZeroX", "Set the X work position to zero." },
            { "DROControl.ZeroY", "Set the Y work position to zero." },
            { "DROControl.ZeroZ", "Set the Z work position to zero." },
            { "DROControl.ZeroA", "Set the A work position to zero." },
            { "DROControl.ZeroB", "Set the B work position to zero." },
            { "DROControl.ZeroC", "Set the C work position to zero." },
            { "DROControl.ZeroU", "Set the U work position to zero." },
            { "DROControl.ZeroV", "Set the V work position to zero." },
            { "DROControl.ZeroW", "Set the W work position to zero." },
            { "DROControl.ZeroAxes", "Set all work positions to zero." },
            { "JogBaseControl.JogStep0", "Select jog step size preset 1." },
            { "JogBaseControl.JogStep1", "Select jog step size preset 2." },
            { "JogBaseControl.JogStep2", "Select jog step size preset 3." },
            { "JogBaseControl.JogStep3", "Select jog step size preset 4." },
            { "JogBaseControl.JogFeed0", "Select jog feed rate preset 1." },
            { "JogBaseControl.JogFeed1", "Select jog feed rate preset 2." },
            { "JogBaseControl.JogFeed2", "Select jog feed rate preset 3." },
            { "JogBaseControl.JogFeed3", "Select jog feed rate preset 4." },
            { "JogBaseControl.FeedInc", "Increase the jog feed rate." },
            { "JogBaseControl.FeedDec", "Decrease the jog feed rate." },
            { "JogBaseControl.StepInc", "Increase the jog step size." },
            { "JogBaseControl.StepDec", "Decrease the jog step size." },
            { "ProbingView.StartProbe", "Start the selected probing routine." },
            { "ProbingView.StopProbe", "Stop the running probing routine." },
            { "ProbingView.ProbeConnectedToggle", "Toggle the simulated probe-connected state." },
            { "KeypressHandler.FeedOverrideFinePlus", "Increase feed override by 1%." },
            { "KeypressHandler.FeedOverrideFineMinus", "Decrease feed override by 1%." },
            { "KeypressHandler.FeedOverrideCoarsePlus", "Increase feed override by 10%." },
            { "KeypressHandler.FeedOverrideCoarseMinus", "Decrease feed override by 10%." },
            { "KeypressHandler.FeedOverrideReset", "Reset feed override to 100%." },
            { "KeypressHandler.FeedOverrideRapidsMedium", "Set rapid override to the medium step." },
            { "KeypressHandler.FeedOverrideRapidsLow", "Set rapid override to the low step." },
            { "KeypressHandler.FeedOverrideRapidsReset", "Reset rapid override to 100%." },
            { "KeypressHandler.FloodOverrideToggle", "Toggle flood coolant (M7/M9)." },
            { "KeypressHandler.MistOverrideToggle", "Toggle mist coolant (M8/M9)." },
            { "KeypressHandler.Fan0Toggle", "Toggle the auxiliary fan output." },
            { "KeypressHandler.SpindleOverrideFinePlus", "Increase spindle override by 1%." },
            { "KeypressHandler.SpindleOverrideFineMinus", "Decrease spindle override by 1%." },
            { "KeypressHandler.SpindleOverrideCoarsePlus", "Increase spindle override by 10%." },
            { "KeypressHandler.SpindleOverrideCoarseMinus", "Decrease spindle override by 10%." },
            { "KeypressHandler.SpindleOverrideStop", string.Format("Stop the spindle while in {0}.", RunLabels.FeedHold) },
            { "KeypressHandler.ProbeConnectedToggle", "Toggle the simulated probe-connected state." },
            { "KeypressHandler.OptionalStopToggle", "Toggle optional stop (M1) handling." },
            { "KeypressHandler.SingleBlockToggle", "Toggle single-block (step one line at a time) mode." }
        };

        private static string Description(string method)
        {
            string d;
            if (method != null && descriptions.TryGetValue(method, out d))
                return d;
            return null;
        }

        private static string JogDescription(string axisLabel)
        {
            if (string.IsNullOrEmpty(axisLabel))
                return null;

            string letter = axisLabel.Substring(0, 1);
            string dir = axisLabel.Contains("+") ? "positive" : "negative";
            return string.Format("Jog the {0} axis in the {1} direction while the key is held.", letter, dir);
        }

        // ---- friendly labels ------------------------------------------------------------------

        private static readonly Dictionary<string, string> labels = new Dictionary<string, string>
        {
            { "JobControl.StartJob", RunLabels.CycleStart + " / resume job" },
            { "JobControl.StopJob", "Stop job" },
            { "JobControl.Home", "Home" },
            { "JobControl.Unlock", "Unlock (clear alarm)" },
            { "JobControl.Reset", "Reset (soft-reset)" },
            { "JobControl.ResetAndUnlock", "Reset and unlock" },
            { "JobControl.FeedHold", RunLabels.FeedHold },
            { "JobControl.FeedRateUp", "Feed rate +" },
            { "JobControl.FeedRateDown", "Feed rate −" },
            { "JobControl.FeedRateUpFine", "Feed rate + (fine)" },
            { "JobControl.FeedRateDownFine", "Feed rate − (fine)" },
            { "DROControl.ZeroX", "Zero X" },
            { "DROControl.ZeroY", "Zero Y" },
            { "DROControl.ZeroZ", "Zero Z" },
            { "DROControl.ZeroA", "Zero A" },
            { "DROControl.ZeroB", "Zero B" },
            { "DROControl.ZeroC", "Zero C" },
            { "DROControl.ZeroU", "Zero U" },
            { "DROControl.ZeroV", "Zero V" },
            { "DROControl.ZeroW", "Zero W" },
            { "DROControl.ZeroAxes", "Zero all axes" },
            { "JogBaseControl.JogStep0", "Jog step size 1" },
            { "JogBaseControl.JogStep1", "Jog step size 2" },
            { "JogBaseControl.JogStep2", "Jog step size 3" },
            { "JogBaseControl.JogStep3", "Jog step size 4" },
            { "JogBaseControl.JogFeed0", "Jog feed rate 1" },
            { "JogBaseControl.JogFeed1", "Jog feed rate 2" },
            { "JogBaseControl.JogFeed2", "Jog feed rate 3" },
            { "JogBaseControl.JogFeed3", "Jog feed rate 4" },
            { "JogBaseControl.FeedInc", "Jog feed +" },
            { "JogBaseControl.FeedDec", "Jog feed −" },
            { "JogBaseControl.StepInc", "Jog step +" },
            { "JogBaseControl.StepDec", "Jog step −" },
            { "ProbingView.StartProbe", "Start probe" },
            { "ProbingView.StopProbe", "Stop probe" },
            { "ProbingView.ProbeConnectedToggle", "Toggle probe connected" },
            { "KeypressHandler.FeedOverrideFinePlus", "Feed override +1%" },
            { "KeypressHandler.FeedOverrideFineMinus", "Feed override −1%" },
            { "KeypressHandler.FeedOverrideCoarsePlus", "Feed override +10%" },
            { "KeypressHandler.FeedOverrideCoarseMinus", "Feed override −10%" },
            { "KeypressHandler.FeedOverrideReset", "Feed override reset" },
            { "KeypressHandler.FeedOverrideRapidsMedium", "Rapids override: medium" },
            { "KeypressHandler.FeedOverrideRapidsLow", "Rapids override: low" },
            { "KeypressHandler.FeedOverrideRapidsReset", "Rapids override: reset" },
            { "KeypressHandler.FloodOverrideToggle", "Toggle flood coolant" },
            { "KeypressHandler.MistOverrideToggle", "Toggle mist coolant" },
            { "KeypressHandler.Fan0Toggle", "Toggle fan" },
            { "KeypressHandler.SpindleOverrideFinePlus", "Spindle override +1%" },
            { "KeypressHandler.SpindleOverrideFineMinus", "Spindle override −1%" },
            { "KeypressHandler.SpindleOverrideCoarsePlus", "Spindle override +10%" },
            { "KeypressHandler.SpindleOverrideCoarseMinus", "Spindle override −10%" },
            { "KeypressHandler.SpindleOverrideStop", "Spindle stop (during hold)" },
            { "KeypressHandler.ProbeConnectedToggle", "Toggle probe connected" },
            { "KeypressHandler.OptionalStopToggle", "Toggle optional stop (M1)" },
            { "KeypressHandler.SingleBlockToggle", "Toggle single block" }
        };

        private static string Label(string method)
        {
            string l;
            if (method != null && labels.TryGetValue(method, out l))
                return l;
            return Prettify(method);
        }

        private static string Prettify(string method)
        {
            if (string.IsNullOrEmpty(method))
                return "(action)";

            int dot = method.IndexOf('.');
            string name = dot >= 0 ? method.Substring(dot + 1) : method;

            var sb = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1]))
                    sb.Append(' ');
                sb.Append(c);
            }

            return sb.ToString();
        }

        public class ActionItem
        {
            public ControllerAction Action { get; }
            public string Label { get; }
            public string Description { get; }
            public ActionItem(ControllerAction action, string label, string description = null)
            {
                Action = action;
                Label = label;
                Description = description;
            }
        }

        public class ControllerRow : INotifyPropertyChanged
        {
            public XInputButton Button { get; }
            public string ButtonName { get; }
            public List<ActionItem> Choices { get; }   // per-button: the default action is marked with '*'

            private ControllerAction action;
            public ControllerAction Action
            {
                get { return action; }
                set { action = value; Notify(nameof(Action)); Notify(nameof(Description)); }
            }

            /// <summary>Description of the currently-selected action (for the row tooltip).</summary>
            public string Description
            {
                get
                {
                    var c = Choices == null ? null : Choices.FirstOrDefault(x => x.Action == action);
                    return c == null ? null : c.Description;
                }
            }

            private bool pressed;
            public bool Pressed
            {
                get { return pressed; }
                set { if (pressed != value) { pressed = value; Notify(nameof(Pressed)); } }
            }

            public ControllerRow(XInputButton button, string buttonName, ControllerAction action, List<ActionItem> choices)
            {
                Button = button;
                ButtonName = buttonName;
                this.action = action;
                Choices = choices;
            }

            public event PropertyChangedEventHandler PropertyChanged;
            private void Notify(string name)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        public class BindingRow : INotifyPropertyChanged
        {
            public KeypressHandler.KeyBinding Model { get; }
            public string Label { get; }
            public string Description { get; set; }
            public bool IsTabSwitch { get; set; }
            public bool IsZoomAction { get; set; }
            public bool IsMacro { get; set; }
            public string FixedKey { get; set; }      // a key set elsewhere, shown but not editable here (a macro's F key)

            /// <summary>What an imported keypad's key stores to mean this row. Null for a dropdown row.</summary>
            public string ActionId
            {
                get
                {
                    return IsChoice ? null
                         : IsJog || IsTabSwitch || IsZoomAction || IsMacro ? Model.Method
                         : Model.Method + "|" + (Model.Context ?? "null");
                }
            }
            public string ActionGroup { get; set; }   // ActionKeyBinder.ActionInfo.Group, when the entry names one
            public bool IsJog { get { return Model.IsJog; } }

            // ---- choice rows: a dropdown in the shortcut column instead of a key-capture button ----
            // A setting that LIVES IN a group, assigned like a key but from a fixed list - the jog
            // preset, the 3D view's mouse gestures. The operator's words (2026-12-15): "just because
            // they're on the mouse doesn't mean we can't treat them like keys."
            public List<string> Choices { get; private set; }
            public bool IsChoice { get { return Choices != null; } }
            private Func<string> getChoice;
            private Action<string> setChoice;
            public string SelectedChoice
            {
                get { return getChoice?.Invoke(); }
                set
                {
                    CNC.Core.DebugLog.Write("keymap", string.Format("choice '{0}': '{1}' -> '{2}'{3}",
                        Label, SelectedChoice, value,
                        setChoice == null ? " REFUSED: no setter" : value == null ? " REFUSED: null" : value == SelectedChoice ? " REFUSED: unchanged" : string.Empty));
                    if (setChoice == null || value == null || value == SelectedChoice)
                        return;
                    setChoice(value);
                    Notify(nameof(SelectedChoice));
                }
            }
            public void RefreshChoice() { Notify(nameof(SelectedChoice)); }

            // Within a group rows sort by SortKey; the "1|" default keeps alphabetical order for key
            // rows while letting choice rows pin themselves to the top of the group in a fixed order.
            public string SortKey { get; set; }

            public BindingRow(string label, List<string> choices, Func<string> get, Action<string> set)
                : this(new KeypressHandler.KeyBinding { Method = "choice:" + label, Context = "null", Key = Key.None, DefaultKey = Key.None }, label)
            {
                Choices = choices;
                getChoice = get;
                setChoice = set;
            }

            public string Category { get; private set; }
            public int CategoryOrder { get; private set; }
            public void Set(string category, int order) { Category = category; CategoryOrder = order; }

            public GroupRowState Group;   // owning outline group (for header change indication)

            // Value when the editor was first opened this session (the persisted / app-startup binding). Used
            // for the "modified" highlight, so a saved custom binding doesn't read as modified on every launch.
            public readonly Key StartupKey;
            public readonly ModifierKeys StartupModifiers;

            /// <summary>True when the binding differs from its factory default (drives Reset-to-default).</summary>
            public bool IsChanged
            {
                get { return Model.Key != Model.DefaultKey || Model.Modifiers != Model.DefaultModifiers; }
            }

            /// <summary>True when the binding differs from its value at first open (drives the highlight).</summary>
            public bool IsModified
            {
                // Tab-switch rows have no factory key (default = unbound), so any binding is a customization worth
                // flagging - and it must highlight the same whether it was set here or via right-click on the tab
                // (where StartupKey already captured the bound value, so the session-baseline test would miss it).
                // Keyed actions keep the session-baseline test so a saved custom binding doesn't light up on open.
                get { return IsTabSwitch ? IsChanged : (Model.Key != StartupKey || Model.Modifiers != StartupModifiers); }
            }

            /// <summary>True when a key is assigned (so Clear is meaningful).</summary>
            public bool IsBound { get { return Model.Key != Key.None || Keypads.KeysFor(ActionId) != null; } }

            public void ResetToDefault()
            {
                Model.Key = Model.DefaultKey;
                Model.Modifiers = Model.DefaultModifiers;
                Refresh();
            }

            private bool capturing;
            public bool Capturing
            {
                get { return capturing; }
                set { capturing = value; Notify(nameof(DisplayText)); }
            }

            public string DisplayText
            {
                get
                {
                    if (capturing)
                        return "Press keys…";
                    string key = Model.Key != Key.None ? ShortcutKey.ToDisplayString(Model.Key, Model.Modifiers) : FixedKey;
                    string pad = Keypads.KeysFor(ActionId);
                    return key == null ? pad ?? "—" : pad == null ? key : key + ",  " + pad;
                }
            }

            public BindingRow(KeypressHandler.KeyBinding model, string label)
            {
                Model = model;
                Label = label;
                SortKey = "1|" + label;
                StartupKey = model.Key;
                StartupModifiers = model.Modifiers;
            }

            public void Refresh()
            {
                Notify(nameof(DisplayText));
                Notify(nameof(IsChanged));
                Notify(nameof(IsModified));
                Notify(nameof(IsBound));
                if (Group != null)
                    Group.Recompute();
            }

            public event PropertyChangedEventHandler PropertyChanged;
            private void Notify(string name)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        /// <summary>Per-outline-group state so the group header can flag (and reset) modified bindings.</summary>
        public class GroupRowState : INotifyPropertyChanged
        {
            public string Name { get; }
            public string Description { get; }
            public int Count { get { return Rows.Count; } }
            public List<BindingRow> Rows { get; } = new List<BindingRow>();

            private bool modified;
            // Any row differs from its factory default (enables "Reset group to defaults").
            public bool Modified
            {
                get { return modified; }
                private set { if (modified != value) { modified = value; Notify(nameof(Modified)); } }
            }

            private bool hasModified;
            // Any row differs from its value at first open (drives the group-header highlight).
            public bool HasModified
            {
                get { return hasModified; }
                private set { if (hasModified != value) { hasModified = value; Notify(nameof(HasModified)); } }
            }

            public GroupRowState(string name, string description)
            {
                Name = name;
                Description = description;
            }

            public void Recompute()
            {
                Modified = Rows.Any(r => r.IsChanged);
                HasModified = Rows.Any(r => r.IsModified);
            }

            public event PropertyChangedEventHandler PropertyChanged;
            private void Notify(string name)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }
    }

    /// <summary>Maps an outline group name to its description for the group-header tooltip.</summary>
    public class KeyMapGroupTooltipConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            return KeyMapEditor.GroupDescription(value as string);
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>Maps an outline group name to its live GroupRowState (for header change-indication / reset).</summary>
    public class KeyMapGroupStateConverter : IValueConverter
    {
        public Dictionary<string, KeyMapEditor.GroupRowState> Lookup;

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            KeyMapEditor.GroupRowState gs;
            return Lookup != null && value is string && Lookup.TryGetValue((string)value, out gs) ? gs : null;
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    public class KeyMapGroupExpandedConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            return KeyMapEditor.IsGroupExpanded(value as string);
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
