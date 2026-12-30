/*
 * MainWindow.xaml.cs - part of ioSender
 *
 * v0.47 / 2026-04-29 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2019-2026, Io Engineering (Terje Io)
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
using System.Windows.Media;
using System.Windows.Media.Animation;
using CNC.Core;
using CNC.Controls;
using CNC.Converters;
using System.Windows.Threading;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Runtime.CompilerServices;
#if ADD_CAMERA
using CNC.Controls.Camera;
#endif

namespace GCode_Sender
{

    public partial class MainWindow : Window
    {
        // Legacy fallback for local/dev builds (BuildInfo.Version == "dev", not embedded by CI).
        private const string legacyVersion = "3.0";
        public static string Version { get { return BuildInfo.Version == "dev" ? legacyVersion : BuildInfo.Version; } }

        /// <summary>
        /// Everything needed to identify exactly which build this is, as one line. Written as the first
        /// status message at startup, because "which version is this" is the first question asked of any
        /// log that gets handed over - and until now a status log carried no answer at all.
        ///
        /// Four parts, because they CAN disagree and each one answers a different question:
        ///   - Version       what the title bar, splash and About box show. CI-stamped for a release or a
        ///                   PR beta ("3.0.beta-pr20"), legacyVersion for a local dev build.
        ///   - assembly      AssemblyVersion, which is what a crash report and the hang-watchdog report
        ///                   identify themselves by - so this is the line that ties those to a release.
        ///   - commit        the exact source. "dev" locally; a real sha only in a CI build.
        ///   - Debug/x86     configuration and bitness. The app runs 32-bit under WOW64 (see the
        ///                   GetWindowLongPtr comment below), which is the context an OutOfMemory needs.
        /// </summary>
        public static string VersionBanner
        {
            get
            {
                string asm = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";

                // A CI sha is 40 characters and would dominate the line; 12 is unambiguous for git and
                // still greppable. "dev" is left exactly as it is - truncating it would hide that this
                // is an unstamped local build, which is the single most useful thing the field says.
                string commit = BuildInfo.CommitSha;
                if (commit != "dev" && commit.Length > 12)
                    commit = commit.Substring(0, 12);

#if DEBUG
                const string config = "Debug";
#else
                const string config = "Release";
#endif
                return string.Format("ioSender {0} - assembly {1}, commit {2}, {3} build, {4}",
                                      Version, asm, commit, config,
                                      Environment.Is64BitProcess ? "x64" : "x86");
            }
        }

        public static MainWindow ui = null;

        /// <summary>
        /// The vertical flyout tab strip (sidebarCanvas's stacked labels). Exposed because the flyout PANELS
        /// open leftward out of that 22px canvas (Canvas.Right=22, ClipToBounds=False, ZIndex 1) and so float
        /// over whatever the Job view has in its right-most panel column - JobView keeps that column clear of
        /// them by measuring against this. Null until the window is built.
        /// </summary>
        public static FrameworkElement SidebarFlyoutStrip
        {
            get { return ui == null ? null : ui.sidebarTabs; }
        }
        public static CNC.Controls.Viewer.Viewer GCodeViewer = null;
        public static UIViewModel UIViewModel { get; } = new UIViewModel();

        private bool saveWinSize = false;

        // The in-process state stream (client/server split, step 6a) - held for the app's lifetime;
        // see its construction below for why it exists before anything consumes it.
        private CNC.Core.MachineStateStream stateStream;

        // The in-process command channel (step 6a, the other direction): Jog + run control, wired to
        // the REAL JobRunner instance the run bar drives. Same additive pattern as the state stream -
        // nothing in the app calls it yet; constructing it proves the wiring and gives a future
        // out-of-process transport its exact in-process reference behaviour.
        private CNC.Core.MachineCommandChannel commandChannel;

        public MainWindow()
        {
            CNC.Core.Resources.Path = AppDomain.CurrentDomain.BaseDirectory;

            // A -testserver launch must never take OS foreground focus, at any point - not just skip our
            // own Activate() call. Testing showed the Opacity 0->1 transition in RevealMainWindow (needed
            // for whole-window RenderTargetBitmap screenshots - see there) is ITSELF enough to make Windows
            // grant the window initial foreground activation, independent of ShowInTaskbar/Activate()/window
            // position. The only reliable fix is WS_EX_NOACTIVATE on the raw window style, applied as soon
            // as the HWND exists (SourceInitialized) - a documented, first-party Win32 flag (not an
            // undocumented API) that tells Windows this window is never activatable, full stop.
            if (App.TestServerPort >= 0)
                SourceInitialized += (s, e) => SetNoActivate();

            InitializeComponent();

            ui = this;

            // The FIRST line into the status log, before anything else here can post one: which build
            // this is. StatusLog.Init (App.OnStartup, well before this constructor) has already opened
            // the file and written its run-started banner, so this lands immediately under it.
            //
            // Routed through the normal funnel rather than StatusLog.Write so it reaches BOTH the Status
            // window and the durable file in one line. LogDetail, not Message: Message would also replace
            // the one-line status readout, and the build identity is not a headline. Not an error either,
            // so it cannot pop the error message box - only isError does that (see FlashMessage).
            (DataContext as GrblViewModel)?.LogDetail(VersionBanner);

            UpdateFusionAddinMenu();
            CheckFusionAddinUpdated();

            // Job tab Run dropdown "Simulate" mode (JobControl.xaml.cs) - CNC Controls can't reference
            // MainWindow directly (see SimulatorManager's own comment on these hooks), so wire them here,
            // same pattern as CameraConfig.DeviceEnumerator below.
            SimulatorManager.SwitchToSimulatorForRun = SwitchToSimulatorForRun;
            SimulatorManager.RestoreConnectionAfterSimulate = RestoreConnectionAfterSimulate;
            FirmwareUpdateManager.DisconnectForFlash = DisconnectForFlash;
            FirmwareUpdateManager.Reconnect = ReconnectAfterFlash;

            // Firmware update check: a dev-build ioSender (BuildInfo.Version == "dev", the same
            // predicate CheckForUpdatesDevBuild keys on) prefers the LOCAL firmware repo's fresh
            // .uf2 over GitHub releases - CNC Controls can't see BuildInfo, so hand the fact over.
            FirmwareUpdateManager.IsDevHost = BuildInfo.Version == "dev";
            FirmwareUpdateManager.SenderVersion = Version;
            FirmwareUpdateManager.IncludePrereleases = BuildInfo.Version == "dev" || BuildInfo.Version.Contains("beta");
//            GCodeViewer = viewer;
            Title = string.Format(Title, Version);
            BaseWindowTitle = Title;

            // Register the Lathe wizard profile sections before the document is read (AppConfig itself
            // can't reference CNC.Controls.Lathe types - see LatheProfileSections' own comment).
            CNC.Controls.Lathe.LatheProfileSections.RegisterSections();

            // Load config synchronously now - before any control Loaded handler (e.g. JogControl)
            // reads AppConfig.Settings.Base. Only the connection is deferred (see CompleteStartup).
            int cfg = AppConfig.Settings.LoadConfig(Title);
            if (cfg != 0)
            {
                Environment.Exit(cfg);
                return;
            }

#if ADD_CAMERA
            // Camera-device bind (menu overhaul): let the App-settings Camera picker enumerate local webcams
            // (CNC.Controls owns the picker but can't reference this assembly's AForge), and drive the Camera
            // menu's visibility off the bound device - re-checked whenever the binding changes in Settings.
            CameraConfig.DeviceEnumerator = Camera.EnumerateDevices;
            if (AppConfig.Settings.Camera != null)
                AppConfig.Settings.Camera.PropertyChanged += (s, e) => {
                    if (e.PropertyName == nameof(CameraConfig.SelectedCamera))
                        UpdateCameraMenu();
                };
#endif

            // Restore the saved window size/position now (before the window is shown) so it opens at the
            // right size instead of painting at the default size and being resized later in CompleteStartup -
            // that post-paint resize was the visible "default layout then redraw" on launch.
            if (AppConfig.Settings.Base.KeepWindowSize)
            {
                if (AppConfig.Settings.Base.WindowWidth == -1)
                    WindowState = WindowState.Maximized;
                else
                {
                    Width = Math.Max(Math.Min(AppConfig.Settings.Base.WindowWidth, SystemParameters.PrimaryScreenWidth), MinWidth);
                    Height = Math.Max(Math.Min(AppConfig.Settings.Base.WindowHeight, SystemParameters.PrimaryScreenHeight), MinHeight);

                    double savedLeft = AppConfig.Settings.Base.WindowLeft, savedTop = AppConfig.Settings.Base.WindowTop;
                    if (!double.IsNaN(savedLeft) && !double.IsNaN(savedTop) && IsOnScreen(savedLeft, savedTop, Width, Height))
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual;
                        Left = savedLeft;
                        Top = savedTop;
                    }
                    else
                    {
                        if (Left + Width > SystemParameters.PrimaryScreenWidth)
                            Left = 0d;
                        if (Top + Height > SystemParameters.PrimaryScreenHeight)
                            Top = 0d;
                    }
                }
            }
            saveWinSize = AppConfig.Settings.Base != null && AppConfig.Settings.Base.KeepWindowSize;

            // DPI diagnostics (-debuglog): dump the scale WPF actually resolves at startup + on any live change,
            // to see whether "tiny UI" is a DPI/scale problem vs a display-resolution problem.
            Loaded += LogDpiDiagnostics;

            // The strip's DRO is typed into like the Job tab's. Enabled once startup is idle, so the window's own
            // initial focus cannot open an axis for editing.
            Loaded += (s, e) => Dispatcher.BeginInvoke(new System.Action(() => stripDro.EnableFocus()), DispatcherPriority.ApplicationIdle);
            stripDro.DROEnabledChanged += StripDro_DROEnabledChanged;

            // Silent startup update check - appends "(update available)" to the title bar (via
            // BaseWindowTitle, the canonical source other code derives Title from on file load/close)
            // rather than popping a dialog. Fire-and-forget: never blocks startup, and GetNewerVersionSilently
            // swallows every failure mode itself, so there is nothing to await/observe here.
            Loaded += async (s, e) =>
            {
                string newer = await GetNewerVersionSilently();
                if (newer != null)
                {
                    BaseWindowTitle = BaseWindowTitle + " (update available)";
                    Title = BaseWindowTitle;
                }
            };
            DpiChanged += (s, e) => CNC.Core.DebugLog.Write("dpi",
                string.Format("DpiChanged: old PixelsPerDip={0} -> new={1}", e.OldDpi.PixelsPerDip, e.NewDpi.PixelsPerDip));

            // Keep sidebarCanvas's top offset in sync with the main-nav tab strip's ACTUAL rendered height,
            // measured from the real TabPanel part inside tabMode's template, instead of a hardcoded pixel
            // guess in XAML. History: that guess (originally 34) was tuned against the tab strip's old
            // MinHeight=32; the Apple-HIG pill redesign raised MinHeight to 34 and two successive manual
            // re-guesses (36, then 38) both turned out still wrong when checked live - a magic number here
            // is fundamentally fragile since it has to be re-derived by hand every time the tab template's
            // rendered size changes for ANY reason (font, DPI, theme). Measuring the real part instead
            // means it's correct by construction and self-corrects if the template changes again.
            Loaded += (s, e) =>
            {
                var headerPanel = FindVisualChild<System.Windows.Controls.Primitives.TabPanel>(tabMode);
                if (headerPanel == null)
                    return;
                void SyncSidebarTop() => sidebarCanvas.Margin = new Thickness(0, headerPanel.ActualHeight, 0, 0);
                headerPanel.SizeChanged += (s2, e2) => SyncSidebarTop();
                SyncSidebarTop();
            };

            if (DataContext is GrblViewModel viewModel)
            {
                CNC.Core.Grbl.GrblViewModel = viewModel;
                CNC.Controls.GamepadInput.Attach(viewModel);   // one gamepad stack, bound to the main model
                // Settings > User Interface > Sound. Attached to the model rather than to the run
                // strip that shows the same lamps, so a sound configured for a limit or the probe
                // still happens while you are on another tab - which is the whole point of wanting
                // one. Does nothing at all until a sound is chosen; all three default to None.
                CNC.Controls.UiSoundWatcher.Attach(viewModel);

                // The state stream (client/server split, step 6a): MachineState -> MachineDelta
                // messages, pumped per status report. Nothing in the app consumes it yet - the client
                // mirror will - but constructing it here makes the wire protocol real and observable
                // now: run with -debuglog=delta and every message appears in the debug log as its
                // wire JSON.
                stateStream = new CNC.Core.MachineStateStream(viewModel);
                commandChannel = new CNC.Core.MachineCommandChannel(viewModel, RunControl.Runner);

                // The ambient client (contracts-only discipline): views that have dropped their
                // CNC Core reference read the machine through this wire-fed twin instead of
                // Grbl.GrblViewModel. First consumer: the Camera tab.
                CNC.Client.MachineClient.Attach(stateStream);
            }

            // The run control is now fixed at the main-window bottom (always visible on every tab), so the
            // floating run-control panel is retired - leave MacroProcessor.RunControlPanel unset (its callers
            // use ?.Invoke, so they no-op). Feed Hold / Stop are always reachable from the fixed bar.

            // Every producer (Load File and each wizard) owns its ProgramView and connects it; host the
            // connected view in the overlay with its own title bar. Wizards (AutoShow) pop it open as Generate
            // feedback; the loaded job connects quietly. On disconnect, revert to the view beneath (job, or none).
            CNC.Controls.ProgramView.ActiveChanged += OnOverlayActiveChanged;

            // A generated program whose source lives on another tab (e.g. Work Order) shows an Edit button;
            // ProgramView/CNC Controls has no reference to MainWindow's tab strip, so it raises this instead
            // of switching tabs itself.
            CNC.Controls.ProgramView.EditRequested += view =>
            {
                if (!view.EditTargetTab.HasValue)
                    return;
                var tab = getTab(view.EditTargetTab.Value);
                if (tab != null)
                    ui.tabMode.SelectedItem = tab;
            };

            // Work Order's Run hands its generated program off to the Job tab and back again - same
            // tab-switch mechanism as EditRequested above.
            CNC.Controls.MacroProcessor.SwitchToTab = viewType =>
            {
                var tab = getTab(viewType);
                if (tab != null)
                    ui.tabMode.SelectedItem = tab;
            };

            // When the active view collapses to its 3-line run view, size the overlay popup to content (top-
            // aligned) instead of stretching full height, so the popup itself shrinks - not just the grid.
            CNC.Controls.ProgramView.CompactChanged += ApplyOverlayCompact;

            // Step 7 (unified streaming engine): MacroProcessor.Run loads the macro as the job and starts
            // it here - the run bar's JobControl instance lives in this assembly, hence the seam.
            CNC.Controls.MacroProcessor.StartLoadedJob = unattended => RunControl.RunMacro(unattended);
            CNC.Controls.MacroProcessor.EndStoppedRun = () => RunControl.Runner.EndStoppedRun();
            AtcMacros.OpenInstallPage = () => GoToMachineSetupStep(7);
            CNC.Controls.MacroProcessor.RegisterPrompts();   // point the engine's (PROMPT)/(MBOX) seams at this assembly's dialogs

            // Matches App.xaml.cs's skip of the single-instance CHECK for a -testserver launch: this
            // instance must not become a pipe listener either, or a later normal launch would silently
            // forward its file-open/activate request into this hidden test instance instead of starting
            // its own window. A -testserver instance is deliberately NOT part of single-instance semantics.
            if (App.TestServerPort < 0)
            {
                new PipeServer(App.Current?.Dispatcher ?? Dispatcher);
                PipeServer.FileTransfer += Pipe_FileTransfer;
                PipeServer.ActivateRequested += BringToForeground;
                PipeServer.ShutdownRequested += Pipe_ShutdownRequested;
            }
            CNC.Controls.KeyboardLog.Start();
            AttachBasePropertyChangedHandler();
            WireBarOverlays();
        }

        // ---- startup splash: the window is created invisible and revealed once startup has settled ----
        private SplashWindow _splash = null;
        private bool _revealed = false;

        public void AttachSplash(SplashWindow splash)
        {
            _splash = splash;
        }

        private void SetSplashStatus(string status)
        {
            _splash?.SetStatus(status);
        }

        // Reveal the (until-now invisible) main window and dismiss the splash. Idempotent: wired to every
        // startup exit (connected+ready, incomplete-setup, disconnected, timeout) so it fires exactly once.
        private void RevealMainWindow()
        {
            if (_revealed)
                return;
            _revealed = true;

            // Opacity ALWAYS goes to 1, even for -testserver: WpfUiTestServer's /screenshot renders the
            // window's own Visual via RenderTargetBitmap (an in-memory render, not a screen grab), and that
            // honours the Window's own Opacity - leaving it at 0 (the startup value) would make every
            // whole-window screenshot come back blank, breaking automated visual verification.
            Opacity = 1d;

            if (App.TestServerPort < 0)
            {
                ShowInTaskbar = true;
                Activate();
            }
            else
            {
                // Parked far outside any real display so the operator never sees it, on top of the
                // WS_EX_NOACTIVATE style already applied in the constructor (the actual focus-steal fix -
                // see there). RenderTargetBitmap doesn't care where a window physically sits, so this
                // doesn't affect screenshots at all.
                Left = -32000;
                Top = -32000;
                ShowInTaskbar = false;
            }

            if (_splash != null)
            {
                _splash.Close();
                _splash = null;
            }

            // -message=text (see App.StartupMessage) - deferred one dispatcher tick so the window has actually
            // painted before the popup steals focus. Skipped for -testserver: no one is watching that window.
            if (App.TestServerPort < 0 && !string.IsNullOrEmpty(App.StartupMessage))
            {
                string msg = App.StartupMessage;
                Dispatcher.BeginInvoke(new System.Action(() =>
                    CNC.Controls.AppDialogs.Show(this, msg, "Startup message", MessageBoxButton.OK, MessageBoxImage.None)),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }

        // ---- bottom-bar overlays: program view (toggle) and/or console log (on command-box focus) ----
        private bool _programOverlay = false, _consoleOverlay = false;

        // Enter leaves the focus in the axis box, and position updates stay suspended until the box loses it - so
        // hand the focus back. Deferred, and only from a box that is no longer editable: tapping from one axis to
        // the next also ends an edit, and must not have the focus taken off the axis just tapped.
        private void StripDro_DROEnabledChanged(bool enabled)
        {
            if (enabled)
                return;

            Dispatcher.BeginInvoke(DispatcherPriority.Input, new System.Action(() =>
            {
                if (Keyboard.FocusedElement is NumericTextBox box && box.IsReadOnly && stripDro.IsAncestorOf(box)
                     && (UIViewModel.CurrentView as UIElement)?.Focus() != true)
                    Focus();
            }));
        }

        private void WireBarOverlays()
        {
            // The console-log overlay used to follow the run strip's MDI box, appearing while you
            // typed there. That box is gone (2026-08-10) - the MDI Console button opens the real
            // console instead, which has the log, the history and multi-line paste - so only the
            // overlay's own focus/Esc handling remains, for anything else that still shows it.
            overlayConsole.LostKeyboardFocus += (s, e) => ScheduleConsoleOverlayCheck();
            overlayConsole.PreviewKeyDown += ConsoleOverlay_Key;

            // A real file load creates the job's own program view and connects it (ProgramView refactor):
            // the overlay hosts it like any tool's view, and Cycle Start streams the freshly loaded file.
            if (DataContext is GrblViewModel gvm)
                gvm.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(GrblViewModel.FileName))
                        OnJobFileChanged((DataContext as GrblViewModel)?.FileName);
                    else if (e.PropertyName == nameof(GrblViewModel.GrblState))
                        UpdateConnectionGatedViews();  // enable operational tabs AND menu entries on connect
                    else if (e.PropertyName == nameof(GrblViewModel.IsJobRunning))
                        OnJobRunningChanged((s as GrblViewModel)?.IsJobRunning == true);
                    else if (e.PropertyName == nameof(GrblViewModel.Message))
                    {
                        // Only for a message the log actually RECORDS - see GrblViewModel.IsLoggableMessage.
                        // Clearing the message is a change to the property but is not a message, and views
                        // clear it on activate, so every tab switch used to pop this window with nothing new
                        // in it.
                        var msgModel = s as GrblViewModel;
                        if (msgModel != null && GrblViewModel.IsLoggableMessage(msgModel.Message))
                            FlashMessage(msgModel.IsMessageError);
                    }
                    else if (e.PropertyName == nameof(GrblViewModel.ConnectionTarget))
                    {
                        UpdateConnectMenuHeader();   // keep the top-level Connect/Reconnect label current
                        UpdateMenuBarInfo();
                    }
                    // The menu-bar summary says WHICH target, and nothing else. It used to append RunTime
                    // as "for HH:MM:SS", but RunTime is the JOB timer (JobTimer, started at Cycle Start)
                    // - not connection uptime - so it read 00:00:00 whenever a job wasn't streaming. The
                    // elapsed time moved next to the State field, where it means something.
                    else if (e.PropertyName == nameof(GrblViewModel.IsConnectionLost))
                        UpdateMenuBarInfo();
                };

            // Status message permanently shown at double size (was a 10s enlarge-then-shrink animation that
            // shifted the whole window layout up/down on every message - distracting; see FlashMessage for
            // the replacement notice mechanism). Doubled once here rather than hardcoding a size, so it
            // always tracks whatever the ambient/theme default actually is.

            // Demo-video timelapse toggle is a capture-only affordance: show it only when the demo
            // marker facility is armed (-demomarker), hidden in normal use.
            btnTimeLapse.Visibility = CNC.Core.DemoMarker.Enabled ? Visibility.Visible : Visibility.Collapsed;

            // Run-bar "All" recording toggle - same gating as Timelapse (see above). Resyncs from
            // ObsBridge just like RtspCamerasControl's own "All" row, so either control reflects the
            // other's state regardless of which one (or a keyboard shortcut) triggered a change.
            btnAllRecord.Visibility = btnTimeLapse.Visibility;
            CNC.Controls.ObsBridge.CamerasChanged += AllRecord_Resync;
            AllRecord_Resync();
        }

        private bool _suppressAllRecordToggled;

        private void AllRecord_Resync()
        {
            _suppressAllRecordToggled = true;
            bool allRecording = true;
            for (int i = 0; i < CNC.Controls.ObsBridge.Cameras.Length; i++)
                allRecording &= CNC.Controls.ObsBridge.IsCameraRecording(i);
            btnAllRecord.IsChecked = allRecording;
            _suppressAllRecordToggled = false;
        }

        private void AllRecord_Toggled(object sender, RoutedEventArgs e)
        {
            if (_suppressAllRecordToggled)
                return;
            CNC.Controls.RtspCamerasControl.ToggleAll(this, btnAllRecord.IsChecked == true);
        }

        // ---- status-bar message flash ----
        // The status line at the bottom is short and easy to miss. Used to briefly enlarge its font (10s) to
        // draw the eye, but that shifted the whole window layout up/down on every message - distracting. The
        // font is now permanently large (see the constructor) and a new message instead flashes
        // msgFlashBorder's background light green (normal) or light red (GrblViewModel.IsMessageError) for
        // 5s, fading back to transparent - same "notice me" job, no layout shift.
        private static readonly Color FlashColorNormal = Color.FromRgb(0xC8, 0xE6, 0xC9);   // light green
        private static readonly Color FlashColorError = Color.FromRgb(0xFF, 0xCD, 0xD2);    // light red

        private void FlashMessage(bool isError)
        {
            // GrblViewModel.Message can be set from a background thread (e.g. ProbingViewModel.WaitForResponse's
            // worker thread calling Grbl.ExecuteCommand -> SetGrblError -> Message), and PropertyChanged fires
            // synchronously on whatever thread made the change - touching msgFlashBorder off the UI thread throws
            // "the calling thread cannot access this object" (issue #7). Hop to the dispatcher first.
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new System.Action(() => FlashMessage(isError)));
                return;
            }

            // The message strip this used to flash is gone from the run strip (2026-08-10), so arriving
            // text has to be displayed somewhere - a message that nothing displays is a message lost.
            //
            // But only for something worth interrupting over. Popping a window in front of the operator
            // is the strongest notification this app has, and spending it on "<name> ready - press Start
            // to run" - a sentence the green Run button already says, posted every time a program becomes
            // ready - made it noise. Errors and alarms pop a small message box; everything else is
            // recorded in GrblViewModel.MessageLog exactly as before and is one Status click away, so
            // nothing is lost - it just stops taking the screen.
            //
            // The box used to be the full status log window, which buried the one relevant line under the
            // whole session's history - Phil, 2026-12-14, with an E-Stop asserted: "opens a window with a
            // bunch of data ... I would prefer a simple message that points to the cause. At present, it
            // will confuse many." So: the message itself, a plain-language cause line when the controller
            // state names one, and a button for the full log for whoever wants the history.
            if (isError)
                ShowErrorMessage();
            else
                RefreshMessageLogText();
        }

        // One error dialog at a time. A refused click with E-Stop asserted produces an error PER CLICK,
        // and the dialog is modal - without the gate each queued FlashMessage would re-open it the moment
        // the last one was dismissed. Every message is in the log regardless.
        private bool errorMessageShowing = false;

        private void ShowErrorMessage()
        {
            var model = DataContext as GrblViewModel;
            string msg = model?.Message;
            if (string.IsNullOrWhiteSpace(msg) || errorMessageShowing)
            {
                RefreshMessageLogText();
                return;
            }

            // Fallout of a reset/recovery the operator just asked for (status-bar Reset / Reset and
            // Unlock, reset keys): the alarm banner and a refused $X are expected - don't pop the
            // box over each one. The message still lands in the log and the status line.
            if (CNC.Core.Grbl.UserRecoveryActive)
            {
                RefreshMessageLogText();
                return;
            }

            string cause = CriticalCause(model);
            string text = cause == null ? msg : msg + "\n\n" + cause;

            errorMessageShowing = true;
            try
            {
                if (AppDialogs.Show(this, text, "Controller message", MessageBoxButton.YesNo, MessageBoxImage.Error,
                                    MessageBoxResult.No, null, "Status log...", "Close") == MessageBoxResult.Yes)
                    ShowMessageLog();
                else
                    RefreshMessageLogText();
            }
            finally
            {
                errorMessageShowing = false;
            }
        }

        /// <summary>
        /// The plain-language reason the controller is refusing, when its reported state names one -
        /// null otherwise. These are the "critical event" states behind grblHAL's error 79, whose text
        /// ("Not allowed while critical event is active.") names no cause and no way out.
        /// </summary>
        private static string CriticalCause(GrblViewModel model)
        {
            if (model == null)
                return null;

            if (model.Signals.Value.HasFlag(CNC.Core.Signals.EStop) ||
                 (model.GrblState.State == GrblStates.Alarm && model.GrblState.Substate == 11))
                return "The E-Stop is asserted: release it, then press Reset.";

            if (model.GrblState.State == GrblStates.Door)
                return "The safety door is open: close it, then press Reset.";

            if (model.GrblState.State == GrblStates.Alarm)
                return "The controller is in ALARM: press Reset, then Unlock, before running anything.";

            return null;
        }

        // ---- -testserver: make the window permanently non-activatable (see the constructor comment) ----
        // GetWindowLongPtr/SetWindowLongPtr are C preprocessor macros, not real DLL exports. On 64-bit
        // Windows the real export is GetWindowLongPtrW; this app runs 32-bit (AnyCPU without an explicit
        // 64-bit preference still lands WOW64 here - confirmed via IsWow64Process), where GetWindowLongPtrW
        // doesn't exist at all - only the older GetWindowLongW (32-bit LONG, not a pointer-sized value)
        // does. Standard cross-bitness pattern: pick the real export by IntPtr.Size at call time.
        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
        {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }
        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
                : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        }
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_NOACTIVATE = 0x08000000L;
        private void SetNoActivate()
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            IntPtr exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)(exStyle.ToInt64() | WS_EX_NOACTIVATE));
        }

        // ---- DPI diagnostics ----
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);
        private static string ProcessDpiAwareness()
        {
            try
            {
                int a = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
                string[] n = { "UNAWARE", "SYSTEM", "PER-MONITOR" };
                return (a >= 0 && a < n.Length) ? n[a] : ("?(" + a + ")");
            }
            catch { return "?"; }
        }

        private void LogDpiDiagnostics(object sender, RoutedEventArgs e)
        {
            try
            {
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
                var src = PresentationSource.FromVisual(this);
                double m11 = src != null ? src.CompositionTarget.TransformToDevice.M11 : 0;
                double m22 = src != null ? src.CompositionTarget.TransformToDevice.M22 : 0;
                CNC.Core.DebugLog.Write("dpi", string.Format(
                    "MainWindow Loaded: awareness={0} DpiScaleX={1} DpiScaleY={2} PixelsPerDip={3} TransformToDevice.M11={4} M22={5} | "
                    + "PrimaryScreen(logical)={6}x{7} WorkArea={8}x{9} | Window Actual={10}x{11} Set={12}x{13} State={14} | savedWin={15}x{16}",
                    ProcessDpiAwareness(), dpi.DpiScaleX, dpi.DpiScaleY, dpi.PixelsPerDip, m11, m22,
                    SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight,
                    SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height,
                    ActualWidth, ActualHeight, Width, Height, WindowState,
                    AppConfig.Settings.Base.WindowWidth, AppConfig.Settings.Base.WindowHeight));
            }
            catch (Exception ex) { CNC.Core.DebugLog.Write("dpi", "diag error: " + ex.Message); }
        }

        // Depth-first search for the first visual-tree descendant of the given type (e.g. the TabPanel
        // part inside a TabControl's default template). Returns null if none is found.
        private static T FindVisualChild<T>(DependencyObject root) where T : DependencyObject
        {
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T match)
                    return match;
                var found = FindVisualChild<T>(child);
                if (found != null)
                    return found;
            }
            return null;
        }

        // ---- Demo-video timelapse window marking (see docs/demo-videos/README.md) ----
        // The operator flips btnTimeLapse at the moment they switch the camera to/from timelapse; each flip
        // writes TIMELAPSE_ON/OFF to the demo marker file so the compositor knows the exact segment to speed
        // up. RUN_START/RUN_END are only fallbacks: auto-ON a few minutes in if the operator never flips it,
        // and a forced auto-OFF at job end. No feed-based runtime estimate exists in the app, so the auto-ON
        // delay is a fixed guess matching the "hands-on for the first few minutes" workflow.
        private const double TimeLapseAutoOnMinutes = 5.0;
        private DispatcherTimer _timelapseAutoTimer;
        private bool _timelapseSuppressMark;

        private void SetTimeLapseChecked(bool value, bool suppressMark)
        {
            _timelapseSuppressMark = suppressMark;
            btnTimeLapse.IsChecked = value;   // fires TimeLapse_Toggled unless the value is unchanged
            _timelapseSuppressMark = false;
        }

        private void TimeLapse_Toggled(object sender, RoutedEventArgs e)
        {
            if (_timelapseSuppressMark)
                return;
            bool on = btnTimeLapse.IsChecked == true;
            CNC.Core.DemoMarker.Mark(on ? "TIMELAPSE_ON" : "TIMELAPSE_OFF");
            if (on)
                StopTimeLapseAutoTimer();   // engaged (by hand or fallback) - no need to auto-fire
        }

        private void OnJobRunningChanged(bool running)
        {
            if (!CNC.Core.DemoMarker.Enabled)
                return;

            if (running)   // RUN_START: fresh job - clear the toggle without marking, arm the fallback
            {
                SetTimeLapseChecked(false, suppressMark: true);
                StartTimeLapseAutoTimer();
            }
            else           // RUN_END: stop the fallback and force timelapse off (marks) if still on
            {
                StopTimeLapseAutoTimer();
                if (btnTimeLapse.IsChecked == true)
                    SetTimeLapseChecked(false, suppressMark: false);
            }
        }

        private void StartTimeLapseAutoTimer()
        {
            StopTimeLapseAutoTimer();
            _timelapseAutoTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(TimeLapseAutoOnMinutes) };
            _timelapseAutoTimer.Tick += TimeLapseAutoTimer_Tick;
            _timelapseAutoTimer.Start();
        }

        private void StopTimeLapseAutoTimer()
        {
            if (_timelapseAutoTimer != null)
            {
                _timelapseAutoTimer.Stop();
                _timelapseAutoTimer.Tick -= TimeLapseAutoTimer_Tick;
                _timelapseAutoTimer = null;
            }
        }

        private void TimeLapseAutoTimer_Tick(object sender, EventArgs e)
        {
            StopTimeLapseAutoTimer();   // one-shot
            if ((DataContext as GrblViewModel)?.IsJobRunning == true && btnTimeLapse.IsChecked != true)
                SetTimeLapseChecked(true, suppressMark: false);   // fallback engage - marks TIMELAPSE_ON
        }

        private void ConsoleOverlay_Key(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape && _consoleOverlay)
            {
                _consoleOverlay = false;
                UpdateOverlay();
                e.Handled = true;
            }
        }

        private void ScheduleConsoleOverlayCheck()
        {
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                if (!overlayConsole.IsKeyboardFocusWithin)
                {
                    _consoleOverlay = false;
                    UpdateOverlay();
                }
            }), DispatcherPriority.Input);
        }

        // Program view and console log share one overlay over the work area, side by side. Each column is
        // shown (and given equal width) only when its trigger is active; the host collapses when neither is.
        private void UpdateOverlay()
        {
            // Program view (right) and console log (above the command box) are independent overlays.
            overlayProgram.Visibility = _programOverlay ? Visibility.Visible : Visibility.Collapsed;
            overlayConsole.Visibility = _consoleOverlay ? Visibility.Visible : Visibility.Collapsed;
        }


        // The loaded job's own program view (ProgramView refactor): Load File creates+connects it so the
        // overlay hosts the job uniformly, alongside the wizards - no more "the fallback == the job" special
        // case. It renders via SetProgram(null) (the null == loaded-job convention) so it keeps the live streamed
        // collection, the mint source highlight and toolpath outline grouping; AutoShow is off so a load
        // doesn't pop the overlay open.
        private CNC.Controls.ProgramView jobProgramView;

        private void OnJobFileChanged(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                CNC.Controls.ObsBridge.StopRecording();   // file closed: stop the demo recording (safety net)
                jobProgramView?.Disconnect();   // file closed: drop the job view (overlay reverts to the empty state)
                return;
            }
            CNC.Controls.ObsBridge.StartRecording();   // program loaded: begin the demo recording (no-op unless armed)

            // Recent files. Here because this is the one hook every load route reaches - the File menu, a
            // drag-drop, the recent list itself, a Work Order handoff - so none of them has to remember.
            // File.Exists is the filter that matters: a generated or borrowed program sets FileName to a
            // NAME, not a path ("Reference tool before job"), and those must never reach the list.
            if (System.IO.File.Exists(fileName))
            {
                CNC.Controls.AppConfig.Settings.Base.AddRecentFile(fileName);
                CNC.Controls.AppConfig.Settings.Save();
            }
            if (jobProgramView == null)
            {
                jobProgramView = new CNC.Controls.ProgramView { AutoShow = false, IsLoadedJob = true };
                CNC.Controls.ProgramView.LoadedJob = jobProgramView;   // the only ProgramView Stock/DeclaredStock are valid on
            }
            jobProgramView.Title = System.IO.Path.GetFileName(fileName.TrimEnd('\\', '/'));
            jobProgramView.SetProgram(null);   // null == the loaded job (GCode.File.Data) - the streamed collection
            jobProgramView.Connect();
        }

        // A program is just a list of G-code blocks; build one from generated text so a wizard program renders
        // in the same program view as a loaded file (no raw-text special case).
        // Host the connected ProgramView in the popup ONLY when it's genuinely transient (AutoShow - a wizard's
        // Generate output, or a plain macro run). The loaded job's own view (jobProgramView, AutoShow=false)
        // already has a persistent home in the docked Job-tab panel (ProgramPanel), so this popup must never
        // show it a second time. No manual toggle any more - it shows/hides purely by AutoShow, since the
        // wizard's Generate output resets on tab-leave and program-exit anyway.
        private void OnOverlayActiveChanged()
        {
            var active = CNC.Controls.ProgramView.Active;
            bool showable = active != null && active.AutoShow;

            overlayActiveHost.Content = showable ? active : null;
            _programOverlay = showable;

            ApplyOverlayCompact();
            UpdateOverlay();
        }

        // Compact (3-line) run view: size the overlay to its content and drop it to the BOTTOM of the tab
        // content area (the title bar slides down so the 3 lines sit at the bottom, flush above the run bar);
        // stretch full height otherwise. Driven by ProgramView.CompactChanged and the active view.
        private void ApplyOverlayCompact()
        {
            bool compact = CNC.Controls.ProgramView.Active?.Compact == true;
            overlayProgram.VerticalAlignment = compact ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        }

        // The single fixed run control + MDI at the main-window bottom (Phase 2c). JobView and other tabs
        // reach them here instead of hosting their own.
        public CNC.Controls.JobControl RunControl { get { return runControl; } }
        // The strip's MDI box, back as of the classic run strip (Base.ClassicRunStrip). Returned
        // unconditionally rather than gated on the setting: IsFocused asks whether keyboard focus is inside
        // the control, and a Collapsed control can never hold focus, so the answer is already correct with
        // the box hidden. The caller is JobView's keyboard-jog guard - it must read true while g-code is
        // being typed, or arrow keys would jog the machine instead of moving the caret.
        public CNC.Controls.MDIControl MdiControl { get { return mdiStrip; } }

        public string BaseWindowTitle { get; set; }

        // " (Classic)" / " (Custom, modified)" - the UI preset, echoed in the window title because that is
        // where it belongs and the OS title bar cannot hold the selector itself (see MainWindow.xaml).
        // Kept OUT of BaseWindowTitle deliberately: that string is the caption for the About and
        // Errors-and-alarms windows, which have nothing to do with which layout is loaded.
        private string presetTitleSuffix = string.Empty;

        // The last file-load title suffix, so re-rendering the title for a preset change does not drop the
        // loaded file's name. The WindowTitle setter is write-only and callers do not re-send it.
        private string fileTitleSuffix = string.Empty;

        public string WindowTitle
        {
            set
            {
                fileTitleSuffix = value ?? string.Empty;
                RenderWindowTitle();
            }
        }

        private void RenderWindowTitle()
        {
            // File open/save/close/transform state now lives on the program view + its right-click menu
            // (menu overhaul), which self-gate on GCode.File - no menu-bar items to toggle here.
            ui.Title = BaseWindowTitle
                     + presetTitleSuffix
                     + (string.IsNullOrEmpty(fileTitleSuffix) ? "" : " - " + fileTitleSuffix);
        }

        /// <summary>
        /// Is a job or macro in flight. Reads the MODEL, which is the thing that knows.
        ///
        /// It used to read back <c>menuMain.IsEnabled != true</c> - the enabled state of a WPF Menu -
        /// which is a rendering of the answer, not the answer. menuMain binds to IsJobRunning through
        /// LogicalNotConverter, so the value round-tripped out through a binding and back in through a
        /// control property, and every consumer that matters was downstream of that: the exit guard in
        /// Window_Closing, Pipe_ShutdownRequested's ShutdownBlocked, and the menus themselves.
        ///
        /// Two things were wrong with that, and the second is the one that bites:
        ///
        ///  - SET AND GET WERE NOT THE SAME PROPERTY. The setter below only disables tab items; it has
        ///    never touched menuMain. So "ui.JobRunning = true" followed by reading ui.JobRunning gave
        ///    back whatever the binding said, not what was just assigned - and JobView does exactly that
        ///    assignment when a hold arrives outside a job.
        ///  - A CONTROL PROPERTY IS ONLY AS TRUE AS ITS LAST LAYOUT PASS. Anything that leaves the menu
        ///    disabled - a stale binding, a re-parent, a DataContext swap - makes the whole app believe a
        ///    job is running: menus dead, shortcuts dead, exit refused, and the tooling's graceful-close
        ///    request timing out against a machine sitting at Idle. Observed 2026-10-30.
        ///
        /// The model's flag can still latch true wrongly - that is a separate defect, and this change
        /// does not fix it. What it fixes is that the answer now comes from one place, so when the flag
        /// IS wrong there is one thing to look at instead of a binding, a converter and a Menu.
        /// </summary>
        public bool JobRunning
        {
            get { return CNC.Core.Grbl.GrblViewModel?.IsJobRunning == true; }
            set {
                foreach (TabItem tabitem in UIUtils.FindLogicalChildren<TabItem>(ui.tabMode))
                {
                    var view = getView(tabitem);
                    if (view != null)
                        tabitem.IsEnabled = (!value && view.CanEnable) || tabitem == ui.tabMode.SelectedItem;
                }
            }
        }

        #region UIEvents

        private void Window_Load(object sender, EventArgs e)
        {
            MainPanelRegistry.LayoutEnabled = true; // ioSender XL: enable the "Main page layout" settings control

            // Defer connection setup and all settings-dependent view initialization to ApplicationIdle
            // so the main window paints before the (possibly blocking) connection dialog appears.
            // SetupAndOpen() runs Load(), which populates AppConfig.Settings.Base; everything in
            // CompleteStartup() depends on that (AppConfigView.Setup, FlyoutItems, Comms.com, ...),
            // so it must run only after SetupAndOpen() has completed.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new System.Action(CompleteStartup));
        }

        private void CompleteStartup()
        {
            // Odd Jobs no longer has its own "Setup" sub-tab (job-flow unification, 2026-07-31) - Setup is
            // the Start Job tab now, one shared screen for both. See AppConfig's layout-migration fixup for
            // dropping the retired sub-tab entry from any profile that still has it.

            // Build the main tabs from the registry (Phase 1: MainWindow is a container). Must run
            // before anything that resolves a tab via getTab()/getView() below.
            RegisterBuiltinTabs();
            BuildTabs();
            BuildViewMenus();

            // Tell the operator (not just the log) if ConfigStore had to discard a section on load - see
            // ConfigStore.LoadWarnings / AppConfig.LastLoadWarnings' own comments. Once per launch; shown
            // here (not the constructor) so it lands after the main window has actually painted.
            if (AppConfig.LastLoadWarnings?.Count > 0)
            {
                AppDialogs.Show(this,
                    "Some saved settings could not be loaded and were reset to their defaults (the rest of your "
                    + "configuration loaded normally):\n\n" + string.Join("\n", AppConfig.LastLoadWarnings)
                    + "\n\nThis usually means a value was saved by a version this build no longer recognises.",
                    "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                AppConfig.LastLoadWarnings = null;
            }

            // The "a configuration overlay has been applied" notice that stood here is gone. It existed
            // because an overlay left no trace: you restarted into a different-looking screen with only the
            // layout itself as evidence, and one that silently applied NOTHING looked identical to one that
            // worked. The Layout selector answers both questions permanently - it names the preset in the
            // menu row and in the window title, so a switch that did not take is visible without a modal
            // standing between the operator and the machine on every launch.

            // Lathe Wizards is never added to the tab bar at all while lathe mode is off (SetTabPresent
            // proactively omits it, rather than adding-then-pruning like other IAvailabilityGated views) -
            // so StretchTabControl.PruneUnavailable never sees it to report it. Note it explicitly here so
            // "Edit Main Page" still lists it as unavailable, with the same reason LatheWizardsView itself
            // would give if it were ever constructed to ask.
            if (!AppConfig.Settings.Base.Lathe.LatheEnabled)
                ComponentAvailability.Note(new[] { new UnavailableComponent {
                    Label = CNC.Controls.Lathe.LatheWizardsView.TabDisplayLabel,
                    Reason = CNC.Controls.Lathe.LatheWizardsView.NotEnabledReason } });

            // Lathe mode is no longer a manual ioSender-side toggle - the controller's own NEWOPT reply
            // reports a "LATHE" capability flag when its Mode of operation setting (Settings > Grbl) is
            // set to Lathe, and Grbl.cs's NEWOPT parsing pushes that through GrblViewModel.LatheModeEnabled
            // (firing PropertyChanged) every time it's (re-)parsed. Persist whatever the controller says so
            // NEXT startup's BuildTabs() above (which runs before a connection exists) shows/hides the
            // Lathe Wizards tab correctly without waiting on a fresh connection - same one-restart-to-take-
            // effect behavior the old manual checkbox had, just detected automatically instead.
            ((GrblViewModel)DataContext).PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(GrblViewModel.LatheModeEnabled) &&
                    AppConfig.Settings.Base.Lathe.LatheEnabled != GrblInfo.LatheModeEnabled)
                    AppConfig.Settings.Base.Lathe.LatheEnabled = GrblInfo.LatheModeEnabled;
            };

            // Config already loaded in the constructor; here we only open the connection (deferred so
            // the main window paints first). res == 2: user cancelled / no connection - stay open
            // (disconnected) so the user can connect later via the Connect menu item.
            SetSplashStatus("Connecting...");
            int res = AppConfig.Settings.OpenConnection(Title, (GrblViewModel)DataContext, App.Current.Dispatcher);
            bool connected = res == 0;

            UpdateSimulatorTint();   // pale-yellow background when the startup target is the simulator

            // App settings now live inside the Settings tab (GrblConfigView forwards Setup to AppConfigView);
            // set the Settings view up first so the app-config controls are populated before the other views.
            var settingsView = getView(getTab(ViewType.GRBLConfig));

            settingsView?.Setup(UIViewModel, AppConfig.Settings);

            // Top-level tabs only - do NOT recurse into nested TabControls, or sub-tabs that host an
            // ICNCView (App Settings = AppConfigView) get wrongly disabled by the enable check below.
            foreach (TabItem tab in ui.tabMode.Items)
            {
                ICNCView view = getView(tab);
                if (view != null && view != settingsView)
                {
                    view.Setup(UIViewModel, AppConfig.Settings);
                    // Initial pre-connection enable state comes from each tab's descriptor (set in
                    // BuildTabs); the connection/JobRunning state drives enable from there on.
                }
            }
#if ADD_CAMERA
            enableCamera(this);
#else
            menuCamera.Visibility = Visibility.Hidden;
#endif
            if (!AppConfig.Settings.GCodeViewer.IsEnabled)
                ShowView(false, ViewType.GCodeViewer);

            // Publish the present tabs to the Edit Main Page > Tabs editor, then apply the saved order/visibility.
            PublishAndApplyTabs();

            // The GCode Viewer settings page was added here. It configured the OLD renderer, which the UI
            // no longer has a way to reach, so nothing on it affected the 3D view in the Job tab - every
            // option was inert. The four the carve view honours now live on the view itself, behind its
            // View options button, next to the picture they describe.

            sidebarTabs.ItemsSource = UIViewModel.SidebarItems;

            // Build sidebar flyouts from the user's FlyoutItems list (Edit Main Page dialog).
            var seenFlyouts = new System.Collections.Generic.HashSet<string>();
            var pinnedFlyouts = new System.Collections.Generic.List<UserControl>();
            foreach (var name in AppConfig.Settings.Base.FlyoutItems)
            {
                if (!seenFlyouts.Add(name))     // guard against duplicate entries
                    continue;

                var item = MainPanelRegistry.ByName(name);
                if (item == null || !item.CanBeFlyout)   // skip leftover main-page-only panels (e.g. jog panels)
                    continue;

                UserControl flyout;
                bool alreadyInCanvas = false;

                switch (item.Kind)
                {
                    case PanelKind.Panel:
                        flyout = new PanelFlyout(item.Name, item.Label, item.CreateFlyout());
                        break;
                    case PanelKind.Offset:
                        flyout = new OffsetFlyout(item.Name);
                        break;
                    case PanelKind.Special: // reuse the controls declared in MainWindow.xaml
                        flyout = item.Name == "Macros" ? (UserControl)macroControl
                               : item.Name == "MachinePosition" ? mposFlyout : null;
                        alreadyInCanvas = true;
                        break;
                    default:
                        flyout = null;
                        break;
                }

                if (flyout == null || !(flyout is ISidebarControl))
                    continue;

                flyout.Visibility = Visibility.Hidden;

                if (flyout is IPinnableFlyout pin)
                {
                    pin.Pinned = AppConfig.Settings.Base.PinnedFlyouts.Contains(name);
                    pin.PinnedChanged += MainPanelFlyout_PinnedChanged;
                }

                if (!alreadyInCanvas)
                {
                    Canvas.SetRight(flyout, 22);
                    sidebarCanvas.Children.Add(flyout);
                }

                UIViewModel.SidebarItems.Add(new SidebarItem((ISidebarControl)flyout));

                if (flyout is IPinnableFlyout pinned && pinned.Pinned)   // reopen pinned flyouts on launch (deferred below)
                    pinnedFlyouts.Add(flyout);
            }

            // Reopen pinned flyouts on launch. Setting Visibility inline (or even at Loaded priority) did not
            // stick - the rest of CompleteStartup (tab select, connect, view Activate) runs right after and the
            // flyouts stayed closed. A one-shot timer asserts it once startup has settled, so it survives any
            // post-layout reset.
            if (pinnedFlyouts.Count > 0)
            {
                var showPinned = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = System.TimeSpan.FromMilliseconds(400)
                };
                showPinned.Tick += (s, e) =>
                {
                    showPinned.Stop();
                    foreach (var f in pinnedFlyouts)
                        f.Visibility = Visibility.Visible;
                };
                showPinned.Start();
            }

            BuildMacroMenuItems();

            // Set the initial connection-gated tab state (Start Job etc. disabled until connect).
            UpdateConnectionGatedViews();

            // Land on the Job (GRBL) tab. It is always enabled, and its Activate runs the controller handshake
            // (Controller.Restart -> OnBooted -> InitSystem -> $I: EXPR/ENUMS/ATC/WCSROT) and manages status
            // polling. Start Job is first in the tab strip but must NOT be the landing: its view does not boot the
            // controller, and activating Job separately just to boot corrupts the poller/init state (dead status
            // feedback, InitSystem re-firing mid-job). The operator clicks Start Job when they want it - by then
            // the controller is booted and its capabilities are known.
            var jobTab = getTab(ViewType.GRBL);
            int landing = jobTab != null ? tabMode.Items.IndexOf(jobTab) : 0;
            UIViewModel.CurrentView = getView((TabItem)tabMode.Items[tabMode.SelectedIndex = landing]);
            if (connected)
            {
                System.Threading.Thread.Sleep(50);
                Comms.com.PurgeQueue();
                // LOG AND CARRY ON, rather than let the connect path abort the rest of startup. What
                // follows this block is not optional: the key hooks, the global shortcut dispatcher, the
                // tab shortcuts and the console restore. On 2026-10-25 an NRE in here took all of them
                // out, and the result was not a dead process but a worse thing - a window that stayed up
                // and kept polling with no keyboard handling at all, holding the single-instance lock, so
                // every later launch quietly forwarded to it and exited. A connect that fails is survivable;
                // a half-initialised application that looks like it will not start is not.
                try
                {
                    UIViewModel.CurrentView.Activate(true, ViewType.Startup);
                }
                catch (System.Exception e)
                {
                    DebugLog.Write("connect", "CompleteStartup: Activate THREW - " + e.GetType().Name + ": " + e.Message
                                            + " - carrying on so the window is still usable\n" + e.StackTrace);
                    ConsoleLog.Write("[startup] the controller handshake failed with " + e.GetType().Name
                                   + " - the window is up but this connection is not initialised; reconnect before running anything.");
                    (DataContext as GrblViewModel).Message = "Startup handshake failed (" + e.GetType().Name
                                                           + ") - reconnect before running anything.";
                }
            }

            // Restore preserved console preferences
            var gvm = DataContext as GrblViewModel;
            gvm.ResponseLogVerbose = AppConfig.Settings.Base.ConsoleVerbose;
            gvm.ResponseLogFilterRT = AppConfig.Settings.Base.ConsoleFilterRT;
            gvm.ResponseLogShowRTAll = AppConfig.Settings.Base.ConsoleShowRTAll;
            // showConsole(), NOT openConsole() - that is a TOGGLE. This block runs on every connect AND
            // on the re-initialisation a SOFT RESET triggers, so with the console already up it hid it:
            // press the remote's Reset-and-unlock, or hit reset any other way, and the console you were
            // reading vanished. The MDI button's own comment has warned about this toggle since
            // 2026-08-13; this call site was simply missed.
            if (AppConfig.Settings.Base.ConsoleWindowOpen)
                showConsole();

            hookWindowKeyHandlers();
            // Jog keys AND keyboard shortcuts, for every window in the application including dialogs opened
            // later - registered once, here, so there is nothing to remember to wire up when a new dialog is
            // added. Register the shortcut dispatcher before hooking, so no window can see a key first.
            CNC.Controls.GlobalKeys.ShortcutDispatcher = dispatchGlobalShortcut;
            CNC.Controls.GlobalKeys.Hook();
            CNC.Controls.Keypads.ShowView = showBoundView;
            CNC.Controls.Keypads.Update();
            registerTabShortcuts();

            // UI-zoom shortcuts (assignable in Keyboard & Controller, "UI zoom" group) - seed real defaults
            // once, then register the actual in/out behaviour; dispatched globally like console/tab shortcuts
            // since ProcessKeypress is only ever called from specific views (Job/Probing/Jog flyout), never at
            // the window level, and zoom needs to work regardless of which tab is showing.
            ActionKeyBinder.SeedDefaults();
            ActionKeyBinder.Register("UiScaleUp", k => { AppConfig.Settings.Base.UiScale += 0.05; return true; });
            ActionKeyBinder.Register("UiScaleDown", k => { AppConfig.Settings.Base.UiScale -= 0.05; return true; });

            // Demo-shoot RTSP camera hotkeys - route through ObsBridge.SetCameraRecording, the same entry
            // point the RtspCamerasControl panel's toggles use, so either can drive the other's state.
            ActionKeyBinder.Register("ObsCamAStart", k => { CNC.Controls.ObsBridge.SetCameraRecording(0, true); return true; });
            ActionKeyBinder.Register("ObsCamAStop", k => { CNC.Controls.ObsBridge.SetCameraRecording(0, false); return true; });
            ActionKeyBinder.Register("ObsCamBStart", k => { CNC.Controls.ObsBridge.SetCameraRecording(1, true); return true; });
            ActionKeyBinder.Register("ObsCamBStop", k => { CNC.Controls.ObsBridge.SetCameraRecording(1, false); return true; });
            ActionKeyBinder.Register("ObsAppStart", k => { CNC.Controls.ObsBridge.SetCameraRecording(2, true); return true; });
            ActionKeyBinder.Register("ObsAppStop", k => { CNC.Controls.ObsBridge.SetCameraRecording(2, false); return true; });

#if DEBUG
            ActionKeyBinder.Register("Screenshot", Screenshot_Action);
#endif

            registerMenuActions();

            if (!string.IsNullOrEmpty(AppConfig.Settings.FileName))
            {
                // Delay loading until app is ready
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new System.Action(() =>
                {
                    GCode.File.Load(AppConfig.Settings.FileName);
                }));
            }

            IGCodeConverter c = new Excellon2GCode();
            GCode.File.AddConverter(c.GetType(), c.FileType, c.FileExtensions);
            c = new HpglToGCode();
            GCode.File.AddConverter(c.GetType(), c.FileType, c.FileExtensions);
            // Outline-only SVG -> plain-Grbl laser g-code. Separate from the Work Order's SVG carving,
            // which emits grblHAL and would be rejected outright by a diode laser controller.
            c = new SvgToLaser();
            GCode.File.AddConverter(c.GetType(), c.FileType, c.FileExtensions);

            GCode.File.AddTransformer(typeof(GCodeRotateViewModel), (string)FindResource("MenuRotate"), UIViewModel.TransformMenuItems);
            GCode.File.AddTransformer(typeof(ArcsToLines), (string)FindResource("MenuArcsToLines"), UIViewModel.TransformMenuItems);
            GCode.File.AddTransformer(typeof(GCodeCompress), (string)FindResource("MenuCompress"), UIViewModel.TransformMenuItems);
            GCode.File.AddTransformer(typeof(CNC.Controls.DragKnife.DragKnifeViewModel), (string)FindResource("MenuDragKnife"), UIViewModel.TransformMenuItems);

            // First-run gate: with no machine saved yet, jump to the Machine Setup Wizard once the controller is
            // ready, then return to the normal UI when the user presses Apply (see ForceMachineSetupIfNeeded).
            // The window is still invisible here - ForceMachineSetupIfNeeded reveals it (selecting the Machine
            // Setup tab first if any step is incomplete) once the controller has reported in.
            if (connected)
            {
                SetSplashStatus("Validating machine...");
                ForceMachineSetupIfNeeded();
            }
            else
                RevealMainWindow();   // no controller / cancelled: show the normal UI disconnected

            // Layout selector: here rather than in Window_Load because it reads AppConfig.Settings.Base
            // (the active preset name) and compares the live config document against the preset file, and
            // Base is only populated by the SetupAndOpen() above. It also has to run after the tabs are
            // built, since the layout tree it fingerprints is what built them.
            RefreshPresets();

            // Safety net: never leave the user staring at the splash if the controller never reports in.
            var revealSafety = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            revealSafety.Tick += (s, e) => { revealSafety.Stop(); RevealMainWindow(); };
            revealSafety.Start();

            // Flag-gated UI test server (‑testserver / IOSENDER_TESTSERVER): the tabs/views are built and the
            // visual tree is realized by now, so an external script can drive the UI by x:Uid. Off by default.
            if (App.TestServerPort >= 0)
                WpfUiTestServer.UiTestServer.Start(this,
                    App.TestServerPort == 0 ? WpfUiTestServer.UiTestServer.DefaultPort : App.TestServerPort,
                    new GrblStatusProvider(this),
                    msg => CNC.Core.DebugLog.Write("testserver", msg));
        }

        private bool _machineSetupForced = false;

        // On first run (no machine saved) wait for the controller to report version + settings, then bring the
        // Machine Setup Wizard to the foreground. Polls so it works regardless of connect/settings-read timing.
        // Soft gate (see the design conversation this came from): only steps 1-4 (machine identity/homing/
        // axis/limits) - the machine genuinely can't be jogged or run anything without those - ever force
        // this dialog open at startup. Probe definitions and ATC macros (steps 5/7) are real requirements
        // too, but only for probing/ATC-dependent work specifically, so they're deferred to a readiness
        // check when Start Job/Odd Jobs Setup is actually opened (StartJobView's own check) instead of
        // blocking every session on a machine that's otherwise perfectly usable.
        private void ForceMachineSetupIfNeeded()
        {
            if (_machineSetupForced)
                return;

            int tries = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (s, e) =>
            {
                bool ready = !string.IsNullOrEmpty(GrblInfo.Version) && GrblSettings.IsLoaded;
                if (!ready && ++tries < 40)   // wait up to ~10s for the controller to report version + settings
                {
                    SetSplashStatus(string.IsNullOrEmpty(GrblInfo.Version) ? "Reading controller..." : "Reading settings...");
                    return;
                }
                timer.Stop();
                if (!ready)
                {
                    RevealMainWindow();   // controller never reported in: reveal the normal UI anyway
                    return;
                }
                // Skip the gate when connected to the simulator - it's not a real machine to set up.
                bool sim = Comms.com != null && Comms.com.IsOpen && AppConfig.Settings.Base.StartSimulator;
                int step = CNC.Controls.MachineSetupWizard.FirstIncompleteStep(hardGateOnly: true);
                if (step == 0 || sim)
                {
                    RevealMainWindow();   // setup complete (or simulator): straight to the normal UI
                    if (step == 0)
                        CheckControllerMacros();
                    return;
                }
                // TEMP DIAGNOSTIC (2026-07-19) - ATC macro gate false-positive investigation.
                ConsoleLog.Write(string.Format("[MainWindow] ForceMachineSetupIfNeeded: initial check step={0}, re-checking after 1200ms settle...", step));

                // Confirm after a short settle: a connect/reset can momentarily yield a stale read - in
                // particular the macro check (step 6) does a synchronous filesystem listing that comes back
                // empty right after a reset, falsely flagging a step. Re-check once things have settled and
                // only gate if still incomplete (avoids the "prompt appears but every tab is green" race).
                SetSplashStatus("Validating setup...");
                var confirm = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                confirm.Tick += (s2, e2) =>
                {
                    confirm.Stop();
                    if (GrblSettings.IsLoaded)
                    {
                        int step2 = CNC.Controls.MachineSetupWizard.FirstIncompleteStep(hardGateOnly: true);
                        // TEMP DIAGNOSTIC (2026-07-19) - see above. step2==0 means the settle re-check
                        // caught a transient race (as designed); step2!=0 means it's still incomplete after
                        // settling, i.e. NOT just the known post-reset stale-listing race.
                        ConsoleLog.Write(string.Format("[MainWindow] ForceMachineSetupIfNeeded: settled re-check step={0} (was {1})", step2, step));
                        if (step2 != 0)
                            ShowMachineSetup(step2);   // select the Machine Setup tab before revealing
                    }
                    RevealMainWindow();
                };
                confirm.Start();
            };
            timer.Start();
        }

        private DispatcherTimer macroCheck;

        // Once per connection: say so if the macros on the controller are missing or out of date, before the
        // operator finds out in the middle of a tool change. Waits for the machine to be idle (it may need
        // homing first). A program started meanwhile ends the wait - JobRunner checks what a program uses.
        private void CheckControllerMacros()
        {
            macroCheck?.Stop();

            if (!GrblInfo.HasFS || !(GrblInfo.AtcMacrosRequired || GrblInfo.HasATC) || SpindleLock.OnSimulator)
                return;

            var model = (GrblViewModel)DataContext;
            var link = Comms.com;
            int idle = 0;
            macroCheck = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            macroCheck.Tick += (s, e) =>
            {
                var timer = (DispatcherTimer)s;
                if (link != Comms.com || link == null || !link.IsOpen || model.IsJobRunning)
                {
                    timer.Stop();
                    return;
                }
                idle = model.GrblState.State == GrblStates.Idle && !System.Windows.Interop.ComponentDispatcher.IsThreadModal ? idle + 1 : 0;
                if (idle < 2)
                    return;
                timer.Stop();

                var bad = AtcMacros.Problems(model);
                string what = AtcMacros.Describe(bad);
                if (bad.Count == 0 || what == AtcMacros.Declined || model.IsJobRunning)
                    return;

                if (AppDialogs.Show(this, string.Format("Macros on the controller need updating:\n\n{0}\n\nTool changes and tool measuring will not run until they are. Update now?", what),
                     "Controller macros", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes) == MessageBoxResult.Yes)
                    GoToMachineSetupStep(7);
                else
                    AtcMacros.Declined = what;
            };
            macroCheck.Start();
        }

        /// <summary>
        /// Bring Machine Setup up wherever the layout puts it - the tab when it is on the bar, its own window
        /// when it is a File-menu entry (the default since 2026-08-03) - and hand back the view so the caller
        /// can drive it. Null only if it could not be shown at all.
        ///
        /// Every caller here used to do getTab(ViewType.MachineSetup) and quietly do nothing when that came
        /// back null, which it always does for a menu-hosted view. The startup gate then showed its "let's
        /// finish setting up your machine" prompt and left the operator on the Job screen - and since the
        /// wizard was never reached, no step could be completed, so FirstIncompleteStep stayed non-zero and
        /// the gate fired again on every single launch. Same shape as ShowWorkOrder; see its comment.
        /// </summary>
        private CNC.Controls.MachineSetupView ShowMachineSetupView()
        {
            TabItem tab = getTab(ViewType.MachineSetup);
            if (tab != null)
            {
                tab.IsEnabled = true;
                tabMode.SelectedItem = tab;
                return getView(tab) as CNC.Controls.MachineSetupView;
            }

            // Machine Setup needs the run strip too - its Probe definitions and Fixture definitions steps
            // jog the machine to locate things, and the jog pad lives on the strip - so it materializes as a
            // tab rather than a window even when the operator has it in the File menu.
            var d = TabRegistry.DescriptorFor(ViewType.MachineSetup);
            if (d == null)
                return null;
            if (d.RequiresRunStrip)
                return showViewAsTab(d) as CNC.Controls.MachineSetupView;

            if (ViewHostWindow.Open(d, UIViewModel, AppConfig.Settings, this) == null)
                return null;

            return ViewHostWindow.ViewInstance(ViewType.MachineSetup) as CNC.Controls.MachineSetupView;
        }

        private void ShowMachineSetup(int step)
        {
            _machineSetupForced = true;

            CNC.Controls.MachineSetupWizard.SetupApplied -= OnMachineSetupApplied;
            CNC.Controls.MachineSetupWizard.SetupApplied += OnMachineSetupApplied;

            ShowMachineSetupView()?.GoToStep(step);

            AppDialogs.Show(this,
                "Let's finish setting up your machine.\n\nWork through the steps - the normal screen opens once all are complete.",
                "Machine setup", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // Jump to a Machine Setup step by CHOICE, not the startup gate - e.g. Start Job/Odd Jobs Setup's own
        // readiness popup sending the operator to review probe definitions or fixtures. Unlike ShowMachineSetup
        // (the forced-gate path), this does NOT set _machineSetupForced or wire the Apply-driven "stay here
        // until every step is complete" loop - the operator can navigate away freely, same as opening the tab
        // by hand. Internal (not private): StartJobView is in this same assembly and has no MainWindow
        // reference of its own to call an instance method on other than the shared MainWindow.ui.
        internal void GoToMachineSetupStep(int step)
        {
            ShowMachineSetupView()?.GoToStep(step);
        }

        // Apply fired: re-check the setup steps. Still gaps -> lead to the next one and stay; all complete
        // -> return to the normal (Grbl) view.
        private void OnMachineSetupApplied()
        {
            int step = CNC.Controls.MachineSetupWizard.FirstIncompleteStep();
            if (step != 0)
            {
                Dispatcher.BeginInvoke(new System.Action(() => ShowMachineSetupView()?.GoToStep(step)));
                return;
            }

            CNC.Controls.MachineSetupWizard.SetupApplied -= OnMachineSetupApplied;
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                TabItem grbl = getTab(ViewType.GRBL);
                if (grbl == null)
                    return;
                tabMode.SelectedItem = grbl;
                // Move keyboard focus onto the Job view (off the wizard's text inputs) so keyboard jogging is
                // live again after setup - otherwise keys land in whatever box last had focus (e.g. the MDI/
                // console prompt) instead of jogging. Deferred to Input priority so it runs after the tab switch.
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new System.Action(() =>
                {
                    if (getView(grbl) is UserControl jv)
                        jv.Focus();
                }));
            }));
        }

        // Reassert pinned flyouts as visible. The sidebar canvas is collapsed off the Job tab, so returning to
        // Job must re-show any pinned flyout (a pin means "stay open"); without this they only appeared via the
        // one-shot launch timer and read as "closed on tab switch".
        private void ShowPinnedFlyouts()
        {
            foreach (var child in sidebarCanvas.Children)
                if (child is IPinnableFlyout f && f.Pinned && child is UIElement el)
                    el.Visibility = Visibility.Visible;
        }

        // Persist a flyout's pin state so it reopens (pinned) on next launch.
        // "Add to menu" macros (Settings: Macros > Create dialog's "Add to main menu" checkbox): each
        // becomes its own top-level menu item, appended after Help. Built once at startup, same as
        // FlyoutItems/MainPanels - a newly ticked/unticked macro takes effect on next launch.
        private void BuildMacroMenuItems()
        {
            int insertAt = menuMain.Items.IndexOf(menuHelp) + 1;
            foreach (var macro in AppConfig.Settings.Macros)
            {
                if (!macro.AddToMenu)
                    continue;

                var item = new MenuItem { Header = (macro.Name ?? string.Empty).Replace("_", "__"), Tag = macro };
                item.Click += (s, e) =>
                {
                    var m = (CNC.GCode.Macro)((MenuItem)s).Tag;
                    if (MacroProcessor.Run(DataContext as GrblViewModel, m.Name, m.Code, m.ConfirmOnExecute))
                        AppConfig.Settings.RecordMacroRun(m.Id);
                };
                menuMain.Items.Insert(insertAt++, item);
            }
        }

        private void MainPanelFlyout_PinnedChanged(IPinnableFlyout flyout)
        {
            var pinned = AppConfig.Settings.Base.PinnedFlyouts;
            if (flyout.Pinned)
            {
                if (!pinned.Contains(flyout.PanelName))
                    pinned.Add(flyout.PanelName);
            }
            else
                pinned.Remove(flyout.PanelName);

            AppConfig.Settings.Save();
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateMenuBarInfo();   // the summary hides itself when the window gets too narrow

            if(saveWinSize && !(AppConfig.Settings.Base.WindowWidth == e.NewSize.Width && AppConfig.Settings.Base.WindowHeight == e.NewSize.Height))
            {
                AppConfig.Settings.Base.WindowWidth = WindowState == WindowState.Maximized ? -1 : e.NewSize.Width;
                AppConfig.Settings.Base.WindowHeight = WindowState == WindowState.Maximized ? -1 : e.NewSize.Height;
                AppConfig.Settings.Save();
            }
        }

        // True if a window placed at (left, top) of the given size would have a grabbable strip of its title
        // bar on some connected monitor (the whole virtual desktop), so a position saved on a screen that is
        // no longer attached is rejected rather than opening the window off-screen.
        private static bool IsOnScreen(double left, double top, double width, double height)
        {
            double vx = SystemParameters.VirtualScreenLeft, vy = SystemParameters.VirtualScreenTop;
            double vr = vx + SystemParameters.VirtualScreenWidth, vb = vy + SystemParameters.VirtualScreenHeight;
            const double grab = 120;   // keep at least this much of the title bar reachable
            return top >= vy - 1 && top < vb - 20 && left + width > vx + grab && left < vr - grab;
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // A macro at an (MBOX)/(PROMPT) hold used to have IsJobRunning FALSE between its bursts (menu
            // enabled), so an X-click (or a tooling shutdown request, which found this the hard way
            // 2026-08-08) sailed through and abandoned the run mid-hold - MacroRunner.IsRunning was added
            // to plug that. Step 7 closed the hole BY CONSTRUCTION: a macro is one continuous stream and a
            // hold is a mid-stream barrier, so IsJobRunning stays true (menu disabled) for the whole run.
            // Same predicate as Pipe_ShutdownRequested's ShutdownBlocked.
            if (!CNC.Core.Grbl.GrblViewModel.IsSDCardJob && JobRunning)
            {
                // JobRunning blocks exit while a job is running/paused (e.g. HOLD) - used to just
                // silently refuse the close with no explanation. Tests the PROPERTY rather than
                // menuMain.IsEnabled directly (as it did until 2026-10-31): one definition, so this
                // guard and ShutdownBlocked cannot come to disagree about what "running" means, and
                // neither depends on a Menu having been laid out.
                e.Cancel = true;
                AppDialogs.Show("Cannot exit while a job or macro is running or paused (e.g. in Hold, or waiting at a macro prompt).\n\nStop or finish it first, then close ioSender.",
                    "Exit blocked", MessageBoxButton.OK, MessageBoxImage.Warning);
                CNC.Controls.WorkOrderView.ExitAbandoned();
                return;
            }

            // Before anything below is torn down, so Cancel leaves ioSender exactly as it was.
            if (!CNC.Controls.WorkOrderView.OkToExit(closing: true))
            {
                e.Cancel = true;
                return;
            }

            // Remember window placement for next launch (size is also tracked live in Window_SizeChanged;
            // position has no live handler, so capture it here). Use RestoreBounds when maximized so we
            // store the un-maximized rectangle, and re-maximize via WindowWidth == -1.
            if (saveWinSize)
            {
                bool maximized = WindowState == WindowState.Maximized;
                Rect b = maximized ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
                AppConfig.Settings.Base.WindowLeft = b.Left;
                AppConfig.Settings.Base.WindowTop = b.Top;
                if (!maximized)
                {
                    AppConfig.Settings.Base.WindowWidth = b.Width;
                    AppConfig.Settings.Base.WindowHeight = b.Height;
                }
                AppConfig.Settings.Save();
            }

            // Safety net for AutoSaveWorkOrderOnExit when Work Order ISN'T the tab on screen at exit -
            // when it is, OkToExit above has already asked or saved, and saving here would override a
            // "Don't save".
            if (!(UIViewModel.CurrentView is CNC.Controls.WorkOrderView))
                CNC.Controls.WorkOrderView.AutoSaveOnAppExit();

            UIViewModel.CurrentView.Activate(false, ViewType.Shutdown);

            if (UIViewModel.Console != null)
            {
                // Don't let the shutdown close overwrite the preserved open state
                UIViewModel.Console.IsVisibleChanged -= Console_IsVisibleChanged;
                UIViewModel.Console.Close();
            }
#if ADD_CAMERA
            if (UIViewModel.Camera != null)
            {
                UIViewModel.Camera.CloseCamera();
                UIViewModel.Camera.Close();
            }
#endif
            Comms.com.DataReceived -= (DataContext as GrblViewModel).DataReceived;

            if (CNC.Core.Grbl.GrblViewModel.AutoReportInterval > 0)
            {
                Comms.com.WriteByte(GrblConstants.CMD_AUTO_REPORTING_TOGGLE);
                System.Threading.Thread.Sleep(50);
            }

            // Shutdown does not go through Disconnect() - that also clears ConnectionTarget, resets
            // IsReady and rebuilds the job view for a reconnect that is never coming - but the log still
            // needs its closing line, or the last connection in the file simply stops, which reads
            // identically to a crash or a dropped link.
            LogDisconnect("application closing");

            using (new UIUtils.WaitCursor())
            {
                Comms.com.Close(); // disconnecting from websocket may take some time...
                AppConfig.Settings.Shutdown();
            }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            //Comms.com.Close(); // Makes fking process hang
        }

        // (The Exit menu item was dropped in the menu overhaul - the window X / Alt+F4 quit via Window_Closing.)

        private void generateResetTestCase_Click(object sender, RoutedEventArgs e)
        {
            new ResetReproViewModel().Show();
        }

        // Open the config folder (where App.config, KeyMap0.xml, grbl backups and restore points live) in Explorer,
        // so the user can find/back up/edit those files without hunting for the install directory.
        private void openConfigFolderMenuItem_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = CNC.Core.Resources.ConfigPath;
                if (string.IsNullOrEmpty(path))
                    path = AppDomain.CurrentDomain.BaseDirectory;
                System.Diagnostics.Process.Start("explorer.exe", "\"" + System.IO.Path.GetFullPath(path).TrimEnd('\\') + "\"");
            }
            catch (Exception ex)
            {
                AppDialogs.Show(ex.Message, "ioSender", MessageBoxButton.OK, MessageBoxImage.Exclamation);
            }
        }

        #region Restart (Help > Support)

        // The three configuration-overlay items this region used to serve are gone - they live on the
        // Layout selector in the menu row now (see the UI presets region). Restart stayed: it is a
        // RECOVERY action, not a configuration one.
        private void menuSupport_SubmenuOpened(object sender, RoutedEventArgs e)
        {
        }

        /// <summary>
        /// Help > Support > Restart ioSender. Relaunches through the same GrblConfigView.DoRestart() the
        /// settings footer and the config-overlay items use - the -self-relaunch handshake with the
        /// single-instance probe lives there and must not be duplicated.
        ///
        /// Worth having as a menu entry rather than "close it and start it again": some state that wedges
        /// a session exists only in memory and is cleared by nothing else. The check-mode lock JobView
        /// takes when $I goes unanswered is the case that prompted this - it re-asserts $C every time the
        /// controller leaves check mode, and $ queries answer error:8 in check mode, so the lock blocks the
        /// very query that clears it. A fresh instance is the way out.
        ///
        /// No job-running guard here: menuMain is bound IsEnabled to IsJobRunning, so the whole menu bar is
        /// dead while a job streams and this cannot be reached mid-burn.
        /// </summary>
        private void restartIoSender_Click(object sender, RoutedEventArgs e)
        {
            if (AppDialogs.Show(this,
                    "Close and reopen ioSender?\n\n"
                    + "Your settings are saved first, so nothing is lost. The connection is dropped and "
                    + "remade, which clears anything held only in memory for this session.",
                    "Restart ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            GrblConfigView.DoRestart();
        }

        #endregion

        #region UI presets (the Layout selector in the menu row)

        // Everything here is presentation - UiPresets owns the library, the modified check and the staging.
        // See its header for why a preset is not an overlay, and AppConfig's overlay region for why a
        // switch is staged-then-restart rather than written live.

        // One row of the selector. The label is built once per refresh rather than bound, because
        // "(modified)" belongs to the ACTIVE row only and is computed, not stored.
        private sealed class PresetRow
        {
            public string Name { get; set; }
            public string Label { get; set; }
        }

        // Guards the SelectionChanged handler while the list is being rebuilt. Without it, assigning
        // SelectedItem during a refresh would read as the operator picking a preset - and a preset switch
        // restarts the app, so a reentrant refresh would relaunch ioSender on its own.
        private bool refreshingPresets;

        private void RefreshPresets()
        {
            refreshingPresets = true;
            try
            {
                string active = UiPresets.ActiveName;
                bool modified = UiPresets.IsModified();

                var rows = UiPresets.All().Select(p => new PresetRow
                {
                    Name = p.Name,
                    Label = p.Name
                          + (string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase) && modified ? "  (modified)" : "")
                          + (p.Error != null ? "  (unreadable)" : "")
                }).ToList();

                cboPreset.ItemsSource = rows;
                cboPreset.SelectedItem = rows.FirstOrDefault(r => string.Equals(r.Name, active, StringComparison.OrdinalIgnoreCase));

                presetTitleSuffix = " (" + active + (modified ? ", modified" : "") + ")";
                RenderWindowTitle();

                menuPresetSave.Header = "_Save changes to \"" + active + "\"";
                menuPresetDelete.Header = "_Delete \"" + active + "\"...";
                menuPresetUndo.IsEnabled = AppConfig.CanUndoOverlay;
            }
            finally
            {
                refreshingPresets = false;
            }
        }

        private void Preset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (refreshingPresets)
                return;

            var row = cboPreset.SelectedItem as PresetRow;
            if (row == null || string.Equals(row.Name, UiPresets.ActiveName, StringComparison.OrdinalIgnoreCase))
                return;

            string leaving = UiPresets.ActiveName;

            if (AppDialogs.Show(this,
                    "Switch the screen layout to \"" + row.Name + "\"?\n\n"
                    + "\"" + leaving + "\" is saved first, with any changes you have made to it, so you can "
                    + "switch back and find it as you left it.\n\nioSender will restart.",
                    "Switch Layout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                RefreshPresets();           // put the selection back on the active preset
                return;
            }

            string error;
            if (!UiPresets.Switch(row.Name, out error))
            {
                AppDialogs.Show(this, "That layout could not be applied:\n\n" + error + "\n\nNothing has been changed.",
                                "Switch Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                RefreshPresets();
                return;
            }

            GrblConfigView.DoRestart();
        }

        private void presetSave_Click(object sender, RoutedEventArgs e)
        {
            string error;
            if (!UiPresets.Save(UiPresets.ActiveName, out error))
            {
                AppDialogs.Show(this, "That layout could not be saved:\n\n" + error,
                                "Save Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            RefreshPresets();
        }

        private void presetSaveAs_Click(object sender, RoutedEventArgs e)
        {
            string name;
            if (!TextPromptDialog.Show(this, "Name for this screen layout:", UiPresets.ActiveName, out name))
                return;

            string clean = UiPresets.Sanitize(name);
            if (UiPresets.Find(clean) != null &&
                AppDialogs.Show(this, "A layout called \"" + clean + "\" already exists.\n\nReplace it?",
                                "Save Layout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            string error;
            if (!UiPresets.Save(clean, out error))
            {
                AppDialogs.Show(this, "That layout could not be saved:\n\n" + error,
                                "Save Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            // No restart and no staging: the arrangement on screen is already this one, so all that
            // changes is which name the profile is tracking.
            AppConfig.Settings.Base.ActivePreset = clean;
            AppConfig.Settings.Save();
            RefreshPresets();
        }

        private void presetExport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export screen layout",
                FileName = UiPresets.Sanitize(UiPresets.ActiveName) + ConfigOverlay.FileExtension,
                Filter = "ioSender layout|*" + ConfigOverlay.FileExtension,
                DefaultExt = ConfigOverlay.FileExtension,
                AddExtension = true
            };
            if (dlg.ShowDialog(this) != true)
                return;

            try
            {
                // Built from the live config (ConfigStore.WriteDocument), so what is exported is the
                // arrangement on screen right now - not the last thing written to App.config, which with
                // auto-save off can be hours stale.
                var doc = ConfigOverlay.ExtractUiLayout(CNC.Core.ConfigStore.WriteDocument(),
                                                        System.IO.Path.GetFileNameWithoutExtension(dlg.FileName));
                var applied = ConfigOverlay.Describe(doc);

                if (applied.Count == 0)
                {
                    AppDialogs.Show(this, "This configuration has no screen-layout sections to export.",
                                    "Export Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                    return;
                }

                doc.Save(dlg.FileName);

                AppDialogs.Show(this,
                    "Saved a layout file containing:\n\n"
                    + string.Join("\n", applied.Select(s => "    " + (s.Merge ? s.Key + "  (merge)" : s.Key)))
                    + "\n\nImporting it elsewhere adopts this screen layout and changes nothing else. "
                    + "The connection port, network host and machine are deliberately not included.",
                    "Export Layout", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AppDialogs.Show(this, "The layout could not be written:\n\n" + ex.Message,
                                "Export Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
            }
        }

        private void presetImport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import screen layout",
                Filter = "ioSender layout|*" + ConfigOverlay.FileExtension + ";*.config|All files|*.*",
                DefaultExt = ConfigOverlay.FileExtension,
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) != true)
                return;

            // Validate BEFORE copying, so a file that is not a layout can never sit in the library looking
            // like one and fail only when it is picked.
            List<ConfigOverlayEntry> sections;
            string name;
            try
            {
                var doc = System.Xml.Linq.XDocument.Load(dlg.FileName);
                sections = ConfigOverlay.Describe(doc);
                name = ConfigOverlay.NameOf(doc);
            }
            catch (Exception ex)
            {
                AppDialogs.Show(this, "That file could not be read as a screen layout:\n\n" + ex.Message,
                                "Import Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            if (sections.Count == 0)
            {
                AppDialogs.Show(this,
                    "That file contains no configuration sections, so there is nothing to import.",
                    "Import Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            if (string.IsNullOrWhiteSpace(name))
                name = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);

            string clean = UiPresets.Sanitize(name);
            string target = UiPresets.PathFor(clean);

            try
            {
                System.IO.Directory.CreateDirectory(CNC.Core.Resources.PresetsFolder);

                if (System.IO.File.Exists(target) &&
                    AppDialogs.Show(this, "You already have a layout called \"" + clean + "\".\n\nReplace it?",
                                    "Import Layout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                System.IO.File.Copy(dlg.FileName, target, true);
            }
            catch (Exception ex)
            {
                AppDialogs.Show(this, "That layout could not be copied into your Presets folder:\n\n" + ex.Message,
                                "Import Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            RefreshPresets();

            // Deliberately not applied: importing is instant and reversible, switching restarts the app.
            AppDialogs.Show(this,
                "\"" + clean + "\" is now in your layout list.\n\n"
                + "Pick it from the Layout selector to switch to it - that is when ioSender restarts.",
                "Import Layout", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void presetFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(CNC.Core.Resources.PresetsFolder);
                System.Diagnostics.Process.Start("explorer.exe",
                    "\"" + CNC.Core.Resources.PresetsFolder.TrimEnd('\\') + "\"");
            }
            catch (Exception ex)
            {
                AppDialogs.Show(this, "That folder could not be opened:\n\n" + ex.Message,
                                "Layouts Folder", MessageBoxButton.OK, MessageBoxImage.Exclamation);
            }
        }

        private void presetDelete_Click(object sender, RoutedEventArgs e)
        {
            string active = UiPresets.ActiveName;
            var preset = UiPresets.Find(active);

            if (preset == null || (preset.Shipped && !System.IO.File.Exists(UiPresets.PathFor(active))))
            {
                AppDialogs.Show(this, "\"" + active + "\" shipped with ioSender, so there is no copy of your own to delete.",
                                "Delete Layout", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (AppDialogs.Show(this,
                    "Delete your saved copy of \"" + active + "\"?\n\n"
                    + "The screen stays exactly as it is - this removes the saved file, not the arrangement "
                    + "you are looking at. The layout is simply no longer in the list to switch back to.",
                    "Delete Layout", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            string error;
            if (!UiPresets.Delete(active, out error))
            {
                AppDialogs.Show(this, "That layout could not be deleted:\n\n" + error,
                                "Delete Layout", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            // The profile is no longer tracking a name it can reach, so it is back to being the operator's
            // own arrangement - which is exactly what "Custom" means.
            if (UiPresets.Find(active) == null)
            {
                AppConfig.Settings.Base.ActivePreset = string.Empty;
                AppConfig.Settings.Save();
            }

            RefreshPresets();
        }

        private void presetUndo_Click(object sender, RoutedEventArgs e)
        {
            if (!AppConfig.CanUndoOverlay)
            {
                AppDialogs.Show(this, "There is no earlier configuration to go back to.",
                                "Undo Layout Switch", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (AppDialogs.Show(this,
                    "Restore your configuration as it was immediately before the last layout switch?\n\n"
                    + "Any settings changed since then are lost. ioSender will restart.",
                    "Undo Layout Switch", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            if (!AppConfig.StageOverlayUndo())
            {
                AppDialogs.Show(this, "The backup could not be staged for restore - see the debug log. Nothing has been changed.",
                                "Undo Layout Switch", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            GrblConfigView.DoRestart();
        }

        #endregion

        // Fusion's per-user AddIns folder - created by Fusion itself on first run, regardless of whether any
        // add-ins are installed yet, so its existence is a simple, good-enough "is Fusion 360 installed for
        // this user" check (no registry/process probing needed).
        private static string FusionAddInsFolder =>
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                   "Autodesk", "Autodesk Fusion 360", "API", "AddIns");

        // Called once at startup (see constructor) - only show the install item when Fusion 360 is actually
        // installed for this user; Fusion's install state won't change mid-session, so no need to re-check.
        private void UpdateFusionAddinMenu()
        {
            bool detected = System.IO.Directory.Exists(FusionAddInsFolder);
            menuInstallFusionAddin.Visibility = detected ? Visibility.Visible : Visibility.Collapsed;
        }

        // Per-user marker recording the last Fusion Addin\ioSenderV2 fingerprint the user was told about -
        // deliberately OUTSIDE the app's own install dir (which CopyFusionAddin wholesale-replaces on every
        // ioSenderV2 update) so it survives updates and still means something the next time we check.
        private static string FusionAddinFingerprintMarker =>
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                   "ioSender", "FusionAddinFingerprint.txt");

        // SHA256 over every *.py file's content under Fusion Addin\ioSenderV2 (sorted by name for a stable
        // order) - this is a handful of small text files, so hashing full content (not just size/mtime,
        // which a git checkout or CI build can reset without the content actually changing) is cheap and
        // precise. Returns null if the folder is missing (caller already checked it exists via
        // installFusionAddin_Click's own guard, but this can run standalone at startup too).
        private static string ComputeFusionAddinFingerprint()
        {
            string dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Fusion Addin", "ioSenderV2");
            if (!System.IO.Directory.Exists(dir))
                return null;
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var combined = new System.IO.MemoryStream())
                {
                    foreach (var file in System.IO.Directory.GetFiles(dir, "*.py").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        byte[] bytes = System.IO.File.ReadAllBytes(file);
                        combined.Write(bytes, 0, bytes.Length);
                    }
                    combined.Position = 0;
                    return Convert.ToBase64String(sha.ComputeHash(combined));
                }
            }
            catch { return null; }
        }

        // Called once at startup, right after UpdateFusionAddinMenu - only meaningful when the add-in is
        // actually installed via OUR symlink (a manual copy-based install via install-windows.ps1 isn't
        // something we can diff without extra bookkeeping, so this only fires for the in-app install path).
        // Warns (once per actual change) that the Fusion-side code changed and Fusion needs a reload to pick
        // it up - otherwise a user who updated ioSenderV2 has no way to know the add-in silently changed
        // underneath their existing Fusion session (the whole point of the symlink is that no reinstall step
        // exists anymore to naturally remind them).
        private void CheckFusionAddinUpdated()
        {
            string link = System.IO.Path.Combine(FusionAddInsFolder, "ioSenderV2");
            string target = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Fusion Addin", "ioSenderV2");
            if (!IsSymlinkTo(link, target))
                return;   // not installed via our symlink - nothing to compare against

            string current = ComputeFusionAddinFingerprint();
            if (current == null)
                return;

            string markerPath = FusionAddinFingerprintMarker;
            string previous = null;
            try
            {
                if (System.IO.File.Exists(markerPath))
                    previous = System.IO.File.ReadAllText(markerPath).Trim();
            }
            catch { }

            if (previous != null && previous != current)
            {
                AppDialogs.Show(
                    "The ioSenderV2 Fusion Addin's code has changed since Fusion 360 last loaded it.\n\n" +
                    "In Fusion 360: Utilities > ADD-INS > Scripts and Add-Ins (Shift+S) > Add-Ins tab > " +
                    "select 'ioSenderV2' > Stop, then Run again (or just restart Fusion) to pick up the update.",
                    "ioSenderV2 Fusion Addin updated");
            }

            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(markerPath));
                System.IO.File.WriteAllText(markerPath, current);
            }
            catch { }
        }

        // Symlinks Fusion's AddIns\ioSenderV2 to <this app's own dir>\Fusion Addin\ioSenderV2 (the folder
        // CopyFusionAddin in ioSender XL.csproj guarantees ships alongside ioSender.exe) instead of copying it,
        // so a future ioSenderV2 update alone refreshes the add-in's code in place - the user only has to
        // reload the add-in (or restart Fusion), never re-run this. mklink /D needs either Windows Developer
        // Mode or admin rights (SeCreateSymbolicLinkPrivilege); try plain first, retry elevated (just this one
        // command, not the whole app) on access-denied.
        private void installFusionAddin_Click(object sender, RoutedEventArgs e)
        {
            string target = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Fusion Addin", "ioSenderV2");
            string link = System.IO.Path.Combine(FusionAddInsFolder, "ioSenderV2");

            if (!System.IO.Directory.Exists(target))
            {
                AppDialogs.Show("The Fusion Addin\\ioSenderV2 folder was not found next to ioSender.exe:\n" + target +
                                "\n\nThis build may predate the bundled add-in - update ioSenderV2 and try again.",
                                "Install ioSenderV2 Fusion Addin", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            if (IsSymlinkTo(link, target))
            {
                AppDialogs.Show("Already installed:\n" + link + "\n\nIn Fusion 360, Utilities > ADD-INS > " +
                                "Scripts and Add-Ins > Add-Ins tab > select 'ioSenderV2' > Run (tick 'Run on Startup').",
                                "Install ioSenderV2 Fusion Addin");
                return;
            }
            if (System.IO.Directory.Exists(link) || System.IO.File.Exists(link))
            {
                AppDialogs.Show("Something else already exists at:\n" + link +
                                "\n\nRemove it first (it may be an older copy-based install), then try again.",
                                "Install ioSenderV2 Fusion Addin", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            // First-time install (not already symlinked, nothing else in the way) - explain what the two
            // commands actually do before creating anything, since the user has no other way to find out
            // until they've already installed and opened Fusion.
            var confirm = AppDialogs.Show(
                "This adds an \"ioSenderV2\" panel to Fusion 360's Manufacture workspace, with two commands:\n\n" +
                "Batch Post Process - works around Fusion Personal Edition's CAM limitations: posts every " +
                "operation in every setup in one go and combines them into a single .nc file (Personal " +
                "Edition normally posts one operation at a time), and restores the rapid (G0) moves that " +
                "Fusion Personal Edition's post-processor downgrades to feed-rate (G1) moves in its output.\n\n" +
                "Feeds and Speeds - exports every operation's current feeds, speeds, tool, and geometry data " +
                "to JSON; ioSenderV2 analyzes it (a table-driven material engine cross-checked against your " +
                "connected controller's actual machine limits, plus an optional AI review) and writes back " +
                "recommended adjustments, which this command then applies to the operations.\n\n" +
                "Continue installing?",
                "Install ioSenderV2 Fusion Addin", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (confirm != MessageBoxResult.OK)
                return;

            string error = TryCreateDirectorySymlink(link, target, elevate: false);
            if (error != null)
                error = TryCreateDirectorySymlink(link, target, elevate: true);

            if (error == null)
            {
                AppDialogs.Show("Installed:\n" + link + " -> " + target +
                                "\n\nNow open Fusion 360 and enable it once:\n" +
                                "Utilities > ADD-INS > Scripts and Add-Ins (Shift+S) > Add-Ins tab > " +
                                "select 'ioSenderV2' > Run (tick 'Run on Startup').\n\n" +
                                "Future ioSenderV2 updates need no reinstall - just reload the add-in.",
                                "Install ioSenderV2 Fusion Addin");
            }
            else
            {
                AppDialogs.Show("Could not create the symlink:\n" + error +
                                "\n\nThis usually means Windows Developer Mode isn't enabled (Settings > " +
                                "Privacy & security > For developers) and elevation was declined. Enable " +
                                "Developer Mode, or approve the elevation prompt, then try again.",
                                "Install ioSenderV2 Fusion Addin", MessageBoxButton.OK, MessageBoxImage.Exclamation);
            }
        }

        // True if <link> is a directory reparse point (symlink/junction) - not merely a same-named real
        // folder - so re-running Install is a safe no-op only when we actually made the link ourselves.
        private static bool IsSymlinkTo(string link, string target)
        {
            try
            {
                var info = new System.IO.DirectoryInfo(link);
                return info.Exists && info.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint);
            }
            catch { return false; }
        }

        // net462 has no Directory.CreateSymbolicLink (that's .NET 6+) - shell out to mklink /D. Returns null
        // on success, else an error string (stderr, or the exception message).
        private static string TryCreateDirectorySymlink(string link, string target, bool elevate)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c mklink /D \"" + link + "\" \"" + target + "\"",
                    UseShellExecute = elevate,   // UseShellExecute is required for Verb="runas" to work
                    CreateNoWindow = !elevate,
                };
                if (elevate)
                    psi.Verb = "runas";
                else
                {
                    psi.RedirectStandardError = true;
                    psi.RedirectStandardOutput = true;
                }

                using (var proc = System.Diagnostics.Process.Start(psi))
                {
                    proc.WaitForExit();
                    if (proc.ExitCode == 0)
                        return null;
                    return elevate ? "mklink exited with code " + proc.ExitCode
                                  : proc.StandardError.ReadToEnd().Trim();
                }
            }
            catch (System.ComponentModel.Win32Exception) when (elevate)
            {
                return "elevation was declined";   // UAC prompt cancelled
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>
        /// Open the manual at the topic for whatever view is current - the one implementation behind both
        /// F1 and Help &gt; User manual, so the menu item and the key can never drift apart.
        /// </summary>
        private void OpenContextHelp()
        {
            ManualHelp.Open(CurrentHelpViewType());
        }

        /// <summary>
        /// Which view context help should answer for.
        /// </summary>
        /// <remarks>
        /// This deliberately does NOT read UIViewModel.CurrentView first, which is what it used to do and
        /// why help opened the manual's front page instead of a topic. That property is only reassigned in
        /// tabMode_SelectionChanged, and that assignment sits behind an <c>IsReady</c> gate - so with no
        /// controller ready it keeps whatever it was given at startup for the whole session, however many
        /// tabs you visit. "Which view is current" then stops being a question about the screen.
        ///
        /// The window is the authority instead: the focused view host if one is up (a menu-hosted view owns
        /// the screen while it is), otherwise the SELECTED TAB, which is what the operator is looking at by
        /// definition and needs no gate to stay true. CurrentView remains the last resort so nothing is
        /// worse off than before.
        /// </remarks>
        private ViewType CurrentHelpViewType()
        {
            // A menu-hosted view in its own window - help there is about that window, not the tab behind it.
            foreach (Window w in Application.Current.Windows)
            {
                if (w is CNC.Controls.ViewHostWindow host && w.IsActive && host.HostedViewType != ViewType.Startup)
                    return host.HostedViewType;
            }

            var tab = tabMode?.SelectedItem as TabItem;
            var tabView = tab != null ? getView(tab) : null;
            if (tabView != null)
                return tabView.ViewType;

            return UIViewModel?.CurrentView?.ViewType ?? ViewType.Startup;
        }

        void userManual_Click(object sender, RoutedEventArgs e)
        {
            OpenContextHelp();
        }

        void aboutWikiItem_Click(object sender, EventArgs e)
        {
            System.Diagnostics.Process.Start("https://github.com/terjeio/ioSender/wiki");
        }

        void tipsWikiItem_Click(object sender, EventArgs e)
        {
            // V2: open the user manual's "getting clean, repeatable results" page instead of the upstream wiki.
            ManualHelp.Open("clean-results");
        }

        void briefTour_Click(object sender, EventArgs e)
        {
            // V2: open the manual's "Intro to CNC" orientation page instead of the upstream blog tour.
            ManualHelp.Open("intro-to-cnc");
        }

        void videoTutorials_Click(object sender, EventArgs e)
        {
            System.Diagnostics.Process.Start("https://youtube.com/playlist?list=PLnSV6o2cRxM5mQQe4ec5cS2J8jBsEciY3");
        }

        void errorAndAlarms_Click(object sender, EventArgs e)
        {
            new ErrorsAndAlarms(BaseWindowTitle) { Owner = Application.Current.MainWindow }.Show();
        }

        void aboutMenuItem_Click(object sender, EventArgs e)
        {
            About about = new About(BaseWindowTitle) { Owner = Application.Current.MainWindow };
            about.DataContext = DataContext;
            about.ShowDialog();
        }

        // Silent startup check - same GitHub "latest release" comparison as the interactive Check for
        // Updates menu item below, but no dialogs and no dev-build release-picker flow: just resolves
        // whether a newer version exists, so Loaded (below) can append " (update available)" to the
        // title bar. Kept as its own small method (a little duplicated GET logic) rather than reusing
        // checkForUpdates_Click, so this new, low-stakes startup path can never regress that already
        // user-verified interactive flow. Returns null on ANY failure (dev build, no releases, offline,
        // timeout, parse failure) - a startup check must never surface a network hiccup to the user.
        private async Task<string> GetNewerVersionSilently()
        {
            if (BuildInfo.Version == "dev")
                return null;   // no fixed version to compare against the same way - see CheckForUpdatesDevBuild

            try
            {
                try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("ioSender/" + Version);
                    client.Timeout = TimeSpan.FromSeconds(15);

                    var httpResponse = await client.GetAsync("https://api.github.com/repos/ioSenderCNC/ioSender/releases/latest");
                    if (!httpResponse.IsSuccessStatusCode)
                        return null;

                    var response = await httpResponse.Content.ReadAsStringAsync();
                    string latestVersion = ParseGitHubReleaseTag(response);
                    return !string.IsNullOrEmpty(latestVersion) && CompareVersions(BuildInfo.Version, latestVersion) < 0
                        ? latestVersion : null;
                }
            }
            catch { return null; }
        }

        // Check for updates: query GitHub's "latest release" for ioSenderCNC/ioSender (a real,
        // versioned, non-prerelease release now - .github/workflows/release.yml publishes one on
        // every push to master, tag "v<version>") and compare its version against the one this
        // binary was built with (BuildInfo.Version, stamped by that same workflow).
        private async void checkForUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (BuildInfo.Version == "dev")
            {
                await CheckForUpdatesDevBuild();
                return;
            }

            const string releasesUrl = "https://api.github.com/repos/ioSenderCNC/ioSender/releases/latest";

            try
            {
                // GitHub requires TLS 1.2; .NET Framework 4.6.2 does not enable it by default
                // (same idiom as SimulatorManager's GitHub calls).
                try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

                using (var client = new System.Net.Http.HttpClient())
                {
                    // GitHub API requires a User-Agent header
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("ioSender/" + Version);
                    client.Timeout = TimeSpan.FromSeconds(15);

                    var httpResponse = await client.GetAsync(releasesUrl);
                    // A 404 means the repository has no published release to compare against
                    // (distinct from a connectivity problem, which would throw below).
                    if (httpResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        AppDialogs.Show(string.Format("No published releases were found for ioSender, so there is nothing to compare against.\n\nYou are running version {0}.", BuildInfo.Version),
                            "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    httpResponse.EnsureSuccessStatusCode();
                    var response = await httpResponse.Content.ReadAsStringAsync();
                    string latestVersion = ParseGitHubReleaseTag(response);
                    if (string.IsNullOrEmpty(latestVersion))
                    {
                        AppDialogs.Show("Could not determine the latest release's version.", "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    if (CompareVersions(BuildInfo.Version, latestVersion) >= 0)
                    {
                        AppDialogs.Show(string.Format("You are running the latest version ({0}).", BuildInfo.Version),
                            "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        var result = AppDialogs.Show(
                            string.Format("A newer version of ioSender is available.\n\nYour version: {0}\nLatest version: {1}\n\nUpdate now? ioSender will close, download and install the new build, and relaunch.", BuildInfo.Version, latestVersion),
                            "Update Available", MessageBoxButton.YesNo, MessageBoxImage.Information);
                        if (result == MessageBoxResult.Yes && CNC.Controls.WorkOrderView.OkToExit())
                        {
                            LaunchInstaller(null);
                            Close();
                        }
                    }
                }
            }
            catch (System.Net.Http.HttpRequestException)
            {
                AppDialogs.Show("Could not connect to GitHub. Please check your internet connection and try again.",
                    "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (TaskCanceledException)
            {
                AppDialogs.Show("The request timed out. Please check your internet connection and try again.",
                    "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                // Surface the exception TYPE (and HResult/inner exception, if any) alongside the message -
                // a bare "Access is denied" with no other context (seen 2026-07-25, likely Windows
                // Firewall/AV silently blocking a freshly-installed, unsigned exe's first outbound
                // connection - install.ps1 unzips rather than using a signed installer that would register
                // a firewall exception) is otherwise nearly undiagnosable after the fact.
                string detail = ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + "): " + ex.Message;
                if (ex.InnerException != null)
                    detail += "\nInner: " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
                AppDialogs.Show("An error occurred while checking for updates:\n" + detail,
                    "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // "Check for Updates" on a local dev build (BuildInfo.Version == "dev", not stamped by the
        // release workflow): there's no embedded version to compare against "latest", so instead of
        // just refusing, list every published release that has an installable ioSender.zip asset and
        // let the operator pick one to install OVER this dev build's own bin folder (not the normal
        // %LocalAppData% install - see install.ps1's -InstallDir) for quick comparison against a real
        // published build.
        private async Task CheckForUpdatesDevBuild()
        {
            List<ReleaseListEntry> releases;
            string error;
            try
            {
                releases = await FetchReleaseList();
                error = null;
            }
            catch (Exception ex)
            {
                releases = null;
                // Same rationale as checkForUpdates_Click's catch: a bare Message (e.g. "Access is
                // denied") is nearly undiagnosable without the exception type/HResult alongside it.
                error = ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + "): " + ex.Message;
                if (ex.InnerException != null)
                    error += "\nInner: " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
            }

            if (error != null)
            {
                AppDialogs.Show("Could not fetch the release list:\n" + error, "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (releases == null || releases.Count == 0)
            {
                AppDialogs.Show("No published releases with an installable ioSender.zip were found.", "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Newest installable bytes first. GitHub's array order is release creation order, which
            // leaves a republished beta (same release, fresh zip) buried under months-old entries.
            releases = releases.OrderByDescending(r => ParseReleaseDate(r.PublishedAt) ?? DateTime.MinValue).ToList();

            var tags = releases.Select(r => r.Tag).ToList();
            var labels = releases.Select(r =>
            {
                var when = ParseReleaseDate(r.PublishedAt);
                return when == null ? r.Tag : string.Format("{0} - {1:yyyy-MM-dd HH:mm}", r.Tag, when.Value.ToLocalTime());
            }).ToList();

            string chosenTag = ReleasePickerDialog.Show(this,
                "This is a local development build with no embedded version to compare against a release.\n\nPick a published release to install over this dev build:",
                "Check for Updates", tags, labels);
            if (chosenTag == null || !CNC.Controls.WorkOrderView.OkToExit())
                return;

            string devDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            LaunchInstaller(string.Format("-Tag {0} -InstallDir \"{1}\"", chosenTag, devDir));
            Close();
        }

        private class ReleaseListEntry
        {
            public string Tag;
            // ISO timestamp of the installable zip (the asset's updated_at; the release's
            // published_at only as a fallback) - see ParseReleaseList for why.
            public string PublishedAt;
        }

        private static DateTime? ParseReleaseDate(string iso)
        {
            DateTime parsed;
            return !string.IsNullOrEmpty(iso) &&
                   DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                                     System.Globalization.DateTimeStyles.AdjustToUniversal, out parsed)
                ? parsed : (DateTime?)null;
        }

        // Fetch every published release for ioSenderCNC/ioSender that carries an installable
        // ioSender.zip asset (newest first, GitHub's own array order).
        private static async Task<List<ReleaseListEntry>> FetchReleaseList()
        {
            const string releasesUrl = "https://api.github.com/repos/ioSenderCNC/ioSender/releases?per_page=30";

            try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }

            using (var client = new System.Net.Http.HttpClient())
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("ioSender/" + Version);
                client.Timeout = TimeSpan.FromSeconds(15);

                var httpResponse = await client.GetAsync(releasesUrl);
                if (httpResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return new List<ReleaseListEntry>();
                httpResponse.EnsureSuccessStatusCode();
                var response = await httpResponse.Content.ReadAsStringAsync();
                return ParseReleaseList(response);
            }
        }

        // Parse a GitHub "list releases" JSON array response, keeping only releases that publish an
        // "ioSender.zip" asset (installable) and aren't drafts - same minimal hand-scanned parsing
        // idiom as ParseGitHubReleaseTag (no JSON library dependency). Segments the array by
        // successive "tag_name" occurrences: each release's own fields/assets are always emitted
        // between its tag_name and the next release's tag_name (confirmed against a real GitHub
        // releases-list response - assets always follow tag_name within the same object).
        private static List<ReleaseListEntry> ParseReleaseList(string json)
        {
            var result = new List<ReleaseListEntry>();
            const string tagKey = "\"tag_name\"";

            int idx = json.IndexOf(tagKey, StringComparison.Ordinal);
            while (idx >= 0)
            {
                int nextIdx = json.IndexOf(tagKey, idx + tagKey.Length, StringComparison.Ordinal);
                string segment = json.Substring(idx, (nextIdx >= 0 ? nextIdx : json.Length) - idx);

                string tag = ExtractJsonStringValue(segment, tagKey);
                if (!string.IsNullOrEmpty(tag))
                {
                    bool isDraft = segment.Contains("\"draft\":true");
                    int zipIdx = segment.IndexOf("\"name\":\"ioSender.zip\"", StringComparison.Ordinal);
                    if (!isDraft && zipIdx >= 0)
                    {
                        // The date that matters is the ZIP ASSET's updated_at, not the release's
                        // published_at: the beta workflow REPLACES the asset on the standing
                        // vbeta-prNN release, so the release date stays at the release's creation
                        // (2026-08-10 for vbeta-pr20) while the installable bytes are from tonight's
                        // push. Labelled with published_at, the freshest build in the list sat
                        // fourth under a four-month-old date and read as stale (reported with a
                        // screenshot, 2026-12-14). The asset's own updated_at always moves with the
                        // bytes. Scanned AFTER the asset's "name" key: the fields of one asset
                        // object follow its name, and nothing between name and updated_at carries
                        // another updated_at of its own.
                        result.Add(new ReleaseListEntry
                        {
                            Tag = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag,
                            PublishedAt = ExtractJsonStringValue(segment.Substring(zipIdx), "\"updated_at\"")
                                          ?? ExtractJsonStringValue(segment, "\"published_at\"")
                        });
                    }
                }

                idx = nextIdx;
            }

            return result;
        }

        // Extract the string value of a top-level "key":"value" pair from a JSON fragment.
        private static string ExtractJsonStringValue(string json, string key)
        {
            int idx = json.IndexOf(key, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            idx = json.IndexOf(':', idx + key.Length);
            if (idx < 0)
                return null;
            int start = json.IndexOf('"', idx + 1);
            if (start < 0)
                return null;
            int end = json.IndexOf('"', start + 1);
            if (end < 0)
                return null;
            return json.Substring(start + 1, end - start - 1);
        }

        // Roll back to the build install.ps1 saved under ioSender\previous (the last update, one
        // version deep - see install.ps1's -Rollback). Reuses that one engine rather than
        // re-implementing the folder swap here.
        private void rollbackVersion_Click(object sender, RoutedEventArgs e)
        {
            var result = AppDialogs.Show(
                "Roll back to the previously installed ioSender build?\n\nioSender will close and the prior build will relaunch. This only works if you have updated at least once - it goes back one version, not further.",
                "Roll Back to Previous Version", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes || !CNC.Controls.WorkOrderView.OkToExit())
                return;

            LaunchInstaller("-Rollback");
            Close();
        }

        // Fetch install.ps1 fresh from GitHub and run it detached (visible PowerShell window, same as
        // the documented one-liner) so it can update/roll back files this running process has locked.
        // Always fetching fresh (rather than shipping a local copy) means a fixed installer bug is
        // picked up automatically instead of running a stale one baked into an old build.
        private static void LaunchInstaller(string arguments)
        {
            const string installScriptUrl = "https://raw.githubusercontent.com/ioSenderCNC/ioSender/master/install.ps1";
            string command = string.IsNullOrEmpty(arguments)
                ? $"& ([scriptblock]::Create((irm '{installScriptUrl}')))"
                : $"& ([scriptblock]::Create((irm '{installScriptUrl}'))) {arguments}";

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"" + command.Replace("\"", "\\\"") + "\"",
                UseShellExecute = true
            });
        }

        // Parse the "tag_name" field (e.g. "v2.8") out of a GitHub release JSON response and strip
        // the leading "v". Minimal JSON parsing to avoid adding a JSON library dependency.
        private static string ParseGitHubReleaseTag(string json)
        {
            const string key = "\"tag_name\"";
            int idx = json.IndexOf(key);
            if (idx < 0)
                return null;
            idx = json.IndexOf(':', idx + key.Length);
            if (idx < 0)
                return null;
            int start = json.IndexOf('"', idx + 1);
            if (start < 0)
                return null;
            int end = json.IndexOf('"', start + 1);
            if (end < 0)
                return null;
            string tag = json.Substring(start + 1, end - start - 1);
            return tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
        }

        // Compares two "major.minor" version strings numerically (not lexically, so "2.9" < "2.10").
        // Returns <0 if a<b, 0 if equal, >0 if a>b.
        private static int CompareVersions(string a, string b)
        {
            int[] Parts(string v) => v.Split('.').Select(p => int.TryParse(p, out int n) ? n : 0).ToArray();
            int[] pa = Parts(a), pb = Parts(b);
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int va = i < pa.Length ? pa[i] : 0;
                int vb = i < pb.Length ? pb[i] : 0;
                if (va != vb) return va - vb;
            }
            return 0;
        }

        // Top-level Connect/Reconnect item: "Connect..." when disconnected, "Reconnect..." when connected
        // (a reconnect disconnects the current target first, then shows the dialog to pick another). Driven
        // by ConnectionTarget changes since, as a top-level click item, there is no submenu-open to hook.
        private void UpdateConnectMenuHeader()
        {
            bool connected = Comms.com != null && Comms.com.IsOpen;
            menuConnect.Header = connected ? "Reco_nnect..." : "Co_nnect...";
        }

        private void LoadFile_Click(object sender, RoutedEventArgs e)
        {
            GCode.File.Open();
        }

        #region Recent files

        /// <summary>
        /// Rebuild the Recent Files submenu each time it opens, so it cannot show a stale list.
        /// </summary>
        private void RecentFiles_SubmenuOpened(object sender, RoutedEventArgs e)
        {
            menuRecentFiles.Items.Clear();

            var recent = CNC.Controls.AppConfig.Settings.Base.RecentFiles;
            if (recent.Count == 0)
            {
                menuRecentFiles.Items.Add(new MenuItem {
                    Header = (string)FindResource("RecentFilesNone"), IsEnabled = false });
                return;
            }

            // ToList: the Click/Remove handlers mutate the stored list, and this menu is rebuilt from it.
            foreach (string path in recent.ToList())
            {
                var item = new MenuItem {
                    Header = RecentFileHeader(path),
                    Tag = path,
                    ToolTip = path,
                    ContextMenu = BuildRecentFileContextMenu(path)
                };
                item.Click += RecentFile_Click;
                menuRecentFiles.Items.Add(item);
            }

            // Clear is on the submenu as well as on each entry's context menu - "right-click to clear" is
            // not discoverable on its own, and an empty list has no entry to right-click.
            menuRecentFiles.Items.Add(new Separator());
            var clear = new MenuItem { Header = (string)FindResource("RecentFilesClear") };
            clear.Click += (s, args) => { ClearRecentFiles(); };
            menuRecentFiles.Items.Add(clear);
        }

        /// <summary>
        /// "filename  (containing folder)" - the bare name is ambiguous between two revisions of a part in
        /// different folders, and the full path is too wide for a menu. The full path is on the tooltip.
        /// </summary>
        /// <remarks>
        /// Underscores are DOUBLED. WPF reads a single underscore in a menu header as an access-key marker
        /// and swallows it, so "cut_outer.nc" would render as "cutouter.nc" with the o underlined - and
        /// g-code filenames are full of underscores.
        /// </remarks>
        private static string RecentFileHeader(string path)
        {
            string name = System.IO.Path.GetFileName(path);
            string dir = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path) ?? string.Empty);
            string text = string.IsNullOrEmpty(dir) ? name : string.Format("{0}      ({1})", name, dir);
            return text.Replace("_", "__");
        }

        private ContextMenu BuildRecentFileContextMenu(string path)
        {
            var menu = new ContextMenu();

            var remove = new MenuItem { Header = (string)FindResource("RecentFilesRemove") };
            remove.Click += (s, args) => {
                CNC.Controls.AppConfig.Settings.Base.RecentFiles.RemoveAll(
                    p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                CNC.Controls.AppConfig.Settings.Save();
                menuFile.IsSubmenuOpen = false;
            };
            menu.Items.Add(remove);

            var clear = new MenuItem { Header = (string)FindResource("RecentFilesClear") };
            clear.Click += (s, args) => { ClearRecentFiles(); };
            menu.Items.Add(clear);

            return menu;
        }

        private void ClearRecentFiles()
        {
            CNC.Controls.AppConfig.Settings.Base.RecentFiles.Clear();
            CNC.Controls.AppConfig.Settings.Save();
            menuFile.IsSubmenuOpen = false;
        }

        private void RecentFile_Click(object sender, RoutedEventArgs e)
        {
            string path = (sender as MenuItem)?.Tag as string;
            if (string.IsNullOrEmpty(path))
                return;

            // The file can have been moved or deleted since it was listed. Offer to drop it rather than
            // letting the loader fail on it and leaving the dead entry in place.
            if (!System.IO.File.Exists(path))
            {
                if (CNC.Controls.AppDialogs.Show(this,
                        string.Format((string)FindResource("RecentFilesMissing"), path), "ioSender",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    CNC.Controls.AppConfig.Settings.Base.RecentFiles.RemoveAll(
                        p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                    CNC.Controls.AppConfig.Settings.Save();
                }
                return;
            }

            GCode.File.Load(path);
        }

        #endregion

        // Main-menu entry points for the Work Order tab (2026-07-31), same idea as Load File above: jump
        // straight to the tab and run its New/Load action, rather than making the operator find the tab
        // and its own toolbar button first.
        private void NewWorkOrder_Click(object sender, RoutedEventArgs e)
        {
            ShowWorkOrder()?.New();
        }

        private void LoadWorkOrder_Click(object sender, RoutedEventArgs e)
        {
            ShowWorkOrder()?.Load();
        }

        // Straight to the laser converter, rather than Load Program plus the right filter. The SVG laser
        // path emits plain-Grbl and is a different job from the Work Order's SVG carving (grblHAL), which
        // is why it gets its own entry instead of a mode on an existing one.
        private void LoadSvgLaser_Click(object sender, RoutedEventArgs e)
        {
            GCode.File.OpenLaserSvg();
        }

        /// <summary>
        /// Bring the Work Order composer up, wherever the layout puts it. Work Order ships as a tab, but
        /// the tabs/menu split is the user's to change in Settings > Main Page - so these menu entries
        /// must not assume either: select the tab when there is one, open the host window when there
        /// isn't. Any caller that needs to drive a relocatable view should follow this shape.
        /// </summary>
        private WorkOrderView ShowWorkOrder()
        {
            var tab = getTab(ViewType.WorkOrder);
            if (tab != null)
            {
                tabMode.SelectedItem = tab;
                return getView(tab) as WorkOrderView;
            }
            return OpenViewWindow(ViewType.WorkOrder) as WorkOrderView;
        }

        /// <summary>
        /// Open (or re-focus) a menu-hosted view's window and hand back the hosted control, for the
        /// callers that need to drive it afterwards (New/Load a work order, jump to a settings page).
        /// Returns null if the view isn't registered in this build.
        /// </summary>
        public UserControl OpenViewWindow(ViewType view)
        {
            var d = TabRegistry.DescriptorFor(view);
            if (d == null)
                return null;
            if (d.RequiresRunStrip)
                return showViewAsTab(d);
            ViewHostWindow.Open(d, UIViewModel, AppConfig.Settings, this);
            return ViewHostWindow.ViewInstance(view);
        }

        private void connectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            // Reconnect: drop the current connection first so the dialog can switch targets/simulators.
            if (Comms.com != null && Comms.com.IsOpen)
                Disconnect("reconnecting");
            else    // closed by something else: still make the handshake run, or $I keeps the old controller's answers
                (jobView() as JobView)?.PrepareForReconnect();

            int res = AppConfig.Settings.Connect(Title, (GrblViewModel)DataContext, App.Current.Dispatcher);
            if (res == 0 && Comms.com != null && Comms.com.IsOpen)
            {
                Comms.com.PurgeQueue();
                // Activate the GRBL view to run the controller handshake (re-runs it after a disconnect
                // because PrepareForReconnect() cleared its init state).
                jobView()?.Activate(true, ViewType.Startup);

                // A menu (re)connect can target a different controller than startup did (e.g. simulator ->
                // real machine), so re-run the first-run wizard gate + ATC macro check against the now-
                // connected controller. Startup only runs these from CompleteStartup; without this a target
                // switch skips provisioning (no Start Job seed, no upload prompt) even though $I now reports
                // a different (ATC) controller. ForceMachineSetupIfNeeded polls for the new $I/settings.
                ForceMachineSetupIfNeeded();
            }

            UpdateSimulatorTint();
        }

        /// <summary>
        /// Re-run the connection after a handshake that came up without readable capabilities (see
        /// JobView's own comment). Deliberately the SAME path as the Connect menu - drop the link, offer
        /// the target, re-run the handshake - rather than a private reconnect of its own: that path is
        /// proven, and it is the one that re-activates the GRBL view so $I is actually asked for again.
        /// Must be invoked once the failing connect has unwound, not from inside it.
        /// </summary>
        internal void ReconnectAfterFailedHandshake()
        {
            connectMenuItem_Click(null, null);
        }

        /// <summary>
        /// Drop the connection, recording WHY in status.log.
        ///
        /// Every caller here has a reason and none of them used to state it, so the log showed a
        /// connection simply ceasing - and since a reconnect logs "Connecting to controller (...)"
        /// immediately afterwards, an operator-initiated reconnect, a switch to the simulator and a
        /// migration off serial all left the same trace. Which of those happened decides whether the
        /// next connect is expected to reach the same machine at all.
        ///
        /// <paramref name="reason"/> is required rather than defaulted: a new call site that has not
        /// thought about it should not silently log "unknown".
        /// </summary>
        /// <summary>
        /// The one place the disconnect line is worded. Callers supply only the reason - they each know
        /// why, and none of them should have to know how the sentence reads.
        ///
        /// Must be called BEFORE the port is closed: it reads the target from PortParams, which whatever
        /// connects next rewrites - migration and the simulator switch both do exactly that - so naming
        /// it afterwards would put the NEW target in the OLD connection's disconnect line.
        /// </summary>
        private void LogDisconnect(string reason)
        {
            (DataContext as GrblViewModel)?.LogDetail(
                string.Format("Disconnected from controller ({0}) - reason: {1}",
                              AppConfig.Settings.Base.PortParams, reason));
        }

        private void Disconnect(string reason)
        {
            if (Comms.com == null || !Comms.com.IsOpen)
                return;

            LogDisconnect(reason);

            // As it is now, not as it was at connect: a simulator started next is set up from these.
            SimulatorManager.RememberMachine();
            MachineOffsets.CaptureFromMachine((GrblViewModel)DataContext);

            Comms.com.Close(); // explicit close - cancels auto-reconnect (see StreamComms.Close)

            var model = (GrblViewModel)DataContext;
            model.ConnectionTarget = null; // status bar -> "Not connected"
            model.IsReady = false;

            // Clear the GRBL view's controller state so the next Connect re-runs the handshake.
            (jobView() as JobView)?.PrepareForReconnect();

            UpdateSimulatorTint();
        }

        // Drop the connection for a firmware flash, first sending the command (if any) that puts the board in
        // its bootloader. Polling stops before that goes out: a poll into a rebooting board would start the
        // auto-reconnect while the flash is running.
        private void DisconnectForFlash(string command)
        {
            if (Comms.com == null || !Comms.com.IsOpen)
                return;

            var model = (GrblViewModel)DataContext;

            LogDisconnect("firmware update");
            SimulatorManager.RememberMachine();
            MachineOffsets.CaptureFromMachine(model);

            model.Poller.SetState(0);
            model.IsReady = false;
            (jobView() as JobView)?.PrepareForReconnect();

            if (command != null)
            {
                Comms.com.WriteCommand(command);
                EventUtils.RunPumped(() => Thread.Sleep(1000));   // let it leave before the close
            }

            Comms.com.Close();
            model.ConnectionTarget = null;
            UpdateSimulatorTint();
        }

        // Back to the same controller after a flash, handshake included, so $I reports the new build.
        private bool ReconnectAfterFlash(string target)
        {
            int res = AppConfig.Settings.ConnectTo(Title, (GrblViewModel)DataContext, App.Current.Dispatcher, target);
            bool ok = res == 0 && Comms.com != null && Comms.com.IsOpen;
            if (ok)
            {
                Comms.com.PurgeQueue();
                jobView()?.Activate(true, ViewType.Startup);
                ForceMachineSetupIfNeeded();
            }
            UpdateSimulatorTint();
            return ok;
        }

        // Job tab Run dropdown "Simulate" support (registered onto SimulatorManager's hooks - see the
        // constructor). Remembers what was connected before switching to the simulator, so
        // RestoreConnectionAfterSimulate can put it back once the simulated run ends. Null (nothing to
        // restore) covers both "wasn't connected to anything real" and "already on the simulator, nothing
        // to switch" - both leave this unset.
        private string _preSimulateTarget = null;

        // Switches the live connection to the bundled simulator, remembering the current real-controller
        // target first. Blocking (launches/connects synchronously), same cost every other connect path here
        // already pays. Returns false, back on the previous connection, if the simulator could not be reached.
        private bool SwitchToSimulatorForRun()
        {
            _preSimulateTarget = (Comms.com != null && Comms.com.IsOpen) ? AppConfig.Settings.Base.PortParams : null;

            if (Comms.com != null && Comms.com.IsOpen)
                Disconnect("switching to the simulator for a simulated run");

            var model = (GrblViewModel)DataContext;
            int res = AppConfig.Settings.ConnectToSimulator(Title, model, App.Current.Dispatcher);
            bool ok = res == 0 && Comms.com != null && Comms.com.IsOpen;
            if (ok)
            {
                Comms.com.PurgeQueue();
                jobView()?.Activate(true, ViewType.Startup);
            }
            else
                RestoreConnectionAfterSimulate();
            UpdateSimulatorTint();
            return ok;
        }

        // Reconnects to whatever was live before SwitchToSimulatorForRun, once the simulated run ends
        // (finish, error, or abort - see JobControl.ResetRunModeAfterJob). A failed reconnect is left as the
        // normal disconnected state (status bar reads "Not connected") rather than a popup - per design, the
        // operator is already looking at the screen right as the job just ended either way.
        private void RestoreConnectionAfterSimulate()
        {
            string target = _preSimulateTarget;
            _preSimulateTarget = null;

            if (Comms.com != null && Comms.com.IsOpen)
                Disconnect("simulated run finished - restoring the previous connection");

            if (string.IsNullOrEmpty(target))
                return;   // wasn't connected to anything real before Simulate - stay disconnected

            var model = (GrblViewModel)DataContext;
            int res = AppConfig.Settings.ConnectTo(Title, model, App.Current.Dispatcher, target);
            if (res == 0 && Comms.com != null && Comms.com.IsOpen)
            {
                Comms.com.PurgeQueue();
                jobView()?.Activate(true, ViewType.Startup);
                ForceMachineSetupIfNeeded();
            }
            UpdateSimulatorTint();
        }

#if DEBUG
        // Debug-only diagnostic hotkey (registered onto ActionKeyBinder above, assignable in Keyboard &
        // Controller > UI zoom group). Captures the window via RenderTargetBitmap - an in-memory render of
        // the Visual, not a screen grab, same technique WpfUiTestServer's own /screenshot uses (see
        // RevealMainWindow's comment) - BEFORE showing the save dialog, so the dialog itself never ends up
        // in the image. Filename defaults to "app_<current tab>.png" (e.g. app_start_job.png).
        private bool Screenshot_Action(Key key)
        {
            byte[] png;
            try
            {
                double dpiX = 96.0, dpiY = 96.0;
                var src = PresentationSource.FromVisual(this);
                if (src?.CompositionTarget != null)
                {
                    dpiX *= src.CompositionTarget.TransformToDevice.M11;
                    dpiY *= src.CompositionTarget.TransformToDevice.M22;
                }
                int w = Math.Max(1, (int)Math.Round(ActualWidth * dpiX / 96.0));
                int h = Math.Max(1, (int)Math.Round(ActualHeight * dpiY / 96.0));
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, dpiX, dpiY, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(this);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var ms = new System.IO.MemoryStream())
                {
                    encoder.Save(ms);
                    png = ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                AppDialogs.Show("Screenshot failed: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return true;
            }

            string tabName = "tab";
            var d = TabRegistry.DescriptorByName(UIViewModel.CurrentView?.ViewType.ToString());
            if (d != null && !string.IsNullOrWhiteSpace(d.Label))
                tabName = SanitizeForFilename(d.Label);

            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ioSenderV2", "Screenshots");
            try { System.IO.Directory.CreateDirectory(dir); } catch { }

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                InitialDirectory = dir,
                FileName = "app_" + tabName + ".png",
                Filter = "PNG image|*.png",
                DefaultExt = ".png",
                AddExtension = true
            };
            if (dlg.ShowDialog(this) == true)
            {
                try { System.IO.File.WriteAllBytes(dlg.FileName, png); }
                catch (Exception ex) { AppDialogs.Show("Could not save screenshot: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Exclamation); }
            }

            return true;
        }

        // "Start Job" -> "start_job"; strips anything that isn't a letter/digit, collapsing runs of
        // whitespace/punctuation into a single underscore.
        private static string SanitizeForFilename(string label)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in label.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                    sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_')
                    sb.Append('_');
            }
            while (sb.Length > 0 && sb[sb.Length - 1] == '_')
                sb.Length--;
            return sb.Length > 0 ? sb.ToString() : "tab";
        }
#endif

        // "Prefer network connection": after a serial/USB connection whose $I reported an IP, probe <ip>:23 and,
        // if it answers, switch the live connection from serial to the network. Called from JobView once the
        // controller info is loaded. No-op unless the option is set, the current link is serial, and an IP is
        // known. The probe runs off the UI thread; the actual switch is marshalled back and deferred so it runs
        // after the serial handshake has fully settled. Guarded against re-entry while a migration is in flight.
        private bool migratingToNetwork = false;

        // ONE attempt per ioSender run, win or lose.
        //
        // migratingToNetwork below is only a re-entry guard - it is cleared in the finally, so it stops two
        // migrations overlapping and does nothing about the NEXT one. And this method is called from JobView
        // every time the controller info loads, which includes every reconnect. That closes a loop:
        //
        //   serial connects -> info loads -> migrate -> the telnet link answers the TCP handshake but not
        //   g-code -> $I goes unanswered -> the capabilities prompt -> back to serial -> info loads ->
        //   migrate again...
        //
        // Observed 2026-09-15 during a network outage, and it ended with the controller in CHECK MODE: the
        // capabilities prompt's "stay connected" option sends $C, so a connection loop eventually answers
        // that prompt in a way that latches check mode. The user's own words: "Prefer network should be a
        // one shot per ioSender startup".
        //
        // Latched where the attempt is COMMITTED, not where it succeeds, so an unreachable controller
        // spends the shot too - otherwise a network that is down for the whole session re-probes on every
        // reconnect, which is the same loop with a 1.5 s delay in it.
        private bool networkMigrationTried = false;

        public void TryMigrateToNetwork()
        {
            var cfg = AppConfig.Settings;
            if (networkMigrationTried || migratingToNetwork || cfg.Base == null || !cfg.Base.PreferNetwork)
                return;
            if (Comms.com == null || !Comms.com.IsOpen || !cfg.Base.PortParams.ToLower().StartsWith("com"))
                return;   // only migrate away from a serial/USB link
            string ip = GrblInfo.IpAddress;
            if (string.IsNullOrWhiteSpace(ip))
                return;

            migratingToNetwork = true;
            networkMigrationTried = true;   // the one shot is spent HERE - see the field's own comment
            string serialTarget = cfg.Base.PortParams;
            var model = (GrblViewModel)DataContext;

            new Thread(() =>
            {
                bool reachable = FirmwareUpdateManager.ProbeGrblTelnet(ip, 23, 1500);
                Dispatcher.BeginInvoke(new System.Action(() =>
                {
                    try
                    {
                        // The link may have dropped or already moved off serial while we were probing.
                        if (reachable && Comms.com != null && Comms.com.IsOpen && cfg.Base.PortParams.ToLower().StartsWith("com"))
                        {
                            Disconnect("migrating from serial to the network interface");
                            bool migrated = cfg.ConnectTo(Title, model, App.Current.Dispatcher, ip + ":23") == 0
                                            && Comms.com != null && Comms.com.IsOpen;
                            if (!migrated)   // network connect failed despite the probe - fall back to the serial port
                                cfg.ConnectTo(Title, model, App.Current.Dispatcher, serialTarget);
                            if (Comms.com != null && Comms.com.IsOpen)
                            {
                                Comms.com.PurgeQueue();
                                jobView()?.Activate(true, ViewType.Startup);
                            }
                            model.Message = migrated
                                ? "Connection migrated to network (" + ip + ":23)"
                                : "Network migration failed; staying on " + serialTarget + " - not retried until ioSender restarts.";
                            UpdateSimulatorTint();
                        }
                        else if (!reachable)
                            // Previously silent. An option that declines without a word reads as broken, and
                            // now that the attempt is one-shot the operator needs to know it has been used.
                            model.Message = "Prefer network: " + ip + ":23 did not answer - staying on " +
                                            serialTarget + ", not retried until ioSender restarts.";
                    }
                    finally
                    {
                        migratingToNetwork = false;
                    }
                }), DispatcherPriority.ApplicationIdle);
            }) { IsBackground = true }.Start();
        }

        // Tint the bottom run-control bar pale yellow while connected to the simulator (Base.StartSimulator is
        // set to the chosen target's sim-ness on each connect) so a virtual machine is unmistakable at a glance.
        // Restored to its default light gray on a real target or when disconnected. Called from every connect path.
        private void UpdateSimulatorTint()
        {
            bool sim = Comms.com != null && Comms.com.IsOpen && AppConfig.Settings.Base.StartSimulator;
            runControlBorder.Background = new System.Windows.Media.SolidColorBrush(sim
                ? System.Windows.Media.Color.FromRgb(0xF7, 0xEF, 0xA8)   // pale yellow = simulator
                : System.Windows.Media.Color.FromRgb(0xF5, 0xF5, 0xF5)); // default light gray
        }

        // Right-click "Target" status item -> Validate. Only enabled while connected; exercises the
        // connected controller's G-code command set in check mode and reports which features it accepts.
        private void targetContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.ContextMenu cm && cm.Items.Count > 0 && cm.Items[0] is MenuItem mi)
                mi.IsEnabled = Comms.com != null && Comms.com.IsOpen;
        }

        private void validateMenuItem_Click(object sender, RoutedEventArgs e)
        {
            ValidateProcessor.Run((GrblViewModel)DataContext);
        }

        // Copy the full status-bar message to the clipboard (the line itself is single-line / can be truncated,
        // so what is copied is the whole Message, not what happens to be visible).
        //
        // This used to be a bare Clipboard.SetText inside an empty catch, which gave the operator no way to
        // tell a successful copy from a failed one. Two separate problems, both measured rather than assumed:
        //   - an empty Message did NOT throw (checked: SetText("") succeeds) - it WIPED the clipboard, so
        //     clicking the button with no message replaced whatever the operator had copied with nothing;
        //   - the Win32 clipboard is a shared, lockable resource. Another app holding it (clipboard managers
        //     and remote-desktop clients do this constantly) makes the call fail, transiently, and the empty
        //     catch hid that completely - the previous clipboard content survives, so a later paste produces
        //     older text and reads as "it copied the wrong thing".
        // Hence: leave the clipboard alone when there is nothing to copy, SetDataObject with a short retry,
        // and a visible confirmation ONLY on a call that actually succeeded.
        // Click on the status line: every status message since launch, timestamped (errors marked "!"),
        // in a plain scrollable window opened at the end (newest). The status line shows one message at a
        // time and overwrites freely - this is the "what did it say a minute ago" answer. A snapshot, not
        // live: click again for a fresh one.
        // The one status-log window. Kept rather than recreated so a new message can refresh what is
        // already on screen instead of stacking a second copy of it.
        private Window messageLogWindow;
        private TextBox messageLogText;

        /// <summary>
        /// The connection summary at the right end of the menu bar: "Connected: TARGET".
        /// It shares that row with the menu, so it HIDES itself on a narrow window rather than
        /// squeezing the menu - the menu is navigation, this is a readout, and a readout loses.
        /// </summary>
        private void UpdateMenuBarInfo()
        {
            if (lblMenuBarInfo == null)
                return;

            var model = DataContext as GrblViewModel;
            string target = model?.ConnectionTarget;

            if (string.IsNullOrEmpty(target) || (model != null && model.IsConnectionLost))
            {
                lblMenuBarInfo.Text = "Not connected";
                lblMenuBarInfo.Foreground = Brushes.Red;
            }
            else
            {
                lblMenuBarInfo.Text = string.Format("Connected: {0}", target);
                lblMenuBarInfo.Foreground = Brushes.ForestGreen;
            }

            // Below this the menu and the summary start to collide. Measured against the menu's own
            // width rather than a guessed constant, so a longer menu (localised, or a new item) still
            // gets the room it needs.
            double needed = menuMain.ActualWidth + lblMenuBarInfo.DesiredSize.Width + 40;
            lblMenuBarInfo.Visibility = ActualWidth >= needed ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ViewStatus_Click(object sender, RoutedEventArgs e)
        {
            ShowMessageLog();
        }

        // The classic run strip's message line, which stands in for the Status button. A separate handler
        // because MouseLeftButtonUp wants a MouseButtonEventHandler - ViewStatus_Click's RoutedEventArgs
        // signature does not satisfy that delegate.
        private void ClassicStatusMessage_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            ShowMessageLog();
        }

        /// <summary>
        /// Update the log window's text if it happens to be open, and do nothing at all if it is not.
        /// The quiet counterpart to ShowMessageLog: a message keeps an already-open window current
        /// without opening one.
        /// </summary>
        private void RefreshMessageLogText()
        {
            if (messageLogWindow == null || messageLogText == null)
                return;

            var log = (DataContext as GrblViewModel)?.MessageLog;
            if (log == null)
                return;

            messageLogText.Text = string.Join(Environment.NewLine, log);
            messageLogText.ScrollToEnd();
        }

        /// <summary>
        /// Show the status-message log, creating it on first use and refreshing it after. Opened by the
        /// Status button, the classic strip's message line, and the error dialog's "Status log..."
        /// button - never by itself: an arriving error shows a message box (ShowErrorMessage), and this
        /// window is the history behind it.
        /// </summary>
        private void ShowMessageLog()
        {
            var log = (DataContext as GrblViewModel)?.MessageLog;
            if (log == null || log.Count == 0)
                return;

            if (messageLogWindow != null)
            {
                messageLogText.Text = string.Join(Environment.NewLine, log);
                messageLogText.ScrollToEnd();
                if (!messageLogWindow.IsVisible)
                    messageLogWindow.Show();
                return;
            }

            var text = new TextBox
            {
                IsReadOnly = true,
                IsUndoEnabled = false,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Text = string.Join("\r\n", log)
            };
            var win = new Window
            {
                Title = "Status messages since launch",
                Owner = this,
                Width = 700,
                Height = 440,
                MinWidth = 300,
                MinHeight = 200,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = text
            };
            // This window is closed and rebuilt on every show, so without this its size and position reset
            // every time. Same restore/save/clamp shape as ConsoleWindow.RestorePlacement/SavePlacement.
            RestoreStatusWindowPlacement(win);
            win.Closing += (s2, e2) => SaveStatusWindowPlacement(win);
            win.Loaded += (s2, e2) => { text.CaretIndex = text.Text.Length; text.ScrollToEnd(); };
            // Esc closes, like the console log and every other floating window here. Bubbling KeyDown,
            // not PreviewKeyDown, for the reason ConsoleWindow.OnKeyDown documents: preview tunnels from
            // the root and would steal the key from any child that wants it first.
            win.KeyDown += (s2, e2) =>
            {
                if (e2.Key == System.Windows.Input.Key.Escape && !e2.Handled)
                {
                    e2.Handled = true;
                    win.Close();
                }
            };
            win.Closed += (s2, e2) =>
            {
                messageLogWindow = null;
                messageLogText = null;
            };
            messageLogWindow = win;
            messageLogText = text;
            win.Show();
        }


        // Clamped to the visible virtual desktop, so a window saved on a monitor that is no longer attached
        // still comes back reachable rather than off-screen.
        private static void RestoreStatusWindowPlacement(Window win)
        {
            var cfg = AppConfig.Settings.Base;

            if (cfg == null)
                return;

            if (!double.IsNaN(cfg.StatusWindowWidth))
                win.Width = Math.Max(Math.Min(cfg.StatusWindowWidth, SystemParameters.VirtualScreenWidth), win.MinWidth);
            if (!double.IsNaN(cfg.StatusWindowHeight))
                win.Height = Math.Max(Math.Min(cfg.StatusWindowHeight, SystemParameters.VirtualScreenHeight), win.MinHeight);

            if (!double.IsNaN(cfg.StatusWindowLeft) && !double.IsNaN(cfg.StatusWindowTop))
            {
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Left = Math.Max(Math.Min(cfg.StatusWindowLeft, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - win.Width), SystemParameters.VirtualScreenLeft);
                win.Top = Math.Max(Math.Min(cfg.StatusWindowTop, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - win.Height), SystemParameters.VirtualScreenTop);
            }
        }

        private static void SaveStatusWindowPlacement(Window win)
        {
            var cfg = AppConfig.Settings.Base;

            if (cfg == null)
                return;

            Rect bounds = win.WindowState == WindowState.Normal ? new Rect(win.Left, win.Top, win.Width, win.Height) : win.RestoreBounds;

            if (cfg.StatusWindowLeft == bounds.Left && cfg.StatusWindowTop == bounds.Top &&
                 cfg.StatusWindowWidth == bounds.Width && cfg.StatusWindowHeight == bounds.Height)
                return;     // nothing moved - don't write the config file for every close

            cfg.StatusWindowLeft = bounds.Left;
            cfg.StatusWindowTop = bounds.Top;
            cfg.StatusWindowWidth = bounds.Width;
            cfg.StatusWindowHeight = bounds.Height;

            AppConfig.Settings.Save();
        }

        // True only if the text is verifiably on the clipboard. Retries because the failure is a transient
        // lock, not a bad argument - the standard mitigation for CLIPBRD_E_CANT_OPEN.
        private static bool CopyToClipboard(string text)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    // copy:true leaves the data on the clipboard after this process exits, which is what an
                    // operator copying an error message to paste into a report actually wants.
                    System.Windows.Clipboard.SetDataObject(text, true);
                    return true;
                }
                catch
                {
                    System.Threading.Thread.Sleep(40);   // let the other app release the lock
                }
            }

            CNC.Core.DebugLog.Write("ui", "CopyMessage: clipboard unavailable after 5 attempts");
            return false;
        }

        // FlashCopied and its "Copied" label lived on the run strip's message widget, which was
        // removed with that widget (2026-08-10). CopyMessage_Click is likewise unreachable now - the
        // status log window is where a message gets read and copied from.

        private void AttachBasePropertyChangedHandler()
        {
            if (AppConfig.Settings.Base != null)
            {
                AppConfig.Settings.Base.PropertyChanged -= Base_PropertyChanged;
                AppConfig.Settings.Base.PropertyChanged += Base_PropertyChanged;
            }
        }

        private void Base_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if(e.PropertyName == nameof(Config.KeepWindowSize))
            {
                // Keep the live save flag in sync with the checkbox - it was only ever set at startup, so
                // enabling the option mid-session previously did nothing until a restart.
                saveWinSize = (sender as Config).KeepWindowSize;
                if(saveWinSize)
                {
                    // Capture (and persist) the current placement the moment it's enabled so THIS window's
                    // size and position are remembered, not just whatever it is at the next close.
                    bool maximized = WindowState == WindowState.Maximized;
                    Rect b = maximized ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
                    AppConfig.Settings.Base.WindowWidth = maximized ? -1 : b.Width;
                    AppConfig.Settings.Base.WindowHeight = maximized ? -1 : b.Height;
                    AppConfig.Settings.Base.WindowLeft = b.Left;
                    AppConfig.Settings.Base.WindowTop = b.Top;
                    AppConfig.Settings.Save();
                }
            }
        }

        private void Pipe_FileTransfer(string filename)
        {
            if(!JobRunning)
                GCode.File.Load(filename);
        }

        // A watcher armed by a pending #SHUTDOWN# request (see Pipe_ShutdownRequested) - null when none
        // is pending. A fresh request always replaces it (Stop the old one first), so re-asking simply
        // resets the window rather than stacking watchers.
        private DispatcherTimer shutdownWatcher;

        // build.ps1 (or any other tooling) asking, over the single-instance pipe, to close gracefully
        // within timeoutSeconds - added 2026-08-08 so a rebuild never kills a live job out from under the
        // operator (see docs/Architecture-Unified-Streaming-Engine.md's own false-crash-alarm lesson from
        // the same session this was built in). Idle: close now - Close() goes through Window_Closing the
        // same as the operator clicking X, but that guard only matters while a job IS running, which we
        // have already ruled out here. Busy: watch for JobRunning to clear and close the moment it does;
        // if the window expires first, just stop watching and keep running - NEVER force-close past the
        // timeout, that would recreate exactly the hazard this exists to prevent. The caller polls the
        // PROCESS itself for up to its own timeout to learn whether this actually happened; nothing is
        // written back over the one-way pipe.
        // The one "is anything the operator cares about in flight" predicate for shutdown decisions.
        // Under the retired two-engine design JobRunning alone was NOT enough: a macro streamed in BURSTS,
        // and between them - at an (MBOX)/(PROMPT) hold, exactly when the operator is standing at the
        // machine following its instructions - IsJobRunning was false. The first live test of this feature
        // closed ioSender in the middle of the Setup macro's "install probe" MBOX hold that way
        // (2026-08-08), abandoning the run; MacroRunner.IsRunning was the stopgap. Step 7 retired it BY
        // CONSTRUCTION: a macro is one continuous stream and a hold is a mid-stream barrier, so
        // IsJobRunning stays true across the whole run including its holds.
        private bool ShutdownBlocked { get { return JobRunning; } }

        private void Pipe_ShutdownRequested(int timeoutSeconds)
        {
            shutdownWatcher?.Stop();
            shutdownWatcher = null;

            // Operator visibility while the watcher waits (user feedback 2026-08-08: the idle path's
            // instant close looked exactly like a crash - "I never saw a notification"). Message is the
            // established status-bar text every wizard/macro already uses.
            var model = DataContext as GrblViewModel;
            if (model != null && ShutdownBlocked)
                model.Message = "Shutdown requested - closing when the job finishes";

            // EVERYTHING goes through the watcher - no instant-close special case - and it requires the
            // predicate clear on TWO consecutive ticks before acting. That second tick is load-bearing:
            // a macro's final burst is handed to the streamer with a DEFERRED Cycle Start (the audit's
            // Finding #2 race), so there is a real window where Run() has returned but IsJobRunning is
            // not yet true - a single instantaneous check can land inside it and read a busy system as
            // idle. Two ticks a second apart is far wider than that handoff ever is.
            int clearTicks = 0;
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            shutdownWatcher = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            shutdownWatcher.Tick += (s, e) =>
            {
                if (!ShutdownBlocked)
                {
                    if (++clearTicks >= 2)
                    {
                        shutdownWatcher.Stop();
                        shutdownWatcher = null;
                        ShowShutdownNoticeAndClose();
                    }
                }
                else
                {
                    clearTicks = 0;
                    if (DateTime.UtcNow >= deadline)
                    {
                        shutdownWatcher.Stop();
                        shutdownWatcher = null;   // gave up - still busy, stay running, caller's own poll times out
                        if (model != null)
                            model.Message = "Shutdown request timed out - still running";
                    }
                }
            };
            shutdownWatcher.Start();
        }

        // The ~2s "why is this window about to disappear" notice, shown before EVERY shutdown-request
        // close (idle-path immediate and busy-path job-finished alike). Chosen by the user over
        // close-instantly and notice-with-Cancel: a vanishing window must always have a visible cause -
        // the silent version was indistinguishable from a crash from the operator's seat, the exact
        // confusion this whole feature exists to kill. Code-built on purpose (no XAML/x:Uid: LocBaml
        // localization can't reach code-built UI, and a 2-second transient doesn't warrant a dialog
        // class); costs every scripted rebuild ~2s, which build.ps1's poll window (timeout+5s) absorbs.
        private void ShowShutdownNoticeAndClose()
        {
            var notice = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Content = new System.Windows.Controls.TextBlock
                {
                    Text = "Shutdown requested - closing...",
                    FontSize = 16,
                    Margin = new Thickness(28, 18, 28, 18)
                }
            };
            notice.Show();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (s, e) =>
            {
                t.Stop();
                notice.Close();
                Close();
            };
            t.Start();
        }

        // Another launch was intercepted by the single-instance gate: surface this (the running) window.
        private void BringToForeground()
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            if (!_revealed)         // still on the startup splash - don't yank it forward mid-init
                return;
            Activate();
            Topmost = true;         // brief topmost bounce reliably raises above the foreground-lock
            Topmost = false;
        }

        // (fileSave/Open/OpenFolder/Close menu handlers removed in the menu overhaul - Load File is its own
        //  top-level menu item, Close is on the program-view header, and Save is in its right-click menu, all
        //  via the static GCode.File. Load Folder itself was retired entirely - see GCodeJob.HasSections.)

        private void TabMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged bubbles - ignore it unless it's the TabControl's OWN tab change (a child
            // combobox, e.g. the 3D viewer's render-mode dropdown, raises it too with non-TabItem items).
            if (!Equals(e.OriginalSource, sender) || e.AddedItems.Count != 1)
                return;

            // A question is up about leaving the current tab. MayLeave settles which tab is selected.
            if (tabMode.IsAsking)
                return;

            ICNCView nextView = getView((TabItem)e.AddedItems[0]);

            // The sidebar flyouts only act on the Job tab, so only show them when it's selected (done
            // regardless of IsReady so it tracks tab changes before a controller is connected too).
            // Skipped mid tab-reorder-drag: a live drag sets IsSelected on the dragged tab every tick, which
            // fires this handler repeatedly - without the guard this line clobbers the drag's own
            // Hidden (see tabMode.ReorderDragging in BuildTabs) back to Visible on the very next tick.
            bool onJob = nextView != null && nextView.ViewType == ViewType.GRBL;
            if (!tabReorderDragging)
                sidebarCanvas.Visibility = onJob ? Visibility.Visible : Visibility.Collapsed;

            // Never activate/deactivate views mid-reorder-drag. Reordering does Items.Remove/Insert, which
            // raises SelectionChanged SYNCHRONOUSLY while the moved TabItem is unparented - and an unparented
            // TabItem has no inherited DataContext, so a view activated in that window sees DataContext == null.
            // That crashed the app with a NullReferenceException in SDCardView.Activate (crash report
            // 2026-07-29 14:47:29Z), and SDCardView is not special - any view whose Activate touches
            // DataContext was exposed. The drag also fired this on EVERY tick, activating a different view
            // each time, which is the real source of the repaint churn the drag-clip was introduced to mask.
            // On drop, the settled selection raises this once more and the right view activates normally.
            if ((sender as StretchTabControl)?.IsReordering == true)
                return;

            if ((DataContext as GrblViewModel).IsReady &&
                UIViewModel.CurrentView != null && nextView != null && nextView != UIViewModel.CurrentView)
            {
                // "Save this work order?": Cancel leaves the Work Order tab selected and nothing is switched.
                if (UIViewModel.CurrentView is CNC.Controls.WorkOrderView workOrder &&
                    !tabMode.MayLeave(getTab(ViewType.WorkOrder), (TabItem)e.AddedItems[0], workOrder.OkToLeaveTab))
                {
                    if (!tabReorderDragging)
                        sidebarCanvas.Visibility = Visibility.Collapsed;
                    return;
                }

                ICNCView prevView = UIViewModel.CurrentView;
                UIViewModel.CurrentView = nextView;
                prevView.Activate(false, nextView.ViewType);
                nextView.Activate(true, prevView.ViewType);
            }

            // Pinned flyouts persist across tab switches. Reassert them on return to Job AFTER the activation
            // above, and again deferred: a post-activation layout pass otherwise re-hides them (the same reason
            // the launch reopen uses a deferred timer instead of an inline Visibility set).
            if (onJob)
            {
                ShowPinnedFlyouts();
                Dispatcher.BeginInvoke(new System.Action(ShowPinnedFlyouts), System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        private void SDCardView_FileSelected(string filename, bool rewind)
        {
            if((ui.DataContext as GrblViewModel).FileName != filename.Substring(filename.IndexOf(':') + 1))
                GCode.File.Close();
            (ui.DataContext as GrblViewModel).FileName = filename;
            (ui.DataContext as GrblViewModel).SDRewind = rewind;
            Dispatcher.BeginInvoke((System.Action)(() => ui.tabMode.SelectedItem = getTab(ViewType.GRBL)));
        }

        #endregion

        public static void CloseFile ()
        {
            // grbl is closed FIRST (it owns the loaded program) and then skipped in the sweep below, so it
            // must be resolved separately - but it was dereferenced unguarded, which is a straight
            // NullReferenceException the moment the Job view is not a tab. It always is one now (see
            // jobView), and the sweep closes every tab regardless, so a null here costs nothing but the
            // ordering.
            ICNCView view, grbl = jobView();

            grbl?.CloseFile();

            foreach (TabItem tabitem in UIUtils.FindLogicalChildren<TabItem>(ui.tabMode))
            {
                if ((view = getView(tabitem)) != null && view != grbl)
                    view.CloseFile();
            }
        }

        /// <summary>
        /// The Job view - the one view guaranteed to be on the tab bar. It is not merely a place to put
        /// things: its Activate runs the controller handshake (InitSystem -> $I, settings, parser state) and
        /// it owns the status poller, so MainPageEditor.CanMenu refuses to move it into a menu and
        /// AppConfig.EnforceMenuPlacement puts back a profile that moved it under an earlier build.
        ///
        /// Resolving it therefore should never fail. It is worth a helper anyway, because the callers that
        /// resolve it inline used `is ICNCView grbl` and no-opped on null: a missing Job view then looks
        /// EXACTLY like a controller that never answered - no dialog, no log line, capabilities silently
        /// unread. If the invariant is ever broken again, this says so instead of swallowing it.
        /// </summary>
        private static ICNCView jobView([CallerMemberName] string caller = null)
        {
            var view = getView(getTab(ViewType.GRBL));

            if (view == null)
                DebugLog.Write("connect", "jobView: Job view is not on the tab bar - " + caller + " had nothing to drive");

            return view;
        }

        private static TabItem getTab(ViewType mode)
        {
            TabItem tab = null;

            foreach (TabItem tabitem in UIUtils.FindLogicalChildren<TabItem>(ui.tabMode))
            {
                var view = getView(tabitem);
                if (view != null && view.ViewType == mode)
                {
                    tab = tabitem;
                    break;
                }
            }

            return tab;
        }

        public static bool EnableView(bool enable, ViewType view)
        {
            TabItem tab = getTab(view);
            if (tab != null)
                tab.IsEnabled = enable;

            return tab != null && enable;
        }

        private bool _connGatedTabsOn = false;

        // Enable/disable the connection-gated tabs (descriptor EnabledWhenDisconnected == false) as the controller
        // connects/disconnects. Only acts on a change of connection so it doesn't fight the JobRunning enable rules
        // during a job (a job never spans a connect transition). Idempotent; safe to call from the state handler.
        // Named "views", not "tabs": a connection-gated view can live on the tab bar OR in a menu, and the
        // two must flip together. They did not - UpdateConnectionGatedMenuItems existed but had no caller,
        // so SD Card / Probing / Height Map / Lathe Tools were built disabled (IsEnabled =
        // EnabledWhenDisconnected) and nothing ever switched them on: greyed out and unclickable with the
        // machine connected and idle (confirmed on hardware 2026-08-04). Calling it from here is what keeps
        // the two paths from drifting apart again.
        private void UpdateConnectionGatedViews()
        {
            bool connected = Comms.com != null && Comms.com.IsOpen;
            if (connected == _connGatedTabsOn)
                return;
            _connGatedTabsOn = connected;

            foreach (TabItem tab in UIUtils.FindLogicalChildren<TabItem>(tabMode))
            {
                var view = getView(tab);
                if (view == null)
                    continue;
                var d = TabRegistry.DescriptorByName(view.ViewType.ToString());
                if (d != null && !d.EnabledWhenDisconnected)
                    tab.IsEnabled = connected;
            }

            UpdateConnectionGatedMenuItems(connected);
        }

        public static void ShowView(bool show, ViewType view)
        {
            TabItem tab = getTab(view);
            if (tab != null && !show)
                ui.tabMode.Items.Remove(tab);
        }

        // Safety net for tab enablement. The JobRunning setter disables every non-selected tab while a job/
        // probe holds the controller (driven by fragile IsGCLock/Hold event pairs); if the clearing event does
        // not line up - e.g. Start Job's auto 3D-probe locks G-code, then the user changes tab - a gated tab can
        // be left disabled with no path back. When the controller is genuinely idle and nothing is streaming,
        // reconcile every tab to its correct not-running state (connection + capability). Idempotent and cheap
        // (writes IsEnabled only when it differs), so it is safe to call on every idle status message. Never runs
        // during a real job - the call site gates on Idle && !IsJobRunning, and a running job is never Idle.
        public void RefreshTabsIdle()
        {
            bool connected = Comms.com != null && Comms.com.IsOpen;
            foreach (TabItem tab in UIUtils.FindLogicalChildren<TabItem>(tabMode))
            {
                var view = getView(tab);
                if (view == null)
                    continue;
                var d = TabRegistry.DescriptorByName(view.ViewType.ToString());
                bool want = (d == null || d.EnabledWhenDisconnected || connected) && view.CanEnable;
                if (tab.IsEnabled != want)
                    tab.IsEnabled = want;
            }
        }

        public static bool IsViewVisible(ViewType view)
        {
            TabItem tab = getTab(view);

            return tab != null;
        }

        // Register the built-in tabs (ioSender XL) as descriptors. This is the one place that knows the
        // concrete tab views; new tabs (incl. from plugins) register their own descriptor instead of
        // editing MainWindow.xaml + the scattered enable/visibility lists. Labels are not yet localized
        // (built-in tabs lost their LocBaml x:Uid headers in the container conversion - revisited when
        // registered-tab localization is designed).
        private void RegisterBuiltinTabs()
        {
            // Availability is binary: every tab is selectable (enabledWhenDisconnected: true - no silent
            // "greyed until connected"), and a tab that needs a capability the controller lacks is REMOVED on
            // connect (JobView.Setup) and listed, with the reason, in Edit Main Page > Unavailable
            // (ComponentAvailability). Tabs that only need a live controller stay available and act on connect.
            // enabledWhenDisconnected: which tabs are usable before a controller connects. Job stays on for
            // offline g-code load/preview; Settings/Tools/Machine Setup are config/setup work. The operational
            // tabs (Setup, Offsets, Probing, Height Map, SD Card, Lathe) need a live controller, so they are
            // disabled until connect and re-enabled by UpdateConnectionGatedViews on the connect transition.
            // --- the main tab bar: the three views used while a job is actually being run ---
            TabRegistry.Register(new TabDescriptor(ViewType.StartJob, TabLabel("TabSetup", "Setup"), () => new StartJobView(), 30, enabledWhenDisconnected: false,
                requiresRunStrip: true));
            TabRegistry.Register(new TabDescriptor(ViewType.GRBL, TabLabel("TabJob", "Job"), () => new JobView(), 40, enabledWhenDisconnected: true, alwaysVisible: true));
            TabRegistry.Register(new TabDescriptor(ViewType.WorkOrder, TabLabel("TabWorkOrder", "Work Order"), () => new WorkOrderView(), 45, enabledWhenDisconnected: true,
                requiresRunStrip: true));
            TabRegistry.Register(new TabDescriptor(ViewType.Offsets, TabLabel("TabOffsets", "Offsets"), () => new OffsetView(), 50, enabledWhenDisconnected: false));

            // --- File menu: the two configuration destinations ---
            TabRegistry.Register(new TabDescriptor(ViewType.MachineSetup, TabLabel("TabMachineSetup", "Machine"), () => new MachineSetupView(), 10, enabledWhenDisconnected: true, alwaysVisible: true,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.File, requiresRunStrip: true));
            TabRegistry.Register(new TabDescriptor(ViewType.GRBLConfig, TabLabel("TabSettings", "Settings"), () => new GrblConfigView(), 20, enabledWhenDisconnected: true, alwaysVisible: true,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.File));

            // --- Tools menu ---
            TabRegistry.Register(new TabDescriptor(ViewType.SDCard, TabLabel("TabSDCard", "SD Card"), () => new SDCardView(), 10, enabledWhenDisconnected: false,
                configure: ctl => ((SDCardView)ctl).FileSelected += SDCardView_FileSelected,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.Tools));
            TabRegistry.Register(new TabDescriptor(ViewType.FeedsAndSpeeds, TabLabel("TabFeedsSpeeds", "Feeds and Speeds"), () => new FeedsAndSpeedsView(), 20, enabledWhenDisconnected: true,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.Tools));
            // Probing and Height Map are on borrowed time (2026-08-03) - listed under Tools for now,
            // deliberately without further investment.
            TabRegistry.Register(new TabDescriptor(ViewType.Probing, TabLabel("TabProbing", "Probing"), () => new CNC.Controls.Probing.ProbingView(), 40, enabledWhenDisconnected: false,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.Tools));
            TabRegistry.Register(new TabDescriptor(ViewType.HeightMap, TabLabel("TabHeightMap", "Height Map"), () => new HeightMapView(), 50, enabledWhenDisconnected: false,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.Tools));
            TabRegistry.Register(new TabDescriptor(ViewType.LatheWizards, TabLabel("TabLatheWizards", "Lathe Tools"), () => new CNC.Controls.Lathe.LatheWizardsView(), 60, enabledWhenDisconnected: false,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.Tools));
            // Was Machine Setup's step 8 until 2026-09-13. All three of its wizards are Generate-first, so it
            // must be a tab when opened - see TabDescriptor.RequiresRunStrip and CalibrationView's header.
            TabRegistry.Register(new TabDescriptor(ViewType.Calibration, TabLabel("TabCalibration", "Calibration"), () => new CalibrationView(), 30, enabledWhenDisconnected: false,
                presentation: ViewPresentation.MenuWindow, menu: ViewMenu.Tools, requiresRunStrip: true));
            // ToolsView is dissolved: its three children (tool table, Trinamic tuner, PID tuner) are
            // listed directly in the Tools menu by BuildViewMenus, so the wrapper tab is gone.
        }

        // Localized tab label via LibStrings, falling back to the English literal if the resource is missing
        // (so a typo'd key or unloaded resource can never blank a tab header).
        private static string TabLabel(string key, string fallback)
        {
            string s = CNC.Controls.LibStrings.FindResource(key);
            return string.IsNullOrEmpty(s) ? fallback : s;
        }

        // Instantiate the tabs into the (XAML-empty) TabControl in the order given by the layout tree
        // (AppConfig.Layout's "tabs" slot). Each node's component key maps to a registered TabDescriptor
        // that supplies the factory/label/enable/configure. The tree is the placement authority; the
        // descriptor is the build recipe. EnsureEssentials guarantees Settings stays reachable.
        private void BuildTabs()
        {
            tabMode.Items.Clear();

            var tabsSlot = AppConfig.Settings.Layout?.Slot(LayoutKeys.SlotTabs);
            if (tabsSlot == null)
                return;

            foreach (var node in tabsSlot.Items)
            {
                var d = TabRegistry.DescriptorByName(node.Component);
                if (d == null)
                {
                    // Not a registered VIEW - it may still be a plain layout component (the tool table,
                    // Trinamic and PID tuners the dissolved Tools tab carried). Those default to Tools-menu
                    // windows, but the tree is the placement authority for them too, so honour a user who
                    // put one back on the bar. They have no ICNCView contract, hence the plain header and
                    // no shortcut badge - the key binding still finds them by Tag (see showComponentView).
                    var comp = ComponentRegistry.Get(node.Component);
                    var compCtl = comp?.Create?.Invoke();
                    if (compCtl == null)
                    {
                        // Unknown/foreign component key (e.g. a tab not in this build). Silent until now,
                        // which made a placement that simply never appeared impossible to tell apart from
                        // one that was never in the tree.
                        CNC.Core.DebugLog.Write("config", "BuildTabs: no view or component registered for \"" + node.Component + "\" - not built");
                        continue;
                    }
                    (compCtl as ICNCView)?.Setup(UIViewModel, AppConfig.Settings);
                    var compTab = new TabItem {
                        Content = compCtl,
                        Tag = node.Component,
                        Uid = "tab_" + node.Component
                    };
                    // Same closability rule as a registered view. These carry no ViewType, so no shortcut
                    // badge - TabHeaderControl takes a null id and simply never shows one.
                    compTab.Header = new CNC.Controls.TabHeaderControl(comp.Label, null,
                        isClosableComponent(node.Component) ? (System.Action)(() => closeTab(compTab)) : null);
                    tabMode.Items.Add(compTab);
                    continue;
                }
                // No Presentation check here on purpose: the TREE is the placement authority. A view
                // the registry defaults to a menu still becomes a tab if the user dragged it back to
                // the tabs slot in Settings > Main Page.
                var tabItem = buildViewTab(d, node.Component);
                if (tabItem == null)
                    continue;

                tabMode.Items.Add(tabItem);
            }

            // Persist drag-reorder of the top-level bar into Config.Tabs + the layout tree (the same store the
            // "Edit Main Page" Tabs editor writes), so the two ways of ordering tabs stay in agreement.
            tabMode.TabsReordered += (s, e) =>
            {
                var order = new System.Collections.Generic.List<string>();
                foreach (TabItem t in tabMode.Items)
                    if (t.Tag is string key && !string.IsNullOrEmpty(key))
                        order.Add(key);
                AppConfig.Settings.ReorderTopLevelTabs(order);
            };

            // The pinned sidebar flyout icons (G28/G30/Set-position etc.) are docked as a SIBLING of tabMode
            // in this window's own layout, not inside it - a Clip on tabMode itself (see StretchTabControl's
            // tab-drag handling) can never reach them, so they kept live-repainting through a tab drag
            // alongside the (now-hidden) tab content. Hide/restore them directly here instead.
            // tabReorderDragging also gates TabMode_SelectionChanged (see there) - a LIVE reorder drag sets
            // IsSelected on the dragged tab every tick, which fires SelectionChanged repeatedly mid-drag;
            // that handler's own "show sidebar when the Job tab is selected" logic was clobbering this
            // Hidden right back to Visible on the very next tick (confirmed on real hardware - the sidebar
            // never actually stayed hidden despite this line running first).
            tabMode.ReorderDragging += (s, dragging) =>
            {
                tabReorderDragging = dragging;
                if (sidebarCanvas != null)
                    sidebarCanvas.Visibility = dragging ? Visibility.Hidden : Visibility.Visible;
            };
        }

        // See tabMode.ReorderDragging's own comment (BuildTabs) for why this exists.
        private bool tabReorderDragging;

        // Fill File/Tools from the layout tree's menu slots - the same tree that drives the tab strip,
        // so the two placements are one decision the user can change in Settings > Main Page rather
        // than something hardcoded here. A slot entry is either a registered view (TabDescriptor, gets
        // the full Setup/Activate lifecycle) or a plain layout component (the former Tools tab's tools).
        private void BuildViewMenus()
        {
            BuildMenuSlot(menuFile, LayoutKeys.SlotMenuFile);
            BuildMenuSlot(menuTools, LayoutKeys.SlotMenuTools);
        }

        private void BuildMenuSlot(MenuItem parent, string slotName)
        {
            var slot = AppConfig.Settings.Layout?.Slot(slotName);
            if (slot == null)
                return;

            foreach (var node in slot.Items)
            {
                var d = TabRegistry.DescriptorByName(node.Component);
                if (d != null)
                {
                    parent.Items.Add(NewViewMenuItem(d));
                    continue;
                }

                var c = ComponentRegistry.Get(node.Component);
                if (c?.Create == null)
                    continue;   // unknown/foreign key - skip, same as BuildTabs
                var item = new MenuItem { Header = c.Label, Uid = "mnu_" + node.Component };
                string k = node.Component, label = c.Label;   // capture per-iteration for the closure
                item.Click += (s, e) => ViewHostWindow.OpenComponent(k, label, UIViewModel, AppConfig.Settings, this);
                parent.Items.Add(item);
                trackMenuShortcut(item, componentViewIds.FirstOrDefault(kv => kv.Value == k).Key);
            }
        }

        // Build (but do not add) the TabItem for a registered view. Split out of BuildTabs 2026-09-13 so a
        // tab can also be created ON DEMAND - see showViewAsTab.
        private TabItem buildViewTab(TabDescriptor d, string componentKey)
        {
            var ctl = d.Create?.Invoke();
            if (ctl == null)
                return null;
            d.Configure?.Invoke(ctl);

            var tabItem = new TabItem
            {
                Content = ctl,
                IsEnabled = d.EnabledWhenDisconnected,
                Tag = componentKey,
                // x:Uid is a markup-only directive, and these tabs are built in code, so they have no
                // authored Uid. Set it explicitly from the registry key (unique + stable) so the UI test
                // server can address the nav tabs by Uid and select one via its SelectionItem peer.
                Uid = "tab_" + componentKey
            };

            // Bindable main-page tabs get a live shortcut badge (upper-right) + a right-click "Bind to Key"
            // menu; other tabs (e.g. the Trinamic tuner, not an ICNCView) keep a plain text header.
            string tabId = ctl is ICNCView icv
                ? tabViewIds.FirstOrDefault(kv => kv.Value == icv.ViewType).Key
                : null;

            // Closable only when there is a menu entry to open it again - see isClosableTab. Evaluated per
            // header rather than once, because the same method builds the startup tabs (where a view placed
            // on the bar must NOT get an X) and the on-demand ones (where it must).
            System.Action onClose = isClosableComponent(componentKey) ? (System.Action)(() => closeTab(tabItem)) : null;

            tabItem.Header = new CNC.Controls.TabHeaderControl(d.Label, tabId, onClose);
            if (tabId != null)
                TabKeyBinder.AttachBindMenu(tabItem, tabId);

            return tabItem;
        }

        /// <summary>
        /// True when this component has a MENU entry that would open it again, which is exactly the
        /// condition under which its tab may be closed.
        /// </summary>
        /// <remarks>
        /// The rule is "can I get it back", not "was this tab created on demand". A tab the operator placed
        /// on the bar has no menu entry - closing it would remove the view from the session with no way to
        /// reopen it short of the layout editor - so it gets no close button and ESC will not touch it. The
        /// layout tree is the placement authority for menus exactly as it is for tabs (BuildMenuSlot reads
        /// the same two slots), so asking the tree is asking the same question the File/Tools menus answered.
        /// </remarks>
        private static bool isClosableComponent(string componentKey)
        {
            if (string.IsNullOrEmpty(componentKey))
                return false;

            var root = AppConfig.Settings.Layout;
            return (root?.Slot(LayoutKeys.SlotMenuFile)?.Items.Any(n => n?.Component == componentKey) ?? false)
                || (root?.Slot(LayoutKeys.SlotMenuTools)?.Items.Any(n => n?.Component == componentKey) ?? false);
        }

        /// <summary>True when this tab may be closed - see <see cref="isClosableComponent"/>.</summary>
        private static bool isClosableTab(TabItem tab)
        {
            return tab != null && isClosableComponent(tab.Tag as string);
        }

        /// <summary>
        /// Close a tab, leaving the view reachable from the menu it came from.
        /// </summary>
        /// <remarks>
        /// Selecting a neighbour FIRST is not cosmetic: TabMode_SelectionChanged is what calls
        /// Activate(false) on the outgoing view, and that is what releases MacroProcessor's shared
        /// Generate-mode statics (ActiveRun/ActiveGenerate/SupportsGenerateMode). Removing the tab without
        /// that would leave the Run bar still pointing its Generate button at a view that is no longer on
        /// screen. Removing the SELECTED item also makes WPF pick the replacement itself, which is a second
        /// way to end up never running the deactivation for the tab actually going away.
        /// </remarks>
        private void closeTab(TabItem tab)
        {
            if (!isClosableTab(tab))
                return;

            if (tabMode.SelectedItem == tab)
            {
                int i = tabMode.Items.IndexOf(tab);
                TabItem next = null;
                for (int step = 1; step < tabMode.Items.Count && next == null; step++)
                {
                    var before = i - step >= 0 ? tabMode.Items[i - step] as TabItem : null;
                    var after = i + step < tabMode.Items.Count ? tabMode.Items[i + step] as TabItem : null;
                    // Prefer the tab to the LEFT (where the permanent tabs live), then the right.
                    next = (before != null && before.IsEnabled) ? before
                         : (after != null && after.IsEnabled) ? after : null;
                }
                if (next == null)
                    return;   // nothing else selectable - leave it open rather than show an empty window
                tabMode.SelectedItem = next;
                if (tabMode.SelectedItem == tab)
                    return;   // the view said no: Cancel on "save this work order?"
            }

            tabMode.Items.Remove(tab);
        }

        /// <summary>
        /// Show a view as a TAB, creating the tab on demand if the operator's layout has it in a menu.
        /// Returns the hosted control, or null if it could not be built.
        /// </summary>
        /// <remarks>
        /// For a view whose descriptor sets RequiresRunStrip. The shared Run bar - Generate/Run, Feed Hold,
        /// Stop, and the jog pad - is docked in THIS window and exists nowhere else, so opening such a view
        /// in a ViewHostWindow puts it in a separate top-level window with none of that reachable: the
        /// calibration wizards' only Generate button, and Machine Setup's Probe/Fixture steps' only jog
        /// controls, are all on the strip. The menu entry stays exactly where the operator put it - it is
        /// only the PRESENTATION that is forced, so the tab strip does not have to carry these permanently.
        ///
        /// A tab created here is not written to the layout tree: it lasts for the session, and the next
        /// launch rebuilds from the saved placement as before.
        /// </remarks>
        private UserControl showViewAsTab(TabDescriptor d)
        {
            if (d == null)
                return null;

            TabItem tab = getTab(d.ViewType);
            if (tab == null)
            {
                tab = buildViewTab(d, d.Name);
                if (tab == null)
                    return null;

                // BuildTabs' own Setup pass has long since run over the tabs that existed at startup, so a
                // tab added now has to be set up here or its view never receives the model at all.
                (tab.Content as ICNCView)?.Setup(UIViewModel, AppConfig.Settings);
                tabMode.Items.Add(tab);
            }

            tab.IsEnabled = true;
            tabMode.SelectedItem = tab;
            return tab.Content as UserControl;
        }

        private MenuItem NewViewMenuItem(TabDescriptor d)
        {
            var item = new MenuItem
            {
                Header = d.Label,
                // Built in code, so no authored x:Uid - set one from the stable registry key so the UI
                // test server can address these the same way it addresses the authored menu items.
                Uid = "mnu_view" + d.Name,
                Tag = d.Name,
                IsEnabled = d.EnabledWhenDisconnected
            };
            // A view that drives the shared Run bar opens as a TAB, not a window - the bar is docked in this
            // window and nowhere else, so a popup would leave its Generate/jog/Feed Hold controls unreachable.
            item.Click += (s, e) =>
            {
                if (d.RequiresRunStrip)
                    showViewAsTab(d);
                else
                    ViewHostWindow.Open(d, UIViewModel, AppConfig.Settings, this);
            };
            // Show the view's shortcut here too. It is the SAME "Tab.<Name>" id a tab header badges, because
            // the binding names the view rather than its current home - so the key a user set while this was
            // a tab is the key this menu entry now advertises.
            trackMenuShortcut(item, tabViewIds.FirstOrDefault(kv => kv.Value == d.ViewType).Key);
            return item;
        }

        // Enable/disable the menu-hosted views on the connect transition, the same way
        // UpdateConnectionGatedViews does for the tabs that remain in the bar. Called from there, never alone.
        private void UpdateConnectionGatedMenuItems(bool connected)
        {
            foreach (var menu in new[] { menuFile, menuTools })
                foreach (var obj in menu.Items)
                {
                    if (!(obj is MenuItem item) || !(item.Tag is string key))
                        continue;
                    var d = TabRegistry.DescriptorByName(key);
                    if (d != null)
                        item.IsEnabled = d.EnabledWhenDisconnected || connected;
                }
        }

        // Publish the tabs currently present (after InitSystem's capability filtering) so the "Edit Main
        // Page" Tabs editor can list them. Ordering/visibility is now driven by the layout tree (BuildTabs),
        // which is kept in sync with the legacy Config.Tabs at load (TabOrder.Apply) - so no reorder here.
        private void PublishAndApplyTabs()
        {
            var infos = new System.Collections.Generic.List<CNC.Controls.TabInfo>();
            var seen = new System.Collections.Generic.HashSet<string>();
            foreach (TabItem t in tabMode.Items)
            {
                // Most tabs host an ICNCView (key = ViewType); some (e.g. Trinamic tuner) host an IGrblConfigTab
                // with no ViewType, so fall back to the TabItem's x:Name so they still appear in the editor.
                var v = getView(t);
                string name = v != null ? v.ViewType.ToString() : t.Name;
                if (string.IsNullOrEmpty(name) || !seen.Add(name))
                    continue;
                infos.Add(new CNC.Controls.TabInfo(name, t.Header?.ToString() ?? name));
            }
            CNC.Controls.TabRegistry.Publish(infos);
        }

#if ADD_CAMERA
        private static bool enableCamera(MainWindow owner)
        {
            if (UIViewModel.Camera == null)
            {
                UIViewModel.Camera = new Camera();
                UIViewModel.Camera.Setup(UIViewModel);
                //        Camera.Owner = owner;
            }

            owner.UpdateCameraMenu();

            return UIViewModel.Camera != null;
        }

        // The in-app camera only sees local webcams (a laptop just shows its built-in, useless for CNC), so the
        // Camera menu is shown/enabled only when a specific device has been bound in the Connect dialog AND that
        // device is currently present. Re-run after the Connect dialog closes so a fresh bind takes effect.
        public void UpdateCameraMenu()
        {
            var cfg = AppConfig.Settings.Camera;
            bool bound = cfg != null && cfg.IsCameraBound &&
                         Camera.EnumerateDevices().Any(d => d.Moniker == cfg.SelectedCamera);
            menuCamera.Visibility = bound ? Visibility.Visible : Visibility.Collapsed;
            menuCamera.IsEnabled = bound;
        }

        private void CameraOpen_Click(object sender, RoutedEventArgs e)
        {
            UIViewModel.Camera.Open();
        }
#else
        private void CameraOpen_Click(object sender, RoutedEventArgs e)
        {
        }
#endif

        // Tools > Machine mirror: the MachineMirror's first real WPF consumer (client/server split,
        // 6a read-side proof) - a read-only window fed exclusively by the MachineDelta stream, never
        // GrblViewModel. One instance at a time; a second click brings the open one forward.
        private MirrorWindow mirrorWindow = null;
        private void machineMirror_Click(object sender, RoutedEventArgs e)
        {
            if (mirrorWindow != null)
            {
                mirrorWindow.Activate();
                return;
            }
            if (stateStream == null)
                return;   // no view model at startup means no stream to mirror - nothing useful to show
            mirrorWindow = new MirrorWindow(stateStream) { Owner = this };
            mirrorWindow.Closed += (s, ev) => mirrorWindow = null;
            mirrorWindow.Show();
        }

        // Public entry point for the "pop out the console" gesture (double-clicking the Console tab -
        // JobWorkspace.BuildCenter wires it), replacing the removed "Open Console" menu item.
        /// <summary>
        /// Run strip's "MDI Console": open the console and put the caret in its input, so the button
        /// leads straight into typing. Merely showing the window would leave focus wherever it was
        /// and the first thing typed would go nowhere.
        /// </summary>
        /// <summary>
        /// Run strip coolant toggles. Same commands CoolantControl sends - GrblCommand.Flood/Mist are
        /// single realtime CONTROL CHARACTERS, not g-code text, so they go straight out rather than
        /// being queued behind streamed lines.
        /// </summary>
        private void Coolant_Click(object sender, RoutedEventArgs e)
        {
            var model = DataContext as GrblViewModel;
            if (model == null)
                return;

            string tag = (sender as FrameworkElement)?.Tag as string;
            if (tag == "Flood")
                model.ExecuteCommand(GrblCommand.Flood);
            else if (tag == "Mist")
                model.ExecuteCommand(GrblCommand.Mist);
        }

        private void MdiConsole_Click(object sender, RoutedEventArgs e)
        {
            // NOT openConsole(): that is a TOGGLE, so pressing this with the console already up hid
            // it and FocusInput immediately showed it again - which read as a flicker and nothing
            // else. Create it if it does not exist, then let FocusInput show and focus it.
            if (UIViewModel.Console == null)
                openConsole();
            UIViewModel.Console?.FocusInput();
        }

        public void OpenConsoleWindow()
        {
            openConsole();
        }

        /// <summary>
        /// Show the console, creating it if need be, and NEVER hide it. For the callers that mean "make
        /// sure it is up" rather than "flip it" - restoring the preserved open state, most of all, which
        /// runs again on every re-initialisation and must be idempotent.
        /// </summary>
        private void showConsole()
        {
            if (UIViewModel.Console == null)
                openConsole();          // creates it shown
            else
                UIViewModel.Console.Show();
        }

        private void openConsole()
        {
            if (UIViewModel.Console == null)
            {
                UIViewModel.Console = new ConsoleWindow();

                // OWNED by the main window, which is what stops it getting BURIED. It is a separate
                // top-level window, and without an owner it is just another window in the z-order: a soft
                // reset runs the whole connect-time re-initialisation, that does UI work which brings the
                // main window forward, and the console dropped behind it. It read exactly like the console
                // closing itself, and it is not - the visibility handler never fired once, which is what
                // finally told us nothing was hiding anything.
                //
                // An owned window always floats above its owner, so this cannot happen again whatever the
                // main window does. It also minimises and restores with it, which is the right behaviour
                // for a tool window anyway.
                UIViewModel.Console.Owner = this;
                UIViewModel.Console.DataContext = DataContext;
                UIViewModel.Console.IsVisibleChanged += Console_IsVisibleChanged;
                // The same window-level key handler on the console window, so shortcuts still work while the
                // console (not the main window) has focus. It carried the console TOGGLE until 2026-08-13 -
                // that is gone, but F1 help, tab switches and every ActionKeyBinder action still need it here.
                UIViewModel.Console.PreviewKeyDown += MainWindow_PreviewKeyDown;
                UIViewModel.Console.Show();
            }
            else
            {
                if (UIViewModel.Console.IsVisible)
                    UIViewModel.Console.Visibility = Visibility.Hidden;
                else
                    UIViewModel.Console.Show();
            }
        }

        private void Console_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // Preserve the floating console window open state for the next session
            if (AppConfig.Settings.Base != null)
            {
                AppConfig.Settings.Base.ConsoleWindowOpen = (bool)e.NewValue;
                AppConfig.Settings.Save();
            }
        }

        private bool windowKeyHandlersHooked = false;

        // Attach the window-level key handlers. This used to be registerConsoleShortcut and also parsed the
        // console toggle's key; that toggle was removed 2026-08-13 (the run strip's MDI button is bindable
        // now - ActionKeyBinder "Program.Mdi"). The HOOKUP itself must stay: this preview is what dispatches
        // F1 context help, tab-switch shortcuts, every ActionKeyBinder action, and the jog forwarding that
        // keeps keyboard jogging alive when focus has drifted off the Job view. Deleting the method with the
        // toggle would have taken all of that with it.
        private void hookWindowKeyHandlers()
        {
            if (windowKeyHandlersHooked)
                return;

            // Tunneling preview so the key is seen before child controls (jog/keypress handlers) consume it.
            PreviewKeyDown += MainWindow_PreviewKeyDown;
            PreviewKeyUp += MainWindow_PreviewKeyUp;   // so a jog started while the Job view is unfocused still stops
            windowKeyHandlersHooked = true;
        }

        // --- tab-switch shortcuts ----------------------------------------------------------------

        // Main-menu commands as bindable actions ("Menu commands" group in Keyboard & Controller). Every one
        // is unbound out of the box; the point is that a command reachable only by mouse can be given a key.
        //
        // Each is registered against the very menu item it drives and invokes that item's own click handler,
        // so there is exactly one implementation of "Load Program" and the shortcut cannot drift from it. The
        // views that MOVED into these menus are not here - they keep their "Tab.*" ids (see showBoundView), so
        // a key bound while a view was a tab still reaches it now that it is a menu entry.
        private void registerMenuActions()
        {
            registerMenuAction("Menu.Connect", menuConnect, () => connectMenuItem_Click(null, null));
            registerMenuAction("Menu.LoadProgram", menuLoadFile, () => LoadFile_Click(null, null));
            registerMenuAction("Menu.LoadWorkOrder", menuLoadWorkOrder, () => LoadWorkOrder_Click(null, null));
            registerMenuAction("Menu.NewWorkOrder", menuNewWorkOrder, () => NewWorkOrder_Click(null, null));
            // SVG laser job loading is held back from the shared branch until it has had more time on a
            // real machine - see Features.SvgLaserJob. Collapsing the menu item is not enough on its own:
            // registering the action would still list it in the keymap editor as something to bind, which
            // is the same exposure by another route. One switch governs both.
            menuLoadSvgLaser.Visibility = Features.SvgLaserJob ? Visibility.Visible : Visibility.Collapsed;
            if (Features.SvgLaserJob)
                registerMenuAction("Menu.LoadSvgLaser", menuLoadSvgLaser, () => LoadSvgLaser_Click(null, null));
            registerMenuAction("Menu.Camera", menuCamera, () => CameraOpen_Click(null, null));

            // Help entries are always available, so the per-item enable gate is a formality - but they are
            // passed anyway so each one can show its bound key in the menu (see trackMenuShortcut).
            registerMenuAction("Menu.Manual", menuManual, () => userManual_Click(null, null));
            registerMenuAction("Menu.Wiki", menuWiki, () => aboutWikiItem_Click(null, null));
            registerMenuAction("Menu.UsageTips", menuUsageTips, () => tipsWikiItem_Click(null, null));
            registerMenuAction("Menu.BriefTour", menuBriefTour, () => briefTour_Click(null, null));
            registerMenuAction("Menu.VideoTutorials", menuVideoTutorials, () => videoTutorials_Click(null, null));
            registerMenuAction("Menu.ErrorCodes", menuErrorsAndAlarms, () => errorAndAlarms_Click(null, null));
            registerMenuAction("Menu.RestartIoSender", menuRestartIoSender, () => restartIoSender_Click(null, null));
            registerMenuAction("Menu.CheckForUpdates", menuCheckForUpdates, () => checkForUpdates_Click(null, null));
            registerMenuAction("Menu.RollBack", menuRollbackVersion, () => rollbackVersion_Click(null, null));
            registerMenuAction("Menu.OpenDataFolder", menuOpenConfigFolder, () => openConfigFolderMenuItem_Click(null, null));
            registerMenuAction("Menu.About", menuAbout, () => aboutMenuItem_Click(null, null));

            // Run-strip buttons ("Program" group). Same contract as the menu commands: press the actual
            // button's own handler rather than reimplementing it, and refuse while that button is disabled
            // so a key can never do what a click currently cannot.
            registerButtonAction("Program.Mdi", btnMdiConsole, () => MdiConsole_Click(null, null));
            registerButtonAction("Program.Status", btnViewStatus, () => ViewStatus_Click(null, null));
            // Peek lives inside the JobControl rather than on the window, so the control hands its button
            // out (PeekButton) instead of this reaching in. Same contract as the two above: the button's own
            // IsEnabled is the whole gate, and the click handler is the single implementation.
            registerButtonAction("Program.Peek", runControl?.PeekButton, () => runControl?.PeekButton?.RaiseEvent(
                new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
        }

        // The button counterpart of registerMenuAction. These live on the run strip rather than in the menu
        // bar, so there is no menuMain gate to consult - the button's own IsEnabled is the whole condition,
        // and it stays live mid-job (unlike the menu, which disables wholesale while a job runs: reaching
        // the MDI console and the message history is exactly what you want DURING a run).
        private void registerButtonAction(string id, System.Windows.Controls.Button button, System.Action invoke)
        {
            ActionKeyBinder.Register(id, k =>
            {
                if (button == null || !button.IsEnabled)
                    return false;
                invoke();
                return true;
            });
        }

        // Refuse the shortcut whenever the menu bar is disabled (menuMain's IsEnabled is bound to
        // !IsJobRunning - the whole menu goes away mid-job) or the item itself is, so a key can never reach a
        // command the menu is currently refusing. Returning false leaves the key unhandled for anything else.
        private void registerMenuAction(string id, MenuItem item, System.Action invoke)
        {
            ActionKeyBinder.Register(id, k =>
            {
                if (menuMain?.IsEnabled != true || (item != null && !item.IsEnabled))
                    return false;
                invoke();
                return true;
            });

            trackMenuShortcut(item, id);
        }

        // Menu items that can carry a keyboard shortcut, paired with the id it is stored under. Two stores
        // feed this - Config.TabShortcuts for the view entries, Config.ActionShortcuts for the menu commands -
        // and the display side does not care which, so they are held in one list.
        private readonly List<KeyValuePair<MenuItem, string>> shortcutMenuItems = new List<KeyValuePair<MenuItem, string>>();
        private bool menuShortcutTextHooked = false;

        private void trackMenuShortcut(MenuItem item, string id)
        {
            if (item == null || string.IsNullOrEmpty(id))
                return;

            shortcutMenuItems.Add(new KeyValuePair<MenuItem, string>(item, id));

            if (!menuShortcutTextHooked)
            {
                // Same event the tab-header badges refresh on (AppConfig.NotifyTabShortcutsChanged, raised by
                // KeyMapEditor.Commit and by TabKeyBinder's right-click bind/clear), so a menu entry and a tab
                // header can never disagree about what a view is bound to.
                AppConfig.TabShortcutsChanged += refreshMenuShortcutText;
                menuShortcutTextHooked = true;
            }
            refreshMenuShortcutText();
        }

        // Show each tracked item's binding in the menu's gesture column - the menu is where a user looks to
        // find out what a command's key is, and until this it advertised nothing even when one was bound.
        private void refreshMenuShortcutText()
        {
            foreach (var pair in shortcutMenuItems)
                pair.Key.InputGestureText = (pair.Value.StartsWith("Menu.", StringComparison.Ordinal)
                                                ? ActionKeyBinder.CurrentDisplay(pair.Value)
                                                : TabKeyBinder.CurrentDisplay(pair.Value))
                                            ?? string.Empty;
        }

        // A parsed tab-switch binding: key + modifiers -> the tab id it selects (see KeyMapEditor.TabTargets).
        private class TabHotkey { public Key Key; public ModifierKeys Modifiers; public string Id; }
        private readonly List<TabHotkey> tabHotkeys = new List<TabHotkey>();
        private bool tabShortcutsHooked = false;

        // View id -> ViewType. A shortcut id names a VIEW, not a place: since the tab bar was cut back
        // (2026-08-03) any of these may sit on the bar OR in the File/Tools menus, and the user can move it
        // either way - so dispatch resolves the id to a TabItem first and falls back to the menu-hosted
        // window. Sub-ids ("Tab.Settings.*") drill in from whichever of the two the parent turned out to be.
        private static readonly Dictionary<string, ViewType> tabViewIds = new Dictionary<string, ViewType>
        {
            { "Tab.Settings",     ViewType.GRBLConfig },
            { "Tab.FeedsSpeeds",  ViewType.FeedsAndSpeeds },
            { "Tab.StartJob",     ViewType.StartJob },
            { "Tab.Job",          ViewType.GRBL },
            { "Tab.Offsets",      ViewType.Offsets },
            { "Tab.SDCard",       ViewType.SDCard },
            { "Tab.Probing",      ViewType.Probing },
            { "Tab.WorkOrder",    ViewType.WorkOrder },
            { "Tab.MachineSetup", ViewType.MachineSetup },
            { "Tab.HeightMap",    ViewType.HeightMap },
            { "Tab.LatheWizard",  ViewType.LatheWizards },
            { "Tab.Calibration",  ViewType.Calibration },
        };

        // The three ex-Tools-tab tools. They are plain layout components (no ViewType, no ICNCView), so they
        // resolve to a component key rather than a ViewType - see ViewHostWindow.OpenComponent. Their ids keep
        // the old nested "Tab.Tools." form so bindings made while they were sub-tabs still work.
        private static readonly Dictionary<string, string> componentViewIds = new Dictionary<string, string>
        {
            { "Tab.Tools.ToolTable", LayoutKeys.ToolTable },
            { "Tab.Tools.Trinamic",  LayoutKeys.Trinamic },
            { "Tab.Tools.PID",       LayoutKeys.PID },
        };

        // (Re)parse the saved tab-switch shortcuts. Called at startup (just after hookWindowKeyHandlers, which
        // hooks the window preview handler that dispatches them) and again whenever the editor saves changes.
        private void registerTabShortcuts()
        {
            tabHotkeys.Clear();

            var saved = AppConfig.Settings.Base.TabShortcuts;
            if (saved != null) foreach (var s in saved)
            {
                Key k;
                ModifierKeys m;
                if (!string.IsNullOrEmpty(s.Key) && ShortcutKey.TryParse(s.Key, out k, out m) && k != Key.None)
                    tabHotkeys.Add(new TabHotkey { Key = k, Modifiers = m, Id = s.Id });
            }

            if (!tabShortcutsHooked)
            {
                AppConfig.TabShortcutsChanged += registerTabShortcuts;
                tabShortcutsHooked = true;
            }
        }

        // Switch to the tab bound to this key, if any. Returns true when handled (so the key is consumed). A
        // hidden or disabled target is left unhandled (no-op); a bare, unmodified key is ignored while a text
        // box has focus so tab shortcuts never eat typed characters in a field.
        private bool dispatchTabShortcut(KeyEventArgs e)
        {
            if (tabHotkeys.Count == 0 || KeyMapEditor.IsCapturing)
                return false;   // don't hijack the key while the user is rebinding a shortcut

            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            ModifierKeys mods = Keyboard.Modifiers;

            // A text-producing combo (no modifier, or Shift only for a capital/symbol) must not be stolen from
            // a focused text box - e.g. typing "J" or "Shift+J" into the MDI field. Ctrl/Alt combos are commands.
            if ((mods == ModifierKeys.None || mods == ModifierKeys.Shift)
                 && Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
                return false;

            var hit = tabHotkeys.FirstOrDefault(h => h.Key == key && h.Modifiers == mods);
            if (hit == null)
                return false;

            return showBoundView(hit.Id);
        }

        // Show whatever a tab-switch id names, wherever it currently lives. Returns true when something was
        // actually shown (so the caller consumes the key); false leaves the key alone - which is what happens
        // for a view removed for a missing capability, or a sub-tab that no longer exists.
        //
        // A plain "Tab.<Name>" id shows the view. The three ex-Tools ids are whole views despite their nested
        // form, so they are matched before the parent split (see componentViewIds).
        //
        // The nested "Tab.<Parent>.<Sub>" path below is now a SAFETY NET, not a feature: second-level targets
        // were withdrawn from KeyMapEditor.TabTargets on 2026-08-03 (top-level destinations only) and
        // ApplyOneTimeFixups strips saved ones. It stays so that a binding written by an older build - or one
        // that outlives the fixup somehow - still lands somewhere sensible instead of half-switching.
        private bool showBoundView(string id)
        {
            string componentKey;
            if (componentViewIds.TryGetValue(id, out componentKey))
                return showComponentView(componentKey);

            int firstDot = id.IndexOf('.');
            int secondDot = firstDot < 0 ? -1 : id.IndexOf('.', firstDot + 1);
            string lookupId = secondDot > 0 ? id.Substring(0, secondDot) : id;

            ViewType vt;
            if (!tabViewIds.TryGetValue(lookupId, out vt))
                return false;

            TabItem tab = getTab(vt);

            if (tab == null)
            {
                // Not on the tab bar - it lives in a menu (or was never placed anywhere). Open or re-focus its
                // window, then drill in exactly as the tab path does. ViewHostWindow.Open caches the view
                // instance, so ViewInstance() is the same control the window is showing.
                var d = TabRegistry.DescriptorFor(vt);
                if (d == null)
                    return false;

                // A view that drives the shared Run bar becomes a tab instead of a window - the bar is
                // docked in this window only (see showViewAsTab). The tab it creates then satisfies the
                // nested drill-in below through the ordinary tab path.
                if (d.RequiresRunStrip)
                {
                    var asTab = showViewAsTab(d);
                    if (asTab == null)
                        return false;
                    if (secondDot > 0)
                    {
                        var tabHost = asTab as ITabBindingHost;
                        if (tabHost == null || !tabHost.SelectSubTab(id))
                            return false;
                    }
                    return true;
                }

                if (ViewHostWindow.Open(d, UIViewModel, AppConfig.Settings, this) == null)
                    return false;

                if (secondDot > 0)
                {
                    var winHost = ViewHostWindow.ViewInstance(vt) as ITabBindingHost;
                    if (winHost == null || !winHost.SelectSubTab(id))
                        return false;   // window is up and focused either way; the inner target just isn't there
                }
                return true;
            }

            if (!tab.IsEnabled)
                return false;   // on the bar but disabled (no connection yet) -> do nothing

            if (secondDot > 0)
            {
                // Nested: select the inner sub-tab first and only switch to the parent if it was actually
                // available. A binding to a sub-tab that has since been removed (e.g. a capability tool tab, or
                // a disabled lathe/probing view) does nothing at all rather than half-switching to the parent.
                var host = getView(tab) as ITabBindingHost;
                if (host == null || !host.SelectSubTab(id))
                    return false;
            }

            tabMode.SelectedItem = tab;
            return true;
        }

        // A plain layout component (tool table / Trinamic / PID): on the bar it is a TabItem with no ICNCView,
        // so getTab can't find it - match it by the TabItem's Tag, the key BuildTabs stamps on it. Falls back
        // to its own host window, the same way a view does.
        private bool showComponentView(string componentKey)
        {
            foreach (TabItem t in tabMode.Items)
            {
                if (!(t.Tag is string key) || key != componentKey)
                    continue;
                if (!t.IsEnabled)
                    return false;
                tabMode.SelectedItem = t;
                return true;
            }

            var c = ComponentRegistry.Get(componentKey);
            return c?.Create != null &&
                   ViewHostWindow.OpenComponent(componentKey, c.Label, UIViewModel, AppConfig.Settings, this) != null;
        }

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Kept as a fallback for keys that reach this window without going through the class handler.
            // GlobalKeys normally gets there first and marks the event handled, in which case this instance
            // handler is not called at all.
            //
            // Suspended is honoured here too: it is a FALLBACK for the same dispatch, so leaving it live
            // while the class handler stands down would defeat the whole point - the bindings editor would
            // still never see a shortcut.
            if (!e.Handled && !CNC.Controls.GlobalKeys.Suspended)
                e.Handled = dispatchGlobalShortcut(e);
        }

        // Every keyboard shortcut this window owns, in priority order. Registered with
        // GlobalKeys.ShortcutDispatcher so it runs for EVERY window in the application - these used to be
        // dispatched only from this window's own PreviewKeyDown, so a shortcut worked on the top-level tabs
        // and nowhere else: not while Machine Setup or Fixture Definition held the keyboard. Jog keys had
        // the same disease and are fixed the same way; see CNC.Controls.GlobalKeys.
        //
        // Each dispatcher below carries its own "don't steal a text-producing key from a text box" guard, so
        // a Ctrl+Alt shortcut still fires while the caret is in a field and an unmodified one does not.
        private bool dispatchGlobalShortcut(KeyEventArgs e)
        {
            // F1 - context help: open the user manual at the page for whatever view is current.
            //
            // Reached only if the macro handler did not take F1 first (GlobalKeys.OnPreviewKeyDown runs
            // ProcessKeypress before this), and in original ioSender F1-F9 were the first nine macro keys -
            // so an operator who uses that convention has no F1 help at all. That is why Help > User manual
            // exists and why its action ships on Shift+F1: a modified key is outside the macro convention,
            // and unlike this branch it is rebindable.
            if (e.Key == Key.F1 && Keyboard.Modifiers == ModifierKeys.None)
            {
                OpenContextHelp();
                return true;
            }

            // ESC discards a generated program that a Generate-first tab handed to the Job tab and that
            // has not been started - gives the previous program back and returns to the tab that built it.
            //
            // FIRST, ahead of the close-tab branch below, because it is the more specific claim on the key:
            // it fires only while there is a handoff outstanding, where "cancel what I just did" can mean
            // nothing else. It shares that branch's guards for the same reasons (see them), and adds
            // nothing of its own - CancelHandoff itself refuses while a job is running, since Esc is not a
            // Stop. Returning false when there is nothing to cancel is what keeps the key falling through
            // to everyone else who wants it.
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None
                && IsActive
                && !(Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
                && CNC.Controls.MacroProcessor.CancelHandoff(DataContext as GrblViewModel))
                return true;

            // ESC closes the current tab, opt-in (Settings > UI) and only when that tab is closable.
            //
            // Three guards, and each one is load-bearing. This dispatcher runs for EVERY window in the
            // application (GlobalKeys), so without the IsActive test an ESC dismissing a dialog would close
            // a tab behind it at the same time. ESC is also the universal "cancel my edit" key, so a focused
            // text box keeps it. And unmodified only - Shift+ESC and friends belong to whoever binds them.
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None
                && AppConfig.Settings.Base.EscClosesTab
                && IsActive
                && !(Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase))
            {
                var cur = tabMode.SelectedItem as TabItem;
                if (isClosableTab(cur))
                {
                    closeTab(cur);
                    return true;
                }
                // Not closable: fall through rather than swallow. ESC has other jobs (the console overlay,
                // a flyout) and a setting that is ON must not make the key dead everywhere else.
            }

            return dispatchTabShortcut(e) || ActionKeyBinder.Dispatch(e);
        }

        private void MainWindow_PreviewKeyUp(object sender, KeyEventArgs e)
        {
            // Mirror the key-down forwarding so a continuous jog started while the Job view was unfocused still
            // receives its key-up and stops. No text-input guard here: an in-progress jog must always cancel.
            if (UIViewModel?.CurrentView is JobView jobView && !jobView.IsKeyboardFocusWithin)
                e.Handled = jobView.ProcessKeyPreview(e);
        }

        private static ICNCView getView(TabItem tab)
        {
            ICNCView view = null;

            foreach (UserControl uc in UIUtils.FindLogicalChildren<UserControl>(tab))
            {
                if (uc is ICNCView) {
                    view = (ICNCView)uc;
                    break;
                }
            }

            return view;
        }
    }
}
