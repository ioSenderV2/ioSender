/*
 * AppConfig.cs - part of CNC Controls library
 *
 * v0.47 / 2026-02-11 / Io Engineering (Terje Io)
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
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Xml.Serialization;
using System.Windows;
using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Threading;
using System.Windows.Media.Media3D;
using CNC.Core;
using CNC.GCode;
using static CNC.GCode.GCodeParser;
using System.Collections.Generic;

namespace CNC.Controls
{
    public class LibStrings
    {
        static ResourceDictionary resource = new ResourceDictionary();

        public static string FindResource(string key)
        {
            if(resource.Source == null)
            try {
                resource.Source = new Uri("pack://application:,,,/CNC.Controls.WPF;Component/LibStrings.xaml", UriKind.Absolute);
            }
            catch
            {
            }

            return resource.Source == null || !resource.Contains(key) ? string.Empty : (string)resource[key];
        }
    }

    [Serializable]
    public class LatheConfig : ViewModelBase
    {
        private bool _isEnabled = false;
        private LatheMode _latheMode = LatheMode.Disabled;

        [XmlIgnore]
        public double ZDirFactor { get { return ZDirection == Direction.Negative ? -1d : 1d; } }

        [XmlIgnore]
        public LatheMode[] LatheModes { get { return (LatheMode[])Enum.GetValues(typeof(LatheMode)); } }

        [XmlIgnore]
        public Direction[] ZDirections { get { return (Direction[])Enum.GetValues(typeof(Direction)); } }

        [XmlIgnore]
        public bool IsEnabled { get { return _isEnabled; } set { _isEnabled = value; OnPropertyChanged(); } }

        // Simple on/off facade over XMode for the App > Main "Lathe mode" checkbox. Enabling defaults to
        // Radius mode (the common case); disabling clears it. XMode remains the actual mutable state (this
        // is fully derived from it) - serialized anyway (not XmlIgnore) so App.config always shows an
        // explicit true/false rather than requiring XMode to be read as a proxy for it.
        public bool LatheEnabled
        {
            get { return _latheMode != LatheMode.Disabled; }
            set { XMode = value ? LatheMode.Radius : LatheMode.Disabled; OnPropertyChanged(); }
        }

        public LatheMode XMode { get { return _latheMode; } set { _latheMode = value; IsEnabled = value != LatheMode.Disabled; } }
        public Direction ZDirection { get; set; } = Direction.Negative;
        public double PassDepthLast { get; set; } = 0.02d;
        public double FeedRate { get; set; } = 300d;
    }

    [Serializable]
    public class ProbeConfig : ViewModelBase
    {
        private bool _CheckProbeStatus = true;

        public bool CheckProbeStatus { get { return _CheckProbeStatus; } set { _CheckProbeStatus = value; OnPropertyChanged(); } }
    }

    [Serializable]
    // A selectable video-input device for the Connect dialog's camera picker. Name is shown; Moniker is the
    // DirectShow device id stored in CameraConfig.SelectedCamera. The list is supplied by the app (which owns
    // the AForge enumeration) via CameraConfig.DeviceEnumerator, so CNC.Controls needs no camera-assembly ref.
    public class CameraDevice
    {
        public string Name { get; set; }
        public string Moniker { get; set; }
        public override string ToString() { return Name; }
    }

    public class CameraConfig : ViewModelBase
    {
        private string _camera = string.Empty;
        private double _xoffset = 0d, _yoffset = 0d, _crossHairX = -1d, _crossHairY = -1d;
        private int _guideScale = 10;
        private bool _moveToSpindle = false, _confirmMove = false;
        private CameraMoveMode _moveMode = CameraMoveMode.BothAxes;

        // Demo-recording (OBS) settings - was IOSENDER_OBS*/IOSENDER_OBSWS_* env vars, moved here so a
        // -demomarker launch has somewhere real to read them from instead of hidden env state (see
        // ObsBridge.ConfigureCameras / App.xaml.cs's demoMarker branch). Only meaningful while demo
        // markers are on (-demomarker); harmless if unset otherwise.
        private string _obsHost = "localhost";
        private int _obsPort = 4455;
        private string _obsPassword = string.Empty;
        private string _obsCamASource = string.Empty, _obsCamAFilter = "Source Record";
        private string _obsCamBSource = string.Empty, _obsCamBFilter = "Source Record";
        private string _obsAppSource = string.Empty, _obsAppFilter = "Source Record";

        [XmlIgnore]
        internal bool IsDirty { get; set; } = false;

        [XmlIgnore]
        public CameraMoveMode[] MoveModes { get { return (CameraMoveMode[])Enum.GetValues(typeof(CameraMoveMode)); } }

        public string SelectedCamera { get { return _camera; } set { _camera = value; IsDirty = true; OnPropertyChanged(); OnPropertyChanged(nameof(IsCameraBound)); } }

        // Set once by the app at startup to the AForge video-device enumeration (null when no camera support).
        // Lets the App-settings Camera panel list devices without CNC.Controls referencing the camera assembly.
        [XmlIgnore]
        public static Func<System.Collections.Generic.List<CameraDevice>> DeviceEnumerator { get; set; }

        // Live list of local video-input devices for the Camera panel's picker (empty when none/no support).
        [XmlIgnore]
        public System.Collections.Generic.List<CameraDevice> AvailableCameras
        {
            get { return DeviceEnumerator != null ? DeviceEnumerator() : new System.Collections.Generic.List<CameraDevice>(); }
        }

        // True when a camera device is bound (Connected in the Camera panel) - gates the Camera menu.
        [XmlIgnore]
        public bool IsCameraBound { get { return !string.IsNullOrEmpty(_camera); } }
        public double XOffset { get { return _xoffset; } set { _xoffset = value; OnPropertyChanged(); } }
        public double YOffset { get { return _yoffset; } set { _yoffset = value; OnPropertyChanged(); } }
        public double CrosshairPosX { get { return _crossHairX; } set { _crossHairX = value; IsDirty = true; OnPropertyChanged(); } }
        public double CrosshairPosY { get { return _crossHairY; } set { _crossHairY = value; IsDirty = true; OnPropertyChanged(); } }
        public int GuideScale { get { return _guideScale; } set { _guideScale = value; IsDirty = true; OnPropertyChanged(); } }
        public bool InitialMoveToSpindle { get { return _moveToSpindle; } set { _moveToSpindle = value; IsDirty = true; OnPropertyChanged(); } }
        public bool ConfirmMove { get { return _confirmMove; } set { _confirmMove = value; IsDirty = true; OnPropertyChanged(); } }
        public CameraMoveMode MoveMode { get { return _moveMode; } set { _moveMode = value; OnPropertyChanged(); } }

        public string ObsHost { get { return _obsHost; } set { _obsHost = value; IsDirty = true; OnPropertyChanged(); } }
        public int ObsPort { get { return _obsPort; } set { _obsPort = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsPassword { get { return _obsPassword; } set { _obsPassword = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsCamASource { get { return _obsCamASource; } set { _obsCamASource = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsCamAFilter { get { return _obsCamAFilter; } set { _obsCamAFilter = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsCamBSource { get { return _obsCamBSource; } set { _obsCamBSource = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsCamBFilter { get { return _obsCamBFilter; } set { _obsCamBFilter = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsAppSource { get { return _obsAppSource; } set { _obsAppSource = value; IsDirty = true; OnPropertyChanged(); } }
        public string ObsAppFilter { get { return _obsAppFilter; } set { _obsAppFilter = value; IsDirty = true; OnPropertyChanged(); } }
    }

    /// <summary>
    /// What the 3D view draws. Deliberately NOT <see cref="GCodeViewerConfig"/>: that belongs to the old
    /// renderer, carries three dozen settings including a colour for every kind of motion, and lived on a
    /// Settings page the carve view never read - so changing anything there appeared to do nothing.
    ///
    /// A handful of toggles, reached from a button on the view itself rather than from a settings tree
    /// three levels deep, and every one of them hides something the view otherwise always draws. Options
    /// about a picture belong next to the picture.
    /// </summary>
    [Serializable]
    public class CarveViewConfig : ViewModelBase
    {
        private bool _showRapids = true, _showStock = true, _showGrid = true, _showStoredPositions = true, _showWorkEnvelope = true;

        // Both OFF by default, and that is a measurement rather than caution. The view froze entirely
        // during a job from 2026-06-29 until these existed, because moving the cone forced a viewport
        // re-render on the thread the job's display marshals share. Measured 2026-10-30 over a 2.3 h
        // simulator run with the view FROZEN: UI input lateness still ran 150-300 ms with a 1778 ms peak,
        // so the freeze was not buying the responsiveness it cost the view for - but "the baseline is
        // already poor" is not evidence that adding work is free, and two baseline runs of the same
        // program differed by ~50%, which is more than any effect measured so far. Default off until a
        // paired comparison says otherwise. See docs\Test-Plan-CarveView-Live-Tracking.md.
        private bool _trackToolDuringCarve = false, _trackRemovalDuringCarve = false;

        // Only these three are adjustable. The rest of the palette is a LEGEND - blue park sign, orange
        // toolsetter sign, green machine zero, orange-red tool - and a legend that each install can
        // rearrange is one the manual, the screenshots and any two people talking about the view can no
        // longer agree on.
        private Color _stock = Color.FromRgb(237, 205, 176);
        private Color _rapid = Color.FromRgb(160, 160, 160);
        private Color _cut = Color.FromRgb(0, 174, 239);

        public bool ShowRapids { get { return _showRapids; } set { _showRapids = value; OnPropertyChanged(); } }
        public bool ShowStock { get { return _showStock; } set { _showStock = value; OnPropertyChanged(); } }
        public bool ShowGrid { get { return _showGrid; } set { _showGrid = value; OnPropertyChanged(); } }
        public bool ShowStoredPositions { get { return _showStoredPositions; } set { _showStoredPositions = value; OnPropertyChanged(); } }

        /// <summary>
        /// The machine's work envelope ($130-$132, placed by the work offset) as a dotted wireframe box.
        /// The bed grid already carries the floor and XY extent; this adds the walls and Z ceiling.
        /// </summary>
        public bool ShowWorkEnvelope { get { return _showWorkEnvelope; } set { _showWorkEnvelope = value; OnPropertyChanged(); } }

        // The 3D view's mouse-drag assignments, as gesture tokens: an optional "Shift+"/"Ctrl+"
        // modifier plus Left/Middle/Right, or "None" (parsed by CarveView.ApplyMouseGestures).
        // Defaults are the Helix stock set - "make defaults what they were before" (operator,
        // 2026-12-15). Assigned per function in Settings > Keyboard's 3D view group, where a Presets
        // row writes all five at once (Classic / Fusion 360); applied live by CarveView.
        private string _orbitMouse = "Right", _orbitMouse2 = "None",
                       _panMouse = "Shift+Right", _panMouse2 = "Middle", _zoomMouse = "Ctrl+Right";

        public string OrbitMouse { get { return _orbitMouse; } set { _orbitMouse = value; OnPropertyChanged(); } }
        public string OrbitMouse2 { get { return _orbitMouse2; } set { _orbitMouse2 = value; OnPropertyChanged(); } }
        public string PanMouse { get { return _panMouse; } set { _panMouse = value; OnPropertyChanged(); } }
        public string PanMouse2 { get { return _panMouse2; } set { _panMouse2 = value; OnPropertyChanged(); } }
        public string ZoomMouse { get { return _zoomMouse; } set { _zoomMouse = value; OnPropertyChanged(); } }

        /// <summary>
        /// Let the tool cone follow the machine while a job streams. The cheap half: one Origin
        /// assignment per status report, which CarveView's own comment calls "cheap".
        /// </summary>
        public bool TrackToolDuringCarve { get { return _trackToolDuringCarve; } set { _trackToolDuringCarve = value; OnPropertyChanged(); } }

        /// <summary>
        /// Also carve the stock as the machine moves - CarveTo mutates the mesh and PushMesh republishes
        /// it, which the same comment calls "the expensive part". Meaningless on its own, so it is gated
        /// on <see cref="TrackToolDuringCarve"/> in the UI AND here: a stored true with tracking off would
        /// otherwise come back to life the moment tracking was switched on, which is not what the operator
        /// who unticked the parent asked for.
        /// </summary>
        public bool TrackRemovalDuringCarve
        {
            get { return _trackRemovalDuringCarve && _trackToolDuringCarve; }
            set { _trackRemovalDuringCarve = value; OnPropertyChanged(); }
        }

        public Color StockColor { get { return _stock; } set { _stock = value; OnPropertyChanged(); } }
        public Color RapidColor { get { return _rapid; } set { _rapid = value; OnPropertyChanged(); } }
        public Color CutColor { get { return _cut; } set { _cut = value; OnPropertyChanged(); } }

        /// <summary>
        /// Back to the shipped palette. A colour picker can produce a scene where the cut path is the same
        /// colour as the stock and nothing on screen says why the toolpath vanished, so the way back must
        /// not require remembering three RGB triplets.
        /// </summary>
        public void ResetColors()
        {
            StockColor = Color.FromRgb(237, 205, 176);
            RapidColor = Color.FromRgb(160, 160, 160);
            CutColor = Color.FromRgb(0, 174, 239);
        }
    }

    [Serializable]
    public class GCodeViewerConfig : ViewModelBase
    {
        private bool _isEnabled = true;
        private int _arcResolution = 10;
        private double _minDistance = 0.05d, _toolDiameter = 3d;
        private bool _showGrid = true, _showAxes = true, _showBoundingBox = false, _showViewCube = true, _showCoordSystem = false, _showWorkEnvelope = false;
        private bool _showTextOverlay = false, _renderExecuted = false, _blackBackground = false, _scaleTool = true;
        private bool _clickToJog = true;
        Color _cutMotion = Colors.Black, _rapidMotion = Colors.LightPink, _retractMotion = Colors.Green, _toolOrigin = Colors.Green, _grid = Colors.Gray, _highlight = Colors.Crimson;

        [XmlIgnore]
        public bool IsHomingEnabled { get { return _isEnabled && GrblInfo.HomingEnabled; } set { OnPropertyChanged(); } }

        public bool IsEnabled { get { return _isEnabled; } set { _isEnabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsHomingEnabled)); } }
        public int ArcResolution { get { return _arcResolution; } set { _arcResolution = value; OnPropertyChanged(); } }
        public double MinDistance { get { return _minDistance; } set { _minDistance = value; OnPropertyChanged(); } }
        public bool ToolAutoScale { get { return _scaleTool; } set { _scaleTool = value; OnPropertyChanged(); } }
        public double ToolDiameter { get { return _toolDiameter; } set { _toolDiameter = value; OnPropertyChanged(); } }
        public bool ShowGrid { get { return _showGrid; } set { _showGrid = value; OnPropertyChanged(); } }
        public bool ShowAxes { get { return _showAxes; } set { _showAxes = value; OnPropertyChanged(); } }
        public bool ShowBoundingBox { get { return _showBoundingBox; } set { _showBoundingBox = value; OnPropertyChanged(); } }
        public bool ShowWorkEnvelope { get { return _showWorkEnvelope && GrblInfo.HomingEnabled; } set { _showWorkEnvelope = value; OnPropertyChanged(); } }
        public bool ShowViewCube { get { return _showViewCube; } set { _showViewCube = value; OnPropertyChanged(); } }
        public bool ShowTextOverlay { get { return _showTextOverlay; } set { _showTextOverlay = value; OnPropertyChanged(); } }
        public bool ShowCoordinateSystem { get { return _showCoordSystem; } set { _showCoordSystem = value; OnPropertyChanged(); } }
        public bool RenderExecuted { get { return _renderExecuted; } set { _renderExecuted = value; OnPropertyChanged(); } }
        public bool ClickToJog { get { return _clickToJog; } set { _clickToJog = value; OnPropertyChanged(); } }
        public bool BlackBackground { get { return _blackBackground; } set { _blackBackground = value; OnPropertyChanged(); } }
        public Color CutMotionColor { get { return _cutMotion; } set { _cutMotion = value; OnPropertyChanged(); } }
        public Color RapidMotionColor { get { return _rapidMotion; } set { _rapidMotion = value; OnPropertyChanged(); } }
        public Color RetractMotionColor { get { return _retractMotion; } set { _retractMotion = value; OnPropertyChanged(); } }
        public Color ToolOriginColor { get { return _toolOrigin; } set { _toolOrigin = value; OnPropertyChanged(); } }
        public Color GridColor { get { return _grid; } set { _grid = value; OnPropertyChanged(); } }
        public Color HighlightColor { get { return _highlight; } set { _highlight = value; OnPropertyChanged(); } }
        public int ViewMode { get; set; } = -1;
        public int ToolVisualizer { get; set; } = 1;
        // Renderer camera state, persisted in App.config - deliberately the WPF Media3D types (this is
        // view state, not machine geometry), so it must be qualified now that CNC.Core has its own Point3D.
        public System.Windows.Media.Media3D.Point3D CameraPosition { get; set; }
        public Vector3D CameraLookDirection { get; set; }
        public Vector3D CameraUpDirection { get; set; }
    }

    [Serializable]
    public class JogUIConfig : ViewModelBase
    {
        private int[] _feedrate = new int[4];
        private double[] _distance = new double[4];

        public JogUIConfig()
        {
        }

        public JogUIConfig(int[] feedrate, double[] distance)
        {
            for(int i = 0; i < feedrate.Length; i++)
            {
                _feedrate[i] = feedrate[i];
                _distance[i] = distance[i];
            }
        }

        [XmlIgnore]
        public int[] Feedrate { get { return _feedrate; } }
        public int Feedrate0 { get { return _feedrate[0]; } set { _feedrate[0] = value; OnPropertyChanged(); } }
        public int Feedrate1 { get { return _feedrate[1]; } set { _feedrate[1] = value; OnPropertyChanged(); } }
        public int Feedrate2 { get { return _feedrate[2]; } set { _feedrate[2] = value; OnPropertyChanged(); } }
        public int Feedrate3 { get { return _feedrate[3]; } set { _feedrate[3] = value; OnPropertyChanged(); } }

        [XmlIgnore]
        public double[] Distance { get { return _distance; } }
        public double Distance0 { get { return _distance[0]; } set { _distance[0] = value; OnPropertyChanged(); } }
        public double Distance1 { get { return _distance[1]; } set { _distance[1] = value; OnPropertyChanged(); } }
        public double Distance2 { get { return _distance[2]; } set { _distance[2] = value; OnPropertyChanged(); } }
        public double Distance3 { get { return _distance[3]; } set { _distance[3] = value; OnPropertyChanged(); } }
    }

    [Serializable]
    public class JogConfig : ViewModelBase
    {
        private bool _kbEnable = true, _defaultSpeedFast = false, _keepUiJogSelection = false;

        private double _fastFeedrate = 500d, _slowFeedrate = 200d, _stepFeedrate = 100d;
        private double _fastDistance = 500d, _slowDistance = 500d, _stepDistance = 0.05d;

        // Master switch for keyboard jogging (default on; users who dislike it can turn it off). Keyboard,
        // on-screen UI, and controller jogging are all independent input methods that are always live - there
        // is no "jog mode" to select; the input you use is the mode.
        public bool KeyboardEnable { get { return _kbEnable; } set { _kbEnable = value; OnPropertyChanged(); } }
        // Restore the on-screen jog distance/speed selection from the previous session on startup.
        public bool KeepUiJogSelection { get { return _keepUiJogSelection; } set { _keepUiJogSelection = value; OnPropertyChanged(); } }
        // Default keyboard continuous-jog speed: false = Slow (Shift -> Fast), true = Fast (Shift -> Slow).
        public bool DefaultSpeedFast { get { return _defaultSpeedFast; } set { _defaultSpeedFast = value; OnPropertyChanged(); } }
        public double FastFeedrate { get { return _fastFeedrate; } set { _fastFeedrate = value; OnPropertyChanged(); } }
        public double SlowFeedrate { get { return _slowFeedrate; } set { _slowFeedrate = value; OnPropertyChanged(); } }
        public double StepFeedrate { get { return _stepFeedrate; } set { _stepFeedrate = value; OnPropertyChanged(); } }
        public double FastDistance { get { return _fastDistance; } set { _fastDistance = value; OnPropertyChanged(); } }
        public double SlowDistance { get { return _slowDistance; } set { _slowDistance = value; OnPropertyChanged(); } }
        public double StepDistance { get { return _stepDistance; } set { _stepDistance = value; OnPropertyChanged(); } }
    }

    [Serializable]
    public class Macros : ViewModelBase
    {
        public ObservableCollection<CNC.GCode.Macro> Macro { get; private set; } = new ObservableCollection<CNC.GCode.Macro>();
    }

    // One saved tab-switch keyboard shortcut: a stable tab id (e.g. "Tab.Job", "Tab.Settings.Grbl") paired
    // with the stored shortcut string (ShortcutKey.ToStorageString form). Persisted in Config.TabShortcuts.
    [Serializable]
    public class TabShortcut
    {
        public string Id { get; set; }
        public string Key { get; set; }
    }

    [Serializable]
    public class Config : ViewModelBase
    {
        private int _pollInterval = 200, /* ms*/  _maxBufferSize = 300, _resetDelay = 2000;
        private bool _useBuffering = false, _keepMdiFocus = true, _filterOkResponse = false, _saveWindowSize = false, _autoCompress = false, _send_comments = false, _addLinenumbers = false;
        private bool _showJogTargetButtons = false;
        private bool _showJobJogPad = true;
        private bool _showJobSplitView = false;
        private bool _classicRunStrip = false;
        private string _activePreset = string.Empty;
        private bool _shutterRemote = false;
        private string _shutterRemoteDevice = string.Empty;
        private string _shutterRemoteName = string.Empty;
        private bool _shutterRemoteSwap = false;
        private int _shutterRemotePrimaryCode = 0;
        private bool _remoteOnPrompt = true, _remoteOnHeightMap = true, _remoteOnRun = true, _remoteOnHold = true, _remoteOnIdle = true;
        private string _remoteRunPrimary = "FeedHold", _remoteRunSecondary = "FeedHold";
        private string _remoteHoldPrimary = "CycleStart", _remoteHoldSecondary = "Stop";
        private string _remoteIdlePrimary = "None", _remoteIdleSecondary = "None";
        private bool _remoteOnAlarm = true;
        private string _remoteAlarmPrimary = "ResetUnlock", _remoteAlarmSecondary = "None";
        // Settings > User Interface > Sound. All three OFF by default: a sender that starts making
        // noises nobody asked for is a sender people turn the speakers off for, and then the one
        // they did want is inaudible too.
        private string _soundOnLimit = "None", _soundOnProbe = "None", _soundOnAlarm = "None";
        private double _jobSplitRatio = 0.5d;
        // Serial is the default transport (2026-08-12). Off means a serial/USB link is left alone; a user
        // who wants the automatic hand-off to network turns it on in Settings. Kept in step with
        // Default-App.config's own PreferNetwork - a config that predates the element falls back to THIS
        // value, so the two disagreeing would give old and new profiles different behaviour.
        private bool _preferNetwork = false;
        private double _uiScale = 1d;
        private bool _autoSaveSettings = false, _promptOnSave = false, _safeGotoZ = true, _blockSpindle = false, _checkTouchPlate = true;
        private bool _autoSaveGrblSettings = false, _promptOnGrblSave = false;
        private bool _autoSaveWorkOrderOnExit = false, _promptBeforeAutoSaveWorkOrder = false;
        private SpindleDirectionCapability _spindleDirectionCapability = SpindleDirectionCapability.Bidirectional;
        private CommandIgnoreState _ignoreM6 = CommandIgnoreState.No, _ignoreM7 = CommandIgnoreState.No, _ignoreM8 = CommandIgnoreState.No, _ignoreG61G64 = CommandIgnoreState.Strip;
        private string _theme = "default";

        [XmlIgnore]
        public Dictionary<string, string> Themes { get; private set; } = new Dictionary<string, string>();

        public string Theme
        {
            get { return _theme; }
            set {
                _theme = value; //.Substring(0, 1).ToUpper() + value.Substring(1);
                OnPropertyChanged();
                // Deliberately no save here: this setter also runs while XmlSerializer deserializes the
                // Core section, and saving mid-load (Base half-replaced) makes the config unloadable.
                // Theme lives in Base, so it is persisted by the normal config save.
                AppConfig.NotifyColorModeChanged();
            }
        }
        public int PollInterval { get { return _pollInterval < 100 ? 100 : _pollInterval; } set { _pollInterval = value; OnPropertyChanged(); } }
        // Go-To safety: lift Z to machine top, traverse X/Y, then descend Z - so a Go To (WCS origin, G28, G30)
        // clears any fixtures/stock standing up in Z instead of cutting a diagonal. Needs homing + soft limits;
        // falls back to a single move otherwise.
        // Refuse everything that would start the spindle - see SpindleLock, which enforces it.
        public bool BlockSpindle { get { return _blockSpindle; } set { _blockSpindle = value; OnPropertyChanged(); SpindleLock.NotifyChanged(); } }
        // Ask for the plate to be touched to the tool before a touch plate probe - see TouchPlateCheckDialog.
        public bool CheckTouchPlate { get { return _checkTouchPlate; } set { _checkTouchPlate = value; OnPropertyChanged(); } }
        public bool SafeGotoZ { get { return _safeGotoZ; } set { _safeGotoZ = value; OnPropertyChanged(); } }
        public string PortParams { get; set; } = "COMn:115200,N,8,1";
        // Default host for the Connect dialog's network tab: the most recent IP successfully connected to.
        // Empty until first set - seeded from the controller's $I-reported IP on a serial connection, then
        // updated to the IP used on each successful network connection. Empty falls back to the mDNS name.
        public string NetworkHost { get; set; } = string.Empty;
        // When set, after a serial/USB connection whose $I reports an IP, ioSender probes <ip>:23 and, if it
        // answers, automatically switches the connection to the network (status line: "Connection migrated...").
        public bool PreferNetwork { get { return _preferNetwork; } set { if (_preferNetwork != value) { _preferNetwork = value; OnPropertyChanged(); } } }
        // Whole-app UI scale (fonts, controls, spacing - not just the 3D viewer). Applied live via a
        // LayoutTransform on MainWindow's root; clamped so a corrupt/hand-edited settings file can't
        // leave the window unusably tiny or oversized.
        public double UiScale { get { return _uiScale; } set { var v = value < 0.5 ? 0.5 : (value > 2.5 ? 2.5 : value); if (_uiScale != v) { _uiScale = v; OnPropertyChanged(); } } }
        public int ResetDelay { get { return _resetDelay; } set { _resetDelay = value; OnPropertyChanged(); } }
        // Remember when the saved target is the bundled simulator so startup auto-reconnect can launch
        // it first (a 127.0.0.1:port target is otherwise indistinguishable from a real network controller).
        public bool StartSimulator { get; set; } = false;
        public string SimulatorArgs { get; set; } = string.Empty;
        // grblHAL_sim "-t" speedup: how fast simulated time runs vs real time. 1 = real time (machine speed),
        // 2/4/... = that many times faster, 0 = as fast as the host can (motion finishes near-instantly).
        // Edit in App.config; not exposed in Settings:App yet.
        public double SimulatorSpeedup { get; set; } = 1.0;
        // Firmware identity (BuildStamp, or "<Version> <Identity>" as a fallback) seen on the last
        // successful connection - wired to GrblInfo.LastKnownBuild at startup (see AppConfig.RegisterSections)
        // so a firmware change across connections/reboots can be flagged in the console.
        public string LastFirmwareBuild { get; set; } = string.Empty;
        // Machine-wide tool-length-reference baseline (machine Z at the toolsetter puck), captured ONCE via
        // Machine Setup's Probes step ("Reference TLO") - every job loads this into #<_tlo_ref> at its own
        // start instead of resetting it to 0, so "work Z" under G43.1 means the same physical height (the
        // puck's own) regardless of which tool is currently mounted. Replaces the old per-fixture
        // Fixture.SpoilboardZ scheme entirely, which cached a RAW machine-Z reading that was only ever valid
        // for the specific tool length in the spindle when it was captured - unsound for Touch Plate users,
        // who deliberately probe with whatever bit they're about to cut with (see the design conversation
        // this replaced - "No need for Zspoil" once TLO is referenced against a fixed physical object first).
        // 0 = never captured.
        public double TloRefBaseline
        {
            get { return _tloRefBaseline; }
            set { _tloRefBaseline = value; OnPropertyChanged(); Grbl.GrblViewModel?.NotifySavedTloReference(); }
        }
        private double _tloRefBaseline = 0d;

        /// <summary>
        /// The tool-length reference the fixtures' validated marks belong to, 0 = not recorded yet. Separate
        /// from TloRefBaseline, which "Reference TLO" also moves without looking at the fixtures: comparing
        /// against that one would hide a real change, and would let small moves add up unnoticed.
        /// </summary>
        public double FixtureTloReference { get; set; } = 0d;

        /// <summary>
        /// Which defined probe measures tool length at the G59.3 position, asked in Machine Setup step 5
        /// AFTER the operator has described the probes they actually own.
        ///
        /// A chosen definition rather than an abstract "kind" because the question only has a real answer
        /// once the probes exist: a machine can hold a toolsetter and two plates, all three of which could
        /// physically do this job, and the one at G59.3 is a fact about the bench that nothing in software
        /// can derive. It also settles which feeds the probe move uses, which a kind could not.
        ///
        /// Keyed by NAME, because that is the only stable handle a ProbeDefinition has - there is no id,
        /// and ProbeDefinitions.Renumber keeps names unique by construction. A name that no longer resolves
        /// (the probe was deleted, or renumbering moved it) falls back rather than failing.
        ///
        /// Empty = not chosen; the TLO step then falls back to the first toolsetter, else the first touch
        /// plate, which is what it did before this existed - so an install that predates the question
        /// behaves exactly as it did.
        /// </summary>
        public string TloProbeName { get; set; } = string.Empty;

        /// <summary>
        /// Machine Z of the SURFACE the tool-length target stands on - the spoilboard or table under the
        /// puck or plate. Captured once in Machine Setup step 5 by jogging a tool down to touch it.
        ///
        /// It is the FLOOR for the tool-length probe: the probe may travel from the G59.3 origin to just
        /// above this and no further, instead of the literal 90 mm that was hardcoded - which is too far
        /// for a short plate low on the table and too short for a tall one. A floor rather than a
        /// prediction of where the target's top is, because every Z here is the machine's AXIS position
        /// and the tool tip hangs a tool-length below it, so any prediction is only true for the tool that
        /// was fitted when it was made. As a bound it cannot mislead: a tool long enough to reach touches
        /// the target first, a tool too short runs out of travel in air.
        ///
        /// 0 = not captured, and the search then falls back to the literal. Zero is safe to overload here
        /// in a way it is not elsewhere: it is the TOP of Z travel on a router, so a spoilboard sitting at
        /// machine Z 0 is not a machine anyone has.
        ///
        /// It is a DATUM, not a limit. Nothing may use it as a floor to rapid to - that confusion is
        /// exactly what drove a rapid 134 mm below the real surface into a touch plate once already.
        /// </summary>
        public double TloSurfaceZ { get; set; } = 0d;

        /// <summary>
        /// How far above the point where the reference tool touched the toolsetter the slow search starts,
        /// in mm. Everything above that is covered by a faster probing move (tlo.macro's fast approach).
        /// It is what a tool may stick out beyond the reference tool and still only be met slowly.
        /// 0 = slow all the way. Not used with a touch plate or the 3D probe. Machine Setup, step 5.
        /// </summary>
        public double TloApproachClearance { get; set; } = 30d;

        /// <summary>
        /// How far along X from G59.3 the machine parks to swap tools (G30), in mm: negative is towards -X.
        /// What was last asked for, offered again by Guided setup. Where it really went is G30 itself.
        /// </summary>
        public double ParkDistance { get; set; } = -120d;

        // ProbeDefinitions.SetItems seeds ONE touch plate on a fresh install (see its own comment) so the
        // Machine Setup gate no longer has to force a stop for step 5 - but those are generic numbers, not
        // this machine's actual probe geometry. False until the operator has been through Setup's readiness
        // popup at least once (whether they edited them or accepted them as-is).
        public bool ProbeDefinitionsReviewed { get; set; } = false;
        // Odd Jobs Work Order tab: which .workorder file the CONTENT currently showing came from (null = never
        // loaded from/saved to one - New, or content only ever entered by hand). The content itself is a
        // separate WorkOrderView.SectionConfig fragment that ConfigPanel<T> already auto-persists on every edit
        // (see ConfigPanel.Persist) - that survives a restart on its own, but WorkOrderView.currentFilePath was
        // just a private field, not part of that fragment, so the association with its SOURCE FILE was lost on
        // every restart even though the toolpaths/operations themselves came back fine. Confirmed as a real gap
        // 2026-07-30. LastWorkOrderName is the New dialog's chosen name (WorkOrderView.pendingName) for the
        // same reason - both are read back in WorkOrderView.OnConfigReady.
        public string LastWorkOrderFilePath { get; set; } = null;
        public string LastWorkOrderName { get; set; } = null;
        // Load File's own remembered folder (GCode.Open) - kept separate from Work Order's Load/Save
        // dialogs (which explicitly pin InitialDirectory to the Work Orders folder every time) so loading a
        // work order doesn't silently drag the next Load File open there too. See GCode.Open's own comment.
        public string LastGCodeFolder { get; set; } = null;
        // True from the first edit after a New/Load/Save until the next Save - the live (auto-persisted)
        // content has diverged from LastWorkOrderFilePath on disk (or was never saved to a file at all, if
        // that's null too). Persisted (not just an in-memory flag) so the warning survives a restart - the
        // live content itself always comes back via the auto-persisted fragment either way, this only tracks
        // whether the NAMED FILE is stale. Checked by WorkOrderView.SaveBeforeLeaving to prompt for a save when
        // leaving Odd Jobs with unsaved changes.
        public bool WorkOrderDirty { get; set; } = false;
        // Run bar labels: default is grbl's own terminology (Cycle Start/Feed Hold) - accurate to what the
        // buttons actually send, but Cycle Start in particular reads oddly to a newer/non-grbl-fluent operator
        // expecting a plain "Start". Opt-in (not the default) since it's a naming preference, not a fix -
        // JobControl.UpdateRunButtonLabel reads this for the normal-mode label; Feed Hold's swap to "Pause"
        // is set alongside it, same condition. Check Run/Dry Run/Simulate keep their own names either way -
        // those are modes worth understanding on their own terms, not a rename target.
        public bool UseFriendlyRunLabels { get; set; } = false;
        // ESC closes the current tab, when that tab is closable. Closable means the view has a MENU entry to
        // launch it again (MainWindow.isClosableTab) - a tab the operator placed on the bar is never closed
        // by this, because nothing would bring it back. Default OFF: ESC is a plain "never mind" key
        // elsewhere in the app, and a key that silently removes what you are looking at has to be asked for.
        public bool EscClosesTab { get; set; } = false;
        // Jog pad's five "go to a place" buttons - the four corner targets and the centre bullseye
        // (JogBaseControl). Default OFF (user, 2026-08-03): they drive the machine across the table at
        // rapid, so the pad ships as a plain arrow pad and the operator opts in once they know what the
        // buttons do. Notifies so the pad follows the checkbox live, no restart.
        // Only affects NEW profiles - a saved config keeps whatever it already has.
        public bool ShowJogTargetButtons { get { return _showJogTargetButtons; } set { if (_showJogTargetButtons != value) { _showJogTargetButtons = value; OnPropertyChanged(); } } }
        // The Job tab's full jog pad (JobView's jogControl - the arrow pad spanning both right-hand columns
        // above the panel stacks). Default ON. Off collapses it and hands the height to the panel columns;
        // the run bar's own compact jog stays either way, which is the point - it is enough for some
        // operators, and the pad is the single largest thing competing with the program view for width.
        // Notifies, so the checkbox takes effect immediately rather than on the layout editor's usual restart.
        public bool ShowJobJogPad { get { return _showJobJogPad; } set { if (_showJobJogPad != value) { _showJobJogPad = value; OnPropertyChanged(); } } }
        // Job tab split screen: the program view and the 3D view side by side with a splitter, instead of
        // the bottom tab strip that switches between them. The left panel column stays; everything else on
        // the tab - the jog pad and the Feed/Spindle/Outline panel columns - gives up its space to the
        // split, since the point is to see the toolpath and the code at once. The right-edge flyouts are
        // unaffected: they belong to the main window, not to this tab.
        //
        // The Console tab goes with the tab strip, and loses nothing by it - the run strip's MDI button
        // already opens the real console window (MainWindow.OpenConsoleWindow), independently of the tab.
        //
        // Notifies, so the checkbox takes effect immediately rather than on restart.
        public bool ShowJobSplitView { get { return _showJobSplitView; } set { if (_showJobSplitView != value) { _showJobSplitView = value; OnPropertyChanged(); } } }
        // Classic run strip: strip the bottom bar back to what the original ioSender had for running a job -
        // the run buttons, Home/Unlock/Reset, State/Check, the block counter and an MDI entry box. Hides this
        // build's additions to the bar: the Jogging/Signals/Overrides columns, the DRO, the compact jog pad
        // and the coolant toggles.
        //
        // The MDI is the one thing that comes BACK rather than being hidden. The bar's "MDI" button (which
        // opens the console) is replaced by an inline entry box in classic mode - MDIControl in Bare mode,
        // the same control the side panels use, so it keeps its command history and Send button. That box
        // carries the Tag="MDI" its code-behind sets, which is what KeypressHandler.ProcessKeypress gates
        // jogging on, so arrow keys typed into it can never move the machine.
        //
        // NOT a general "classic UI" switch: it governs the run strip only. Tab bar and panel arrangement
        // are already data (Layout/TabsKeys, MainPanels/LeftPanels) and belong in a config overlay, not in
        // a code path. Notifies, so the checkbox takes effect immediately rather than on restart.
        public bool ClassicRunStrip { get { return _classicRunStrip; } set { if (_classicRunStrip != value) { _classicRunStrip = value; OnPropertyChanged(); } } }
        // The named screen arrangement this profile is currently tracking - see UiPresets. Empty means it
        // is tracking none, which the selector shows as "Custom"; that is a real preset name there, so an
        // unnamed arrangement is still written out before a switch replaces it.
        //
        // Deliberately NOT one of ConfigOverlay.UiLayoutCoreElements: a preset document must not carry the
        // name of the preset it was exported from, or applying someone else's arrangement would relabel
        // your own profile as theirs - and on a switch, the incoming Core merge would overwrite the very
        // field that records which preset was just switched to.
        public string ActivePreset { get { return _activePreset; } set { if (_activePreset != value) { _activePreset = value; OnPropertyChanged(); } } }
        // Let a Bluetooth camera shutter remote drive the machine from arm's length: answer a prompt, feed
        // hold a running job, resume or stop a held one - see RemoteActions for exactly what a press means
        // where. It began as "release a height-map hold" (hence the old HeightMapRemote name, renamed when
        // it stopped being about the height map) so the plate could be moved without walking back to the
        // keyboard sixteen times.
        //
        // Off by default and deliberately so: making it work at all needs a low-level keyboard hook (see
        // ShutterRemote), and nobody who has not asked for that should get it. Persisted because an
        // operator who owns such a remote owns it every session.
        public bool ShutterRemoteEnabled { get { return _shutterRemote; } set { if (_shutterRemote != value) { _shutterRemote = value; OnPropertyChanged(); } } }
        // The raw-input device path of the ONE remote that drives the machine, or empty for "any device".
        //
        // Without this, every volume key means what the remote's means - including the laptop's own, so
        // reaching up to turn the music down during a job holds the machine. A low-level hook cannot tell
        // devices apart (KBDLLHOOKSTRUCT carries no identity), so the path is learned from raw input; see
        // RemoteDevices for why that is possible at all and what had to be measured first.
        //
        // Captured by ticking ShutterRemoteEnabled, which arms a one-shot bind, and cleared by unticking -
        // so re-ticking rebinds. That is the whole binding UI, and it is deliberate: a remote is a thing
        // you have in your hand, and pressing its button is a better way to identify it than picking a
        // device path out of a list. It also survives the remote being replaced, which is the case the
        // operator actually hits ("the shop ate the first one").
        //
        // Empty is not a failure state: nothing is bound, so any device's volume keys act, exactly as
        // before this existed. Fail OPEN - a remote that cannot be identified must not stop working.
        public string ShutterRemoteDevice { get { return _shutterRemoteDevice; } set { if (_shutterRemoteDevice != value) { _shutterRemoteDevice = value ?? string.Empty; OnPropertyChanged(); } } }
        // The name Windows shows for the bound remote ("PICO V0.1:079B5C11FFF"), captured at bind time.
        // Stored rather than resolved on demand because it can only be read while the device is PRESENT,
        // and the settings page is most often opened when it is not. Cosmetic: empty just means the
        // status line falls back to the device path.
        public string ShutterRemoteName { get { return _shutterRemoteName; } set { if (_shutterRemoteName != value) { _shutterRemoteName = value ?? string.Empty; OnPropertyChanged(); } } }
        // Which of the remote's two buttons is the PRIMARY one - the one that says OK, Continue, Start.
        //
        // The buttons are not labelled up and down. On the operator's PICO the iOS button is the larger
        // one and sits on top, so it reads as "up" to a hand, while the key it actually sends is VOLUME
        // DOWN. Asking anyone to know that is absurd, so the app learns it instead: the button pressed
        // during binding becomes the primary one, and this records whether that meant inverting.
        //
        // false = volume up is primary (the common case), true = the two are swapped.
        public bool ShutterRemoteSwapButtons { get { return _shutterRemoteSwap; } set { if (_shutterRemoteSwap != value) { _shutterRemoteSwap = value; OnPropertyChanged(); } } }

        // The HID report code of the PRIMARY button - the one held down when the remote was bound.
        //
        // Not a virtual key. Windows' translation of this remote's consumer usage into a keystroke turned
        // out to be intermittent (present one run, absent the next, and the keyboard hook saw it once all
        // day), so the report itself is the only dependable signal. On the operator's PICO the two
        // buttons report 0x10 and 0x20, with 0x00 for release. Zero means nothing has bound yet.
        public int ShutterRemotePrimaryCode { get { return _shutterRemotePrimaryCode; } set { if (_shutterRemotePrimaryCode != value) { _shutterRemotePrimaryCode = value; OnPropertyChanged(); } } }

        // ---- What the remote's buttons do, per machine state -----------------------------------------
        //
        // Five rows, each independently switchable, because a behaviour someone dislikes should be
        // turnable off rather than a reason to stop using the remote. The two rows that ANSWER SOMETHING
        // ALREADY ON SCREEN - a prompt, the height map's hold - are on/off only: there the button is
        // saying yes to a question, and what else it might mean is not an open question.
        //
        // The three that depend only on machine state are the operator's to assign, from
        // RemoteFunctions.Catalog. Defaults reproduce exactly what the remote did before these existed:
        // both buttons Feed Hold while running, Cycle Start / Stop while holding. Idle starts as Nothing
        // on both, because a pendant that does something the moment it is nudged on a bench is a trap.
        public bool RemoteOnPrompt { get { return _remoteOnPrompt; } set { if (_remoteOnPrompt != value) { _remoteOnPrompt = value; OnPropertyChanged(); } } }
        public bool RemoteOnHeightMap { get { return _remoteOnHeightMap; } set { if (_remoteOnHeightMap != value) { _remoteOnHeightMap = value; OnPropertyChanged(); } } }
        public bool RemoteOnRun { get { return _remoteOnRun; } set { if (_remoteOnRun != value) { _remoteOnRun = value; OnPropertyChanged(); } } }
        public bool RemoteOnHold { get { return _remoteOnHold; } set { if (_remoteOnHold != value) { _remoteOnHold = value; OnPropertyChanged(); } } }
        public bool RemoteOnIdle { get { return _remoteOnIdle; } set { if (_remoteOnIdle != value) { _remoteOnIdle = value; OnPropertyChanged(); } } }

        public string RemoteRunPrimary { get { return _remoteRunPrimary; } set { if (_remoteRunPrimary != value) { _remoteRunPrimary = value ?? "None"; OnPropertyChanged(); } } }
        public string RemoteRunSecondary { get { return _remoteRunSecondary; } set { if (_remoteRunSecondary != value) { _remoteRunSecondary = value ?? "None"; OnPropertyChanged(); } } }
        public string RemoteHoldPrimary { get { return _remoteHoldPrimary; } set { if (_remoteHoldPrimary != value) { _remoteHoldPrimary = value ?? "None"; OnPropertyChanged(); } } }
        public string RemoteHoldSecondary { get { return _remoteHoldSecondary; } set { if (_remoteHoldSecondary != value) { _remoteHoldSecondary = value ?? "None"; OnPropertyChanged(); } } }
        public string RemoteIdlePrimary { get { return _remoteIdlePrimary; } set { if (_remoteIdlePrimary != value) { _remoteIdlePrimary = value ?? "None"; OnPropertyChanged(); } } }
        public string RemoteIdleSecondary { get { return _remoteIdleSecondary; } set { if (_remoteIdleSecondary != value) { _remoteIdleSecondary = value ?? "None"; OnPropertyChanged(); } } }

        // ALARM. The state a crashed or soft-limited machine sits in, and the one where the operator most
        // wants a button rather than a mouse - hands are usually on the work, and the recovery is always
        // the same. Defaults to Reset and unlock on the primary, which is what anyone does next anyway and
        // which moves nothing: the machine is already stopped. That is why this row defaults to ACTING
        // where Idle defaults to Nothing.
        public bool RemoteOnAlarm { get { return _remoteOnAlarm; } set { if (_remoteOnAlarm != value) { _remoteOnAlarm = value; OnPropertyChanged(); } } }
        public string RemoteAlarmPrimary { get { return _remoteAlarmPrimary; } set { if (_remoteAlarmPrimary != value) { _remoteAlarmPrimary = value ?? "None"; OnPropertyChanged(); } } }
        public string RemoteAlarmSecondary { get { return _remoteAlarmSecondary; } set { if (_remoteAlarmSecondary != value) { _remoteAlarmSecondary = value ?? "None"; OnPropertyChanged(); } } }
        // Each of these holds one of three things: "None", a UiSounds catalogue id, or a full path to
        // the operator's own .wav - see UiSounds for why a custom pick does not get its own setting.
        // Null coalesces to "None" for the same reason the remote ones do: a half-written config must
        // read as silence, not as an unhandled null on a status report.
        public string SoundOnLimit { get { return _soundOnLimit; } set { if (_soundOnLimit != value) { _soundOnLimit = value ?? "None"; OnPropertyChanged(); } } }
        public string SoundOnProbe { get { return _soundOnProbe; } set { if (_soundOnProbe != value) { _soundOnProbe = value ?? "None"; OnPropertyChanged(); } } }
        public string SoundOnAlarm { get { return _soundOnAlarm; } set { if (_soundOnAlarm != value) { _soundOnAlarm = value ?? "None"; OnPropertyChanged(); } } }
        // Where the splitter sits, as the program view's share of the split (0..1). Persisted so a layout
        // the operator has dragged to suit their screen survives a restart, like every other placement here.
        public double JobSplitRatio { get { return _jobSplitRatio < 0.1d || _jobSplitRatio > 0.9d ? 0.5d : _jobSplitRatio; } set { _jobSplitRatio = value; } }
        public bool UseBuffering { get { return _useBuffering; } set { _useBuffering = value; OnPropertyChanged(); } }
        public bool KeepWindowSize { get { return _saveWindowSize; } set { if (_saveWindowSize != value) { _saveWindowSize = value; OnPropertyChanged(); } } }
        public double WindowWidth { get; set; } = 925;
        public double WindowHeight { get; set; } = 660;
        public double WindowLeft { get; set; } = double.NaN;   // NaN = never saved -> use the default placement
        public double WindowTop { get; set; } = double.NaN;
        public int OutlineFeedRate { get; set; } = 500;
        public int MaxBufferSize { get { return _maxBufferSize < 300 ? 300 : _maxBufferSize; } set { _maxBufferSize = value; OnPropertyChanged(); } }
        public string Editor { get; set; } = "notepad.exe";
        public bool KeepMdiFocus { get { return _keepMdiFocus; } set { _keepMdiFocus = value; OnPropertyChanged(); } }
        public bool FilterOkResponse { get { return _filterOkResponse; } set { _filterOkResponse = value; OnPropertyChanged(); } }
        public bool AutoCompress { get { return _autoCompress; } set { _autoCompress = value; OnPropertyChanged(); } }
        public bool SendComments { get { return _send_comments; } set { _send_comments = value; OnPropertyChanged(); } }
        public bool AddLineNumbers { get { return _addLinenumbers; } set { _addLinenumbers = value; OnPropertyChanged(); } }
        public bool ConsoleVerbose { get; set; } = false;
        public bool ConsoleFilterRT { get; set; } = false;
        public bool ConsoleShowRTAll { get; set; } = false;
        public bool ConsoleWindowOpen { get; set; } = false;
        // ConsoleShortcut / ConsoleShortcutEscMigrated were removed 2026-08-13 along with the "Toggle
        // console window" action - the run strip's MDI button is bindable now (ActionKeyBinder
        // "Program.Mdi"), which is the same destination by a route that does not need its own config key
        // or its own store. A saved profile may still carry both elements; XmlSerializer ignores elements
        // it has no property for, so they are harmless and disappear on the next save.
        // Point size for the console scrollback. Notifies so the console updates live.
        private double _consoleFontSize = 10d;
        public double ConsoleFontSize { get { return _consoleFontSize; } set { if (_consoleFontSize != value) { _consoleFontSize = Math.Max(6d, Math.Min(32d, value)); OnPropertyChanged(); } } }
        // Point size for the MDI input line, sized SEPARATELY from the scrollback above it (2026-08-13).
        // The scrollback is a log you skim; this is the line you type g-code into and have to read back before
        // pressing Enter, so it defaults to roughly double and has its own A-/A+ pair. Upper clamp is higher
        // than the scrollback's for the same reason.
        private double _consoleInputFontSize = 22d;
        public double ConsoleInputFontSize { get { return _consoleInputFontSize; } set { if (_consoleInputFontSize != value) { _consoleInputFontSize = Math.Max(8d, Math.Min(48d, value)); OnPropertyChanged(); } } }
        // Last machine picked in the Machine Setup Wizard ("Manufacturer|Product|Model"), restored next run.
        public string LastMachine { get; set; } = string.Empty;
        // One-shot "have they seen it" flag for the Feeds & Speeds tab's Intro sub-tab (FeedsAndSpeedsView) -
        // shown once ever per profile, then that tab defaults to Load / Import from then on.
        public bool FeedsAndSpeedsIntroShown { get; set; } = false;
        public double ConsoleWindowLeft { get; set; } = double.NaN;
        public double ConsoleWindowTop { get; set; } = double.NaN;
        public double ConsoleWindowWidth { get; set; } = double.NaN;
        public double ConsoleWindowHeight { get; set; } = double.NaN;
        // Status-message log window (MainWindow.ShowMessageLog). It pops itself whenever a message arrives
        // now that the message strip is gone - and dismisses itself again 10s later unless touched - so
        // where it lands matters more than for a window you open on purpose, and it lands there repeatedly.
        // NaN = never saved -> the default 700x440 centred on the owner.
        public double StatusWindowLeft { get; set; } = double.NaN;
        public double StatusWindowTop { get; set; } = double.NaN;
        public double StatusWindowWidth { get; set; } = double.NaN;
        public double StatusWindowHeight { get; set; } = double.NaN;
        // Keyboard shortcuts for switching main-page tabs and Settings sub-tabs, keyed by a stable tab id
        // (e.g. "Tab.Job", "Tab.Settings.Grbl"). Empty by default - no tab has a shortcut out of the box.
        // Edited in the Key Mappings editor; dispatched at the main-window level like the console shortcut.
        // Starts empty so the XmlSerializer's append-on-load (see MainPanels note above) can't duplicate.
        public List<TabShortcut> TabShortcuts { get; set; } = new List<TabShortcut>();

        // Reuses TabShortcut's {Id, Key} shape for UI-zoom keyboard shortcuts (Settings:App's UI scale) -
        // see ActionKeyBinder. Edited in Keyboard & Controller's "UI zoom" group like tab-switch shortcuts;
        // unlike those, these DO ship with defaults, seeded once by ActionKeyBinder.SeedDefaults() if a
        // given Id is entirely absent (an explicit Clear leaves an empty-Key row so the default isn't
        // silently reapplied on the next run).
        public List<TabShortcut> ActionShortcuts { get; set; } = new List<TabShortcut>();

        [XmlIgnore]
        public CommandIgnoreState[] CommandIgnoreStates { get { return (CommandIgnoreState[])Enum.GetValues(typeof(CommandIgnoreState)); } }
        public CommandIgnoreState IgnoreM6 { get { return _ignoreM6; } set { _ignoreM6 = value; OnPropertyChanged(); } }
        public CommandIgnoreState IgnoreM7 { get { return _ignoreM7; } set { _ignoreM7 = value; OnPropertyChanged(); } }
        public CommandIgnoreState IgnoreM8 { get { return _ignoreM8; } set { _ignoreM8 = value; OnPropertyChanged(); } }
        public CommandIgnoreState IgnoreG61G64 { get { return _ignoreG61G64; } set { _ignoreG61G64 = value; OnPropertyChanged(); } }
        public ObservableCollection<CNC.GCode.Macro> Macros { get; set; } = new ObservableCollection<CNC.GCode.Macro>();
        public int LastMacroId { get; set; } = -1;   // most recently run macro (any entry point); UI defaults to it
        public JogConfig Jog { get; set; } = new JogConfig();
        public JogUIConfig JogUiMetric { get; set; } = new JogUIConfig(new int[4] { 5, 100, 500, 1000 }, new double[4] { .01d, .1d, 1d, 10d });
        public JogUIConfig JogUiImperial { get; set; } = new JogUIConfig(new int[4] { 5, 10, 50, 100 }, new double[4] { .001d, .01d, .1d, 1d });

        // Configurable main page (ioSender XL), edited via the "Edit Main Page" dialog.
        // MainPanels: ordered component keys (MainPanelRegistry) filling the six main-page slots
        // (col-major, [0,1,2]=left, [3,4,5]=right).
        // FlyoutItems: ordered component keys (panels / offset codes / specials) shown as sidebar flyouts.
        // Anything in neither list is unassigned (shown nowhere). Applied on restart.
        // NOTE: persisted as a comma-joined list of component keys (the *Keys properties below), NOT as
        // List<string> directly. XmlSerializer APPENDS to a pre-initialized List<T> on load (defaults +
        // saved), which silently discarded the user's edits; a string property is replaced cleanly, and a
        // missing element still falls back to the initializer defaults for configs that predate the feature.
        // UIJogging FIRST and deliberately: the jog pad only hides its own Distance/Feed radio columns when a
        // UI Jogging panel is placed somewhere (see JogBaseControl.JogControl_Loaded). Without one the pad
        // renders those two radio stacks crowded against the arrows - which is what a fresh profile used to
        // look like, and is not the intended jog UI. The 2x4 grid panel is, so it ships placed.
        private List<string> _mainPanels = new List<string> { "UIJogging", "KeyboardJogging", "Goto", "Spindle", "Coolant", "WorkParameters", "Feed" };
        private List<string> _flyoutItems = new List<string> { "Macros", "MachinePosition" };
        // LeftPanels: ordered panel names filling the area left of the 3D view (default = the original DRO +
        // program-limits stack). Signals/Status stay fixed below it.
        private List<string> _leftPanels = new List<string> { "DRO", "ProgramLimits" };
        // Tabs: ordered ViewType names of the main TabControl tabs that should be shown, in display order.
        // Empty (the default) means "show all available tabs in their built-in order" - no reordering/hiding.
        private List<string> _tabs = new List<string>();
        // HiddenViews: component keys the user has deliberately placed NOWHERE - not on the tab bar, not in a
        // menu (Settings > Main Page > Top-level tabs). It has to be recorded explicitly, because "in no slot"
        // is also what a brand-new component looks like, and EnforceMenuPlacement puts THOSE into their
        // default menu so they can't go missing. Without this list, hiding a menu-defaulted view was
        // impossible - it came straight back on the next load.
        private List<string> _hiddenViews = new List<string>();
        // RecentFiles: full paths of recently loaded programs, MOST RECENT FIRST, capped at RecentFilesMax.
        // Asked for 2026-10-31. Global, not per machine profile - a g-code file is a file, and the operator
        // who keeps one machine would only find a per-profile list surprising.
        private List<string> _recentFiles = new List<string>();

        [XmlIgnore]
        public List<string> MainPanels { get { return _mainPanels; } set { _mainPanels = value ?? new List<string>(); } }
        [XmlIgnore]
        public List<string> HiddenViews { get { return _hiddenViews; } set { _hiddenViews = value ?? new List<string>(); } }
        [XmlIgnore]
        public List<string> RecentFiles { get { return _recentFiles; } set { _recentFiles = value ?? new List<string>(); } }
        [XmlIgnore]
        public List<string> Tabs { get { return _tabs; } set { _tabs = value ?? new List<string>(); } }
        [XmlIgnore]
        public List<string> FlyoutItems { get { return _flyoutItems; } set { _flyoutItems = value ?? new List<string>(); } }
        [XmlIgnore]
        public List<string> LeftPanels { get { return _leftPanels; } set { _leftPanels = value ?? new List<string>(); } }

        // A persisted, comma-joined list of component keys - see the NOTE above for why this is a string
        // property rather than List<string>.
        /// <summary>How many entries the Recent Files menu keeps.</summary>
        public const int RecentFilesMax = 10;

        /// <summary>
        /// Recent files, persisted. Same joined-string shape as the panel lists above and for the same
        /// reason - XmlSerializer APPENDS to a pre-initialized List&lt;T&gt;, so a List property would grow
        /// on every load.
        /// </summary>
        /// <remarks>
        /// Separated by '|', NOT the comma the panel-key lists use: these are file paths, and a comma is
        /// perfectly legal in a Windows path while '|' is not. A comma separator would split one path into
        /// two bogus entries the first time somebody loaded "parts, final.nc".
        /// </remarks>
        public string RecentFilesList
        {
            get { return string.Join("|", _recentFiles); }
            set
            {
                _recentFiles = string.IsNullOrEmpty(value)
                    ? new List<string>()
                    : new List<string>(value.Split('|')).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            }
        }

        /// <summary>
        /// Put <paramref name="path"/> at the top of the recent list, removing any earlier appearance of it
        /// so the list holds each file once, and trimming to <see cref="RecentFilesMax"/>.
        /// </summary>
        public void AddRecentFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            // Case-insensitive, because Windows paths are - without this, loading the same file from a
            // differently-cased path (a drag-drop versus a typed path) would list it twice.
            _recentFiles.RemoveAll(p => string.Equals(p, path, System.StringComparison.OrdinalIgnoreCase));
            _recentFiles.Insert(0, path);
            while (_recentFiles.Count > RecentFilesMax)
                _recentFiles.RemoveAt(_recentFiles.Count - 1);
        }

        public string MainPanelsKeys
        {
            get { return string.Join(",", _mainPanels); }
            set { _mainPanels = string.IsNullOrEmpty(value) ? new List<string>() : new List<string>(value.Split(',')); }
        }
        public string FlyoutItemsKeys
        {
            get { return string.Join(",", _flyoutItems); }
            set { _flyoutItems = string.IsNullOrEmpty(value) ? new List<string>() : new List<string>(value.Split(',')); }
        }
        public string LeftPanelsKeys
        {
            get { return string.Join(",", _leftPanels); }
            set { _leftPanels = string.IsNullOrEmpty(value) ? new List<string>() : new List<string>(value.Split(',')); }
        }
        public string TabsKeys
        {
            get { return string.Join(",", _tabs); }
            set { _tabs = string.IsNullOrEmpty(value) ? new List<string>() : new List<string>(value.Split(',')); }
        }
        public string HiddenViewsKeys
        {
            get { return string.Join(",", _hiddenViews); }
            set { _hiddenViews = string.IsNullOrEmpty(value) ? new List<string>() : new List<string>(value.Split(',')); }
        }

        // One-shot: the Height Map tab was introduced after tab layouts started persisting, so an existing
        // saved layout/tab-order won't include it and would filter it out. Injected once on load (then the
        // user can hide it like any tab). See AppConfig load.
        public bool HeightMapTabMigrated { get; set; } = false;

        // One-shot: Load Stock was renamed "Start Job" and made the first tab (before Job). An existing saved
        // layout/tab-order pins its old position, so move it to the front once on load (the user can reorder
        // afterwards like any tab). See AppConfig load.
        public bool StartJobTabFirstMigrated { get; set; } = false;

        // Names of flyouts the user has pinned; reopened (pinned) on next launch. (Empty default -> append is harmless.)
        public List<string> PinnedFlyouts { get; set; } = new List<string>();
        // Macro.Id of up to 4 macros pinned to the quick-access shortlist shown by the Macros main-page panel
        // (MacroPinnedListControl) - index 0 is the top slot. Newly pinned macros go in slot 0, pushing the
        // rest down; whatever falls off slot 3 loses its pinned status.
        public List<int> PinnedMacros { get; set; } = new List<int>();
        // Settings:App autosave on tab-leave / close (opt-in); PromptOnSave shows a confirm/discard list of changes.
        public bool AutoSaveSettings { get { return _autoSaveSettings; } set { _autoSaveSettings = value; OnPropertyChanged(); } }
        public bool PromptOnSave { get { return _promptOnSave; } set { _promptOnSave = value; OnPropertyChanged(); } }
        // Grbl (controller $) settings autosave on leaving the Grbl tab (opt-in, default off - $ writes go to
        // hardware). When off, leaving the tab with unsaved changes still prompts "save now?" (legacy behavior).
        public bool AutoSaveGrblSettings { get { return _autoSaveGrblSettings; } set { _autoSaveGrblSettings = value; OnPropertyChanged(); } }
        public bool PromptOnGrblSave { get { return _promptOnGrblSave; } set { _promptOnGrblSave = value; OnPropertyChanged(); } }
        // Odd Jobs Work Order autosave on leaving that tab (opt-in, default off - preserves the legacy
        // unconditional "save before leaving?" prompt). When on, PromptBeforeAutoSaveWorkOrder decides whether
        // that save happens silently or still asks first - see WorkOrderView.SaveBeforeLeaving.
        public bool AutoSaveWorkOrderOnExit { get { return _autoSaveWorkOrderOnExit; } set { _autoSaveWorkOrderOnExit = value; OnPropertyChanged(); } }
        public bool PromptBeforeAutoSaveWorkOrder { get { return _promptBeforeAutoSaveWorkOrder; } set { _promptBeforeAutoSaveWorkOrder = value; OnPropertyChanged(); } }
        // Read by WorkOrderCompiler (Climb/Conventional's CW/CCW orbit math) and SpindleControl (hides
        // whichever of CW/CCW the machine can't actually run) - see SpindleDirectionCapability's own comment.
        public SpindleDirectionCapability SpindleDirectionCapability { get { return _spindleDirectionCapability; } set { _spindleDirectionCapability = value; OnPropertyChanged(); } }

        public LatheConfig Lathe { get; set; } = new LatheConfig();
        public CameraConfig Camera { get; set; } = new CameraConfig();
        public GCodeViewerConfig GCodeViewer { get; set; } = new GCodeViewerConfig();
        public CarveViewConfig CarveView { get; set; } = new CarveViewConfig();
        public ProbeConfig Probing { get; set; } = new ProbeConfig();
    }

    public class AppConfig : ViewModelBase
    {
        private string configfile = null;
        private bool? MPGactive = null;
        private Config _base = null;

        // Startup connection parameters parsed from the command line by LoadConfig(), consumed later
        // by OpenConnection() (the two are split so config loads synchronously before controls load,
        // while the connection is deferred so the window paints first).
        private bool _selectPort = false;
        private bool _forgetNetwork = false;   // -forgetnetwork: force the startup connect dialog, ignore the saved target
        private bool _useSimulator = false;    // -simulator: connect to the bundled simulator, launching it first if needed
        private int? _useSimulatorPort = null; // optional explicit port from "-simulator <port>"; null = use saved/default (23)
        private string _startupPort = string.Empty, _startupBaud = string.Empty;

        public string FileName { get; private set; }

        private static readonly Lazy<AppConfig> settings = new Lazy<AppConfig>(() => new AppConfig());

        // Set when a load migrated the on-disk format (legacy <Config> v1 -> sectioned <AppConfig> v2)
        // or imported a legacy standalone file, so LoadConfig persists the converted form immediately.
        private bool _migratedFormat = false;

        // One-line-per-section summary of anything ConfigStore had to discard on the last load (see
        // ConfigStore.LoadWarnings) - null/empty on a clean load. Static + public so the shell can check
        // it once after startup and show the operator a one-time notice; always also written to
        // ConsoleLog regardless of whether anything shows it.
        public static List<string> LastLoadWarnings = null;

        // Full Config serializer for reading the legacy v1 (<Config>) file - nested objects included.
        private static readonly XmlSerializer legacySerializer = new XmlSerializer(typeof(Config));

        // Core-section serializer: the same Config type but with the carved-out nested objects omitted
        // (they are written/read as their own <section>s). Built once - constructing an XmlSerializer with
        // overrides generates a dynamic assembly each time, so it must be cached.
        private static readonly XmlSerializer coreSerializer = BuildCoreSerializer();

        private static XmlSerializer BuildCoreSerializer()
        {
            var ov = new XmlAttributeOverrides();
            var ignore = new XmlAttributes { XmlIgnore = true };
            foreach (var member in new[] { "Jog", "JogUiMetric", "JogUiImperial", "Lathe", "Camera", "GCodeViewer", "Probing" })
                ov.Add(typeof(Config), member, ignore);
            return new XmlSerializer(typeof(Config), ov);
        }

        private bool _sectionsRegistered = false;

        // Register the built-in config sections (Core first, so it rebuilds Base before the nested
        // sections assign into it). The nested sections delegate to Base.<X> so the AppConfig.Base.<X>
        // facade keeps returning the same instances after the carve-out.
        private void RegisterSections()
        {
            if (_sectionsRegistered)
                return;
            _sectionsRegistered = true;

            ConfigStore.Register(new XmlObjectSection<Config>("Core", () => Base, v => Base = v, coreSerializer));
            ConfigStore.Register(new XmlObjectSection<JogConfig>("Jog", () => Base.Jog, v => Base.Jog = v));
            ConfigStore.Register(new XmlObjectSection<JogUIConfig>("JogUiMetric", () => Base.JogUiMetric, v => Base.JogUiMetric = v));
            ConfigStore.Register(new XmlObjectSection<JogUIConfig>("JogUiImperial", () => Base.JogUiImperial, v => Base.JogUiImperial = v));
            ConfigStore.Register(new XmlObjectSection<LatheConfig>("Lathe", () => Base.Lathe, v => Base.Lathe = v));
            ConfigStore.Register(new XmlObjectSection<CameraConfig>("Camera", () => Base.Camera, v => Base.Camera = v));
            ConfigStore.Register(new XmlObjectSection<GCodeViewerConfig>("GCodeViewer", () => Base.GCodeViewer, v => Base.GCodeViewer = v));
            ConfigStore.Register(new XmlObjectSection<ProbeConfig>("Probing", () => Base.Probing, v => Base.Probing = v));

            // Feature data formerly kept in standalone .xml files next to App.config, folded in as sections via
            // RegisterFolded (registers the section + one-time legacy importer + tracks the file for deletion after
            // the migrated save). See DeleteFoldedInFiles / ConfigStore for the mechanism.
            RegisterFolded<ProbeDefinitionList>("Probes",
                () => ProbeDefinitions.Export(), v => ProbeDefinitions.SetItems(v), "ProbeDefinitions.xml");

            // Game-controller button map (was ControllerMap.xml). CNC.Core can't see the config store, so it keeps
            // ControllerMapper.SectionConfig in sync and calls PersistHook to save; we wire that hook here.
            RegisterFolded<ControllerMapFile>("Controller",
                () => ControllerMapper.SectionConfig, v => ControllerMapper.SectionConfig = v, "ControllerMap.xml");
            ControllerMapper.PersistHook = () => Save();

            // Keyboard key mappings (was KeyMap0.xml) - legacy file uses a custom XML root, so a custom importer.
            RegisterFolded<List<KeypressHandler.KeypressHandlerFn>>("KeyMap",
                () => KeypressHandler.SectionConfig, v => KeypressHandler.SectionConfig = v, "KeyMap0.xml", () => KeypressHandler.ReadLegacyFile());
            KeypressHandler.PersistHook = () => Save();

            // Imported keypads: their keys, names and assignments.
            ConfigStore.Register(new XmlObjectSection<List<Keypad>>("Keypads", () => Keypads.Items, v => Keypads.Items = v));

            // Tool/wizard parameter blobs (were their own .xml files). These live in CNC.Controls so they save
            // via AppConfig directly; each keeps a static holder the section reads.
            // The "SurfaceSpoilboard" section is gone with its wizard (2026-08-02, replaced by the Work Order
            // Surface toolpath, which persists inside the work order itself). An existing App.config may still
            // carry the section; ConfigStore loads sections independently, so an unclaimed one is simply
            // ignored rather than failing the load.
            RegisterFolded<AutoSquareParams>("AutoSquare",
                () => AutoSquareWizard.SectionConfig, v => AutoSquareWizard.SectionConfig = v, "AutoSquare.xml");
            // Squareness measured by probing a reference square instead of drilling/pinning an L - the second
            // Squareness tab, 2026-09-16. Separate section rather than shared with "AutoSquare": the two tabs
            // hold genuinely different things (a square's arm lengths and thickness vs a drill pattern's bit,
            // depth, peck and feeds), and only the ganged-axis pick is common. No legacy standalone file, so
            // ImportLegacy is always a no-op here and the section starts with its own defaults.
            RegisterFolded<AutoSquareProbeParams>("AutoSquareProbe",
                () => AutoSquareProbeWizard.SectionConfig, v => AutoSquareProbeWizard.SectionConfig = v, "AutoSquareProbe.xml");
            // No legacy standalone file (new section) - "StepperCalProbe.xml" never exists, so ImportLegacy is
            // always a no-op and the section just starts with StepperCalProbeParams' own defaults.
            RegisterFolded<StepperCalProbeParams>("StepperCalProbe",
                () => StepperCalibrationProbeWizard.SectionConfig, v => StepperCalibrationProbeWizard.SectionConfig = v, "StepperCalProbe.xml");
            // Restored 2026-09-13 with the scratch wizard itself (retired 2026-08-02 in d93286ca, when the
            // probe method was briefly the only one kept). The probe method needs a 3D probe AND a located
            // Corner Fence AND a reference block of known size; this one needs a V-bit and calipers, which is
            // the whole reason it is back - a machine with no 3D probe defined had no way to calibrate at all.
            // "StepperCalScratch.xml" is the pre-folding standalone file, so ImportLegacy is a real path here
            // (unlike StepperCalProbe's) for a profile that predates section folding.
            RegisterFolded<ScratchParams>("StepperCalScratch",
                () => StepperCalibrationScratchWizard.SectionConfig, v => StepperCalibrationScratchWizard.SectionConfig = v, "StepperCalScratch.xml");
            // Maintenance runs (grease spread / stress test), Calibration's fifth tab (2026-12-01). New
            // section - "Maintenance.xml" never existed as a standalone file, so ImportLegacy is a no-op.
            RegisterFolded<MaintenanceParams>("Maintenance",
                () => MaintenanceView.SectionConfig, v => MaintenanceView.SectionConfig = v, "Maintenance.xml");
            // Shared by both StartJobView instances now - the real Start Job tab and Odd Jobs' "Setup" sub-tab
            // (job-flow unification, 2026-07-31 - see StartJobConfig's own comment). Used to be two
            // independent sections; the second ("OddJobsSetup") is retired outright, no migration - Setup was
            // never meant to be duplicated per program source in the first place.
            RegisterFolded<StartJobSettings>("StartJob",
                () => StartJobConfig.Section, v => StartJobConfig.Section = v, "StartJob.xml");
            // Brand-new section (2026-08-01), no legacy standalone file - same "never exists" idiom as
            // StepperCalProbe's own registration above. Registered BEFORE OddJobsWorkOrder deliberately -
            // ConfigStore.ReadDocument processes sections in REGISTRATION order, and OddJobsWorkOrder's own
            // load-side ReconcileToolIds (below) needs CustomTools.SectionConfig already populated (built-ins
            // merged in) to look tools up against - MergeFactoryDefaultTools runs synchronously in THIS
            // section's own set callback, so it's guaranteed done before OddJobsWorkOrder's runs next.
            RegisterFolded<CustomToolList>("CustomTools",
                () => CustomTools.SectionConfig,
                v => { CustomTools.SectionConfig = v; if (MergeFactoryDefaultTools()) _migratedFormat = true; },
                "CustomTools.xml");
            // The composed work order (jobs -> operations) that replaced the five fixed job wizards, plus the
            // per-(tool, diameter, material) feeds/speeds the operator dialed in themselves. SyncToolNames
            // runs on every save (get side effect - Write() reads through this getter) so each operation's
            // ToolName snapshot is always current; ReconcileToolIds runs once on load (set side effect,
            // BEFORE the section is exposed to the rest of the app) to repair/invalidate a Tool Id that no
            // longer means what it did when saved - see both methods' own comments (WorkOrderModel.cs).
            RegisterFolded<WorkOrder>("OddJobsWorkOrder",
                () => { WorkOrderView.SectionConfig?.SyncToolNames(); return WorkOrderView.SectionConfig; },
                v => { if (v != null && v.ReconcileToolIds()) _migratedFormat = true; WorkOrderView.SectionConfig = v; },
                "OddJobsWorkOrder.xml");
            RegisterFolded<ToolMemoryList>("OddJobsToolMemory",
                () => OddJobsToolMemory.SectionConfig, v => OddJobsToolMemory.SectionConfig = v, "OddJobsToolMemory.xml");

            // Hierarchical layout tree (Phase 2b). Registered after Core so its migration importer can
            // read Base.Tabs when the section is absent (first run on a build that has it).
            layoutSection = new LayoutSection(() => LayoutMigration.FromFlat(Base?.Tabs));
            ConfigStore.Register(layoutSection);

            // Drag-reorder order for the sub-tab strips that have no other order authority (Probing/Settings).
            ConfigStore.Register(new OwnedSection<TabOrderConfig>("TabOrder"));

            // Jog panel selection, migrated off Properties.Settings/user.config (see UiState.cs).
            ConfigStore.Register(new OwnedSection<UiState>("UiState", UiState.ImportLegacy));

            // SVG-to-laser dialog values. Power and feed for a material are found by burning test strips;
            // before this they were rebuilt from the field initializers on every single import, because
            // GCode.LoadViaConverter constructs the converter fresh each time.
            ConfigStore.Register(new OwnedSection<SvgLaserSettings>("SvgLaser"));

            // How much of the table is actually spoilboard. Kept apart from the travel limits on purpose -
            // the gantry can reach past the board to the toolsetter and must keep being allowed to.
            ConfigStore.Register(new OwnedSection<WorkSurface>("WorkSurface"));

            // Height Map tab choices - notably which area the grid covers, which decides whether the run
            // sets the work origin from the table or trusts one that is already there.
            ConfigStore.Register(new OwnedSection<HeightMapConfig>("HeightMap"));

            // Workholding fixture library (Machine Setup: Fixture definitions; selected by Start Job) -
            // replaces the retired G28 named-position combo. Needs the ObservableCollection-mirror callback
            // (for the wizard's DataGrid), so it registers via XmlObjectSection directly rather than
            // OwnedSection. Starts empty - no prepopulation (a fixture is inherently per-machine/physical).
            ConfigStore.Register(new XmlObjectSection<FixtureList>("Fixtures",
                () => Fixtures.Export(), v => Fixtures.SetItems(v)));
        }

        // The current main-window layout tree (Phase 2b). Always EnsureEssentials-repaired (safe to consume).
        private LayoutSection layoutSection;
        public LayoutNode Layout { get { return layoutSection?.Root; } }

        // Show/hide a top-level tab component in the persisted layout, so a config toggle (e.g. the App > Main
        // "Lathe mode" checkbox) can add/remove a tab that only appears after a restart. Mirrors the HeightMap
        // injection below: updates BOTH the layout tree (the post-restart authority BuildTabs reads) AND the
        // legacy flat Config.Tabs list when the user has a customised order. When adding, insert after
        // afterComponent (or append). Safe to call repeatedly (idempotent).
        public void SetTabPresent(string component, bool present, string afterComponent = null)
        {
            var tabsSlot = layoutSection?.Root?.Slot(LayoutKeys.SlotTabs);

            if (present)
            {
                if (tabsSlot != null && tabsSlot.Items.FindIndex(n => n.Component == component) < 0)
                {
                    int after = afterComponent == null ? -1 : tabsSlot.Items.FindIndex(n => n.Component == afterComponent);
                    tabsSlot.Items.Insert(after >= 0 ? after + 1 : tabsSlot.Items.Count, new LayoutNode(component));
                }
                if (Base != null && Base.Tabs.Count > 0 && !Base.Tabs.Contains(component))
                {
                    int after = afterComponent == null ? -1 : Base.Tabs.FindIndex(t => t == afterComponent);
                    Base.Tabs.Insert(after >= 0 ? after + 1 : Base.Tabs.Count, component);
                }
            }
            else
            {
                tabsSlot?.Items.RemoveAll(n => n.Component == component);
                if (Base != null && Base.Tabs.Count > 0)
                    Base.Tabs.Remove(component);
            }

            Save();
        }

        // Persist a drag-reorder of the top-level tab bar. presentOrder is the new left-to-right order of the
        // tabs currently on screen (component keys). Updates BOTH the layout tree's "tabs" slot (the post-restart
        // authority BuildTabs reads) AND the legacy flat Config.Tabs, matching what "Edit Main Page" writes, so
        // the drag order and the editor never disagree. Tabs absent from screen (capability-hidden, e.g. Lathe)
        // keep their stored slots - only the on-screen tabs are reordered among themselves.
        public void ReorderTopLevelTabs(IEnumerable<string> presentOrder)
        {
            var order = presentOrder.ToList();
            var tabsSlot = layoutSection?.Root?.Slot(LayoutKeys.SlotTabs);
            if (tabsSlot != null)
                ApplyOrder(tabsSlot.Items, n => n.Component, order);
            if (Base?.Tabs != null && Base.Tabs.Count > 0)
                ApplyOrder(Base.Tabs, s => s, order);
            Save();
        }

        // Persist a drag-reorder of a nested container slot (e.g. the Tools sub-tabs, container "Tools" slot
        // "tools"). Same present-only semantics as ReorderTopLevelTabs; there is no legacy flat mirror for
        // nested slots, so only the tree is written.
        public void ReorderSlot(string containerComponent, string slotName, IEnumerable<string> presentOrder)
        {
            if (layoutSection?.Root == null)
                return;
            var node = LayoutTree.Flatten(layoutSection.Root).FirstOrDefault(n => n.Component == containerComponent);
            var slot = node?.Slot(slotName);
            if (slot == null)
                return;
            ApplyOrder(slot.Items, n => n.Component, presentOrder.ToList());
            Save();
        }

        // Reorder the present items of a list to match presentOrder, leaving every non-present item pinned to its
        // current slot. Each slot that currently holds a present item receives the next present item from the
        // requested order; unknown/hidden items are untouched.
        private static void ApplyOrder<T>(List<T> list, Func<T, string> keyOf, List<string> presentOrder)
        {
            var present = new HashSet<string>(presentOrder);
            var byKey = new Dictionary<string, T>();
            foreach (var item in list)
            {
                var k = keyOf(item);
                if (present.Contains(k) && !byKey.ContainsKey(k))
                    byKey[k] = item;
            }
            var q = new Queue<T>();
            foreach (var k in presentOrder)
                if (byKey.TryGetValue(k, out var item))
                    q.Enqueue(item);
            for (int i = 0; i < list.Count && q.Count > 0; i++)
                if (present.Contains(keyOf(list[i])))
                    list[i] = q.Dequeue();
        }

        // Standalone config files now folded into App.config as sections (populated below via RegisterFolded).
        // After a migrated load persists the merged config, these redundant files are deleted so only App.config
        // remains. Kept in registration order.
        private static readonly List<string> FoldedInFiles = new List<string>();

        // Lets a downstream project (one AppConfig can't reference, e.g. CNC Controls Lathe) register its own
        // ConfigStore section directly and still get the same "delete the legacy file after a migrated save"
        // cleanup as a RegisterFolded call made here. Call once, before LoadConfig() reads the document.
        public static void TrackFoldedInFile(string legacyFileName)
        {
            if (!FoldedInFiles.Contains(legacyFileName))
                FoldedInFiles.Add(legacyFileName);
        }

        // Register a section backed by a serializable DTO T, folded in from a legacy standalone file: get/set
        // expose the feature's holder for T, legacyFileName is the old file (imported once when the section is
        // absent, then deleted). A feature with a non-default XML root passes its own importer. This is the shared
        // "save/restore a config fragment" plumbing - each feature supplies only its DTO and how to read/write it.
        private void RegisterFolded<T>(string key, Func<T> get, Action<T> set, string legacyFileName, Func<T> importer = null) where T : class
        {
            ConfigStore.Register(new XmlObjectSection<T>(key, get, set, null, importer ?? (() => ReadLegacyXml<T>(legacyFileName))));
            if (!FoldedInFiles.Contains(legacyFileName))
                FoldedInFiles.Add(legacyFileName);
        }

        // Generic one-time importer: deserialize a legacy standalone XML file (default serializer / root) into T.
        private static T ReadLegacyXml<T>(string fileName) where T : class
        {
            try
            {
                string path = Path.Combine(CNC.Core.Resources.ConfigPath ?? string.Empty, fileName);
                if (!File.Exists(path))
                    return null;
                var xs = new XmlSerializer(typeof(T));
                using (var fs = File.OpenRead(path))
                    return (T)xs.Deserialize(fs);
            }
            catch { return null; }
        }

        private static void DeleteFoldedInFiles()
        {
            foreach (var name in FoldedInFiles)
            {
                try
                {
                    string p = Path.Combine(CNC.Core.Resources.ConfigPath ?? string.Empty, name);
                    if (File.Exists(p))
                        File.Delete(p);
                }
                catch { /* best-effort; a leftover file is harmless (the section supersedes it) */ }
            }
        }

        private AppConfig()
        {
            RegisterSections();
            SpindleLock.IsConfigured = () => _base != null && _base.BlockSpindle;
            JobRunner.GetToolChangeSetup = MacroProcessor.ToolChangeSetup;
            GrblViewModel.GetSavedTloReference = () => SavedTloReference;
        }

        /// <summary>
        /// The saved tool length reference if it can be used, else NaN. It is a machine Z, so a real one is
        /// negative. Not used on a simulator: its toolsetter stands at a height of its own.
        /// </summary>
        internal static double SavedTloReference
        {
            get
            {
                var config = settings.IsValueCreated ? settings.Value._base : null;
                return config != null && config.TloRefBaseline < 0d && !SpindleLock.OnSimulator ? config.TloRefBaseline : double.NaN;
            }
        }

        // Was raised off Properties.Settings.Default.PropertyChanged. Kept a no-op until the singleton
        // exists so a Config deserialized before/outside AppConfig cannot re-enter the Lazy initializer.
        internal static void NotifyColorModeChanged()
        {
            if (settings.IsValueCreated)
                settings.Value.OnPropertyChanged(nameof(ColorMode));
        }

        public static AppConfig Settings { get { return settings.Value; } }

        // Raised when tab-switch shortcuts are changed in the Key Mappings editor so the main window(s)
        // can re-read and re-register them without a restart.
        public static event System.Action TabShortcutsChanged;
        public static void NotifyTabShortcutsChanged() { TabShortcutsChanged?.Invoke(); }

        // Base.Theme IS the colour mode - Settings.Default.ColorMode was only ever a mirror of it.
        public static string ColorMode { get { return Settings.Base?.Theme ?? "Standard"; } }

        public Config Base
        {
            get { return _base; }
            private set
            {
                // LoadConfig() replaces this with a freshly-deserialized Config AFTER
                // MainWindow's InitializeComponent() has already established any XAML
                // bindings on Path=Base.<prop> (e.g. the UI-scale LayoutTransform) - those
                // bindings only re-evaluate if "Base" itself raises PropertyChanged.
                _base = value;
                OnPropertyChanged();
            }
        }

        public ObservableCollection<CNC.GCode.Macro> Macros { get { return Base == null ? null : Base.Macros; } }
        public int LastMacroId { get { return Base == null ? -1 : Base.LastMacroId; } }
        public JogConfig Jog { get { return Base == null ? null : Base.Jog; } }
        public JogUIConfig JogUiMetric { get { return Base == null ? null : Base.JogUiMetric; } }
        public JogUIConfig JogUiImperial { get { return Base == null ? null : Base.JogUiImperial; } }

        public CameraConfig Camera { get { return Base == null ? null : Base.Camera; } }
        public LatheConfig Lathe { get { return Base == null ? null : Base.Lathe; } }
        public GCodeViewerConfig GCodeViewer { get { return Base == null ? null : Base.GCodeViewer; } }
        public CarveViewConfig CarveView { get { return Base == null ? null : Base.CarveView; } }
        public ProbeConfig Probing { get { return Base == null ? null : Base.Probing; } }

        public bool Save(string filename)
        {
            bool ok = false;

            if (Base == null)
                Base = new Config();

            // Compose Core + the carved-out sections (plus any sections from features not in this
            // build, preserved verbatim) into the single sectioned App.config document.
            XDocument doc = ConfigStore.WriteDocument();
            string tmp = filename + ".tmp";

            try
            {
                // Write atomically: serialize to a sibling temp file, then swap it into place. Writing
                // straight to the live file with FileMode.Create truncates it to zero the instant it
                // opens, so an interrupted serialize, a killed process, or a OneDrive sync lock mid-write
                // leaves a 0-byte config - which is exactly how the real config got destroyed. With this,
                // the live file is only ever replaced by a fully-written one.
                using (FileStream fsout = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    doc.Save(fsout);   // any failure throws here, before the swap - live file untouched

                if (File.Exists(filename))
                {
                    // Swap in the new file. Recovery from a bad save is handled by the startup-time
                    // Backups\<datetime>_App.config snapshot (see BackupStartupSnapshot), not a rolling .bak.
                    try { File.Replace(tmp, filename, null); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // Fallback where Replace is unsupported (some sync placeholders).
                        File.Copy(tmp, filename, true);
                        File.Delete(tmp);
                    }
                }
                else
                    File.Move(tmp, filename);    // first save - nothing to replace

                configfile = filename;
                ok = true;
            }
            catch (Exception e)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* leave the temp for inspection */ }
                AppDialogs.Show(e.Message, "ioSender", MessageBoxButton.OK, MessageBoxImage.Exclamation);
            }

            return ok;
        }

        public bool Save()
        {
            Camera.IsDirty = false;
            return configfile != null && Save(configfile);
        }

        // Record the most recently run macro (from any entry point) and persist it, so the UI can
        // default to it. No-op (and no save) if unchanged.
        public void RecordMacroRun(int id)
        {
            if (Base != null && Base.LastMacroId != id)
            {
                Base.LastMacroId = id;
                Save();
            }
        }

        #region Config overlays (layer a config fragment onto this profile)

        // See ConfigOverlay.cs for the format and why it exists. The three file names below all live in
        // the per-user config folder alongside App.config.
        //
        // Applying is STAGED, never done to the live file: dozens of call sites throughout the app call
        // AppConfig.Settings.Save() at will, so anything written to App.config while the app is running is
        // liable to be overwritten by the in-memory state moments later. Instead "Apply" drops the fragment
        // next to the config and restarts; the merge happens in TryLoad below, at the one point where the
        // document on disk is authoritative and nothing has read it yet. That also makes the command-line
        // -overlay flag and the menu command literally the same code path.

        private const string PendingOverlayName = "pending-overlay.ioconfig";
        private const string PendingRestoreName = "pending-restore.config";
        private const string PreOverlayBackupName = "pre-overlay-App.config";

        private static string ConfigDirFile(string name)
        {
            string dir = CNC.Core.Resources.ConfigPath;
            if (string.IsNullOrEmpty(dir))
                dir = AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(dir, name);
        }

        public static string PendingOverlayPath { get { return ConfigDirFile(PendingOverlayName); } }
        public static string PendingRestorePath { get { return ConfigDirFile(PendingRestoreName); } }

        // The profile as it was immediately before the last overlay was staged - what "Undo" restores.
        public static string PreOverlayBackupPath { get { return ConfigDirFile(PreOverlayBackupName); } }
        public static bool CanUndoOverlay { get { try { return File.Exists(PreOverlayBackupPath); } catch { return false; } } }

        // Overlay file to layer on the next load: the -overlay command-line argument (transient - applied
        // in memory, never written back) or a staged pending file (persistent - consumed and saved).
        private static string _overlayPath;
        private static bool _overlayPersist;

        // (The two statics that recorded what the last load applied are gone with the post-restart notice
        //  they fed - see MainWindow's note where that dialog used to be. What a load layered on is still
        //  recorded, in the debug log below, which is where a question about it is actually answered.)

        /// <summary>
        /// Stage <paramref name="sourceFile"/> to be layered onto this profile on the next launch, taking a
        /// pre-overlay backup of the current config first. Returns false (with nothing staged) if the file
        /// cannot be copied. The caller saves + restarts.
        /// </summary>
        public static bool StageOverlay(string sourceFile)
        {
            try
            {
                if (!File.Exists(sourceFile))
                    return false;

                // Backup FIRST and from the live file - this is the copy Undo restores, so it has to be the
                // profile as it stands before the overlay, not after.
                if (File.Exists(CNC.Core.Resources.IniFile))
                    File.Copy(CNC.Core.Resources.IniFile, PreOverlayBackupPath, true);

                File.Copy(sourceFile, PendingOverlayPath, true);
                return true;
            }
            catch (Exception ex)
            {
                CNC.Core.DebugLog.Write("config", "StageOverlay failed - " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Stage the pre-overlay backup to be restored wholesale on the next launch (the Undo path). Same
        /// staging reason as above: the running instance must not write App.config.
        /// </summary>
        public static bool StageOverlayUndo()
        {
            try
            {
                if (!File.Exists(PreOverlayBackupPath))
                    return false;
                File.Copy(PreOverlayBackupPath, PendingRestorePath, true);
                return true;
            }
            catch (Exception ex)
            {
                CNC.Core.DebugLog.Write("config", "StageOverlayUndo failed - " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Stage a chosen App.config snapshot to be swapped in at the next startup, and report whether it
        /// was staged. The caller restarts; ConsumePendingRestore below does the swap before Load() runs.
        ///
        /// Staged rather than applied in place because the live config is READ ONCE at startup and held in
        /// memory: overwriting the file under a running session would be undone by the next Save, which
        /// would write the in-memory copy straight back over it. The restore has to happen before anything
        /// has loaded, and that means a restart.
        ///
        /// This is the same mechanism the overlay undo uses - one staging slot, consumed once.
        /// </summary>
        public static bool StageConfigRestore(string backupPath)
        {
            try
            {
                if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath))
                    return false;

                File.Copy(backupPath, PendingRestorePath, true);
                CNC.Core.DebugLog.Write("config", "config restore staged from " + Path.GetFileName(backupPath));
                return true;
            }
            catch (Exception ex)
            {
                CNC.Core.DebugLog.Write("config", "StageConfigRestore failed - " + ex.Message);
                return false;
            }
        }

        // Consume a staged restore: swap the backup over App.config before anything reads it. Runs at
        // startup, before Load(), so the restored file is simply the config this session loads.
        private static void ConsumePendingRestore()
        {
            try
            {
                if (!File.Exists(PendingRestorePath))
                    return;

                File.Copy(PendingRestorePath, CNC.Core.Resources.IniFile, true);
                File.Delete(PendingRestorePath);
                try { File.Delete(PreOverlayBackupPath); } catch { }   // consumed - one level of undo, not a stack
                try { File.Delete(PendingOverlayPath); } catch { }     // an unconsumed overlay must not re-apply
                CNC.Core.DebugLog.Write("config", "config restored from pre-overlay backup");
            }
            catch (Exception ex)
            {
                CNC.Core.DebugLog.Write("config", "ConsumePendingRestore failed - " + ex.Message);
            }
        }

        // Layer the pending/-overlay fragment onto the just-parsed config document. Returns true if the
        // document changed (the caller then flags a save so the merge becomes part of the profile).
        private bool ApplyPendingOverlay(XDocument doc)
        {
            if (string.IsNullOrEmpty(_overlayPath))
                return false;

            List<string> applied;
            string name = null;
            try
            {
                var overlay = XDocument.Load(_overlayPath);
                name = CNC.Core.ConfigOverlay.NameOf(overlay);
                applied = CNC.Core.ConfigOverlay.Apply(doc, overlay);
            }
            catch (Exception ex)
            {
                CNC.Core.DebugLog.Write("config", "overlay " + _overlayPath + " could not be read - " + ex.Message);
                applied = new List<string>();
            }

            CNC.Core.DebugLog.Write("config", string.Format("overlay {0}{1}: {2} section(s) applied [{3}]",
                                    Path.GetFileName(_overlayPath),
                                    string.IsNullOrWhiteSpace(name) ? "" : " (\"" + name + "\")",
                                    applied.Count, string.Join(", ", applied)));

            return applied.Count > 0;
        }

        // Delete a staged overlay only once the load it was layered into actually SUCCEEDED - consuming it
        // at merge time would throw it away if the parse then failed and Load() fell back to a backup copy.
        // Consumed even when it applied nothing: a fragment that does not match (wrong file, or a profile
        // still in the legacy v1 format) would otherwise be retried identically on every launch forever.
        private static void ConsumeStagedOverlay()
        {
            if (string.IsNullOrEmpty(_overlayPath) || !_overlayPersist)
                return;

            try { File.Delete(_overlayPath); } catch { }
            _overlayPath = null;
        }

        #endregion

        public bool Load(string filename)
        {
            // Try the live config first. If it is missing, 0 bytes, or otherwise unreadable - an
            // interrupted save or a sync truncation can leave it empty - fall back to the newest
            // Backups\<DayOfWeek>\App.config_<timestamp> startup snapshot (latest_App.config is a
            // hard-linked alias to it, checked first). Recovering the last good copy avoids losing
            // the user's settings AND the destructive "create new?" prompt that a false "invalid"
            // used to trigger.
            _migratedFormat = false;

            if (TryLoad(filename))
                return true;

            string newest = null;
            try
            {
                string latest = Path.Combine(Resources.BackupsFolder, "latest_App.config");
                newest = File.Exists(latest) ? latest
                    : RotatingFileStore.ExistingDayDirectories(Resources.BackupsFolder)
                        .SelectMany(d => Directory.GetFiles(d, "App.config_*"))
                        .OrderByDescending(f => f)
                        .FirstOrDefault();
            }
            catch { }

            if (newest != null && TryLoad(newest))
            {
                configfile = filename;                                  // keep writing to the real path
                try { File.Copy(newest, filename, true); } catch { /* leave the backup as the source of truth */ }
                return true;
            }

            return false;
        }

        // Snapshot the current live config to Backups\<DayOfWeek>\App.config_<timestamp>, once per
        // session (before any in-session edits), so Load() has a known-good fallback and the user has a
        // manual restore point. Folder placement, per-folder retention and the "latest_App.config" alias
        // are all handled by RotatingFileStore - the same scheme the debug/console/crash logs use.
        // Best-effort; failure must not block startup.
        public static void BackupStartupSnapshot(string filename)
        {
            try
            {
                if (!File.Exists(filename))
                    return;

                string dayDir = RotatingFileStore.PrepareDayDirectory(Resources.BackupsFolder, "App.config", retentionCount: 10);
                string path = Path.Combine(dayDir, "App.config_" + RotatingFileStore.Stamp() + ".config");
                File.Copy(filename, path, true);

                RotatingFileStore.UpdateLatestLink(Resources.BackupsFolder, "latest_App.config", path);
            }
            catch { }
        }

        // Deserialize one config file into Base, tolerating a transient unreadable / 0-length state by
        // retrying briefly. Returns false (Base untouched) if the file is absent or never becomes parseable.
        private bool TryLoad(string filename)
        {
            if (!File.Exists(filename))
                return false;

            bool ok = false;

            // The file can be momentarily unreadable at startup - build output still flushing, sync/AV
            // holding it open, a previous instance closing, or a save still in flight - so retry a few
            // times before giving up rather than declaring a good config invalid on the first hiccup.
            for (int attempt = 0; attempt < 6 && !ok; attempt++)
            {
                try
                {
                    // A 0-length file is not a config, it is a save that was interrupted or not yet
                    // flushed. Don't hand it to the deserializer (it would just throw a vague error) -
                    // treat it as a transient and let Load() fall back to the backup if it persists.
                    if (new FileInfo(filename).Length == 0L)
                        throw new IOException("config file is empty");

                    XDocument doc;
                    using (StreamReader reader = new StreamReader(filename))
                        doc = XDocument.Load(reader);

                    if (ConfigStore.IsLegacy(doc))
                    {
                        // Legacy v1 (<Config>): deserialize the whole graph (nested objects included)
                        // into Base, then flag a migrate-save so it is rewritten as sectioned v2.
                        using (var r = doc.Root.CreateReader())
                            Base = (Config)legacySerializer.Deserialize(r);
                        // ReadDocument is bypassed on this path, so run section legacy-importers
                        // explicitly (e.g. build the Layout tree from the flat Config.Tabs).
                        ConfigStore.ImportLegacyForAbsentSections();
                        _migratedFormat = true;
                    }
                    else
                    {
                        // Layer any pending config overlay onto the document BEFORE it is read: the merge is
                        // pure XML (see ConfigOverlay), so every section - including keys this build does not
                        // own - is covered without the sections' owners knowing overlays exist. A persisted
                        // overlay flags a migrate-save so it becomes part of the profile rather than being
                        // re-applied from the fragment on every launch.
                        if (ApplyPendingOverlay(doc) && _overlayPersist)
                            _migratedFormat = true;

                        // v2 (<AppConfig>): the Core section rebuilds Base, the nested sections fill it
                        // in, unowned sections are preserved, and absent sections may import a legacy file.
                        ConfigStore.ReadDocument(doc);
                        if (Base == null)
                            Base = new Config();
                        if (ConfigStore.MigratedOnLoad)
                            _migratedFormat = true;
                        // Surface (don't silently swallow) any section ConfigStore had to skip - see
                        // ConfigStore.LoadWarnings' own comment. Logged unconditionally (cheap, durable);
                        // the shell shows a one-time startup notice too - see LastLoadWarnings.
                        if (ConfigStore.LoadWarnings.Count > 0)
                        {
                            LastLoadWarnings = new List<string>(ConfigStore.LoadWarnings);
                            foreach (var w in LastLoadWarnings)
                                CNC.Core.ConsoleLog.Write("[AppConfig] section discarded on load - " + w);
                        }
                    }
                    configfile = filename;

                    // Drop any session-only macros that leaked into the saved file. Iterate a COPY:
                    // removing from the live collection while enumerating it throws, which would have
                    // made a valid config look invalid (the very false-negative this guards against).
                    foreach (var macro in new List<CNC.GCode.Macro>(Base.Macros))
                        if (macro.IsSession)
                            Base.Macros.Remove(macro);

                    ApplyOneTimeFixups();

                    ConsumeStagedOverlay();

                    ok = true;
                }
                catch
                {
                    // Back off and retry; a genuinely malformed file fails every attempt and returns false.
                    if (attempt + 1 < 6)
                        Thread.Sleep(150);
                }
            }

            return ok;
        }

        /// <summary>
        /// 2026-08-03: the main bar was cut back to the views used while a job runs; the rest moved to
        /// the File/Tools menus, which are now layout slots of their own. A profile saved before that
        /// has every component in the "tabs" slot and no menu slots at all, so without this it would
        /// keep the old thirteen-tab bar and get empty menus.
        ///
        /// Runs ONCE per profile, detected by the menu slots being absent entirely. That matters: once
        /// a user has dragged something back onto the tabs in Settings > Main Page, this must never
        /// undo it - which is why the trigger is "no menu slots yet", not "component is in tabs".
        /// </summary>
        private void MigrateTopLevelComponentsToMenus()
        {
            var root = Layout;
            if (root == null || root.Slot(LayoutKeys.SlotTabs) == null)
                return;
            if (root.Slot(LayoutKeys.SlotMenuFile) != null || root.Slot(LayoutKeys.SlotMenuTools) != null)
                return;   // already migrated (or authored fresh) - leave the arrangement alone

            var tabs = root.Slot(LayoutKeys.SlotTabs);
            var toMenu = DefaultMenuPlacement;

            var fileItems = new List<LayoutNode>();
            var toolsItems = new List<LayoutNode>();

            // The retired Tools CONTAINER: promote whatever tools it still holds to Tools menu entries,
            // keeping the user's own ordering of them, then drop the wrapper node.
            var toolsNode = tabs.Items.FirstOrDefault(n => n.Component == LayoutKeys.Tools);
            if (toolsNode != null)
            {
                var inner = toolsNode.Slot(LayoutKeys.SlotTools);
                if (inner != null)
                    foreach (var t in inner.Items)
                        toolsItems.Add(new LayoutNode(t.Component));
                tabs.Items.Remove(toolsNode);
            }

            foreach (var node in tabs.Items.ToList())
            {
                string slot;
                if (!toMenu.TryGetValue(node.Component, out slot))
                    continue;
                (slot == LayoutKeys.SlotMenuFile ? fileItems : toolsItems).Add(node);
                tabs.Items.Remove(node);
            }

            // Work Order stays on the bar (user, 2026-08-03) - File > Load/New Work Order select the
            // tab rather than opening a window. Nothing to move.

            root.Slots.Add(new LayoutSlot(LayoutKeys.SlotMenuFile, fileItems.ToArray()));
            root.Slots.Add(new LayoutSlot(LayoutKeys.SlotMenuTools, toolsItems.ToArray()));

            // The retired Tools wrapper has no home in the new model - drop it from the legacy list too.
            // Everything else is handled by EnforceMenuPlacement, which runs right after this and also
            // covers profiles that were migrated before that invariant existed.
            if (Base?.Tabs != null)
                Base.Tabs.RemoveAll(t => t == LayoutKeys.Tools);
        }

        /// <summary>
        /// Keep the legacy flat tab list and the layout tree from contradicting each other. Runs every
        /// load and is idempotent - unlike the one-shot migration above, which cannot help a profile
        /// that has already been through it.
        ///
        /// Two invariants:
        ///  1. A component sitting in a menu slot must NOT be in Base.Tabs. TabOrder.Apply rebuilds the
        ///     tabs slot to contain exactly Base.Tabs' entries, so a leftover there puts the component
        ///     back on the bar at every launch - which is what kept Feeds and Speeds pinned to the tab
        ///     strip no matter how often it was removed in Edit Main Page.
        ///  2. A component that belongs in a menu by default, and is in neither the tabs slot nor a
        ///     menu slot, is unreachable - put it back in its default menu.
        ///
        /// Neither fights a deliberate choice: moving something back to the tabs in the editor puts it
        /// in the tabs slot, where invariant 1 doesn't apply and invariant 2 is satisfied.
        /// </summary>
        private void EnforceMenuPlacement()
        {
            var root = Layout;
            var fileSlot = root?.Slot(LayoutKeys.SlotMenuFile);
            var toolsSlot = root?.Slot(LayoutKeys.SlotMenuTools);
            if (fileSlot == null || toolsSlot == null)
                return;   // not migrated yet - MigrateTopLevelComponentsToMenus owns that case

            // Invariant 3: the Job view is never menu-hosted. It is not just a place to put things - it boots
            // the controller (Activate -> InitSystem -> $I, settings, parser state), owns the status poller and
            // hosts the run controls, and the call sites that drive it resolve it with getTab(ViewType.GRBL),
            // which returns null for a menu-hosted view. Menuing Job therefore cost you the connect handshake
            // silently. MainPageEditor.CanMenu stops it being chosen; this puts back a profile that chose it
            // under an earlier build. Runs BEFORE inMenus is computed so the tabs-list cleanup below doesn't
            // then strip the entry we just restored.
            var tabsSlot = root.Slot(LayoutKeys.SlotTabs);
            if (tabsSlot != null)
            {
                int demenued = fileSlot.Items.RemoveAll(n => n?.Component == LayoutKeys.Grbl)
                             + toolsSlot.Items.RemoveAll(n => n?.Component == LayoutKeys.Grbl);
                if (demenued > 0)
                {
                    if (tabsSlot.Items.FindIndex(n => n?.Component == LayoutKeys.Grbl) < 0)
                        tabsSlot.Items.Insert(0, new LayoutNode(LayoutKeys.Grbl));
                    // TabOrder.Apply rebuilds the tabs slot from this flat list whenever it is non-empty, so
                    // restoring only the tree would be undone on the very next load.
                    if (Base?.Tabs != null && Base.Tabs.Count > 0 && !Base.Tabs.Contains(LayoutKeys.Grbl))
                        Base.Tabs.Insert(0, LayoutKeys.Grbl);
                    _migratedFormat = true;   // persist the repair rather than redoing it every launch
                    CNC.Core.DebugLog.Write("config", "EnforceMenuPlacement: Job view moved back to the tab bar");
                }
            }

            var inMenus = new HashSet<string>(
                fileSlot.Items.Concat(toolsSlot.Items).Select(n => n.Component), StringComparer.Ordinal);

            if (Base?.Tabs != null && Base.Tabs.Count > 0)
                Base.Tabs.RemoveAll(t => inMenus.Contains(t));

            var hidden = new HashSet<string>(Base?.HiddenViews ?? new List<string>(), StringComparer.Ordinal);

            foreach (var kv in DefaultMenuPlacement)
            {
                if (LayoutTree.Contains(root, kv.Key))
                    continue;
                if (hidden.Contains(kv.Key))
                    continue;   // placed nowhere ON PURPOSE - invariant 2 must not undo a deliberate choice
                (kv.Value == LayoutKeys.SlotMenuFile ? fileSlot : toolsSlot).Items.Add(new LayoutNode(kv.Key));
            }
        }

        /// <summary>
        /// A component may appear at most ONCE across the three root slots - it is a placement, and a thing
        /// cannot be in two places. Keeps the first occurrence (so the user's own ordering of the real one
        /// survives) and drops the rest.
        ///
        /// Added 2026-08-03 after a retired fixup was found appending a duplicate Work Order tab on every
        /// launch (see the OddJobs note in ApplyOneTimeFixups). The generator is gone, but a profile that ran
        /// those builds carries the duplicates in its saved tree and would keep showing them for ever - this
        /// repairs it in place rather than making the user delete their config. Cheap and idempotent, so it
        /// stays as a standing invariant: a future placement bug gets cleaned up instead of accumulating.
        /// </summary>
        private void DeduplicateTopLevelPlacements()
        {
            var root = Layout;
            if (root == null)
                return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            int removed = 0;

            foreach (var slotName in LayoutKeys.RootSlots)
            {
                var slot = root.Slot(slotName);
                if (slot == null)
                    continue;
                removed += slot.Items.RemoveAll(n => n?.Component == null || !seen.Add(n.Component));
            }

            if (removed > 0)
            {
                _migratedFormat = true;   // persist the repair so it is done once, not re-done every launch
                CNC.Core.DebugLog.Write("config", string.Format(
                    "ApplyOneTimeFixups: dropped {0} duplicate top-level placement(s)", removed));
            }
        }

        // Where a component lives unless the user has moved it. Shared by the one-shot migration and the
        // every-load invariant above so the two can never disagree about a component's default home.
        private static readonly Dictionary<string, string> DefaultMenuPlacement =
            new Dictionary<string, string>(StringComparer.Ordinal) {
                { LayoutKeys.MachineSetup,   LayoutKeys.SlotMenuFile  },
                { LayoutKeys.Settings,       LayoutKeys.SlotMenuFile  },
                { LayoutKeys.SDCard,         LayoutKeys.SlotMenuTools },
                { LayoutKeys.FeedsAndSpeeds, LayoutKeys.SlotMenuTools },
                { LayoutKeys.Probing,        LayoutKeys.SlotMenuTools },
                { LayoutKeys.HeightMap,      LayoutKeys.SlotMenuTools },
                { LayoutKeys.LatheWizards,   LayoutKeys.SlotMenuTools },
                // New 2026-09-13. EnforceMenuPlacement adds anything in this map that the tree does not
                // already mention, so an EXISTING profile - which cannot know about a view that did not
                // exist when it was written - picks the Calibration entry up on its next load rather than
                // being left with no way to reach it at all.
                { LayoutKeys.Calibration,    LayoutKeys.SlotMenuTools },
                { LayoutKeys.ToolTable,      LayoutKeys.SlotMenuTools },
                { LayoutKeys.Trinamic,       LayoutKeys.SlotMenuTools },
                { LayoutKeys.PID,            LayoutKeys.SlotMenuTools },
            };

        // One-time config fixups: converting/invalidating already-persisted data after a code change
        // that changes what a saved value MEANS (not a permanent back-compat shim - the fixup runs every
        // load, but is written to be a no-op once every file in the wild has actually been through it,
        // and is meant to be deleted once that's confirmed). Normally empty - add a block here when a
        // change needs one, remove it again once testing on real saved App.config files is done.
        private void ApplyOneTimeFixups()
        {
            // 2026-07-29: SecretStore moved off the Windows registry to a portable file in the config
            // directory (CNC.Core is platform-free now). Adopt anything still in HKCU so an existing
            // user's API key survives. Guarded on "nothing stored yet", so it is a no-op from then on.
            LegacySecrets.MigrateAll();

            MigrateTopLevelComponentsToMenus();
            EnforceMenuPlacement();

            // 2026-08-03: keyboard shortcuts address TOP-LEVEL destinations only - the tab strip and the
            // menus (KeyMapEditor.TabTargets). Every second-level target was withdrawn, so drop any binding
            // saved against one: the dispatcher would still resolve several of them, and a key that fires
            // while being invisible in the editor is worse than one that is simply gone.
            //
            // "Tab.Tools" (the dissolved container tab) goes with them; its three CHILDREN do not - they are
            // top-level views now and keep their nested-looking ids, which is why this tests the specific
            // prefixes rather than "does the id contain two dots".
            //
            // An earlier version of this fixup, written the same morning, stripped only "Tab.Settings.*" and
            // "Tab.MachineSetup.*" while the editor still OFFERED those targets - so it silently deleted
            // bindings the user could still make. Whatever this list strips must stay out of TabTargets.
            string[] retiredPrefixes = { "Tab.Settings.", "Tab.MachineSetup.", "Tab.Probing.", "Tab.OddJobs.", "Tab.LatheWizard." };
            int deadShortcuts = Base?.TabShortcuts?.RemoveAll(
                t => t?.Id != null && (t.Id == "Tab.Tools" || retiredPrefixes.Any(p => t.Id.StartsWith(p, StringComparison.Ordinal)))) ?? 0;
            if (deadShortcuts > 0)
                CNC.Core.DebugLog.Write("config", string.Format(
                    "ApplyOneTimeFixups: removed {0} shortcut(s) for withdrawn second-level tab targets", deadShortcuts));

            // 2026-07-20 (later still): LayoutKeys.StepperCalProbe (new Tools sub-tab) was added to
            // DefaultLayout.Build(), but that only seeds a FRESH profile - an already-persisted Layout tree
            // (this app supports per-user tab reordering, so most real profiles have one) never gets a
            // newly-introduced component merged in on its own; LayoutTree.EnsureEssentials only guarantees
            // the top-level Essential tabs, not a leaf inside an existing slot. Also reorders the Tools slot
            // to the requested sequence (a one-time explicit preference, same mechanism as a correctness
            // fixup) - this supersedes/subsumes the earlier "just append if missing" version, since a full
            // reorder already guarantees the new tab exists too. The "tools" slot lives on the "Tools" CHILD
            // node, not the root - Root.Slot(SlotTools) always returned null (confirmed via diagnostics: the
            // root only has the top-level "tabs" slot) - ToolsView.BuildTools's own working code finds it the
            // same way this now does: flatten the tree, find the Tools component node, THEN read its slot.
            var toolsNode = LayoutTree.Flatten(layoutSection?.Root).FirstOrDefault(n => n.Component == LayoutKeys.Tools);
            var toolsSlot = toolsNode?.Slot(LayoutKeys.SlotTools);
            if (toolsSlot != null)
            {
                string[] desiredOrder = {
                    LayoutKeys.ToolTable, LayoutKeys.Trinamic, LayoutKeys.PID
                };
                var byKey = toolsSlot.Items.GroupBy(n => n.Component).ToDictionary(g => g.Key, g => g.First());
                var reordered = desiredOrder.Select(k => byKey.TryGetValue(k, out var n) ? n : new LayoutNode(k)).ToList();
                foreach (var n in toolsSlot.Items)   // future-proofing: keep anything unexpected, appended at the end
                    if (!desiredOrder.Contains(n.Component))
                        reordered.Add(n);
                if (!toolsSlot.Items.Select(n => n.Component).SequenceEqual(reordered.Select(n => n.Component)))
                    toolsSlot.Items = reordered;

                // Drop retired Tools components a persisted profile still carries (same RemoveAll pattern as
                // the Odd Jobs slot fixup below).
                //   2026-08-01: StepperCal / StepperScratch - the probe method replaced both.
                //   2026-08-02: StepperCalProbe + Squareness now live in Machine Setup's Calibration step and
                //               SurfaceSpoilboard is a Work Order toolpath kind. Without this, an existing
                //               profile keeps three dead nodes whose components no longer resolve, and
                //               BuildTools would silently render an empty strip for them.
                string[] retiredToolsComponents = {
                    LayoutKeys.StepperCal, LayoutKeys.StepperScratch,
                    LayoutKeys.StepperCalProbe, LayoutKeys.Squareness, LayoutKeys.SurfaceSpoilboard
                };
                toolsSlot.Items.RemoveAll(n => retiredToolsComponents.Contains(n.Component));
            }

            // 2026-07-24 (RETIRED 2026-08-03): this used to append LayoutKeys.FeedsAndSpeeds to the root
            // tabs slot AND to Base.Tabs whenever the tree didn't contain it, to get the then-new tab
            // onto already-persisted profiles. It ran on every load, so once the tabs/menu split made
            // placement the USER's choice it became a bug: removing Feeds and Speeds in Edit Main Page
            // put it straight back on the bar at the next launch, however many times you removed it.
            // MigrateTopLevelComponentsToMenus now seeds it into the Tools menu (including for profiles
            // that never had it), so nothing here needs to force it anywhere.
            var tabsSlot = layoutSection?.Root?.Slot(LayoutKeys.SlotTabs);

            // 2026-07-26 (RETIRED 2026-08-03): this appended LayoutKeys.OddJobs to the tabs slot whenever the
            // tree didn't contain one - the same "get a new tab onto existing profiles" idiom as the
            // FeedsAndSpeeds block above, and retired for a worse version of the same reason.
            //
            // Once OddJobs itself was retired, NOTHING ever put an OddJobs node in the tree, so the guard was
            // permanently true and this planted one on every single load - and the promotion fixup below then
            // found that fresh node and swapped it for a WorkOrder. Net result: one extra Work Order tab per
            // launch, for ever. Observed 2026-08-03 as three Work Order tabs on a config two launches old.
            //
            // The lesson generalises: an "add it if the tree lacks it" fixup for a component that nothing else
            // creates is not idempotent, it is a generator. Anything of this shape needs a persisted one-shot
            // flag (see HeightMapTabMigrated) or it must not exist.

            // 2026-07-26 (later still): LayoutKeys.OddJobs went from a leaf (the fixup just above, added
            // earlier this session before the tab had sub-tabs) to a container with its own "oddjobs" slot -
            // same SlotTools-merge story as StepperCalProbe above: an already-persisted OddJobs node (whether
            // from the fixup just above or a fresh leaf some other way) never picks up a newly-introduced slot
            // on its own.
            // 2026-07-28: the five fixed job wizards (SurfaceStock/DrillBore/Counterbore/Pocket/Contour) were
            // replaced by the single WorkOrder composer tab, so the slot is now Setup + WorkOrder. A profile
            // saved with the old leaves would keep rendering tabs whose components no longer exist (silently
            // skipped by BuildJobs, leaving stale entries in the tab-editor's list) - drop them and add the
            // new one.
            // 2026-07-31: Odd Jobs' own "Setup" sub-tab is retired too (job-flow unification - Setup is one
            // shared screen now, hosted on the Start Job tab, not duplicated per program source) - same
            // stale-entry problem, same fix: drop it from any profile that has it.
            var oddJobsNode = LayoutTree.Flatten(layoutSection?.Root).FirstOrDefault(n => n.Component == LayoutKeys.OddJobs);
            if (oddJobsNode != null)
            {
                var oddJobsSlot = oddJobsNode.Slot(LayoutKeys.SlotOddJobs);
                if (oddJobsSlot == null)
                {
                    oddJobsSlot = new LayoutSlot(LayoutKeys.SlotOddJobs);
                    oddJobsNode.Slots.Add(oddJobsSlot);
                }
                string[] retiredComponents = { "SurfaceStock", "DrillBore", "Counterbore", "Pocket", "Contour", LayoutKeys.OddJobsSetup };
                oddJobsSlot.Items.RemoveAll(n => retiredComponents.Contains(n.Component));
                if (!oddJobsSlot.Items.Any(n => n.Component == LayoutKeys.OddJobsWorkOrder))
                    oddJobsSlot.Items.Add(new LayoutNode(LayoutKeys.OddJobsWorkOrder));
            }

            // 2026-07-31 (same day, later still): the Odd Jobs container itself is retired now - Work Order
            // was its only remaining sub-tab (the fixup just above), so it's promoted to a bare top-level tab
            // instead of a tab-inside-a-tab. Swap OddJobs for WorkOrder at the SAME position in both the
            // tree's tabs slot and the legacy flat Base.Tabs list, rather than remove+append, so an operator's
            // existing tab ORDER doesn't jump just because the tab was renamed/promoted underneath them.
            //
            // SWAP ONLY. Both halves used to fall back to "...else append Work Order if it is missing", and
            // ApplyOneTimeFixups is not one-time - it runs on EVERY load, so those appends were generators.
            // The flat-list one was the live bug: move Work Order to the Tools menu and it leaves the tabs
            // slot, but it is then absent from Base.Tabs, so the append put it back there; TabOrder.Apply
            // rebuilds the tabs slot to be exactly that flat list, and DeduplicateTopLevelPlacements keeps
            // the first placement found - tabs is the first root slot - so the menu entry was dropped and
            // the tab reappeared. The setting looked like it simply did not work. Reported 2026-10-28.
            //
            // Nothing is lost by dropping the appends: a profile that has never heard of Work Order has it
            // in no slot at all, which is exactly what a brand-new component looks like, and
            // EnforceMenuPlacement already puts those into their default placement.
            if (tabsSlot != null)
            {
                int idx = tabsSlot.Items.FindIndex(n => n.Component == LayoutKeys.OddJobs);
                if (idx >= 0)
                    tabsSlot.Items[idx] = new LayoutNode(LayoutKeys.WorkOrder);
            }
            if (Base != null && Base.Tabs.Count > 0)
            {
                int idx = Base.Tabs.IndexOf(LayoutKeys.OddJobs);
                if (idx >= 0)
                    Base.Tabs[idx] = LayoutKeys.WorkOrder;
            }

            // 2026-07-24 (later still): FeedsAndSpeedsView's "have they seen the Intro tab" flag briefly
            // lived as a loose FeedsAndSpeedsIntroShown.txt marker file in the config folder before moving
            // into Config.FeedsAndSpeedsIntroShown (this file, above) - clean up that now-unused stray file
            // from any profile that ran during the brief window it existed.
            try
            {
                string staleMarker = Path.Combine(CNC.Core.Resources.ConfigPath ?? "", "FeedsAndSpeedsIntroShown.txt");
                if (File.Exists(staleMarker))
                    File.Delete(staleMarker);
            }
            catch { }

            // LAST, deliberately: several fixups above move or add top-level nodes, so this is the point at
            // which the tree is final and a stray duplicate can be cleaned up.
            DeduplicateTopLevelPlacements();
        }

        // 2026-08-02: the Work Order built-in tools moved from a hardcoded OddJobsTool enum into a seeded
        // CustomTools section (Id 0-13 - see Default-App.config's own comment on that section). A profile
        // whose CustomTools section already existed before this change (this box's own custom-tool testing
        // earlier the same session, or simply anyone who added a custom tool before upgrading to a build
        // with this merge) never gets the section-absent template fallback in ConfigStore.ReadDocument on
        // its own - called from the CustomTools registration's own set callback (RegisterSections) to merge
        // in whichever seeded Ids it's still missing, same "merge newly introduced defaults into an existing
        // list" idiom as the Layout-tree fixups in ApplyOneTimeFixups. Reads the SAME template payload the
        // absent-section path already falls back to, rather than duplicating the tool list here. Returns
        // whether anything was added (caller resaves to make it durable).
        private const int LastOriginalToolId = 13;

        private static bool MergeFactoryDefaultTools()
        {
            try
            {
                var payload = GetTemplateSectionPayload("CustomTools");
                if (payload == null)
                    return false;
                var template = (CustomToolList)new XmlSerializer(typeof(CustomToolList)).Deserialize(payload.CreateReader());
                if (template?.Entries == null)
                    return false;

                if (CustomTools.SectionConfig == null)
                    CustomTools.SectionConfig = new CustomToolList();
                var haveIds = new HashSet<int>(CustomTools.SectionConfig.Entries.Select(t => t.Id));
                bool added = false;
                foreach (var t in template.Entries)
                {
                    // Shipped after operators had tools of their own (the 30 and 60 degree V-bits), so the number
                    // may be somebody else's here: skip it if there is a V-bit of that angle, else take a free one.
                    if (t.Id > LastOriginalToolId)
                    {
                        if (CustomTools.SectionConfig.Entries.Any(o => o.Kind == t.Kind && Math.Abs(o.IncludedAngleDeg - t.IncludedAngleDeg) < 0.01d))
                            continue;
                        if (haveIds.Contains(t.Id))
                            t.Id = CustomTools.NextId();
                    }
                    if (haveIds.Add(t.Id))
                    {
                        CustomTools.SectionConfig.Entries.Add(t);
                        added = true;
                    }
                }
                return added;
            }
            catch { return false; }
        }

        public void Shutdown()
        {
            if (Camera.IsDirty)
                Save();
        }

        private bool isComPort(string port)
        {
            return !(port.ToLower().StartsWith("ws://") || char.IsDigit(port[0]));
        }

        private void setPort(string port, string baud)
        {
            if (isComPort(port) && port.IndexOf(':') == -1)
            {
                string prop = string.Format(":{0},N,8,1", string.IsNullOrEmpty(baud) ? "115200" : baud);
                string[] values = port.Split('!');
                if (isComPort(Base.PortParams))
                {
                    var props = Base.PortParams.Substring(Base.PortParams.IndexOf(':')).Split(',');
                    if(props.Length >= 4)
                        prop = string.Format(":{0},{1},{2},{3}", (string.IsNullOrEmpty(baud) ? props[0] : baud), props[1], props[2], props[3]);
                }
                port = values[0] + prop + (values.Length > 1 ? ",," + values[1] : "");
            }
            Base.PortParams = port;
        }

        // Combined load + open, kept for callers that connect synchronously at startup.
        public int SetupAndOpen(string appname, GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher)
        {
            int status = LoadConfig(appname);
            return status == 0 ? OpenConnection(appname, model, dispatcher) : status;
        }

        // Name of the read-only factory-default template shipped next to the exe (app folder).
        public const string DefaultTemplateName = "Default-App.config";

        // The factory-default Config, read once from the read-only Default-App.config template in the app folder
        // (Resources.Path). The settings panels' "Reset to Default" reads its values from here, so the shipped
        // template defines the defaults. Falls back to code defaults (new Config()) if it's missing/unreadable.
        private static Config _factoryDefaults;
        public static Config GetFactoryDefaults()
        {
            if (_factoryDefaults != null)
                return _factoryDefaults;

            Config tpl = null;
            try
            {
                string dir = string.IsNullOrEmpty(CNC.Core.Resources.Path) ? AppDomain.CurrentDomain.BaseDirectory : CNC.Core.Resources.Path;
                string path = Path.Combine(dir, DefaultTemplateName);

                if (File.Exists(path))
                {
                    var doc = XDocument.Load(path);
                    if (ConfigStore.IsLegacy(doc))
                    {
                        using (var r = doc.Root.CreateReader())
                            tpl = (Config)legacySerializer.Deserialize(r);
                    }
                    else
                    {
                        // v2 sectioned: Core carries the scalar Config props; Jog / JogUiMetric are their own sections.
                        tpl = (Config)DeserializeSection(doc, "Core", coreSerializer) ?? new Config();
                        if (DeserializeSection(doc, "Jog", new XmlSerializer(typeof(JogConfig))) is JogConfig jog)
                            tpl.Jog = jog;
                        if (DeserializeSection(doc, "JogUiMetric", new XmlSerializer(typeof(JogUIConfig))) is JogUIConfig jum)
                            tpl.JogUiMetric = jum;
                    }
                }
            }
            catch { tpl = null; }

            _factoryDefaults = tpl ?? new Config();
            return _factoryDefaults;
        }

        // Raw XDocument of the shipped template, for ConfigStore.TemplateSectionLookup - separate cache
        // from GetFactoryDefaults' deserialized Config (that one only carries Core/Jog/JogUiMetric; this
        // one exposes EVERY section the template has, by key, undeserialized, so ConfigStore can hand a
        // section's own payload to its own Read() regardless of which feature/build owns that key).
        private static XDocument _templateDoc;
        private static bool _templateDocLoadAttempted;

        // ConfigStore.TemplateSectionLookup implementation - see that field's own comment. Loaded once,
        // lazily, on first use (typically the first ReadDocument() of a load that has an absent section).
        private static XElement GetTemplateSectionPayload(string key)
        {
            if (!_templateDocLoadAttempted)
            {
                _templateDocLoadAttempted = true;
                try
                {
                    string dir = string.IsNullOrEmpty(CNC.Core.Resources.Path) ? AppDomain.CurrentDomain.BaseDirectory : CNC.Core.Resources.Path;
                    string path = Path.Combine(dir, DefaultTemplateName);
                    if (File.Exists(path))
                    {
                        var doc = XDocument.Load(path);
                        if (!ConfigStore.IsLegacy(doc))
                            _templateDoc = doc;
                    }
                }
                catch { _templateDoc = null; }
            }

            return _templateDoc?.Root?.Elements("section")
                                      .FirstOrDefault(sec => (string)sec.Attribute("key") == key)
                                     ?.Elements().FirstOrDefault();
        }

        // Deserialize one <section key="..."> payload from a v2 config document.
        private static object DeserializeSection(XDocument doc, string key, XmlSerializer ser)
        {
            try
            {
                var payload = doc.Root.Elements("section")
                                      .FirstOrDefault(sec => (string)sec.Attribute("key") == key)
                                     ?.Elements().FirstOrDefault();
                if (payload == null)
                    return null;
                using (var r = payload.CreateReader())
                    return ser.Deserialize(r);
            }
            catch { return null; }
        }

        // The per-user config directory (%AppData%\ioSender\). Created on first use; on the first run after this
        // relocation (no App.config there yet) the app folder's existing user files are migrated in (moved) so
        // nothing is lost, or seeded from the template on a fresh install. Falls back to the app folder if AppData
        // can't be resolved/created.
        private static string ResolveUserConfigDir()
        {
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                string userDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ioSender");
                Directory.CreateDirectory(userDir);
                if (!userDir.EndsWith("\\"))
                    userDir += "\\";

                if (!File.Exists(Path.Combine(userDir, "App.config")))
                    SeedUserConfigDir(appDir, userDir);

                return userDir;
            }
            catch
            {
                return appDir;   // AppData unavailable - keep the legacy app-folder behaviour
            }
        }

        // First-run migration: MOVE the user-written files that exist in the app folder into the per-user folder,
        // so upgrading keeps the current settings/keymaps/probe defs/backups AND leaves the app folder holding
        // only the read-only Default-App.config template (no stale App.config to later override the defaults).
        // If there was no existing App.config to migrate (fresh install), seed it by COPYING the template.
        // Best-effort: any move/copy failure is skipped, never fatal.
        private static void SeedUserConfigDir(string appDir, string userDir)
        {
            try
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "App.config", "App.config.bak", "KeyMap0.xml", "ControllerMap.xml",
                    "settings.txt", "offsets.nc", "ProbeDefinitions.xml",
                    "StartJob.xml", "AutoSquare.xml", "StepperCalScratch.xml", "SurfaceSpoilboard.xml"
                };
                try
                {
                    foreach (var f in Directory.GetFiles(appDir, "*Profiles.xml")) names.Add(Path.GetFileName(f));
                    foreach (var f in Directory.GetFiles(appDir, "*.macro")) names.Add(Path.GetFileName(f));
                }
                catch { /* directory listing best-effort */ }

                foreach (var name in names)
                {
                    string src = Path.Combine(appDir, name), dst = Path.Combine(userDir, name);
                    if (File.Exists(src) && !File.Exists(dst))
                        try { File.Move(src, dst); } catch { }
                }

                // grbl settings restore points (a subfolder): move each file across.
                string sbSrc = Path.Combine(appDir, "settings-backups"), sbDst = Path.Combine(userDir, "settings-backups");
                if (Directory.Exists(sbSrc))
                {
                    try { Directory.CreateDirectory(sbDst); } catch { }
                    foreach (var f in Directory.GetFiles(sbSrc))
                    {
                        string dst = Path.Combine(sbDst, Path.GetFileName(f));
                        if (!File.Exists(dst))
                            try { File.Move(f, dst); } catch { }
                    }
                }

                // Fresh install (no existing App.config was migrated): seed the per-user App.config by copying the
                // shipped read-only template so first-run starts from the curated defaults, then lay the
                // shipped default PRESET over it (see SeedDefaultPreset).
                string userCfg = Path.Combine(userDir, "App.config");
                string template = Path.Combine(appDir, DefaultTemplateName);
                if (!File.Exists(userCfg) && File.Exists(template))
                    try { File.Copy(template, userCfg); SeedDefaultPreset(userCfg); } catch { }

                // The example work order, only where there is no WorkOrders folder yet.
                string workOrders = Path.Combine(userDir, "WorkOrders");
                if (!Directory.Exists(workOrders) && File.Exists(CNC.Core.Resources.ShippedExampleWorkOrder))
                    try
                    {
                        Directory.CreateDirectory(workOrders);
                        File.Copy(CNC.Core.Resources.ShippedExampleWorkOrder, Path.Combine(workOrders, CNC.Core.Resources.ExampleWorkOrderName));
                    }
                    catch { }
            }
            catch { /* migration is best-effort; a missing file just re-initialises to defaults */ }
        }

        // The arrangement a BRAND-NEW INSTALL opens on. Not the same question as "what are the factory
        // defaults": Default-App.config is the source of "Reset to Default" for every settings panel and
        // DefaultV3.0.ioconfig is GENERATED from it, so making the template itself Classic would collapse
        // those two documents into one and leave no way back to the V3 look. The shipped Classic preset is
        // merged onto the just-seeded profile instead.
        //
        // Done HERE, not via AppConfig.StageOverlay, because this is the one moment the file on disk is
        // authoritative and nothing has read it yet - so first launch already looks Classic, with no staged
        // fragment and no restart. (That is the same reason the overlay merge itself lives in TryLoad.)
        public const string DefaultPresetName = "ioSenderClassic";

        private static void SeedDefaultPreset(string userCfg)
        {
            try
            {
                string preset = Path.Combine(CNC.Core.Resources.ShippedPresetsFolder,
                                             DefaultPresetName + CNC.Core.ConfigOverlay.FileExtension);
                if (!File.Exists(preset))
                    return;

                var doc = XDocument.Load(userCfg);
                var applied = CNC.Core.ConfigOverlay.Apply(doc, XDocument.Load(preset));
                if (applied.Count == 0)
                    return;

                // ActivePreset is deliberately NOT one of UiLayoutCoreElements - a preset's own Core merge
                // must not be able to rewrite which preset is active (see UiPresets.Switch) - so the merge
                // above does not set it. Without this the selector would read "Custom" over a Classic
                // arrangement, and the first switch away would save Classic's layout under that name.
                var core = doc.Root?.Elements("section")
                                    .FirstOrDefault(s => (string)s.Attribute("key") == "Core")
                                    ?.Elements().FirstOrDefault();
                if (core != null)
                {
                    var active = core.Element("ActivePreset");
                    if (active != null)
                        active.Value = DefaultPresetName;
                    else
                        core.Add(new XElement("ActivePreset", DefaultPresetName));
                }

                doc.Save(userCfg);
                CNC.Core.DebugLog.Write("config", "fresh install seeded with preset " + DefaultPresetName +
                                                  " [" + string.Join(", ", applied) + "]");
            }
            catch (Exception ex)
            {
                // A seed that fails leaves the curated template in place - a worse look, never a broken
                // profile. Said out loud because it is otherwise invisible: the app just opens on V3.
                CNC.Core.DebugLog.Write("config", "default preset seed failed - " + ex.Message);
            }
        }

        // Parse command-line args and load the config file (populates Base). Must run BEFORE any
        // control Loaded handlers that read AppConfig.Settings.Base (e.g. JogControl), so call it
        // synchronously at construction. Returns 1 on config error (caller should exit), else 0.
        public int LoadConfig(string appname)
        {
            int status = 0;
            _selectPort = false;
            _useSimulator = false;
            _useSimulatorPort = null;
            _startupPort = _startupBaud = string.Empty;
            string port = string.Empty, baud = string.Empty;

            // Wire the template-default fallback before anything below can call ReadDocument (a section
            // absent from the user's own file - e.g. a feature added since they last saved - recovers the
            // shipped template's curated value instead of just the bare C# field-initializer default).
            ConfigStore.TemplateSectionLookup = GetTemplateSectionPayload;

            // Read-only shipped resources (CSVs, images, the App.config template) are read from the app folder;
            // all user-written state lives in a per-user folder (%AppData%\ioSender), seeded from the app folder
            // on first run so an existing install's settings/keymaps/backups carry over. A -configpath arg below
            // still overrides ConfigPath (portable use).
            CNC.Core.Resources.Path = AppDomain.CurrentDomain.BaseDirectory;
            CNC.Core.Resources.ConfigPath = ResolveUserConfigDir();

            string[] args = Environment.GetCommandLineArgs();

            int p = 0;
            while (p < args.GetLength(0)) switch (args[p++].ToLowerInvariant())
                {
                    case "-inifile":
                        CNC.Core.Resources.IniName = GetArg(args, p++);
                        break;

                    case "-debugfile":
                        CNC.Core.Resources.DebugFile = GetArg(args, p++);
                        break;

                    case "-configpath":
                        var path = GetArg(args, p++);
                        if(Path.IsPathRooted(path) && Directory.Exists(path))
                            Resources.ConfigPath = path + (path.EndsWith("\\") ? string.Empty : "\\");
                        else
                            AppDialogs.Show("Invalid -configpath argument", "ioSender", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                        break;

                    case "-locale":
                    case "-language": // deprecated
                        CNC.Core.Resources.Locale = GetArg(args, p++);
                        break;

                    case "-port":
                        port = GetArg(args, p++);
                        break;

                    case "-baud":
                        baud = GetArg(args, p++);
                        break;

                    case "-selectport":
                        _selectPort = true;
                        break;

                    // Connect to the bundled simulator on startup instead of the saved target, launching it
                    // first if it isn't already running - the command-line equivalent of the Connect dialog's
                    // Simulator tab. Reuses -port/-baud's existing machinery (see the port-string rewrite
                    // below, once Base is loaded) rather than inventing a separate connect syntax. An optional
                    // port number ("-simulator 8901") picks which port the simulator listens on AND which port
                    // ioSender connects to - the same simPort variable drives both below - so several instances
                    // (e.g. parallel test agents) can each run their own simulator without colliding on the
                    // default port. Only consumed as the port if it actually parses as one, so a bare
                    // "-simulator" followed by an unrelated arg/file still works exactly as before.
                    case "-simulator":
                        _useSimulator = true;
                        if (p < args.GetLength(0) && int.TryParse(args[p], out int simulatorPortArg))
                        {
                            _useSimulatorPort = simulatorPortArg;
                            p++;
                        }
                        break;

                    // Testing/repro aid: ignore the saved connection target for this run and show the connection
                    // dialog at startup (which can scan the network), instead of auto-connecting the remembered
                    // host. Non-destructive - nothing is written to the config unless you then pick a target - so
                    // the on-disk remembered value survives. Handy for reproducing startup-timing bugs (the modal
                    // connect dialog delays the handshake) without hand-editing app.config.
                    case "-forgetnetwork":
                        _forgetNetwork = _selectPort = true;
                        break;

                    // Layer a config fragment onto this profile for THIS RUN only - nothing is written back,
                    // so a relaunch without the flag returns to the saved profile untouched. The persistent
                    // equivalent is Help > Support > Apply configuration overlay, which stages the same file
                    // and goes through the same merge (see the Config overlays region).
                    case "-overlay":
                        _overlayPath = GetArg(args, p++);
                        _overlayPersist = false;
                        break;

                    case "-islegacy":
                        CNC.Core.GrblInfo.IsLegacyController = true;
                        break;

                    // Preload a program on startup: --LoadFile <path> opens a single g-code file.
                    case "--loadfile":
                        {
                            var f = GetArg(args, p++);
                            if (!string.IsNullOrEmpty(f) && File.Exists(f))
                                FileName = f;
                            break;
                        }

                    default:
                        if (!args[p - 1].EndsWith(".exe") && File.Exists(args[p - 1]))
                            FileName = args[p - 1];
                        break;
                }

            // Config overlays, both consumed here at the last moment before the config is read (-configpath
            // above may have just moved the folder they live in). A staged restore swaps the whole file back;
            // a staged overlay is layered by TryLoad and persisted. An explicit -overlay wins and stays
            // transient - a fragment being tried out must not silently become the profile.
            ConsumePendingRestore();
            if (string.IsNullOrEmpty(_overlayPath) && File.Exists(PendingOverlayPath))
            {
                _overlayPath = PendingOverlayPath;
                _overlayPersist = true;
            }

            bool loaded = Load(CNC.Core.Resources.IniFile);

            // A TRANSIENT overlay (-overlay) must not be able to become permanent, and merely not flagging a
            // save is not enough: dozens of call sites call Save() during a normal session (window placement,
            // a connect, a macro run), and each one writes the whole in-memory state - overlay included.
            // Proven the hard way 2026-08-12: one -overlay run persisted its layout AND, because
            // TabOrder.Apply then pruned the tabs slot back to the flat Config.Tabs, deleted a component out
            // of the profile entirely. So point this session's writes at a side file instead; the real
            // profile is then untouchable for the run, which is what "try this out" has to mean.
            if (loaded && !string.IsNullOrEmpty(_overlayPath) && !_overlayPersist)
            {
                configfile = CNC.Core.Resources.IniFile + ".overlay-session";
                CNC.Core.DebugLog.Write("config", "-overlay is transient: this session's saves go to " + configfile);
            }

            if (loaded)
            {
                // Snapshot the pre-session config once at startup, before any in-session edits, so
                // Load()'s crash recovery and the user's own Backups folder both have a known-good copy.
                BackupStartupSnapshot(CNC.Core.Resources.IniFile);
            }
            else
            {
                if (AppDialogs.Show(LibStrings.FindResource("CreateConfig"), appname, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    // Never silently destroy an existing non-empty config: if Load failed but a file is
                    // present (a transient lock that outlasted the retries, or genuine corruption), copy
                    // it aside before overwriting so the user's settings are recoverable.
                    BackupStartupSnapshot(CNC.Core.Resources.IniFile);

                    // Explicit path, not Save(): the load FAILED, so configfile was never set and the
                    // no-argument overload would silently write nothing and report false.
                    if (!Save(CNC.Core.Resources.IniFile))
                    {
                        AppDialogs.Show(LibStrings.FindResource("CreateConfigFail"), appname);
                        status = 1;
                    }
                }
                else
                    return 1;
            }

            if (Base == null)   // Load failed and no usable config was created - cannot continue safely
                return 1;

            Base.Themes.Add("Standard", LibStrings.FindResource("ThemeDefault"));
            Base.Themes.Add("Black", LibStrings.FindResource("ThemeBlack"));
            Base.Themes.Add("Dark", LibStrings.FindResource("ThemeDark"));
            Base.Themes.Add("Light", LibStrings.FindResource("ThemeLight"));
            Base.Themes.Add("White", LibStrings.FindResource("ThemeWhite"));

            // One-shot: a tab introduced after layouts/tab-orders started persisting won't be in a saved tree
            // or Config.Tabs, so it would be filtered out and never built (hence not even listed in the editor
            // to re-add). Inject it once - into the layout tree (after Probing) and the legacy Config.Tabs if the
            // user has a customised list - then flag it so the user can hide it afterwards like any tab.
            if (!Base.HeightMapTabMigrated)
            {
                Base.HeightMapTabMigrated = true;

                // Tree-wide Contains, not "is it in the tabs slot": since the tabs/menu split, Height Map's
                // DEFAULT home is the Tools menu, so a brand-new profile has it placed perfectly well and the
                // old tabs-slot-only test read that as missing and put a second one on the bar. "Not on the
                // tab strip" has not meant "absent" since menus became placement slots of their own - the
                // same trap EnforceMenuPlacement's invariant 2 is written around.
                var tabsSlot = layoutSection?.Root?.Slot(LayoutKeys.SlotTabs);
                if (tabsSlot != null && !LayoutTree.Contains(layoutSection?.Root, LayoutKeys.HeightMap))
                {
                    int after = tabsSlot.Items.FindIndex(n => n.Component == LayoutKeys.Probing);
                    tabsSlot.Items.Insert(after >= 0 ? after + 1 : tabsSlot.Items.Count, new LayoutNode(LayoutKeys.HeightMap));
                }
                if (Base.Tabs.Count > 0 && !Base.Tabs.Contains(LayoutKeys.HeightMap))
                {
                    int after = Base.Tabs.FindIndex(t => t == LayoutKeys.Probing);
                    Base.Tabs.Insert(after >= 0 ? after + 1 : Base.Tabs.Count, LayoutKeys.HeightMap);
                }
                _migratedFormat = true;   // persist the injected layout/flag via the save below
            }

            // (The Esc -> F12 console-toggle migration that lived here went with the toggle itself, removed
            //  2026-08-13. Both config keys are gone; see the note where ConsoleShortcut was declared.)

            // One-shot: move Load Stock (now "Start Job") to the front of the tab order for existing saved
            // layouts that pin its old position. Mirrors the HeightMap injection above - guarded by a flag so a
            // later manual reorder is respected.
            if (!Base.StartJobTabFirstMigrated)
            {
                Base.StartJobTabFirstMigrated = true;

                var tabsSlot = layoutSection?.Root?.Slot(LayoutKeys.SlotTabs);
                if (tabsSlot != null)
                {
                    int idx = tabsSlot.Items.FindIndex(n => n.Component == LayoutKeys.StartJob);
                    if (idx > 0)
                    {
                        var node = tabsSlot.Items[idx];
                        tabsSlot.Items.RemoveAt(idx);
                        tabsSlot.Items.Insert(0, node);
                    }
                }
                if (Base.Tabs.Count > 0)
                {
                    Base.Tabs.Remove(LayoutKeys.StartJob);
                    Base.Tabs.Insert(0, LayoutKeys.StartJob);
                }

                // Also drop the F-key from an already-seeded "Start Job" macro: it used to auto-bind the first
                // free F-key (F1); Start Job is driven from its tab now, so clear the default assignment once.
                var startJob = Base.Macros?.FirstOrDefault(m => string.Equals(m.Name, "Start Job", StringComparison.OrdinalIgnoreCase));
                if (startJob != null)
                    startJob.FKey = 0;

                _migratedFormat = true;   // persist the reordered layout/flag via the save below
            }

            // Keep the layout tree's top-level tab order in sync with the legacy Config.Tabs (still the
            // editor's source until the layout editor edits the tree). Transitional - tree drives the build.
            if (layoutSection != null)
            {
                TabOrder.Apply(layoutSection.Root, Base.Tabs);

                // Apply() REBUILDS the tabs slot to contain exactly Base.Tabs' entries, which silently DELETES
                // any node in that slot the flat list doesn't name - and it runs long after
                // ApplyOneTimeFixups, so the menu-placement invariant never sees the orphan.
                //
                // That is how Height Map ended up in no slot at all (observed 2026-08-03): it sat in the tabs
                // slot, EnforceMenuPlacement correctly left it alone because it WAS in the tree, then Apply
                // dropped it because the flat list didn't mention it, and it was gone. Re-running the
                // invariant here rescues anything Apply orphaned back to its default menu, so a component can
                // never be deleted out of existence by a flat list that predates it.
                EnforceMenuPlacement();
                DeduplicateTopLevelPlacements();

                // The final placement, after every fixup has had its say. Cheap, and the one record of what
                // the tree actually says before MainWindow builds from it - a component that vanishes between
                // the config file and the tab bar is otherwise invisible to diagnose.
                CNC.Core.DebugLog.Write("config", "layout tabs: [" + string.Join(", ",
                    layoutSection.Root.Slot(LayoutKeys.SlotTabs)?.Items.Select(n => n.Component) ?? Enumerable.Empty<string>())
                    + "]  (flat Tabs: [" + string.Join(", ", Base.Tabs) + "])");
            }

            // The load migrated the on-disk format (legacy v1 -> sectioned v2) or imported a legacy
            // standalone file: persist the converted form now so the stored config is canonical. The
            // previous file is preserved as .bak by the atomic Save (recoverable on a downgrade).
            if (_migratedFormat)
            {
                Save();
                _migratedFormat = false;
                DeleteFoldedInFiles();   // their data is now in App.config; drop the redundant standalone files
            }

            // -simulator: rewrite the startup target to 127.0.0.1:<port> and mark it as a simulator
            // connection (same fields PersistSimulatorChoice sets from the Connect dialog's Simulator tab),
            // so OpenConnection's StartSimulatorFor launches the bundled sim before connecting. An
            // explicit "-simulator <port>" wins outright; otherwise reuses the last simulator port if the
            // saved target was itself already a simulator connection, else falls back to 23 (PortDialog's
            // own default).
            if (_useSimulator)
            {
                int simPort = 23;
                if (Base.StartSimulator && !string.IsNullOrEmpty(Base.PortParams))
                {
                    var parts = Base.PortParams.Split(':');
                    int existing;
                    if (parts.Length == 2 && int.TryParse(parts[1], out existing))
                        simPort = existing;
                }
                if (_useSimulatorPort.HasValue)
                    simPort = _useSimulatorPort.Value;

                Base.StartSimulator = true;
                Base.SimulatorArgs = "-p " + simPort;
                port = "127.0.0.1:" + simPort;
            }
            // -port names a machine: without this, one given after a simulator session started the simulator
            // as well and was treated as it.
            else if (!string.IsNullOrEmpty(port) && port != Base.PortParams)
                Base.StartSimulator = false;

            _startupPort = port;
            _startupBaud = baud;

            // Firmware-change detection (GrblInfo.Get(), called per connection): seed from the persisted
            // value, persist back on change, and surface a console message when it actually changes across
            // connections (CNC.Core can't see AppConfig/ResponseLog styling directly, so these are hooks).
            GrblInfo.LastKnownBuild = Base.LastFirmwareBuild;
            GrblInfo.PersistHook = build => { Base.LastFirmwareBuild = build; Save(); };
            GrblInfo.FirmwareChangedHook = (was, now) =>
            {
                if (Grbl.GrblViewModel != null)
                    Grbl.GrblViewModel.ResponseLog.Add(string.Format("[MSG:Firmware changed since last connection - was: {0}, now: {1}]", was, now));
            };

            return status;
        }

        // Open the startup connection (the saved target, or via PortDialog when -selectport / no saved
        // port), then run the controller handshake. Safe to defer to ApplicationIdle so the window
        // paints first; LoadConfig() must already have populated Base.
        public int OpenConnection(string appname, GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher)
        {
            int status = 0;
            string port = _startupPort;

            CNC.Core.DebugLog.Write("connect", string.Format("OpenConnection: savedTarget='{0}' selectPort={1} forgetNetwork={2} startupPort='{3}'",
                Base?.PortParams, _selectPort, _forgetNetwork, port));

            if (!string.IsNullOrEmpty(port))
                _selectPort = false;

            if (!_selectPort)
            {
                if (!string.IsNullOrEmpty(port))
                    setPort(port, _startupBaud);
                if (!OpenStreamFor(model, dispatcher))
                    status = 2;
            }

            if ((Comms.com == null || !Comms.com.IsOpen) && string.IsNullOrEmpty(port))
            {
                PortDialog portsel = new PortDialog();

                port = portsel.ShowDialog(Base.PortParams);
                if (string.IsNullOrEmpty(port))
                    status = 2;

                else
                {
                    PersistSimulatorChoice(portsel);
                    setPort(port, string.Empty);
                    if (OpenStreamFor(model, dispatcher))
                        Save();
                    else
                        status = 2;
                }
            }

            return InitConnectedController(appname, model, status);
        }

        // Open the comms stream for the current Base.PortParams, picking the transport from the
        // target string (ws:// / COMx / host:port). Shared by startup and the Connect menu item. False when
        // the target is the simulator and there is none to start - the user has been told why.
        private bool OpenStreamFor(GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher)
        {
            // The stream classes take a portable SynchronizationContext, not a Dispatcher (CNC.Core is
            // being made WPF-free for a .NET 8 server). DispatcherSynchronizationContext is exactly the
            // dispatcher's own context, so replies still marshal to this UI thread as they always did.
            //
            // Input, NOT the default Normal - this is a SAFETY property, not a tuning knob.
            // A DispatcherSynchronizationContext posts at DispatcherPriority.Normal (9); WPF delivers user
            // input at Input (5). A job dense enough to keep the reply stream saturated therefore starves
            // every click and keypress for as long as it runs - INCLUDING Feed Hold. Confirmed on real
            // hardware 2026-08-04: a 6282-line chamfer job held the planner full (Bf:0) for 25 s straight,
            // the operator pressed Feed Hold seconds in, and the hold byte did not reach the controller
            // until 0.85 s AFTER the job had already finished and the reply flood drained. Reproduced
            // exactly in a dispatcher harness: with replies at Normal an Input-priority callback never ran
            // across 3000 replies; at Input it ran after the first one.
            // The latency this costs at the machine is nil - the planner buffer is what absorbs sender
            // scheduling, and it was 100 blocks ahead for that entire run.
            // Input (5) is deliberately still ABOVE Background (4): EventUtils.DoEvents pushes a frame that
            // exits at Background, so replies must outrank that or the blocking handshakes stop being
            // pumped - the priority trap that broke connect in 2938371.
            var syncContext = new System.Windows.Threading.DispatcherSynchronizationContext(
                dispatcher, System.Windows.Threading.DispatcherPriority.Input);

            // Before the stream exists, so the first byte is already in the right file.
            LogRouting.Route(Base.StartSimulator || LogRouting.IsLocalTarget(Base.PortParams));

            // By address alone: StartSimulator can be left over from an earlier session.
            SpindleLock.OnSimulator = LogRouting.IsLocalTarget(Base.PortParams);
            model.NotifySavedTloReference();

            if (Base.StartSimulator && !StartSimulatorFor(model, dispatcher))
                return false;
#if USEWEBSOCKET
            if (Base.PortParams.ToLower().StartsWith("ws://"))
                new WebsocketStream(Base.PortParams, syncContext);
            else
#endif
            if (Base.PortParams.ToLower().StartsWith("com"))
                new SerialStream(Base.PortParams, Base.ResetDelay, syncContext);
            else if (Base.PortParams.Contains(":")) // host:port (IP or hostname)
                new TelnetStream(Base.PortParams, syncContext);
            else
#if USEELTIMA
                new EltimaStream(Config.PortParams, Config.ResetDelay, syncContext);
#else
                new SerialStream(Base.PortParams, Base.ResetDelay, syncContext);
#endif
            // Report the target only once the link is actually open (drives the green/red target box).
            // "Simulator" instead of the raw 127.0.0.1:port when the target is the bundled sim - Base.StartSimulator
            // is the same flag PersistSimulatorChoice sets from the Connect dialog's Simulator tab / -simulator.
            model.ConnectionTarget = (Comms.com != null && Comms.com.IsOpen)
                ? (Base.StartSimulator ? "Simulator" : Base.PortParams)
                : null;

            return true;
        }

        // Get the simulator ready and running, for every way of reaching it: the Connect dialog, a startup
        // auto-reconnect, -simulator, and the Run button's Simulate mode. The first time, and after the
        // machine's settings have changed, that takes a few seconds; the rest of the time none.
        private bool StartSimulatorFor(GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher)
        {
            if (preparingSimulator)     // the wait below pumps, so the menu that led here can be clicked again
                return false;

            string problem = null;
            bool ready = false;
            preparingSimulator = true;
            try
            {
                EventUtils.RunPumped(() =>
                    ready = SimulatorManager.Prepare(text => dispatcher.BeginInvoke(new System.Action(() => model.Message = text)), out problem));
            }
            finally { preparingSimulator = false; }

            model.Message = string.Empty;
            if (problem != null)
                AppDialogs.Show(problem, "ioSender", MessageBoxButton.OK, ready ? MessageBoxImage.Warning : MessageBoxImage.Error);
            if (!ready)
                return false;

            string exe = SimulatorManager.SimulatorExePath();

            // Mirror the machine's geometry FIRST and unconditionally: the simulator derives G30/G59.3
            // from this file at boot, so a running instance booted with whatever was there before and
            // will never re-read it. If the geometry actually changed, restart so it takes effect -
            // the simulator holds no state worth preserving across a connect.
            if (MachineOffsets.WriteSimSetup(exe) && SimulatorManager.IsProcessRunningByExe(exe))
                SimulatorManager.StopSimulator(exe);

            if (!SimulatorManager.IsProcessRunningByExe(exe))
                SimulatorManager.StartSimulator(exe, MachineOffsets.SimulatorArgs(exe, Base.SimulatorArgs), true);

            return true;
        }

        private bool preparingSimulator = false;

        // Remember an IP address to default the Connect dialog's network tab to next time. Call once a
        // connection is fully up (GrblInfo loaded, so $I/GrblInfo.IpAddress is available). On a network
        // connection store the IP just used (most recent wins); on a serial connection seed it from the
        // controller's reported IP only while still unset. The bundled simulator's address (always
        // 127.0.0.1, static and useless to remember) is excluded from BOTH branches - the elseif used to
        // have no such guard, so a simulator's own $I-reported IP (if it reports one at all) could still
        // slip in and clobber a real machine's remembered NetworkHost.
        public void CaptureConnectedIp()
        {
            if (Base.StartSimulator)
                return;

            string target = Base.PortParams ?? string.Empty, lower = target.ToLower();
            bool isNetwork = !lower.StartsWith("com") && target.Contains(":");

            string ip = null;
            if (isNetwork)
            {
                string host = lower.StartsWith("ws://") ? target.Substring(5) : target;   // [ws://]host:port
                int c = host.IndexOf(':');
                ip = c > 0 ? host.Substring(0, c) : host;
            }
            else if (string.IsNullOrEmpty(Base.NetworkHost) && !string.IsNullOrWhiteSpace(GrblInfo.IpAddress))
                ip = GrblInfo.IpAddress;   // serial: seed from the controller's $I-reported IP

            if (!string.IsNullOrWhiteSpace(ip) && ip != Base.NetworkHost)
            {
                Base.NetworkHost = ip;
                Save();
            }
        }

        // Persist whether the chosen connection is the bundled simulator (and how to launch it) so a
        // later startup auto-reconnect to the same target can bring the simulator up first.
        private void PersistSimulatorChoice(PortDialog portsel)
        {
            Base.StartSimulator = portsel.IsSimulatorConnection;
            if (portsel.IsSimulatorConnection)
                Base.SimulatorArgs = portsel.SimulatorArgs;
        }

        // Show the connection dialog and connect to the chosen target without reloading config.
        // Used by the Connect menu item when the app is running but not connected.
        public int Connect(string appname, GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher)
        {
            PortDialog portsel = new PortDialog();

            string port = portsel.ShowDialog(Base.PortParams);
            if (string.IsNullOrEmpty(port))
                return 2;

            PersistSimulatorChoice(portsel);
            setPort(port, string.Empty);
            if (!OpenStreamFor(model, dispatcher))
                return 2;
            Save();

            return InitConnectedController(appname, model, 0);
        }

        // Connect to a specific target without showing the dialog. Used by the "prefer network" auto-migrate
        // (serial -> network) flow; a migrated network target is always a real controller, never the simulator.
        public int ConnectTo(string appname, GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher, string target)
        {
            Base.StartSimulator = false;
            setPort(target, string.Empty);
            OpenStreamFor(model, dispatcher);
            Save();

            return InitConnectedController(appname, model, 0);
        }

        // Connect straight to the bundled %AppData%\Simulator simulator, without showing the dialog - the
        // Job tab Run dropdown's "Simulate" mode (see MainWindow.SwitchToSimulatorForRun). Same -simulator
        // startup port-reuse logic as LoadConfig's own simulator branch. Deliberately does NOT Save() - a
        // Simulate run is session-only and must never silently become the app's saved startup target; the
        // caller is expected to reconnect to the real target afterward (RestoreConnectionAfterSimulate).
        // Returns 2 (matching the dialog-cancelled convention) if there is no simulator to start.
        public int ConnectToSimulator(string appname, GrblViewModel model, System.Windows.Threading.Dispatcher dispatcher)
        {
            int simPort = 23;
            if (Base.StartSimulator && !string.IsNullOrEmpty(Base.PortParams))
            {
                var parts = Base.PortParams.Split(':');
                int existing;
                if (parts.Length == 2 && int.TryParse(parts[1], out existing))
                    simPort = existing;
            }

            Base.StartSimulator = true;
            Base.SimulatorArgs = "-p " + simPort;
            setPort("127.0.0.1:" + simPort, string.Empty);
            if (!OpenStreamFor(model, dispatcher))
                return 2;

            return InitConnectedController(appname, model, 0);
        }

        // Run the controller handshake (MPG detection, status reporting) once the stream is open.
        private int InitConnectedController(string appname, GrblViewModel model, int status)
        {
            if (Comms.com != null && Comms.com.IsOpen)
            {
                Comms.com.DataReceived += model.DataReceived;

                // Auto-reconnect: let the view model react when the link drops / is restored.
                model.PollInterval = Base.PollInterval;
                Comms.com.ConnectionLost += model.OnConnectionLost;
                Comms.com.Reconnected += model.OnReconnected;

                CancellationToken cancellationToken = new CancellationToken();

                // Start MPG detection from a clean slate. A reconnect or transport switch (e.g. network -> serial)
                // delivers a one-off burst - a controller reset/startup banner, stale data from the previous link,
                // or an auto-report backlog - and ioSender never enables auto-reporting itself, so any such traffic
                // arriving in the detection window below is misread as a pendant polling Grbl -> a false "pendant
                // active" prompt. A single purge doesn't cover it: the burst can land DURING the 500 ms listen. So
                // drain repeatedly over a short settle window first; a genuine pendant (or real continuous auto-
                // reporting) keeps arriving and is still caught by the detection below.
                for (int drain = 0; drain < 6; drain++)
                {
                    Comms.com.PurgeQueue();
                    Thread.Sleep(40);
                }

                // Wait 400ms to see if a MPG is polling Grbl...

                EventUtils.RunPumped(() =>
                {
                    MPGactive = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    null,
                    a => model.OnRealtimeStatusProcessed += a,
                    a => model.OnRealtimeStatusProcessed -= a,
                    500);
                });

                if (MPGactive == true)
                {
                    MPGactive = null;

                    EventUtils.RunPumped(() =>
                    {
                        MPGactive = WaitFor.SingleEvent<string>(
                        cancellationToken,
                        null,
                        a => model.OnRealtimeStatusProcessed += a,
                        a => model.OnRealtimeStatusProcessed -= a,
                        500, () => Comms.com.WriteByte(GrblConstants.CMD_STATUS_REPORT_ALL));
                    });

                    if (MPGactive == true)
                    {
                        // Window 1 only saw *some* unsolicited traffic; window 2 just pulled a fresh full status
                        // report, so model.IsMPGActive now reflects the controller's authoritative MPG state. If no
                        // pendant actually has control, this was a reconnect / auto-report / burst false positive -
                        // proceed and do NOT raise the dialog (which would otherwise wait forever for a "pendant
                        // released" event that can never come, since there is no pendant). Turn off auto-reporting
                        // if that was the source so it stops tripping detection.
                        if (model.IsMPGActive != true)
                        {
                            MPGactive = false;
                            if (model.AutoReportingEnabled && model.AutoReportInterval > 0)
                            {
                                model.AutoReportingEnabled = false;
                                Comms.com.WriteByte(GrblConstants.CMD_AUTO_REPORTING_TOGGLE);
                            }
                        }
                    }
                }

                // ...if so show dialog for wait for it to stop polling and relinquish control.
                if (MPGactive == true)
                {
                    MPGPending await = new MPGPending(model) { Owner = Application.Current.MainWindow };
                    await.ShowDialog();
                    if (await.Cancelled)
                    {
                        Comms.com.Close(); //!!
                        status = 2;
                    }
                }

                model.IsReady = true;
            }
            else if (status != 2)
            {
                AppDialogs.Show(string.Format(LibStrings.FindResource("ConnectFailed"), Base.PortParams), appname, MessageBoxButton.OK, MessageBoxImage.Error);
                status = 2;
            }

            return status;
        }

        private string GetArg(string[] args, int i)
        {
            return i < args.GetLength(0) ? args[i] : null;
        }
    }

    public class Controller
    {
        GrblViewModel model;

        public enum RestartResult
        {
            Ok = 0,
            NoResponse,
            Close,
            Exit
        }

        public Controller (GrblViewModel model)
        {
            this.model = model;
        }

        // How many times the operator has been asked to keep waiting on this connect. Bounded so a machine
        // that will never answer cannot turn into an endless sequence of identical dialogs.
        private int waitPrompts = 0;

        /// <summary>
        /// Offer to keep waiting for a controller that has not answered yet.
        ///
        /// Defaults to Yes: someone who has just plugged in a board and pressed connect almost always means
        /// to wait for it, and the cost of a wrong Yes is ten seconds while the cost of a wrong No is doing
        /// the whole connect again.
        /// </summary>
        private bool AskToKeepWaiting()
        {
            if (waitPrompts >= 3)
                return false;

            waitPrompts++;

            return AppDialogs.Show(
                "The controller has not answered yet.\r\n\r\n" +
                "Some boards reset when the port is opened and take several seconds to start up. " +
                "Keep waiting for about ten more seconds?",
                "ioSender - waiting for the controller",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes;
        }

        public bool ResetPending { get; private set; } = false;
        public string Message { get; private set; }

        public RestartResult Restart ()
        {
            // Start EMPTY, not from model.Message. JobView reads this as "a message Restart set for
            // itself" and gives it precedence over the connect outcome - so carrying the pre-connect
            // status line in here made "nothing to report" indistinguishable from a deliberate message,
            // and every connect after the first re-announced whatever the last one had left on screen.
            //
            // Observed 2026-08-24: a connect to COM6 logged "Connected: 192.168.1.247:23" - the previous
            // network session's line - and, because that branch won, skipped LogConnectionDetail
            // entirely, so the settings count and capabilities were never reported. The first connect of
            // a session looked right only because model.Message happened to be empty at startup.
            //
            // MsgHome below is the one thing Restart genuinely has to say for itself, and it still wins.
            Message = string.Empty;
            model.Message = string.Format(LibStrings.FindResource("MsgWaiting"), AppConfig.Settings.Base.PortParams);

            string response = GrblInfo.Startup(model);

            // Nothing yet. Before treating that as a failure, offer to go on waiting: a controller that
            // resets when its port is opened - which cheap boards do - can take five or ten seconds to come
            // back, and 2.5s of silence says nothing about whether it ever will.
            //
            // Asked rather than simply waiting longer, because the two cases are indistinguishable from
            // here and cost opposite things. A slow board wants patience; a wrong port, a dead board or an
            // unplugged cable wants to be told promptly rather than after a minute of hopeful silence. The
            // operator knows which they are looking at.
            while (response == string.Empty && AskToKeepWaiting())
            {
                model.Message = string.Format(LibStrings.FindResource("MsgWaiting"), AppConfig.Settings.Base.PortParams);
                response = GrblInfo.Startup(model, 40);      // ~10s
            }

            if (response.StartsWith("<"))
            {
                if (model.GrblState.State != GrblStates.Unknown)
                {
                    switch (model.GrblState.State)
                    {
                        case GrblStates.Alarm:

                            model.Poller.SetState(AppConfig.Settings.Base.PollInterval);

                            if (!model.SysCommandsAlwaysAvailable) switch(model.GrblState.Substate)
                            {
                                case 1: // Hard limits
                                    if (!GrblInfo.IsLoaded)
                                    {
                                        if (model.LimitTriggered)
                                        {
                                            AppDialogs.Show(string.Format(LibStrings.FindResource("MsgNoCommAlarm"), model.GrblState.Substate.ToString()), "ioSender");
                                            if (AttemptReset())
                                                model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
                                            else
                                            {
                                                AppDialogs.Show(LibStrings.FindResource("MsgResetFailed"), "ioSender");
                                                return RestartResult.Close;
                                            }
                                        }
                                        else if (AttemptReset())
                                            model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
                                    }
                                    else
                                        response = string.Empty;
                                    break;

                                case 2: // Soft limits
                                    if (!GrblInfo.IsLoaded)
                                    {
                                        AppDialogs.Show(string.Format(LibStrings.FindResource("MsgNoCommAlarm"), model.GrblState.Substate.ToString()), "ioSender");
                                        if (AttemptReset())
                                            model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
                                        else
                                        {
                                            AppDialogs.Show(LibStrings.FindResource("MsgResetFailed"), "ioSender");
                                            return RestartResult.Close;
                                        }
                                    }
                                    else
                                        response = string.Empty;
                                    break;

                                case 10: // EStop
                                    if (GrblInfo.IsGrblHAL && model.Signals.Value.HasFlag(Signals.EStop))
                                    {
                                        AppDialogs.Show(LibStrings.FindResource("MsgEStop"), "ioSender", MessageBoxButton.OK, MessageBoxImage.Warning);
                                        while (!AttemptReset() && model.GrblState.State == GrblStates.Alarm)
                                        {
                                            if (AppDialogs.Show(LibStrings.FindResource("MsgEStopExit"), "ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                                                return RestartResult.Close;
                                        }
                                    }
                                    else
                                        AttemptReset();
                                    if (!GrblInfo.IsLoaded)
                                        model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
                                    break;

                                case 11: // Homing required
                                    if (GrblInfo.IsLoaded)
                                        response = string.Empty;
                                    else
                                        Message = LibStrings.FindResource("MsgHome");
                                    break;

                                case 17: // Motor fault
                                        if (!(GrblInfo.IsGrblHAL && model.Signals.Value.HasFlag(Signals.MotorFault)))
                                        {
                                            AttemptReset();
                                            if (!GrblInfo.IsLoaded)
                                                model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
                                        }
                                    break;


                            }
                            break;

                        case GrblStates.Tool:
                            Comms.com.WriteByte(GrblConstants.CMD_STOP);
                            break;

                        case GrblStates.Door:
                            if (!GrblInfo.IsLoaded)
                            {
                                if (AppDialogs.Show(LibStrings.FindResource("MsgDoorOpen"), "ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                                    return RestartResult.Close;
                                else
                                {
                                    bool exit = false;
                                    do
                                    {
                                        Comms.com.PurgeQueue();

                                        bool? res = null;
                                        CancellationToken cancellationToken = new CancellationToken();

                                        EventUtils.RunPumped(() =>
                                        {
                                            res = WaitFor.SingleEvent<string>(
                                                cancellationToken,
                                                s => TrapReset(s),
                                                a => model.OnGrblReset += a,
                                                a => model.OnGrblReset -= a,
                                                200, () => Comms.com.WriteByte(GrblConstants.CMD_STATUS_REPORT));
                                        });

                                        if (!(exit = !model.Signals.Value.HasFlag(Signals.SafetyDoor)))
                                        {
                                            if (AppDialogs.Show(LibStrings.FindResource("MsgDoorExit"), "ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                                            {
                                                exit = true;
                                                return RestartResult.Close;
                                            }
                                        }
                                    } while (!exit);
                                }
                                if(model.GrblState.State == GrblStates.Door && model.GrblState.Substate == 0)
                                    Comms.com.WriteByte(GrblConstants.CMD_RESET);
                            }
                            else
                            {
                                AppDialogs.Show(LibStrings.FindResource("MsgDoorPersist"), "ioSender", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                                response = string.Empty;
                            }
                            break;

                        case GrblStates.Hold:
                        case GrblStates.Sleep:
                            if (AppDialogs.Show(string.Format(LibStrings.FindResource("MsgNoComm"), model.GrblState.State.ToString()),
                                                    "ioSender", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                                return RestartResult.Close;
                            else if (!AttemptReset())
                            {
                                AppDialogs.Show(LibStrings.FindResource("MsgResetExit"), "ioSender");
                                return RestartResult.Close;
                            }
                            break;

                        case GrblStates.Idle:
                            if (response.Contains("|SD:Pending"))
                                AttemptReset();
                            break;
                    }
                }
            }
            else
            {
                // No (or unparseable) response from the controller. Don't force-quit: offer a choice so the
                // operator can keep ioSender open to inspect the console, save the -debugfile log, or retry a
                // reconnect. Yes = exit (the old behaviour); No = stay open (RestartResult.NoResponse).
                string detail = response == string.Empty
                                    ? LibStrings.FindResource("MsgNoResponseExit")
                                    : string.Format(LibStrings.FindResource("MsgBadResponseExit"), response);
                return AppDialogs.Show(detail + "\r\n\r\nExit ioSender now? Choose No to keep it open so you can inspect the console, save the log, or reconnect.",
                                       "ioSender - no controller response", MessageBoxButton.YesNo, MessageBoxImage.Stop) == MessageBoxResult.Yes
                    ? RestartResult.Exit
                    : RestartResult.NoResponse;
            }

            return response == string.Empty ? RestartResult.NoResponse : RestartResult.Ok;
        }

        private void TrapReset(string rws)
        {
            ResetPending = false;
        }

        private bool AttemptReset()
        {
            ResetPending = true;
            Comms.com.PurgeQueue();

            bool? res = null;
            CancellationToken cancellationToken = new CancellationToken();

            EventUtils.RunPumped(() =>
            {
                res = WaitFor.SingleEvent<string>(
                    cancellationToken,
                    s => TrapReset(s),
                    a => model.OnGrblReset += a,
                    a => model.OnGrblReset -= a,
                    AppConfig.Settings.Base.ResetDelay, () => Comms.com.WriteByte(GrblConstants.CMD_RESET));
            });

            return !ResetPending;
        }
    }
}
