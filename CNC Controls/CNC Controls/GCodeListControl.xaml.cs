/*
 * GcodeListControl.xaml.cs - part of CNC Controls library for Grbl
 *
 * v0.47 / 2025-12-25 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2020-2025, Io Engineering (Terje Io)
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

using System.Data;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Microsoft.Win32;
using CNC.Core;
using CNC.GCode;

namespace CNC.Controls
{
    /// <summary>
    /// Interaction logic for GCodeListControl.xaml
    /// </summary>
    public partial class GCodeListControl : UserControl
    {
        public ScrollViewer scroll = null;
        private ObservableCollection<GCodeBlock> _program;   // null = show the loaded job (GCode.File)

        // Mint marks the view that is the streamer's configured input source (what Cycle Start will run).
        private static readonly Brush MintBrush = MakeFrozen(Color.FromRgb(0xE4, 0xF6, 0xE6));
        private static Brush MakeFrozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public GCodeListControl()
        {
            InitializeComponent();

            ctxMenu.DataContext = this;
            // Re-mark the source highlight whenever the active program changes (a wizard tab set/cleared, a job
            // loaded), even on views whose own program didn't change (e.g. the loaded-job view).
            MacroProcessor.ActiveProgramChanged += RefreshSourceHighlight;
            Unloaded += (s, e) => MacroProcessor.ActiveProgramChanged -= RefreshSourceHighlight;

            // Press and hold. The finger going down can select the line under it, so what was selected before
            // is noted first: holding a line of a multi-line selection opens the menu for all of it.
            grdGCode.PreviewStylusDown += (s, e) =>
            {
                _selectedBeforeTouch = grdGCode.SelectedItems.Count < 1000 ? grdGCode.SelectedItems.Cast<object>().ToList() : null;
            };
            _touchMenu = new TouchHoldMenu(grdGCode, held => { SelectHeldLine(held); PrepareMenu(); });

            // The same for the mouse. A right-click does not select by itself, and the menu is about the
            // selected line - so without this it would act on some other line, or not offer the line items.
            grdGCode.ContextMenuOpening += (s, e) =>
            {
                var source = e.OriginalSource as DependencyObject;
                var row = source as DataGridRow ?? UIUtils.TryFindParent<DataGridRow>(source);
                if (row != null && !row.IsSelected)
                    grdGCode.SelectedItem = row.Item;
                if (!PrepareMenu() && UIUtils.TryFindParent<Expander>(source) == null)
                    e.Handled = true;       // nothing applies: no menu (a section heading has a menu of its own)
            };

            // Tap or click the list while it is empty to load a program. Both halves of the click have to land
            // here: a tap that closes the open menu only delivers the second.
            grdGCode.AddHandler(MouseLeftButtonDownEvent, new System.Windows.Input.MouseButtonEventHandler((s, e) =>
                _pressedEmptyList = IsEmptyListClick(e)), true);
            grdGCode.AddHandler(MouseLeftButtonUpEvent, new System.Windows.Input.MouseButtonEventHandler((s, e) =>
            {
                bool clicked = _pressedEmptyList && IsEmptyListClick(e);
                _pressedEmptyList = false;
                if (clicked)    // deferred, so the click is over and done with before a dialog opens on top of it
                    Dispatcher.BeginInvoke(new System.Action(LoadProgram), System.Windows.Threading.DispatcherPriority.Background);
            }), true);
        }

        private bool _pressedEmptyList = false;

        private bool IsEmptyListClick(System.Windows.Input.MouseButtonEventArgs e)
        {
            return grdGCode.Items.Count == 0 && CanLoadProgram &&
                    !(e.OriginalSource is System.Windows.Controls.Primitives.DataGridColumnHeader) &&
                    UIUtils.TryFindParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(e.OriginalSource as DependencyObject) == null;
        }

        // Only the view of the loaded job loads a file, and never while a job runs or another load is under
        // way. The File menu is disabled as a whole while a job runs.
        private bool CanLoadProgram
        {
            get
            {
                var model = DataContext as GrblViewModel;
                return _program == null && model != null && !model.IsJobRunning && !model.IsLoading;
            }
        }

        private void LoadProgram()
        {
            if (CanLoadProgram)
                GCode.File.Open();
        }

        private void LoadProgram_Click(object sender, RoutedEventArgs e)
        {
            LoadProgram();
        }

        private void sectionMenu_Opened(object sender, RoutedEventArgs e)
        {
            foreach (var item in ((ContextMenu)sender).Items.OfType<MenuItem>())
                if (item.Tag as string == "load")
                    Show(item, CanLoadProgram);
        }

        private readonly TouchHoldMenu _touchMenu;
        private List<object> _selectedBeforeTouch = null;

        private void SelectHeldLine(DependencyObject held)
        {
            _explainShow?.Stop();
            explainPopup.IsOpen = false;    // the menu is taking its place

            var row = held as DataGridRow ?? UIUtils.TryFindParent<DataGridRow>(held);
            if (row == null)
                return;                     // a section heading, or the empty part of the list

            if (_selectedBeforeTouch != null && _selectedBeforeTouch.Contains(row.Item))
            {
                if (_selectedBeforeTouch.Count != grdGCode.SelectedItems.Count)
                {
                    grdGCode.SelectedItems.Clear();
                    foreach (var item in _selectedBeforeTouch)
                        grdGCode.SelectedItems.Add(item);
                }
            }
            else if (!row.IsSelected)
                grdGCode.SelectedItem = row.Item;
        }

        // The program this view renders. A program is just a list of G-code blocks - loaded file or wizard,
        // all the same. Pass null to fall back to the loaded job. Cuts the old hard-wired tie to GCode.File.
        public void SetProgram(ObservableCollection<GCodeBlock> blocks)
        {
            _program = blocks;
            object list = (object)_program ?? GCode.File.Data;
            if (list is System.Collections.IEnumerable en)
                AssignBlockNumbers(en);
            grdGCode.DataContext = list;
            ApplyGrouping(_program == null && ((DataContext as GrblViewModel)?.HasOutline ?? false));
            RefreshSourceHighlight();
            RefreshDataColumnWidth();   // swapping the bound collection is a row change like any other
        }

        // Block column = a continuous program line-number sequence: jump to an explicit N word when a line carries
        // one, otherwise continue previous + 1 (so O<...> calls, comments and any unnumbered line get a sensible,
        // in-sequence number). Runs on the displayed collection each SetProgram; BlockDisplay only raises a change
        // when it actually differs, so re-binds during a run do not churn the grid.
        private static void AssignBlockNumbers(System.Collections.IEnumerable blocks)
        {
            long n = 0;
            foreach (var o in blocks)
                if (o is GCodeBlock b)
                {
                    n = b.HasExplicitLineNum ? b.ExplicitLineNum : n + 1;
                    b.BlockDisplay = n.ToString();
                }
        }

        // Mint the background only when this view shows the streamer's configured input source: the active
        // wizard program when one is set, otherwise the loaded job. So exactly the program Cycle Start will run
        // is highlighted - a wizard's program view goes mint and the loaded-job view does not, and vice versa.
        private void RefreshSourceHighlight()
        {
            bool isSource = MacroProcessor.ActiveRun != null
                ? _program != null                                // the active wizard program's view
                : _program == null && GCode.File.IsLoaded;        // the loaded-job view

            grdGCode.Background = isSource ? MintBrush : Brushes.Transparent;
            grdGCode.RowBackground = isSource ? MintBrush : Brushes.White;
        }

        #region Dependency properties

        public static readonly DependencyProperty SingleSelectedProperty = DependencyProperty.Register(nameof(SingleSelected), typeof(bool), typeof(GCodeListControl), new PropertyMetadata(false));
        public bool SingleSelected
        {
            get { return (bool)GetValue(SingleSelectedProperty); }
            private set { SetValue(SingleSelectedProperty, value); }
        }

        public static readonly DependencyProperty MultipleSelectedProperty = DependencyProperty.Register(nameof(MultipleSelected), typeof(bool), typeof(GCodeListControl), new PropertyMetadata(false));
        public bool MultipleSelected
        {
            get { return (bool)GetValue(MultipleSelectedProperty); }
            private set { SetValue(MultipleSelectedProperty, value); }
        }
        #endregion

        // Plain-language explanation tooltip. Computed lazily on open for just the hovered row (never
        // precomputed - a program can be 300k+ lines). If the hovered row is part of a multi-row selection,
        // explain every selected line; otherwise explain the one line. Uses the loaded program's parsed
        // tokens (GCode.File.Tokens, keyed to a block by LineNumber); a view without matching tokens (e.g.
        // a wizard's own program) falls back to describing the raw text.
        // --- Hover explanation balloon (interactive Popup - click to copy) ------------------------------
        // A ToolTip can't be moused into and clicked, so the explanation is a StaysOpen Popup driven by two
        // hover timers: show ~450 ms after the pointer settles on a row; close ~250 ms after it leaves the row
        // AND the balloon (the gap lets the pointer travel onto the balloon to click it).
        private System.Windows.Threading.DispatcherTimer _explainShow, _explainClose;
        // Watchdog for a balloon that was opened and then never told to close. See EnsureExplainTimers.
        private System.Windows.Threading.DispatcherTimer _explainWatch;
        private int _explainIdleTicks;
        private DataGridRow _hoverRow;
        // Captured at MouseEnter, not re-read from _hoverRow.Item when the (450ms-delayed) show-timer fires -
        // EnableRowVirtualization means the SAME DataGridRow container can be recycled onto a DIFFERENT
        // GCodeBlock while the timer is pending (a scroll swaps a container's Item without a matching
        // MouseLeave/MouseEnter pair, since the container itself never physically left the pointer), which
        // was showing the explanation for whatever line the row got recycled to - usually adjacent to, not
        // the line the pointer was actually still resting on. Pinning the block at the moment of entry means
        // the explanation always matches what the user pointed at, not whatever the container recycled to.
        private GCodeBlock _hoverBlock;
        private string _explainText = string.Empty;

        private void EnsureExplainTimers()
        {
            if (_explainShow != null)
                return;
            _explainShow = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(450) };
            _explainShow.Tick += (s, e) => { _explainShow.Stop(); ShowExplain(); };
            _explainClose = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(250) };
            _explainClose.Tick += (s, e) => { _explainClose.Stop(); explainPopup.IsOpen = false; };

            // The only close path above is the anchor row's OWN MouseLeave, so an event that never arrives
            // strands a StaysOpen popup permanently - anchored to a DataGridRow that may not even exist any
            // more, which leaves no way to dismiss it short of restarting. That is not hypothetical here:
            // _hoverBlock's note directly above already records that virtualization recycles a container onto
            // a different block WITHOUT a matching MouseLeave/MouseEnter pair, and the end of a job
            // re-templates every row at once as Sent flips to "ok". Seen 2026-08-06 - a work order finished
            // and left the balloon on screen, undismissable.
            //
            // Rather than chase each way an event can go missing, watch the thing that actually matters: is
            // anyone using this balloon? Closing only after NEITHER the anchor row NOR the balloon has been
            // under the pointer for two consecutive ticks means it cannot fire while the balloon is genuinely
            // being read, nor during the 250ms grace the pointer gets to travel onto it.
            _explainWatch = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(1) };
            _explainWatch.Tick += (s, e) =>
            {
                if (!explainPopup.IsOpen)
                {
                    _explainWatch.Stop();
                    return;
                }

                bool inUse = (_hoverRow != null && _hoverRow.IsMouseOver) || explainPopup.IsMouseOver;
                _explainIdleTicks = inUse ? 0 : _explainIdleTicks + 1;
                if (_explainIdleTicks >= 2)
                {
                    _explainWatch.Stop();
                    explainPopup.IsOpen = false;
                }
            };
        }

        private void Row_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            EnsureExplainTimers();
            _hoverRow = sender as DataGridRow;
            _hoverBlock = _hoverRow?.Item as GCodeBlock;
            _explainClose.Stop();
            _explainShow.Stop();
            if (_hoverBlock != null)
                _explainShow.Start();
        }

        private void Row_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _explainShow.Stop();
            if (explainPopup.IsOpen)
                _explainClose.Start();   // grace period to let the pointer reach the balloon
        }

        private void ShowExplain()
        {
            var block = _hoverBlock;
            if (block == null || _hoverRow == null || !_hoverRow.IsMouseOver)
                return;
            if (TouchHoldMenu.IsFingerDown)
                return;     // a finger still down is holding for the menu; a tap has lifted by now
            _explainText = BuildExplanation(block);
            explainText.Text = _explainText;
            explainHint.Text = "click to copy";
            explainPopup.PlacementTarget = _hoverRow;
            explainPopup.IsOpen = false;   // force a reposition when moving between rows
            explainPopup.IsOpen = true;
            _explainIdleTicks = 0;
            _explainWatch.Start();
        }

        private void ExplainPopup_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _explainClose?.Stop();   // pointer is on the balloon - keep it open
        }

        private void ExplainPopup_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _explainClose?.Start();
        }

        private void ExplainPopup_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                System.Windows.Clipboard.SetText(_explainText ?? string.Empty);
                explainHint.Text = "copied ✓";
            }
            catch { }
            e.Handled = true;
        }

        private string BuildExplanation(GCodeBlock block)
        {
            // A background load is still appending blocks on a worker thread - not wrong to explain a block
            // that's already in the grid (its own Tokens are set at construction, before it's ever added -
            // see GCodeJob.ParseFileLines/AddBlock), just politely say so rather than explain a half-loaded
            // program that's still visibly changing under the pointer.
            if ((DataContext as GrblViewModel)?.IsLoading == true)
                return "Program is still loading…";

            var selected = grdGCode.SelectedItems;

            // Multi-row selection that includes the hovered row -> line-by-line breakdown of the selection.
            if (selected != null && selected.Count > 1 && selected.Contains(block))
            {
                var blocks = selected.OfType<GCodeBlock>().ToList();
                blocks.Sort((a, b) => a.LineNum.CompareTo(b.LineNum));   // program order, not click order
                return GCodeExplainer.ExplainSelection(blocks, blocks.ToDictionary(b => b.LineNum, b => b.Tokens));
            }

            // Each block carries exactly the tokens the parser generated FOR IT (set at construction time -
            // see GCodeBlock.Tokens) - no line-number matching against a global token list needed, and so no
            // risk of a coincidental match against an unrelated line's explicit N-word (see Tokens' comment).
            return GCodeExplainer.ExplainBlock(block, block.Tokens);
        }

        private void grdGCode_Drag(object sender, DragEventArgs e)
        {
            GCode.File.Drag(sender, e);
        }

        private void grdGCode_Drop(object sender, DragEventArgs e)
        {
            GCode.File.Drop(sender, e);
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            scroll = UIUtils.GetScrollViewer(grdGCode);
            grdGCode.DataContext = (object)_program ?? GCode.File.Data;
            if (DataContext is GrblViewModel)
            {
                (DataContext as GrblViewModel).PropertyChanged += GCodeListControl_PropertyChanged;
                ApplyGrouping(_program == null && (DataContext as GrblViewModel).HasOutline);
            }
            RefreshSourceHighlight();

            // Rows can appear WITHOUT a file load: Work Order's Run pushes its generated program straight
            // into the bound collection, and the wizards call SetProgram. Neither toggles IsLoading, so the
            // recalculation below never ran on those paths and the Data column stayed a stub until the user
            // nudged a column splitter. ItemContainerGenerator raises this however the items change and
            // whichever collection is bound, so this one hook covers the file load, the Work Order handoff,
            // SetProgram, and the empty-at-startup case that the Loaded call alone could never fix.
            // The source highlight rides the same hook, for the same reason. It is derived from
            // GCode.File.IsLoaded - which is simply "are there any blocks" - so it becomes wrong the moment
            // rows appear and nothing recomputes it. Loading a file did exactly that: the list rendered
            // white, and only a tab switch (which pokes MacroProcessor and raises ActiveProgramChanged) put
            // it right. Assigning the same frozen brush again is a no-op, so this is safe to run per batch.
            grdGCode.ItemContainerGenerator.ItemsChanged += (s, ea) => { RefreshDataColumnWidth(); RefreshSourceHighlight(); };

            // The Data column has a worked-out pixel width, so it must follow anything that changes the room
            // available: the list being resized, and a section being opened or closed (which can bring the
            // vertical scrollbar in or out, and realizes the first rows and with them the row header).
            grdGCode.SizeChanged += (s, ea) => RefreshDataColumnWidth();
            grdGCode.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, ea) =>
            {
                if (ea.ViewportWidthChange != 0d || ea.ExtentHeightChange != 0d)
                    RefreshDataColumnWidth();
            }));

            RefreshDataColumnWidth();
        }

        private bool _widthRefreshPending = false;

        // Give the Data column all the width the other columns leave.
        //
        // This is arithmetic rather than Width="*" because WPF shares star widths out across realized ROWS.
        // With none on screen the columns keep their minimums, and nothing revisits them when rows do turn up.
        // That happened with no program loaded (2026-08-04) and again with a sectioned program, whose sections
        // all start closed: 90 px of Data beside 335 px of nothing, and opening a section did not fix it
        // (2026-12-28). Toggling the column off Star and back only re-ran the same sharing over no rows.
        //
        // Deferred to Loaded priority so it measures after the layout pass. The pending flag collapses a burst
        // (ItemsChanged can fire repeatedly for one logical change) into a single recalculation.
        private void RefreshDataColumnWidth()
        {
            if (_widthRefreshPending)
                return;
            _widthRefreshPending = true;

            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                _widthRefreshPending = false;

                // The viewport already excludes the vertical scrollbar.
                var viewer = UIUtils.GetScrollViewer(grdGCode);
                double avail = viewer == null ? 0d : viewer.ViewportWidth;
                if (avail <= 0d)
                    return;     // not on screen yet - SizeChanged brings us back

                var dataColumn = grdGCode.Columns[2];
                double target = System.Math.Floor(avail - grdGCode.RowHeaderActualWidth
                                                        - grdGCode.Columns[0].ActualWidth - grdGCode.Columns[1].ActualWidth);
                bool fits = target >= dataColumn.MinWidth;
                target = System.Math.Max(target, dataColumn.MinWidth);

                if (System.Math.Abs(dataColumn.ActualWidth - target) >= 1d)
                    dataColumn.Width = new DataGridLength(target);

                // Sized to fit, there is nothing to scroll sideways to. Left on Auto, opening a section showed
                // the horizontal scrollbar for the one pass before the column shrank, and it then stayed.
                grdGCode.HorizontalScrollBarVisibility = fits ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void GCodeListControl_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (sender is GrblViewModel) switch (e.PropertyName)
            {
                case nameof(GrblViewModel.ScrollPosition):
                    // In the compact (3-line) run view, keep the executing line centred instead of the normal
                    // "5 rows from the top" scroll - the executing line drives it (see BlockExecuting below).
                    if (_compactRows > 0)
                    {
                        CenterExecutingLine();
                        break;
                    }
                    // An instance created collapsed (e.g. the program overlay) has no realized ScrollViewer
                    // yet - try to acquire it lazily, and skip until it exists rather than NRE.
                    if (scroll == null)
                        scroll = UIUtils.GetScrollViewer(grdGCode);
                    if (scroll == null)
                        break;
                    int sp = ((GrblViewModel)sender).ScrollPosition;
                    if (sp == 0)
                        scroll.ScrollToTop();
                    else
                        scroll.ScrollToVerticalOffset(sp);
                    break;

                case nameof(GrblViewModel.BlockExecuting):
                    // Drives the compact view: re-centre on the newly executing line (also covers the first few
                    // lines, where ScrollPosition = index-5 stays negative and never fires).
                    if (_compactRows > 0)
                        CenterExecutingLine();
                    break;

                case nameof(GrblViewModel.HasOutline):
                    ApplyGrouping(_program == null && ((GrblViewModel)sender).HasOutline);
                    break;

                case nameof(GrblViewModel.IsLoading):
                    // Scope the "busy" hourglass to the program list only (the rest of the UI stays responsive
                    // while a file loads on the background thread). ForceCursor so it shows over the rows.
                    bool loading = ((GrblViewModel)sender).IsLoading;
                    Cursor = loading ? System.Windows.Input.Cursors.Wait : null;
                    ForceCursor = loading;
                    if (!loading)
                        RefreshDataColumnWidth();   // real rows exist now - see RefreshDataColumnWidth's own comment
                    break;
            }
        }

        // --- Compact (N-line) run view ------------------------------------------------------------------
        // Shrink the list to a few rows kept centred on the executing line (previous / current / next), so a
        // running program takes little space. 0 = normal, unbounded. Driven by ProgramView.Compact.
        private int _compactRows = 0;

        public void SetCompactRows(int rows)
        {
            _compactRows = rows > 0 ? rows : 0;
            if (_compactRows > 0)
            {
                if (!ConstrainHeight())                                   // rows may not be realized yet
                    Dispatcher.BeginInvoke(new System.Action(() => { ConstrainHeight(); CenterExecutingLine(); }),
                                           System.Windows.Threading.DispatcherPriority.Loaded);
                CenterExecutingLine();
            }
            else
                grdGCode.ClearValue(MaxHeightProperty);                   // back to full height
        }

        // Cap the grid at the column header + N data rows. Returns false until a row is measurable.
        private bool ConstrainHeight()
        {
            if (_compactRows <= 0)
                return true;
            double rowH = MeasuredRowHeight(), hdrH = MeasuredHeaderHeight();
            if (rowH <= 0)
                return false;
            grdGCode.MaxHeight = hdrH + rowH * _compactRows + 4;          // +gridlines/border slack
            return true;
        }

        private double MeasuredRowHeight()
        {
            double h = FindVisualChild<DataGridRow>(grdGCode)?.ActualHeight ?? 0;
            return h > 0 ? h : (FontSize > 0 ? FontSize * 1.6 : 20);      // fallback before rows realize
        }

        private double MeasuredHeaderHeight()
        {
            double h = FindVisualChild<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(grdGCode)?.ActualHeight ?? 0;
            return h > 0 ? h : 22;
        }

        // Scroll so the executing line sits in the middle of the compact window (previous above, next below).
        private void CenterExecutingLine()
        {
            if (_compactRows <= 0)
                return;
            if (scroll == null)
                scroll = UIUtils.GetScrollViewer(grdGCode);
            if (scroll == null)
                return;
            int exec = (DataContext as GrblViewModel)?.BlockExecuting ?? -1;
            if (exec < 0)
                return;
            int top = exec - _compactRows / 2;
            scroll.ScrollToVerticalOffset(top < 0 ? 0 : top);
        }

        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null)
                return null;
            int n = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t)
                    return t;
                var deeper = FindVisualChild<T>(child);
                if (deeper != null)
                    return deeper;
            }
            return null;
        }

        // Group the gcode list by toolpath section when the loaded file has section markers (outline view),
        // ungrouped flat list otherwise. The DataGrid uses the default view of GCode.File.Data.
        private void ApplyGrouping(bool grouped)
        {
            var view = CollectionViewSource.GetDefaultView(grdGCode.DataContext);

            // Durable instrumentation, because "the outline was there and then it wasn't" is otherwise
            // unanswerable from the outside: there is more than one GCodeListControl over the SAME loaded
            // job (the Job tab's docked ProgramPanel and MainWindow's jobProgramView), they share one
            // collection view, and they are kicked by DIFFERENT triggers - SetProgram for one, the
            // HasOutline notification for both. Say which instance ran, what it decided, and whether the
            // blocks it is grouping actually carry a Section yet: a grouped view over Section==null blocks
            // is what "the outline disappeared" looked like on 2026-09-18.
            if (DebugLog.Enabled)
            {
                int blocks = 0, sectioned = 0;
                if (grdGCode.DataContext is System.Collections.IEnumerable items)
                    foreach (var o in items)
                        if (o is GCodeBlock b) { blocks++; if (b.Section != null) sectioned++; }
                DebugLog.Write("gcode", string.Format(
                    "ApplyGrouping({0}) on list #{1} (shows the loaded job={2}): {3} block(s), {4} with a Section, view={5}",
                    grouped, GetHashCode(), _program == null, blocks, sectioned,
                    view == null ? "NONE" : view.GetType().Name));
            }

            if (view == null)
                return;

            using (view.DeferRefresh())
            {
                view.GroupDescriptions.Clear();
                if (grouped)
                    view.GroupDescriptions.Add(new PropertyGroupDescription("Section"));
            }

            view.Refresh();

            // None of DeferRefresh's Dispose (documented to trigger a refresh), an explicit view.Refresh(),
            // nor UpdateLayout() was enough to make the grouped layout actually repaint when this fires right
            // after GCode.Pop's batched restore (2026-08-01) - the data was correct throughout (confirmed:
            // even a minute of scrolling never surfaced it), only an actual tab switch did. A tab switch is a
            // much stronger signal than a view refresh - Visibility Collapsed->Visible plus, more to the
            // point, the DataGrid's ItemsSource binding gets fully torn down and rebuilt against a "new"
            // DataContext, not just asked to redraw its EXISTING one. Replicate that directly: toggle
            // DataContext off and back on to force ItemsSource/virtualization to rebuild from scratch, rather
            // than trying to find the one specific Invalidate*/Refresh call that a plain re-layout was missing.
            var dc = grdGCode.DataContext;
            grdGCode.DataContext = null;
            grdGCode.DataContext = dc;
        }

        private void StartSection_Click(object sender, RoutedEventArgs e)
        {
            StartSection(GetGroup(sender), false);
        }

        private void RunSection_Click(object sender, RoutedEventArgs e)
        {
            StartSection(GetGroup(sender), true);
        }

        private static CollectionViewGroup GetGroup(object sender)
        {
            var mi = sender as MenuItem;
            var group = mi?.DataContext as CollectionViewGroup;
            if (group == null)
            {
                var cm = mi?.Parent as ContextMenu;
                group = (cm?.PlacementTarget as FrameworkElement)?.DataContext as CollectionViewGroup;
            }
            return group;
        }

        // Run a toolpath outline section. runOnlyThisToolpath: stop at the end of this section
        // ("Run just this toolpath"); otherwise run from here to program end ("Start from this toolpath").
        private void StartSection(CollectionViewGroup group, bool runOnlyThisToolpath)
        {
            if (group == null || group.ItemCount == 0)
                return;

            var first = group.Items[0] as GCodeBlock;
            var last = group.Items[group.ItemCount - 1] as GCodeBlock;
            var model = DataContext as GrblViewModel;
            if (first == null || last == null || model == null)
                return;

            int startIndex = GCode.File.Data.IndexOf(first);
            int endIndex = GCode.File.Data.IndexOf(last);
            if (startIndex < 0 || endIndex < 0 || !model.StartFromBlock.CanExecute(startIndex))
                return;

            // Whether the program has a lead-in to run decides both what the prompt promises and which branch
            // below runs, so it is settled before the operator is asked rather than after.
            //
            // Asked by NAME, not by "where is the first section start". The lead-in's own first block IS
            // marked as a section start - it has to be, or the group would not render - so a "first section
            // start > 0" test could never be true and this always took the no-lead-in branch. The symptom was
            // a prompt confidently telling the operator the program had no start-up section when it did.
            bool haveLeadIn = GCode.File.Data.Count > 0 && GCode.File.Data[0].Section == GCodeJob.LeadInSectionName;

            // Says what HAPPENS, and nothing else. Two earlier drafts said more and both were worse: one
            // explained the neutralise-and-stream mechanism and warned about the cost on a large file, the
            // next still claimed it "runs the entire file", which stopped being true once skipped toolpaths
            // were genuinely skipped rather than sent as empty comments. Three sections named, in the order
            // they run, is the whole truth.
            string prompt = runOnlyThisToolpath
                ? (haveLeadIn
                    ? string.Format("Run only toolpath \"{0}\"?\r\rThis will run Program start, this toolpath, and Program end. In that order.", group.Name)
                    : string.Format("Run only toolpath \"{0}\"?\r\rThe program stops at the end of this toolpath. There is no Program start section to run, so units, plane and work offset will be whatever the machine currently holds.", group.Name))
                : (haveLeadIn
                    ? string.Format("Start the run from toolpath \"{0}\"?\r\rThis will run Program start, then from this toolpath to the end of the program.", group.Name)
                    : string.Format("Start the run from toolpath \"{0}\" and continue to the end?\r\rThere is no Program start section to run, so units, plane and work offset will be whatever the machine currently holds.", group.Name));

            if (AppDialogs.Show(prompt, "ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            // BOTH commands run the program's OWN preamble rather than a synthetic prolog, whenever there is
            // one to run. That is a correctness change, not a convenience: started mid-program, a section
            // sets no units, no plane and no work offset - it inherited whatever happened to be live. The
            // three-word prolog only ever covered the first two of those.
            //
            // Expressed as a filter over the whole program rather than a block range, because neither
            // command's real extent is contiguous: both begin with Program start and then jump. The pump
            // advances past a filtered-out block without sending anything.
            //
            // Falls back to the old behaviour - bound the run, queue the synthetic prolog - for a program
            // with no Program start section, which is any file whose very first block is already inside a
            // section.
            if (haveLeadIn)
            {
                string chosen = first.Section;
                int from = startIndex;

                model.RunBlockFilter = runOnlyThisToolpath
                    // Program start, this toolpath, Program end. In that order.
                    ? (System.Func<int, bool>)(i =>
                    {
                        var b = i >= 0 && i < GCode.File.Data.Count ? GCode.File.Data[i] : null;
                        return b != null && (b.Section == GCodeJob.LeadInSectionName ||
                                             b.Section == chosen ||
                                             b.Section == GCodeJob.EpilogueSectionName);
                    })
                    // Program start, then from this toolpath to the end - so everything after the chosen
                    // section runs too, Program end included, by virtue of being after it.
                    : (i =>
                    {
                        if (i >= from)
                            return true;
                        var b = i >= 0 && i < GCode.File.Data.Count ? GCode.File.Data[i] : null;
                        return b != null && b.Section == GCodeJob.LeadInSectionName;
                    });
                // The program's own preamble replaces the synthetic prolog - it is the real thing the author
                // wrote, so nothing needs re-establishing by hand.
                model.StartFromBlock.Execute(0);
                return;
            }

            // Bound the run to this section only, when requested.
            if (runOnlyThisToolpath)
                model.RunToBlock = endIndex;

            // Re-establish modal state (distance/feed mode, plane, units) for a mid-program start.
            // Queued ahead of the toolpath via the streamed command queue, which is drained first
            // by SendNextLine and survives CycleStart's serial PurgeQueue.
            foreach (var line in GCodeJob.DefaultProlog)
                GCode.File.Commands.Enqueue(line);

            model.StartFromBlock.Execute(startIndex);
        }

        void grdGCode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // DataContext can be transiently null/not-yet-a-GrblViewModel here: SetProgram's own DataContext
            // reassignment (switching the active program) fires this SelectionChanged mid-transition.
            var grbl = DataContext as GrblViewModel;
            if (grbl == null)
                return;

            SingleSelected = grdGCode.SelectedItems.Count == 1 && grbl.StartFromBlock.CanExecute(grdGCode.SelectedIndex);
            MultipleSelected = grdGCode.SelectedItems.Count >= 0 && grbl.StartFromBlock.CanExecute(grdGCode.SelectedIndex);
        }

        private void StartHere_Click(object sender, RoutedEventArgs e)
        {
            // Warning, not a question. The prompt now NAMES what is and is not re-established and points at
            // Start from toolpath as the supported route (see the VerifyStartFrom resource) - the old wording
            // asked "are you sure the controller is in the correct state" without ever saying which parts of
            // that state the app was about to leave alone. OKCancel rather than YesNo because the operator is
            // acknowledging a limitation rather than answering a question, and it defaults to Cancel.
            if (grdGCode.SelectedItems.Count == 1 &&
                 AppDialogs.Show(string.Format(LibStrings.FindResource("VerifyStartFrom"), ((GCodeBlock)(grdGCode.SelectedItems[0])).LineNum),
                                  "ioSender", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            {
                // The SAME modal-reset prolog StartSection queues. Starting from a selected LINE skips
                // whatever set the distance/feed mode, plane and units earlier in the program for exactly
                // the same reason starting from a toolpath does - but only StartSection ever sent it, so
                // this path resumed on whatever modal state happened to be live from the last thing the
                // machine did. Two routes into one operation, one of them arbitrarily unprotected.
                //
                // Deliberately NOT widened while fixing the inconsistency: the prolog restores units,
                // plane and distance/feed mode, and it does NOT restore the WCS, the tool-length offset,
                // the feed rate or the spindle. Adding those is a real gap (see docs/Architecture-Peek.md
                // section 10) but it is a DESIGN change, not a bug fix - a blind M3 in a prolog would start
                // a spindle on a resume the operator may not be standing at. Making the two paths agree is
                // the defect; what they agree ON is a separate decision.
                foreach (var line in GCodeJob.DefaultProlog)
                    GCode.File.Commands.Enqueue(line);

                (DataContext as GrblViewModel).StartFromBlock.Execute(grdGCode.SelectedIndex);
            }
        }

        private void CopyMDI_Click(object sender, RoutedEventArgs e)
        {
            if (grdGCode.SelectedItems.Count == 1)
                (DataContext as GrblViewModel).MDIText = ((GCodeBlock)(grdGCode.SelectedItems[0])).Data;
        }
        private void ToggleBreak_Click(object sender, RoutedEventArgs e)
        {
            if (grdGCode.SelectedItems.Count == 1)
                ((GCodeBlock)(grdGCode.SelectedItems[0])).BreakAt ^= true;
        }

        private void SendController_Click(object sender, RoutedEventArgs e)
        {
            if (grdGCode.SelectedItems.Count >= 1 &&
                 AppDialogs.Show(LibStrings.FindResource("VerifySendController"), "ioSender",
                                  MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                var model = DataContext as GrblViewModel;

                if (model.GrblError != 0)
                    model.ExecuteCommand("");

                List<GCodeBlock> rows = new List<GCodeBlock>();

                for (int i = 0; i < grdGCode.SelectedItems.Count; i++)
                    rows.Add(((GCodeBlock)(grdGCode.SelectedItems[i])));

                rows.Sort(new RowComparer());

                foreach (GCodeBlock row in rows)
                    model.ExecuteCommand(row.Data);

            }
        }

        // Enable Save when either the loaded job (the shared static GCode.File) or this view's OWN program
        // (_program - a wizard's Generate output, e.g. Start Job) has content. Runs each time the menu opens
        // so it tracks load/close without a per-instance binding on the loaded state. Also (re)builds the
        // Transform submenu from the registered transformers - built fresh here rather than sharing the single
        // UIViewModel MenuItem set, which cannot be a child of multiple context menus. Transform only applies
        // to the loaded job - a wizard's generated program has no transformer pipeline.
        private static bool Show(FrameworkElement item, bool applies)
        {
            item.Visibility = applies ? Visibility.Visible : Visibility.Collapsed;
            return applies;
        }

        // Show only what can be used right now: the menu has to fit above a finger. Called before it opens, not
        // from its Opened event, or it would be placed at its full size and then shrink.
        // False when nothing can be.
        private bool PrepareMenu()
        {
            mnuTransform.Items.Clear();
            var names = GCode.File.TransformerNames;
            for (int i = 0; i < names.Count; i++)
            {
                var item = new MenuItem { Header = names[i], Tag = i };
                item.Click += Transform_Click;
                mnuTransform.Items.Add(item);
            }

            // Non-short-circuiting on purpose: every item has to be visited.
            bool line = Show(mnuSendToController, MultipleSelected) | Show(mnuStartFromHere, SingleSelected) |
                         Show(mnuCopyToMDI, SingleSelected) | Show(mnuToggleBreak, SingleSelected);
            bool sections = grdGCode.Items.GroupDescriptions.Count > 0 && grdGCode.Items.Count > 0;
            Show(mnuExpandSections, sections);
            Show(mnuCollapseSections, sections);
            bool program = Show(mnuLoadProgram, CanLoadProgram) |
                            Show(mnuSaveProgram, _program != null ? _program.Count > 0 : GCode.File.IsLoaded) |
                             Show(mnuTransform, _program == null && GCode.File.IsLoaded && names.Count > 0);

            Show(sepSections, line && sections);
            Show(sepProgram, (line || sections) && program);

            return line || sections || program;
        }

        // --- Which sections are open -------------------------------------------------------------------
        // Kept here rather than in the Expanders, because the list is virtualized: a section scrolled out of
        // view has no Expander, and a recycled one still carries the state of the section it showed before.
        // Each Expander takes its state from here when it comes into view (Loaded / DataContextChanged), and a
        // click on its header is what changes it.
        private bool _sectionsOpen = false;     // what every section is, except those listed below
        private readonly HashSet<string> _sectionExceptions = new HashSet<string>();
        private object _sectionsProgram = null; // first block of the program the state above belongs to

        // A different program starts with every section closed. Recognized by its first block, as programs
        // arrive by several routes (file load, Work Order, SetProgram) with no common notification.
        private void ForgetSectionsOfOldProgram()
        {
            var list = grdGCode.DataContext as System.Collections.IList;
            if (list == null || list.Count == 0 || ReferenceEquals(list[0], _sectionsProgram))
                return;

            _sectionsProgram = list[0];
            _sectionsOpen = false;
            _sectionExceptions.Clear();
        }

        private bool IsSectionOpen(CollectionViewGroup section)
        {
            ForgetSectionsOfOldProgram();
            return _sectionsOpen != _sectionExceptions.Contains(section.Name as string ?? string.Empty);
        }

        private void ShowSectionState(object sender)
        {
            var expander = sender as Expander;
            var section = expander?.DataContext as CollectionViewGroup;
            if (section != null)
                expander.IsExpanded = IsSectionOpen(section);
        }

        private void Section_Loaded(object sender, RoutedEventArgs e)
        {
            ShowSectionState(sender);
        }

        private void Section_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            ShowSectionState(sender);
        }

        // Not every change is the operator's: WPF keeps its own record of a virtualized section's state and
        // puts it back when the section returns to view, which undid Collapse all for the sections off screen.
        // So put ours back - deferred, because a real click changes the state first and reports it second.
        private void Section_Toggled(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(new System.Action(() => ShowSectionState(sender)),
                                   System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void Section_Click(object sender, RoutedEventArgs e)
        {
            var expander = sender as Expander;
            var section = expander?.DataContext as CollectionViewGroup;
            if (section == null || expander.IsExpanded == IsSectionOpen(section))
                return;

            string name = section.Name as string ?? string.Empty;
            if (!_sectionExceptions.Remove(name))
                _sectionExceptions.Add(name);
        }

        private void ExpandSections_Click(object sender, RoutedEventArgs e)
        {
            SetAllSections(true);
        }

        private void CollapseSections_Click(object sender, RoutedEventArgs e)
        {
            SetAllSections(false);
        }

        private void SetAllSections(bool open)
        {
            ForgetSectionsOfOldProgram();
            _sectionsOpen = open;
            _sectionExceptions.Clear();

            foreach (var expander in KeyMapEditor.FindVisualChildren<Expander>(grdGCode).ToList())
                ShowSectionState(expander);
        }

        private void Transform_Click(object sender, RoutedEventArgs e)
        {
            GCode.File.Transform((int)((MenuItem)sender).Tag);
        }

        private void SaveProgram_Click(object sender, RoutedEventArgs e)
        {
            if (_program != null)
                SaveOwnProgram();
            else
                GCode.File.Save();
        }

        // Save this view's OWN program (a wizard's Generate output) to a file the operator picks - mirrors
        // GCode.File.Save() but writes _program instead of the loaded job, since a wizard-generated program
        // (e.g. Start Job) is never itself the loaded job.
        private void SaveOwnProgram()
        {
            var saveDialog = new SaveFileDialog { Filter = "GCode file (*.nc)|*.nc", AddExtension = true, DefaultExt = ".nc" };

            if (saveDialog.ShowDialog() == true)
            {
                try
                {
                    using (var stream = new StreamWriter(saveDialog.FileName))
                    {
                        foreach (var line in _program)
                            stream.WriteLine(line.Data);
                    }
                }
                catch (IOException)
                {
                }
            }
        }
    }

    internal class RowComparer : IComparer<GCodeBlock>
    {
        public int Compare(GCodeBlock a, GCodeBlock b)
        {
            return (int)a.LineNum - (int)b.LineNum;
        }
    }
}
