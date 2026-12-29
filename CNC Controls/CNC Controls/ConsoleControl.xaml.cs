/*
 * ConsoleControl.xaml.cs - part of CNC Controls library for Grbl
 *
 * v0.01 / 2020-01-27 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2020, Io Engineering (Terje Io)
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
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ScrollBar - telling a user's scroll gesture from ours
using System.Windows.Documents;   // AdornerLayer - see the find-in-log highlighting
using System.Windows.Input;
using System.Windows.Media;   // VisualTreeHelper - same
using System.Windows.Threading;
using CNC.Core;

namespace CNC.Controls
{
    /// <summary>
    /// Interaction logic for ConsoleControl.xaml
    /// </summary>
    public partial class ConsoleControl : UserControl
    {
        // -1 = not navigating history (editing a fresh line); otherwise an index into the shared
        // GrblViewModel.MDIHistory (newest first), which both this prompt and the MDI strip feed.
        private int historyIndex = -1;

        public ConsoleControl()
        {
            InitializeComponent();

            // Handle keys in the tunnelling PreviewKeyDown (with handledEventsToo) so Up/Down
            // reach us before the TextBox/keyboard-navigation consumes them - a plain bubbling
            // KeyDown never sees the arrows on a focused single-line TextBox.
            txtInput.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(txtInput_KeyDown), true);

            // The scrollback refreshes on this timer, not per ResponseLog change - see FlushLog.
            logFlush = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            logFlush.Tick += (s, e) => FlushLog(false);
            logFlush.Start();
            DataContextChanged += (s, e) => HookLog();
            Loaded += (s, e) => HookLog();

            // Find-in-log highlighting is drawn in an adorner over the scrollback, so it has to be repainted
            // whenever what is on screen moves under it. ScrollChanged bubbles out of the TextBox's own
            // internal ScrollViewer, which is why this can be handled on the TextBox itself. Both are cheap
            // no-ops while nothing is being searched for (the adorner renders nothing without a query).
            txtOutput.AddHandler(ScrollViewer.ScrollChangedEvent,
                                 new ScrollChangedEventHandler((s, e) => _highlight?.InvalidateVisual()));
            txtOutput.SizeChanged += (s, e) => _highlight?.InvalidateVisual();

            // ---- Who moved the scrollback? ----
            // Following the tail is a USER INTENT, not something to re-read off the scroll offset (see
            // FlushLog). These are the only gestures that change it, and every one of them is a real input
            // event - a programmatic scroll cannot reach them. Preview, so a handled event still counts.
            txtOutput.PreviewMouseWheel += (s, e) => UserScrolled();
            txtOutput.PreviewKeyDown += (s, e) => { if (IsScrollKey(e.Key)) UserScrolled(); };
            txtOutput.PreviewMouseLeftButtonDown += (s, e) =>
            {
                // Pressing the scrollbar means "I am taking over" - stop following NOW rather than at the end
                // of the drag, or the next flush yanks the thumb out from under the mouse.
                if (IsWithinScrollBar(e.OriginalSource as DependencyObject))
                    SetFollowTail(false, "scrollbar pressed");
            };
            txtOutput.PreviewMouseLeftButtonUp += (s, e) => UserScrolled();

            // Resolve the adorner layer once there IS one - GetAdornerLayer returns null before the control
            // is in a rendered tree, and the console is built well before it is first shown.
            Loaded += (s, e) => RefreshHighlight();
        }

        // ---- Coalesced scrollback refresh ----
        //
        // Every response line lands in GrblViewModel.ResponseLog on the UI thread. Rebuilding the text
        // for each one (which the old binding did - the WHOLE 2000-line join plus a full TextBox.Text
        // re-set, twice per line once the trim's RemoveAt fired too) costs O(scrollback) per line, and a
        // dense job's response rate multiplied that into a saturated UI thread: no repaints, starved
        // input, and minutes of backlog draining after the job itself had finished. Marking a dirty flag
        // is all the per-line work now; the join happens at most four times a second, and not at all
        // while the console isn't on screen (it catches up the moment it becomes visible).

        private GrblViewModel logModel;
        private readonly DispatcherTimer logFlush;
        private bool logDirty;

        private void HookLog()
        {
            var m = DataContext as GrblViewModel;
            if (ReferenceEquals(m, logModel))
                return;
            if (logModel != null)
                logModel.ResponseLog.CollectionChanged -= ResponseLog_CollectionChanged;
            logModel = m;
            if (logModel != null)
            {
                logModel.ResponseLog.CollectionChanged += ResponseLog_CollectionChanged;
                logDirty = true;
                FlushLog(true);
            }
        }

        private void ResponseLog_CollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            logDirty = true;

            // Lines removed off the TOP shift every remaining line up by one, so a pixel offset held across the
            // flush points at different text afterwards. Count them and subtract the difference below. Both
            // sources land here: the 2000-line cap's RemoveAt(0) (GrblViewModel), and "Clear up to here".
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
                trimmedSinceFlush += e.OldItems == null ? 1 : e.OldItems.Count;
            else if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                trimmedSinceFlush = 0;   // Clear all - the old offset means nothing against an empty log
        }

        // ---- Follow the tail: an INTENT, not a measurement ----
        //
        // True = keep the newest line on screen. It starts true and is cleared by exactly one thing: the user
        // scrolling the log backwards themselves (wheel, scrollbar, PageUp/Home/arrows - see the constructor).
        // Scrolling back down to the bottom sets it again. Nothing the flush itself does can change it.
        //
        // This replaces re-deriving "am I at the bottom?" from txtOutput.VerticalOffset on every flush, which is
        // where the console's recurring jump-to-line-0 came from. That reading is only meaningful if a layout
        // pass ran between the previous flush's ScrollToEnd and this one's measurement, and on the pop-out MDI
        // Console window it does not: MainWindow.openConsole news the window up, sets DataContext - which fires
        // HookLog -> FlushLog straight away - and only THEN calls Show(). At that first flush the TextBox has no
        // template yet, so its internal ScrollViewer is null and ScrollToEnd is a silent no-op; the window then
        // lays out 2000 lines of text at offset 0. Every flush after that read offset 0 against a full extent,
        // concluded "the user has scrolled to the top", and dutifully restored offset 0 - forever. The window is
        // recreated on every start when it was left open, so it was stuck from launch, while the Console tab
        // (laid out before its first flush) looked fine. Two previous fixes (2026-09-06 and 2026-09-16) each
        // patched one side of the same measurement and left the other holding the snap.
        //
        // An intent flag is also self-healing: a ScrollToEnd that lands on a control with no ScrollViewer does
        // nothing and the next tick simply tries again, instead of being read back as a decision.
        private bool followTail = true;

        private void SetFollowTail(bool follow, string why)
        {
            if (followTail == follow)
                return;
            followTail = follow;
            DebugLog.Write("console", (follow ? "follow tail ON - " : "follow tail OFF - ") + why);
        }

        // Re-read where the user's gesture actually left the view, and follow again if it landed at the bottom.
        // Deferred to Background: the offset at the moment the input event arrives is still the PRE-gesture one -
        // the ScrollViewer applies a scroll during arrange, which runs at Render priority, above this.
        private void UserScrolled()
        {
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                bool atBottom = txtOutput.ExtentHeight <= txtOutput.ViewportHeight + 1.0 ||
                                txtOutput.VerticalOffset >= txtOutput.ExtentHeight - txtOutput.ViewportHeight - 1.0;
                SetFollowTail(atBottom, atBottom ? "user scrolled back to the bottom" : "user scrolled up");
            }), DispatcherPriority.Background);
        }

        private static bool IsScrollKey(Key k)
        {
            return k == Key.PageUp || k == Key.PageDown || k == Key.Up || k == Key.Down ||
                   k == Key.Home || k == Key.End;
        }

        private static bool IsWithinScrollBar(DependencyObject d)
        {
            while (d != null)
            {
                if (d is ScrollBar)
                    return true;
                d = VisualTreeHelper.GetParent(d);
            }
            return false;
        }

        // Lines dropped off the top since the last flush, and the line count that produced the current extent -
        // together they convert "the log scrolled under you" into the pixel correction the restore below needs.
        private int trimmedSinceFlush;
        private int lastLineCount;

        private void FlushLog(bool force)
        {
            if (!logDirty || logModel == null || (!force && !IsVisible))
                return;
            logDirty = false;

            // Assigning Text snaps the internal ScrollViewer to offset 0, so this method has to put the view back
            // afterwards. Where it goes is decided by followTail, NOT by measuring the offset we are about to
            // destroy - see the followTail comment for why measuring it was the bug.
            //
            // The scrolled-up case still needs the offset read BEFORE the replacement: afterwards it describes
            // the snap, not the user.
            double prevOffset = txtOutput.VerticalOffset, prevH = txtOutput.HorizontalOffset;
            double lineH = txtOutput.ExtentHeight / Math.Max(1, lastLineCount);
            int trimmed = trimmedSinceFlush;
            trimmedSinceFlush = 0;

            var log = logModel.ResponseLog;
            var sb = new System.Text.StringBuilder(log.Count * 16);
            foreach (var line in log)
                sb.AppendLine(line);   // same join the old converter produced, so line-index math holds
            txtOutput.Text = sb.ToString();
            lastLineCount = log.Count;

            if (followTail)
            {
                // Assigning Text also puts the caret at 0, and a focused TextBox brings its caret into view -
                // which would undo the scroll below. Park the caret at the end first so both agree.
                txtOutput.CaretIndex = txtOutput.Text.Length;
                txtOutput.ScrollToEnd();
            }
            else
            {
                // Hold the same TEXT still, not the same pixel offset: once the scrollback is at its cap every
                // line added drops one off the top, and an uncorrected offset would creep down the log at the
                // stream's rate. Horizontal offset is preserved verbatim - nothing shifts sideways.
                txtOutput.ScrollToVerticalOffset(Math.Max(0d, prevOffset - trimmed * lineH));
                txtOutput.ScrollToHorizontalOffset(prevH);
            }

            // Assigning Text invalidates every match offset we hold: new lines were appended, and once the
            // scrollback hits its cap the trim drops lines off the TOP, which shifts every offset left. Stale
            // offsets would highlight the wrong text, which is worse than highlighting none. Recompute against
            // the text we just wrote. Only while a search is actually running - see RecomputeMatches' caller
            // note; with an empty query this is a no-op and the console pays nothing for having the feature.
            if (_matchQuery.Length > 0)
            {
                int prev = _matchIndex >= 0 && _matchIndex < _matches.Count ? _matches[_matchIndex] : -1;
                RecomputeMatches();
                // Keep pointing at the same occurrence where we still can; otherwise fall back to the first.
                _matchIndex = prev >= 0 ? _matches.IndexOf(prev) : -1;
                if (_matchIndex < 0 && _matches.Count > 0)
                    _matchIndex = 0;
                RefreshHighlight();
                UpdateMatchUi();
            }
        }

        // LogOnly: hide the inline input prompt and show just the scrollback - used by the run-control
        // bar's console overlay, where the bar's command box is the input. Default false = full console
        // (input + log), as on the Console tab.
        public static readonly DependencyProperty LogOnlyProperty = DependencyProperty.Register(
            nameof(LogOnly), typeof(bool), typeof(ConsoleControl), new PropertyMetadata(false, OnLogOnlyChanged));

        public bool LogOnly
        {
            get { return (bool)GetValue(LogOnlyProperty); }
            set { SetValue(LogOnlyProperty, value); }
        }

        private static void OnLogOnlyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var c = (ConsoleControl)d;
            c.inputRow.Visibility = (bool)e.NewValue ? Visibility.Collapsed : Visibility.Visible;
        }

        // Terminal-style prompt: route the typed line through the same MDI command the global
        // MDI strip uses (it echoes the command into ResponseLog), recording it in the shared
        // MDIHistory; Up/Down recall it.
        private void txtInput_KeyDown(object sender, KeyEventArgs e)
        {
            var model = DataContext as GrblViewModel;
            var tb = sender as TextBox;
            if (model == null || tb == null)
                return;

            switch (e.Key)
            {
                case Key.Return:
                    {
                        // Send each line: a single typed line is the common case, but a MULTI-LINE PASTE sends
                        // every non-empty line in order (one MDI command each) - so you can paste a block of
                        // commands and fire them all with one Enter.
                        var lines = tb.Text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
                        bool sent = false;
                        if (model.MDICommand.CanExecute(null))
                        {
                            if (model.GrblError != 0)
                                model.ExecuteCommand("");   // clear a pending error first, as the MDI strip does
                            foreach (var raw in lines)
                            {
                                string cmd = raw.Trim();
                                if (cmd.Length == 0)
                                    continue;
                                model.MDICommand.Execute(cmd);
                                model.AddMDIHistory(cmd);
                                sent = true;
                            }
                        }
                        if (sent)
                        {
                            tb.Clear();
                            historyIndex = -1;
                            // The command's echo and its response are about to land in the log; the console
                            // should be looking at them, not at wherever it was scrolled. See FlushLog.
                            SetFollowTail(true, "MDI command sent");
                            txtOutput.ScrollToEnd();
                        }
                        e.Handled = true;
                    }
                    break;

                case Key.Up:
                    RecallHistory(tb, true);
                    e.Handled = true;
                    break;

                case Key.Down:
                    RecallHistory(tb, false);
                    e.Handled = true;
                    break;

                case Key.Escape:
                    // Only consume Esc when there is something to clear. On an empty box it must keep
                    // bubbling so ConsoleWindow's own handler can hide the window - two-stage: Esc clears
                    // the line, Esc again closes the console. Handling it unconditionally (as this did)
                    // meant Esc did nothing visible whenever the input was already empty, which is most of
                    // the time. See ConsoleWindow.OnKeyDown.
                    if (tb.Text.Length == 0)
                        break;
                    tb.Clear();
                    historyIndex = -1;
                    e.Handled = true;
                    break;
            }
        }

        private void RecallHistory(TextBox tb, bool older)
        {
            var hist = (DataContext as GrblViewModel)?.MDIHistory;
            if (hist == null || hist.Count == 0)
                return;

            // hist[0] is the most recent. Up steps to older entries; Down steps back toward the
            // (empty) edit line. historyIndex == -1 is the fresh line.
            historyIndex = older ? Math.Min(historyIndex + 1, hist.Count - 1)
                                 : Math.Max(historyIndex - 1, -1);

            tb.Text = historyIndex < 0 ? string.Empty : hist[historyIndex];
            tb.CaretIndex = tb.Text.Length;
        }

        // Put the cursor in the command prompt as soon as the console becomes visible (tab
        // switch or pop-out window shown) so it can be typed into immediately. Deferred to Input
        // priority so the element is laid out/focusable first.
        private void ConsoleControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                FlushLog(true);   // catch up on whatever arrived while hidden
                // Not with a touch screen: focus in a text box opens the Windows keyboard over the page, on every
                // switch to the Job tab. Tapping the box, or the MDI Console button, still puts the cursor there.
                if (Tablet.TabletDevices.Count == 0)
                    Dispatcher.BeginInvoke(new System.Action(() => txtInput.Focus()), DispatcherPriority.Input);
            }
        }

        private void btn_Clear(object sender, RoutedEventArgs e)
        {
            SetFollowTail(true, "log cleared");   // an empty log has no "where I was" to hold
            (DataContext as GrblViewModel).ResponseLog.Clear();
        }

        // Output-window right-click menu. Capture which line was clicked so "Clear up to here" knows where.
        private int _rightClickLine = -1;

        private void Output_RightDown(object sender, MouseButtonEventArgs e)
        {
            var tb = sender as TextBox;
            int ci = tb.GetCharacterIndexFromPoint(TouchHoldMenu.HeldPoint(tb) ?? e.GetPosition(tb), true);
            _rightClickLine = ci >= 0 ? tb.GetLineIndexFromCharacterIndex(ci) : -1;
        }

        private void OutClearAll_Click(object sender, RoutedEventArgs e)
        {
            SetFollowTail(true, "log cleared");
            (DataContext as GrblViewModel)?.ResponseLog.Clear();
        }

        private void OutClearToHere_Click(object sender, RoutedEventArgs e)
        {
            var log = (DataContext as GrblViewModel)?.ResponseLog;
            if (log == null || _rightClickLine < 0)
                return;
            int n = Math.Min(_rightClickLine + 1, log.Count);   // remove the clicked line and everything above it
            for (int i = 0; i < n; i++)
                log.RemoveAt(0);
        }

        private void OutSave_Click(object sender, RoutedEventArgs e)
        {
            var log = (DataContext as GrblViewModel)?.ResponseLog;
            if (log == null)
                return;
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*", FileName = "console.txt" };
            if (dlg.ShowDialog() == true)
                System.IO.File.WriteAllLines(dlg.FileName, log);
        }

        private void consoleOption_Click(object sender, RoutedEventArgs e)
        {
            // Preserve all three console checkbox states for the next session
            // (the IsChecked bindings have already updated the model)
            if (AppConfig.Settings.Base != null)
            {
                var model = DataContext as GrblViewModel;
                AppConfig.Settings.Base.ConsoleVerbose = model.ResponseLogVerbose;
                AppConfig.Settings.Base.ConsoleFilterRT = model.ResponseLogFilterRT;
                AppConfig.Settings.Base.ConsoleShowRTAll = model.ResponseLogShowRTAll;
                AppConfig.Settings.Save();
            }
        }

        // ---- Text sizes. Two independent settings, two steppers: the scrollback (Config.ConsoleFontSize)
        //      and the MDI input line (Config.ConsoleInputFontSize). They were one value with the input
        //      hardcoded at 11; the input is what you type g-code into and read back before pressing Enter,
        //      so it gets its own size and its own buttons rather than following the log's. ----

        private void FontSmaller_Click(object sender, RoutedEventArgs e) { AdjustFont(-1d); }
        private void FontLarger_Click(object sender, RoutedEventArgs e) { AdjustFont(1d); }

        private void InputFontSmaller_Click(object sender, RoutedEventArgs e) { AdjustInputFont(-1d); }
        private void InputFontLarger_Click(object sender, RoutedEventArgs e) { AdjustInputFont(1d); }

        private void AdjustFont(double delta)
        {
            var b = AppConfig.Settings.Base;
            if (b == null)
                return;
            b.ConsoleFontSize = b.ConsoleFontSize + delta;   // clamped 6-32 in the setter
            AppConfig.Settings.Save();
        }

        private void AdjustInputFont(double delta)
        {
            var b = AppConfig.Settings.Base;
            if (b == null)
                return;
            b.ConsoleInputFontSize = b.ConsoleInputFontSize + delta;   // clamped 8-48 in the setter
            AppConfig.Settings.Save();
        }

        // ---- Find in log: search the console scrollback, highlight/scroll each match, n-of-m + up/down / F3-F4 ----

        private readonly List<int> _matches = new List<int>();   // character offsets of each match in txtOutput
        private int _matchIndex = -1;
        private string _matchQuery = string.Empty;
        private SearchHighlightAdorner _highlight;

        // The adorner layer only exists once we are in a visual tree that has one, and this control is hosted
        // three ways (Console tab, floating console window, run-control overlay), so resolve it lazily and
        // tolerate not getting one rather than assuming.
        private SearchHighlightAdorner Highlight()
        {
            if (_highlight != null)
                return _highlight;

            var layer = AdornerLayer.GetAdornerLayer(txtOutput);
            if (layer == null)
            {
                // Say so rather than drawing nothing in silence. Without a layer the highlighting simply does
                // not appear, which looks exactly like "the search is broken again" - the one report this whole
                // change exists to answer. A Window's default template supplies an AdornerDecorator, so this
                // should not happen in any of the three hosts; if it ever does, the log names it.
                DebugLog.Write("ui", "console find: no adorner layer over the scrollback - match highlighting is unavailable");
                return null;
            }

            _highlight = new SearchHighlightAdorner(txtOutput);
            layer.Add(_highlight);
            return _highlight;
        }

        // Push the current match set at the adorner. Called after every search, nav, scroll and log flush.
        private void RefreshHighlight()
        {
            var h = Highlight();
            if (h == null)
                return;

            if (_matchQuery.Length == 0 || _matches.Count == 0)
                h.Clear();
            else
                h.SetMatches(_matches, _matchQuery.Length, _matchIndex);
        }

        private void searchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            RunSearch(searchBox.Text);
        }

        private void searchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Return) { NavMatch(1); e.Handled = true; }
            else if (e.Key == Key.F3) { NavMatch(1); e.Handled = true; }
            else if (e.Key == Key.F4) { NavMatch(-1); e.Handled = true; }
        }

        private void Console_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F3) { NavMatch(1); e.Handled = true; }
            else if (e.Key == Key.F4) { NavMatch(-1); e.Handled = true; }
        }

        private void btnMatchNext_Click(object sender, RoutedEventArgs e) { NavMatch(1); }
        private void btnMatchPrev_Click(object sender, RoutedEventArgs e) { NavMatch(-1); }

        // (Re)compute all match offsets for the current query against the live scrollback text.
        private void RunSearch(string query)
        {
            _matches.Clear();
            _matchIndex = -1;
            _matchQuery = query ?? string.Empty;

            string text = txtOutput.Text ?? string.Empty;
            if (_matchQuery.Length > 0)
            {
                int i = 0;
                while ((i = text.IndexOf(_matchQuery, i, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    _matches.Add(i);
                    i += _matchQuery.Length;
                }
            }

            if (_matches.Count > 0)
            {
                _matchIndex = 0;
                SelectMatch();
            }
            else
            {
                txtOutput.Select(txtOutput.SelectionStart, 0);
                // Emptying the search box means the user is done reading matches: if the view is sitting at the
                // bottom, resume following. Same rule as any other gesture - decided from where they left it.
                if (_matchQuery.Length == 0)
                    UserScrolled();
            }

            RefreshHighlight();
            UpdateMatchUi();
        }

        // Step to the next (+1) / previous (-1) match, wrapping. Re-runs the search first so matches stay in
        // sync with a scrollback that may have grown since the last keystroke.
        private void NavMatch(int dir)
        {
            if (_matchQuery.Length == 0)
                return;

            // Recompute against current text; keep the caret near where we were.
            int prev = _matchIndex >= 0 && _matchIndex < _matches.Count ? _matches[_matchIndex] : -1;
            RecomputeMatches();
            if (_matches.Count == 0)
            {
                RefreshHighlight();
                UpdateMatchUi();
                return;
            }

            if (prev >= 0)
                _matchIndex = _matches.IndexOf(prev);
            if (_matchIndex < 0)
                _matchIndex = 0;

            _matchIndex = ((_matchIndex + dir) % _matches.Count + _matches.Count) % _matches.Count;
            SelectMatch();
            RefreshHighlight();
            UpdateMatchUi();
        }

        private void RecomputeMatches()
        {
            _matches.Clear();
            string text = txtOutput.Text ?? string.Empty;
            if (_matchQuery.Length == 0)
                return;
            int i = 0;
            while ((i = text.IndexOf(_matchQuery, i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                _matches.Add(i);
                i += _matchQuery.Length;
            }
        }

        private void SelectMatch()
        {
            if (_matchIndex < 0 || _matchIndex >= _matches.Count)
                return;
            int start = _matches[_matchIndex];
            // Jumping to a match is the user asking to look at that match - stop following, or the next flush
            // (250 ms away, on a live stream) drags them straight back to the bottom off it.
            SetFollowTail(false, "search match selected");
            txtOutput.Select(start, _matchQuery.Length);
            int line = txtOutput.GetLineIndexFromCharacterIndex(start);
            if (line >= 0)
                txtOutput.ScrollToLine(line);
        }

        private void UpdateMatchUi()
        {
            btnMatchPrev.IsEnabled = btnMatchNext.IsEnabled = _matches.Count > 0;
            txtMatchCount.Text = _matches.Count > 0
                ? string.Format("{0} of {1}", _matchIndex + 1, _matches.Count)
                : (_matchQuery.Length > 0 ? "no matches" : string.Empty);
        }

        /// <summary>
        /// Put the caret in the MDI input. Called when the console is opened FOR typing (the run
        /// strip's "MDI Console" button) rather than merely shown - opening it and leaving focus
        /// elsewhere means the first thing typed goes nowhere.
        /// </summary>
        public void FocusInput()
        {
            txtInput.Focus();
            System.Windows.Input.Keyboard.Focus(txtInput);
            txtInput.CaretIndex = txtInput.Text == null ? 0 : txtInput.Text.Length;
        }
    }
}
