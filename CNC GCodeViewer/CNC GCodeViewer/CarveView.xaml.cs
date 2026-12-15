/*
 * CarveView.xaml.cs - part of CNC GCodeViewer
 *
 * A live 3D machine view with local g-code playback, in WORK coordinates: the bed, a stock
 * block sized to the loaded program, the program's toolpath, and a cone at the tool position - following
 * the live work position, or, on Play, a local simulation of the program (no controller motion). Phase 2
 * of the carve view (see docs/3D-Carve-View-Design.md); real-time material removal is added in Phase 3.
 * Registered as the Job tab's "3D View" center component.
 *
 * Coordinates: everything is in WORK coordinates so the toolpath, playback, stock and live cone all align.
 * The toolpath/playback are the program's own (work) coordinates; the live cone uses Position (the live
 * WORK position - NOT WorkPosition, see the subscription); the machine envelope ($130-$132), which sizes
 * the bed grid and bounds the stored-position markers, is shifted by the work offset (WorkPositionOffset)
 * into work space.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HelixToolkit.Wpf;
using CNC.Core;
using CNC.GCode;
using CNC.Controls;   // GeometryInterop.ToMedia3D
// As in Renderer.xaml.cs: bare "Point3D" here is the WPF one (Vector3D arithmetic, Point3DCollection);
// machine geometry arrives as CNC.Core.Point3D and converts via ToMedia3D().
using Point3D = System.Windows.Media.Media3D.Point3D;

namespace CNC.Controls.Viewer
{
    public partial class CarveView : UserControl, IToolpathView
    {
        private struct Seg { public Point3D A, B; public bool Rapid; public double Len; public double Radius; public int Shape; public double Angle; }

        // cutter shapes (from the program's TOOL TYPE=): flat end-mill, ball-nose, V-bit (Angle = included deg)
        private const int ShapeFlat = 0, ShapeBall = 1, ShapeVbit = 2;

        // Cutter geometry per tool number and declared stock size now come from the shared
        // CNC.Core.GCodeProgramComments parser (rebuilt once per completed Load File/Load Folder) instead
        // of a private copy of the same (TOOL T=n D=d TYPE=FLAT|BALL|VBIT [A=angle]) / (STOCK X=.. Y=.. Z=..)
        // regexes - drives the carve radius + cone and the stock block size.
        private double defaultToolRadius = 3d;
        private int defaultToolShape = ShapeFlat;
        private double defaultToolAngle;
        private double stockX, stockY, stockZ;   // stock size from GCodeProgramComments.Stock; 0 = unknown
        private double stockOX, stockOY;         // stock's minimum corner in work coords, when declared
        private bool haveStockOrigin;            // false = size only (e.g. Fusion) -> centre it on the cut

        // current cutter geometry the carve uses (set per segment in playback, or the default for live motion)
        private double curR = 3d;
        private int curShape = ShapeFlat;
        private double curAngle;

        private GrblViewModel model;
        private Position wpos;           // live WORK position (drives the cone when not playing)
        private TruncatedConeVisual3D toolCone;
        private bool framed;
        private string lastEnvExtents;   // re-arms framing when the envelope changes size/place - see BuildScene

        // ---- program / stock ----
        private readonly List<Seg> segs = new List<Seg>();
        private int builtCount = -1;          // token count of the program the toolpath was last built from
        private string builtName;             // FileName likewise (Parser.Tokens is a reused list, so we can't
                                              // compare by reference - detect a new program by name + count)
        private LinesVisual3D cutLines, rapidLines;
        private Point3D bMin, bMax;     // program bounding box (work coords)
        private bool haveBox;

        // The deepest Z reached by an actual CUTTING move - G1/G2/G3 and nothing else. The bounding box
        // above cannot answer this: Grow() takes every segment the emulator produces, so a rapid, a probe
        // approach, a "G53 G0 ... Z0" preamble or an expanded G28/G30 park all drag bMin.Z down with them.
        // That is the same contamination the XY footprint already had to stop trusting (see InitHeightmap's
        // "EXACTLY the declared board" comment) - it was never a cut-extent signal in Z either. A Setup or
        // probing program has no cutting moves at all, so nothing is allowed to argue with the declared
        // stock thickness: a 6.35 mm board was being drawn ~80 mm thick because the toolsetter probe and
        // the move to stock origin were counted as if they had cut that deep. Reported 2026-08-12.
        private double cutMinZ;
        private bool haveCutZ;

        // ---- playback ----
        private int segIdx;
        private double segPos;          // distance travelled into the current segment
        private bool playing;
        private double speedMul = 1d;
        private const double BaseSpeed = 40d;            // mm/s at 1x
        private const double TickSeconds = 0.033d;       // ~30 fps
        private DispatcherTimer timer;

        // ---- material removal (dexel heightmap) ----
        private double[,] hmap;                          // per-cell top-Z height of the stock
        private int hnx, hny;
        private double hx0, hy0, hcell, htop, hbot;
        private MeshGeometry3D carveMesh;
        private Point3DCollection meshPos;               // the mesh's live Positions (mutated in place as we carve)
        private readonly List<int> dirtyCells = new List<int>();   // top-vert indices carved since the last push
        private int rebuildSkip;
        private ModelVisual3D carveVisual;
        private Point3D lastPos;                         // previous cutter position (swept-path carve)
        private bool haveLast;

        public CarveView()
        {
            InitializeComponent();
            // Loaded is NOT a reliable moment to find the DataContext. Hosted in a TabItem it was, because
            // the tab realises its content only when selected, by which time the context has propagated.
            // Split screen builds this into a ContentControl in code, where Loaded can fire BEFORE the
            // context arrives - so model stayed null, nothing ever subscribed to FileName, and the scene
            // only rebuilt on visibility changes. It sat on the no-program 150x150 default through a
            // Generate (traced 2026-08-10: "loaded=False ... file=''" with the program plainly on screen).
            DataContextChanged += (s, e) => { AttachModel(); ScheduleBuild(); };

            // Bindable actions for the Keyboard editor's "3D view" group (ActionKeyBinder catalog).
            // Registered here, not in Loaded: Register is idempotent and the registry is static, so the
            // one carve view a layout hosts owns these ids from the moment it is constructed, popped out
            // or docked. Play reports false with nothing to play - a bound key must be able to say "did
            // nothing" (the same contract the run-strip handlers follow). The toggles flip the live
            // settings object; the view rebuilds through its own PropertyChanged subscription, so they
            // work even while the 3D view is visible but not focused.
            ActionKeyBinder.Register("Carve.Play",  k => { if (segs.Count == 0) return false; Play_Click(null, null); return true; });
            ActionKeyBinder.Register("Carve.Pause", k => { Pause_Click(null, null); return true; });
            ActionKeyBinder.Register("Carve.Stop",  k => { Stop_Click(null, null); return true; });
            ActionKeyBinder.Register("Carve.ToggleGrid",         k => { var o = AppConfig.Settings.CarveView; o.ShowGrid = !o.ShowGrid; return true; });
            ActionKeyBinder.Register("Carve.ToggleWorkEnvelope", k => { var o = AppConfig.Settings.CarveView; o.ShowWorkEnvelope = !o.ShowWorkEnvelope; return true; });
            ActionKeyBinder.Register("Carve.ToggleStock",        k => { var o = AppConfig.Settings.CarveView; o.ShowStock = !o.ShowStock; return true; });
            ActionKeyBinder.Register("Carve.ToggleRapids",       k => { var o = AppConfig.Settings.CarveView; o.ShowRapids = !o.ShowRapids; return true; });
            ActionKeyBinder.Register("Carve.ToggleMarkers",      k => { var o = AppConfig.Settings.CarveView; o.ShowStoredPositions = !o.ShowStoredPositions; return true; });

            // Camera view snaps + projection toggle, via Helix's own routed commands so the behavior
            // (turn about the model up direction, honor RotateAroundMouseDownPoint, etc.) is exactly
            // what the view cube does. CameraController is null until the template applies - refuse
            // then, same "did nothing" contract as Play with no program.
            ActionKeyBinder.Register("Carve.ViewTop",    k => ExecCameraCommand(HelixToolkit.Wpf.CameraController.TopViewCommand));
            ActionKeyBinder.Register("Carve.ViewBottom", k => ExecCameraCommand(HelixToolkit.Wpf.CameraController.BottomViewCommand));
            ActionKeyBinder.Register("Carve.ViewFront",  k => ExecCameraCommand(HelixToolkit.Wpf.CameraController.FrontViewCommand));
            ActionKeyBinder.Register("Carve.ViewBack",   k => ExecCameraCommand(HelixToolkit.Wpf.CameraController.BackViewCommand));
            ActionKeyBinder.Register("Carve.ViewLeft",   k => ExecCameraCommand(HelixToolkit.Wpf.CameraController.LeftViewCommand));
            ActionKeyBinder.Register("Carve.ViewRight",  k => ExecCameraCommand(HelixToolkit.Wpf.CameraController.RightViewCommand));
            ActionKeyBinder.Register("Carve.OrthoToggle", k => { viewport.Orthographic = !viewport.Orthographic; return true; });

            ApplyMouseGestures();
        }

        private bool ExecCameraCommand(System.Windows.Input.RoutedCommand cmd)
        {
            var cc = viewport?.CameraController;
            if (cc == null)
                return false;
            cmd.Execute(null, cc);
            return true;
        }

        /// <summary>
        /// Mouse gestures for the camera, from the five per-function assignments in CarveViewConfig
        /// (set in Settings &gt; Keyboard's 3D view group). Defaults are Helix's stock set, measured
        /// off the vendored DLL (2026-12-15): right-drag orbits, Shift+right or middle pans,
        /// Ctrl+right drag-zooms. The primary orbit/pan fall back to those if a stored token fails
        /// to parse - a view that cannot be orbited is strictly worse than one with the wrong button.
        /// </summary>
        private void ApplyMouseGestures()
        {
            var cfg = AppConfig.Settings.CarveView;

            viewport.RotateGesture = ParseMouseGesture(cfg.OrbitMouse)
                ?? new System.Windows.Input.MouseGesture(System.Windows.Input.MouseAction.RightClick);
            viewport.RotateGesture2 = ParseMouseGesture(cfg.OrbitMouse2);
            viewport.PanGesture = ParseMouseGesture(cfg.PanMouse)
                ?? new System.Windows.Input.MouseGesture(System.Windows.Input.MouseAction.RightClick, System.Windows.Input.ModifierKeys.Shift);
            viewport.PanGesture2 = ParseMouseGesture(cfg.PanMouse2);
            viewport.ZoomGesture = ParseMouseGesture(cfg.ZoomMouse);
        }

        // "Shift+Middle" -> the gesture; "None", null, or an unknown token -> null (no binding).
        private static System.Windows.Input.MouseGesture ParseMouseGesture(string token)
        {
            if (string.IsNullOrEmpty(token) || token == "None")
                return null;

            var mods = System.Windows.Input.ModifierKeys.None;
            string button = token;
            int plus = token.LastIndexOf('+');
            if (plus > 0)
            {
                button = token.Substring(plus + 1);
                if (token.IndexOf("Shift", StringComparison.OrdinalIgnoreCase) >= 0) mods |= System.Windows.Input.ModifierKeys.Shift;
                if (token.IndexOf("Ctrl", StringComparison.OrdinalIgnoreCase) >= 0) mods |= System.Windows.Input.ModifierKeys.Control;
            }

            switch (button)
            {
                case "Left": return new System.Windows.Input.MouseGesture(System.Windows.Input.MouseAction.LeftClick, mods);
                case "Middle": return new System.Windows.Input.MouseGesture(System.Windows.Input.MouseAction.MiddleClick, mods);
                case "Right": return new System.Windows.Input.MouseGesture(System.Windows.Input.MouseAction.RightClick, mods);
                default: return null;
            }
        }

        private void CarveView_Loaded(object sender, RoutedEventArgs e)
        {
            AttachModel();
            viewport.SizeChanged += (s, ev) => FrameIfNeeded();   // frame once the viewport has a render size
            ScheduleBuild();
        }

        // Idempotent: whichever of Loaded/DataContextChanged wins the race does the wiring, the other is a
        // no-op. Both have to try, because neither is guaranteed to be the one that has a model.
        private void AttachModel()
        {
            if (model != null || !(DataContext is GrblViewModel m))
                return;
            model = m;
            // model.Position, NOT model.WorkPosition - and the names are the whole trap.
            //
            // Position IS the live work position: on a controller that reports MPos (which grblHAL does),
            // GrblViewModel sets Position.Set(ToWorkFrame(MachinePosition)) on every status report, which
            // also undoes the WCS rotation. WorkPosition is only written on the other branch - when the
            // controller reports WPos directly - so on this hardware it is an object that never changes.
            //
            // Subscribing to it meant the cone sat wherever it was first drawn and only moved during
            // playback, which owns it separately. Reported 2026-09-21: "when I'm jogging around it don't
            // move, it just sits there on the origin of the stock".
            wpos = model.Position;
            if (wpos != null)
                wpos.PropertyChanged += Wpos_PropertyChanged;
            model.PropertyChanged += Model_PropertyChanged;

            // The machine envelope is sized from $130-$132, and those arrive AFTER this view first builds
            // itself. Measured 2026-09-21: the scene was built at 01:36:45.399 with travel (0,0,0), and the
            // settings landed at 01:36:46.055 - two thirds of a second later. Nothing asked for a rebuild,
            // so the envelope stayed collapsed to its 1 mm floor for the rest of the session: a dot above
            // the stock, indistinguishable from "no envelope drawn".
            //
            // Jogging and running did not help, because neither changes anything the scene signature
            // watches. Only the settings themselves do, and they have an event for exactly this.
            GrblSettings.SettingsReloaded += Settings_Reloaded;

            // The stored-position markers come from the $# report, which arrives on its own schedule -
            // and the settings hook above does not cover it, because $# is not settings. Same shape as
            // the envelope: data the scene needs, landing after the scene was built, with nothing asking
            // for a redraw. Watching the collection covers both the late arrival and a later re-teach.
            GrblWorkParameters.CoordinateSystems.CollectionChanged += CoordinateSystems_Changed;

            // The view options apply live while their dialog is open, so the effect of a toggle is visible
            // at the moment it is made rather than on the next rebuild for some other reason.
            AppConfig.Settings.CarveView.PropertyChanged += ViewOptions_Changed;
        }

        private void ViewOptions_Changed(object sender, PropertyChangedEventArgs e)
        {
            // The mouse assignments shape input, not the scene - apply them and skip the rebuild.
            switch (e.PropertyName)
            {
                case nameof(CarveViewConfig.OrbitMouse):
                case nameof(CarveViewConfig.OrbitMouse2):
                case nameof(CarveViewConfig.PanMouse):
                case nameof(CarveViewConfig.PanMouse2):
                case nameof(CarveViewConfig.ZoomMouse):
                    ApplyMouseGestures();
                    return;
            }
            ScheduleBuild();
        }

        private void CoordinateSystems_Changed(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new System.Action(ScheduleBuild), DispatcherPriority.Background);
        }

        /// <summary>
        /// The controller's settings have (re)arrived - the envelope may now have a size, or a different
        /// one. The signature check inside BuildScene makes this free when nothing actually moved.
        /// </summary>
        private void Settings_Reloaded(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new System.Action(ScheduleBuild), DispatcherPriority.Background);
        }

        // Build the scene on a fresh dispatcher cycle. BuildToolpath runs GCodeEmulator.Execute, which pumps the
        // dispatcher (Machine.Reset -> GrblParserState.Get -> DoEvents); doing that directly from a layout/focus
        // pass (e.g. the IsVisibleChanged raised while a TabItem takes focus) throws "dispatcher processing is
        // suspended". Deferring runs it after the pass. The flag coalesces repeated requests.
        private bool buildScheduled;
        private void ScheduleBuild()
        {
            if (buildScheduled)
                return;
            buildScheduled = true;
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                buildScheduled = false;

                // DO NOT BUILD WHILE A PROGRAM IS LOADING. A background load parses on a WORKER thread
                // (GCodeProgram.BackgroundLoad -> Task.Run -> GCodeJob.ParseFileLines) and APPENDS to
                // GCodeParser.Tokens for the whole parse. That is the very List GCodeJob.Tokens hands out
                // by reference and that BuildToolpath walks with a foreach, so a build started now races
                // the loader and the enumerator throws "Collection was modified; enumeration operation may
                // not execute" - issue #24, from a large program plus a click on this view. Reproduced in
                // tools/carve-race-probe: 716 builds into a single background load before it threw, and
                // the same list walks 80,008 actions clean once the load has finished.
                //
                // The FileName hook in Model_PropertyChanged schedules a build into exactly this window -
                // FileName is set by AddBlock(Action.New) at the START of a load, before the worker begins.
                //
                // A snapshot is NOT the fix. new List<>(GCode.File.Tokens) enumerates the list to copy it,
                // so it carries the same race in a shorter window: a reliable crash becomes a rare one.
                // Skipping costs nothing, because the IsLoading hook below rebuilds the moment the load
                // completes - which is also when the token count is final and worth building from.
                if (model != null && model.IsLoading)
                    return;

                if (IsVisible)
                    BuildScene();
            }), DispatcherPriority.Background);
        }

        private void CarveView_Unloaded(object sender, RoutedEventArgs e)
        {
            GrblSettings.SettingsReloaded -= Settings_Reloaded;
            GrblWorkParameters.CoordinateSystems.CollectionChanged -= CoordinateSystems_Changed;
            AppConfig.Settings.CarveView.PropertyChanged -= ViewOptions_Changed;
            if (wpos != null)
                wpos.PropertyChanged -= Wpos_PropertyChanged;
            if (model != null)
                model.PropertyChanged -= Model_PropertyChanged;
            timer?.Stop();
        }

        // A program load (FileName change) while the view is open: rebuild the toolpath/stock.
        private void Model_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GrblViewModel.FileName) && IsVisible)
                ScheduleBuild();
            // The work offset is what places the machine envelope in work space, and a Setup/probe run
            // changes it WHILE this view is open. Rebuilding only when the view became visible was enough
            // while this lived in a TAB - returning to the tab re-showed it, which re-asked - but split
            // screen keeps it permanently visible, so after a probe moved the origin nothing ever re-asked
            // and the envelope kept its old placement while the stock and toolpath sat in the new frame.
            // Reported 2026-08-10: "3D view ... is not even in the work envelope", right after a Setup run.
            //
            // Cheap to call on every notification: BuildScene's signature check already includes the
            // offset, so an unchanged one returns early instead of re-adding the carve mesh.
            else if (e.PropertyName == nameof(GrblViewModel.WorkPositionOffset) && IsVisible)
                ScheduleBuild();
            // The load has finished, so the token list is complete and nothing is appending to it. This is
            // the other half of the guard in ScheduleBuild: the FileName notification that would normally
            // have built this view arrives at the START of a load and is now skipped, so without this hook
            // the view would sit empty until something else happened to ask for a rebuild.
            else if (e.PropertyName == nameof(GrblViewModel.IsLoading) && model != null && !model.IsLoading && IsVisible)
                ScheduleBuild();
        }

        // The controller settings/offsets that size + place the envelope and the loaded program may arrive after
        // this control is built, so rebuild the scene each time the view is shown.
        private void CarveView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
                ScheduleBuild();
        }

        private void Wpos_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {

            UpdateTool();
        }


        // ---- IToolpathView ----

        /// <summary>Show a program's toolpath. The scene is rebuilt from GCode.File, so the tokens are
        /// only the host's way of saying "there is a program now".</summary>
        public void Open(List<GCodeToken> tokens)
        {
            ScheduleBuild();
        }

        /// <summary>
        /// The program is gone, so the carve goes with it. The mesh depicts material removed BY THAT
        /// PROGRAM: leaving it up claims the stock is cut when nothing on screen says so, and the next
        /// job would preview onto an already-carved surface - simulated removal indistinguishable from
        /// real. The board itself stays, uncarved, because the material is still on the table.
        /// </summary>
        public void Close()
        {
            carveVisual = null;
            carveMesh = null;
            meshPos = null;
            hmap = null;
            haveLast = false;
            dirtyCells.Clear();
            haveBox = haveCutZ = false;
            segs.Clear();
            // The signature is built from the program, which has just emptied, so this would rebuild
            // anyway - but only once something asks. Ask now, so the stale carve cannot be seen in the
            // gap before the next program loads (which is exactly when the operator looks at it).
            lastSceneSig = null;
            ScheduleBuild();
        }

        private static double Travel(int axis)
        {
            double t = GrblSettings.GetDouble(GrblSetting.MaxTravelBase + axis);
            return double.IsNaN(t) ? 0d : Math.Abs(t);
        }

        // +machine direction away from home (mirrors SurfaceSpoilboard): with force-set-origin the home corner
        // sits at machine 0 and travel is positive on the homing-dir axes; otherwise grbl keeps travel <= 0.
        private static double AxisDir(int axis)
        {
            if (GrblInfo.ForceSetOrigin)
                return GrblInfo.HomingDirection.HasFlag(GrblInfo.AxisIndexToFlag(axis)) ? 1d : -1d;
            return -1d;
        }

        private static double EnvMin(int axis) { return AxisDir(axis) > 0d ? 0d : -Travel(axis); }
        private static double EnvMax(int axis) { return AxisDir(axis) > 0d ? Travel(axis) : 0d; }

        // Work offset (machine = work + WCO), 0 when unknown - used to draw the machine envelope in work space.
        private double Wco(int axis)
        {
            var o = model?.WorkPositionOffset;
            if (o == null)
                return 0d;
            double v = axis == 0 ? o.X : axis == 1 ? o.Y : o.Z;
            return double.IsNaN(v) ? 0d : v;
        }

        // The stored positions worth drawing: the tool-swap park and the tool-length position. Both are
        // places the machine GOES, which is what makes them worth seeing next to the stock - a fixture or
        // a work offset is somewhere the work IS, and the stock already shows that.
        //
        // All-zero means never taught (grbl has no "is defined" flag), so an untaught G30 is not drawn at
        // machine zero as though it were a real park - the same filter the go-to menu applies, for the
        // same reason.
        private static readonly string[] MarkedPositions = { "G30", "G59.3" };

        private static bool IsTaught(CoordinateSystem cs)
        {
            if (cs == null)
                return false;
            for (int i = 0; i < GrblInfo.NumAxes && i < cs.Values.Length; i++)
                if (!double.IsNaN(cs.Values[i]) && cs.Values[i] != 0d)
                    return true;
            return false;
        }

        // Machine -> work, the same plain subtraction that places the envelope. Under a ROTATED work
        // coordinate system that is an approximation: the rotation says how the work frame sits on the
        // table, and honouring it is the controller's job. The markers are therefore exactly as right as
        // the envelope they sit inside, which is the consistency that matters here - the live cone goes
        // through ToWorkFrame and IS rotation-correct, so on a rotated WCS the cone is the one to trust.
        private Point3D MarkerPoint(CoordinateSystem cs)
        {
            return new Point3D(
                (cs.Values.Length > 0 ? cs.Values[0] : 0d) - Wco(0),
                (cs.Values.Length > 1 ? cs.Values[1] : 0d) - Wco(1),
                (cs.Values.Length > 2 ? cs.Values[2] : 0d) - Wco(2));
        }

        // Signature of the inputs that shape the scene: the program (identity + size) plus the machine envelope
        // and work offset that size/place it. Re-showing the tab rebuilds only when one of these actually
        // changed - otherwise the retained visuals (including the live-carved mesh) just re-render.
        private string lastSceneSig;
        private string SceneSignature()
        {
            int cnt = GCode.File.Tokens?.Count ?? 0;
            string name = model?.FileName ?? string.Empty;
            // The stock belongs in the signature too, or editing it in Setup leaves the old block on
            // screen: the program is unchanged, so nothing else here would differ.
            var st = CNC.Core.GCodeProgramComments.Stock;
            var sec = StartJobConfig.Section;
            string stockSig = st != null
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "d{0:F2},{1:F2},{2:F2},{3},{4:F2},{5:F2}",
                                st.Value.X, st.Value.Y, st.Value.Z, st.Value.HasOrigin, st.Value.OX, st.Value.OY)
                : sec != null
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "s{0:F2},{1:F2},{2:F2}",
                                    sec.Width, sec.Height, sec.Thickness)
                    : "-";
            // The markers go in too, or re-teaching G30 leaves the old pin on screen: nothing else in
            // this signature would differ.
            var marks = new System.Text.StringBuilder();
            foreach (string code in MarkedPositions)
            {
                var cs = GrblWorkParameters.CoordinateSystems.FirstOrDefault(c => c.Code == code);
                marks.Append(IsTaught(cs)
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}:{1:F3},{2:F3},{3:F3};",
                                    code, cs.Values[0], cs.Values[1], cs.Values.Length > 2 ? cs.Values[2] : 0d)
                    : code + ":-;");
            }

            // Homing too: it decides whether machine zero is a place worth marking, and a controller that
            // turns it on without changing a travel limit would otherwise leave the signature identical
            // and the home dot missing for the rest of the session. Same argument for the view options -
            // a toggle changes nothing else here, so without them the rebuild they request is discarded
            // as redundant and the checkbox does nothing.
            var opt = AppConfig.Settings.CarveView;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}|{1}|{2:F3},{3:F3},{4:F3},{5:F3},{6:F3},{7:F3}|{8}|{9}|{10}|{11}{12}{13}{14}{15}|{16},{17},{18}",
                cnt, name,
                EnvMin(0) - Wco(0), EnvMax(0) - Wco(0),
                EnvMin(1) - Wco(1), EnvMax(1) - Wco(1),
                EnvMin(2) - Wco(2), EnvMax(2) - Wco(2),
                stockSig, marks, GrblInfo.HomingEnabled,
                opt.ShowRapids, opt.ShowStock, opt.ShowGrid, opt.ShowStoredPositions, opt.ShowWorkEnvelope,
                opt.CutColor, opt.RapidColor, opt.StockColor);
        }

        private void BuildScene()
        {
            if (viewport == null)
                return;

            // Skip the (expensive) clear-and-rebuild when nothing that shapes the scene has changed since the
            // last build and the scene is still populated. Re-adding the full carve mesh (300k+ triangles for a
            // large program) on every IsVisibleChanged is what made returning to the Job tab stall for ~1-2 s;
            // when unchanged the retained visuals re-render for free - just refresh the tool cone + framing.
            string sig = SceneSignature();

            // Instrumentation only (-debuglog=carve). Two fixes aimed at the stock block have now failed to
            // change what the operator sees, so the next step is reading what this method actually does
            // rather than reasoning about it again: whether a program is even loaded, whether the STOCK
            // comment parsed, whether the signature short-circuit skipped the rebuild, and whether the
            // viewport had a size to lay out into (the missing-gridlines-until-tab-switch report).
            if (DebugLog.Enabled)
            {
                var st = CNC.Core.GCodeProgramComments.Stock;
                DebugLog.Write("carve", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "BuildScene vp={0:0}x{1:0} children={2} sigChanged={3} loaded={4} haveBox={5} tokens={6} | stock={7} | file=\"{8}\"",
                    viewport.ActualWidth, viewport.ActualHeight, viewport.Children.Count,
                    sig != lastSceneSig, GCode.File.IsLoaded, haveBox, GCode.File.Tokens?.Count ?? 0,
                    st == null ? "(none declared)" : string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "X={0:0.###} Y={1:0.###} Z={2:0.###} hasOrigin={3} OX={4:0.###} OY={5:0.###}",
                        st.Value.X, st.Value.Y, st.Value.Z, st.Value.HasOrigin, st.Value.OX, st.Value.OY),
                    model?.FileName ?? string.Empty));

                // The envelope's own numbers, because "the machine envelope is not drawn" cannot be told
                // from "the machine envelope is drawn 1 mm wide at the origin" by looking at the picture -
                // both are an empty screen with the stock framed by ZoomExtents. Travel comes from
                // $130-$132 and reads 0 when the lookup misses, which collapses the box; the placement
                // comes from the work offset. Logging the raw travel, the resulting bounds and the WCO
                // separates those three causes in one line.
                DebugLog.Write("carve", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "envelope travel=({0:0.###},{1:0.###},{2:0.###}) dir=({3:0},{4:0},{5:0}) fso={6} | wco=({7:0.###},{8:0.###},{9:0.###}) | box X {10:0.###}..{11:0.###} Y {12:0.###}..{13:0.###} Z {14:0.###}..{15:0.###}",
                    Travel(0), Travel(1), Travel(2),
                    AxisDir(0), AxisDir(1), AxisDir(2), GrblInfo.ForceSetOrigin,
                    Wco(0), Wco(1), Wco(2),
                    EnvMin(0) - Wco(0), EnvMax(0) - Wco(0),
                    EnvMin(1) - Wco(1), EnvMax(1) - Wco(1),
                    EnvMin(2) - Wco(2), EnvMax(2) - Wco(2)));
            }

            if (sig == lastSceneSig && viewport.Children.Count > 0)
            {
                UpdateTool();
                FrameIfNeeded();
                return;
            }
            lastSceneSig = sig;

            viewport.Children.Clear();
            viewport.Children.Add(new DefaultLights());
            // Cleared on every rebuild; whichever stock path runs below puts it back up if it has nothing
            // to draw. (Not cleared on the short-circuit return above - that scene is unchanged, message
            // included.)
            if (txtNoStock != null)
                txtNoStock.Visibility = Visibility.Collapsed;

            // machine envelope shifted into work coordinates
            double xmin = EnvMin(0) - Wco(0), xmax = EnvMax(0) - Wco(0);
            double ymin = EnvMin(1) - Wco(1), ymax = EnvMax(1) - Wco(1);
            double zmin = EnvMin(2) - Wco(2), zmax = EnvMax(2) - Wco(2);
            double xs = Math.Max(xmax - xmin, 1d), ys = Math.Max(ymax - ymin, 1d), zs = Math.Max(zmax - zmin, 1d);

            // Re-arm the one-shot framing whenever the envelope's extents change. The first build runs
            // BEFORE the controller's settings arrive, so FrameIfNeeded zoomed onto a 1 mm scene - the
            // cone and a giant marker ball filling the screen at startup (reported with a screenshot,
            // 2026-12-14) - and framed=true then kept that camera for the session. Keyed to the envelope
            // alone, not the scene signature, so an option toggle or a re-taught marker never yanks a
            // camera the operator has placed; a work-offset change moves the whole scene, so re-framing
            // there is the right thing too.
            string envExtents = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:F3},{1:F3},{2:F3},{3:F3},{4:F3},{5:F3}", xmin, xmax, ymin, ymax, zmin, zmax);
            if (envExtents != lastEnvExtents)
            {
                lastEnvExtents = envExtents;
                framed = false;
            }

            var options = AppConfig.Settings.CarveView;

            // Work envelope as a DOTTED wireframe box. The grid below is built from these same numbers and
            // already carries the footprint - the floor and the XY extent - so the box adds the walls and
            // the Z ceiling. Dotted (short dashes with gaps) so the twelve edges read as a boundary rather
            // than competing with the toolpath; optional because headroom is not a question every operator
            // asks this view.
            if (options.ShowWorkEnvelope)
                AddWorkEnvelope(xmin, xmax, ymin, ymax, zmin, zmax);

            // bed grid at the envelope floor
            if (options.ShowGrid)
            {
                viewport.Children.Add(new GridLinesVisual3D
                {
                    Center = new Point3D((xmin + xmax) / 2d, (ymin + ymax) / 2d, zmin),
                    LengthDirection = new Vector3D(1, 0, 0),
                    Normal = new Vector3D(0, 0, 1),
                    Length = xs,
                    Width = ys,
                    MinorDistance = 50d,
                    MajorDistance = 100d,
                    Thickness = 0.6d,
                    Fill = Brushes.Gray
                });
            }

            // stored-position markers, inside the envelope they are measured against
            if (options.ShowStoredPositions)
            {
                int marked = AddPositionMarkers(zmin);
                if (DebugLog.Enabled)
                    DebugLog.Write("carve", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "markers drawn={0} of {1} | coordinateSystems={2}",
                        marked, MarkedPositions.Length, GrblWorkParameters.CoordinateSystems.Count));

                AddHomeMarker();
            }

            // stock: the solid carve mesh (deforms as the cutter passes) when a program is loaded; otherwise a
            // plain default block. Only one of them is shown so there is no z-fighting/see-through.
            //
            // BuildToolpath runs either way - it also produces the segment list that playback and the stock
            // sizing depend on, so skipping it to hide a block would take the program's motion with it.
            BuildToolpath();
            if (options.ShowStock)
            {
                if (carveVisual != null)
                {
                    // Repaint before adding. The carve mesh is built once per program, so like the toolpath
                    // lines it would otherwise keep the colour it was born with until the next file opened.
                    if (carveVisual.Content is GeometryModel3D mesh)
                    {
                        mesh.Material = MaterialHelper.CreateMaterial(options.StockColor);
                        mesh.BackMaterial = MaterialHelper.CreateMaterial(Shade(options.StockColor));
                    }
                    viewport.Children.Add(carveVisual);
                }
                else
                    AddStock();
            }

            // tool cone - tip at the cutter, widening upward
            toolCone = new TruncatedConeVisual3D
            {
                Origin = new Point3D(0d, 0d, 0d),
                Normal = new Vector3D(0, 0, 1),
                Height = Math.Max(zs * 0.2d, 15d),
                BaseRadius = 0d,
                TopRadius = Math.Max(defaultToolRadius, 0.5d),   // real cutter radius from the program's (TOOL ...)
                Fill = Brushes.OrangeRed
            };
            viewport.Children.Add(toolCone);

            UpdateTool();
            FrameIfNeeded();
        }

        // Frame the scene once - but only after the viewport has a render size. ZoomExtents before layout frames a
        // degenerate box (it ends up zoomed onto the tool tip). Re-armed (framed=false) when a program loads, and
        // also driven from the viewport's SizeChanged so the first real layout triggers it.
        private void FrameIfNeeded()
        {
            if (framed || viewport == null || viewport.ActualWidth < 1d || viewport.ActualHeight < 1d)
                return;
            framed = true;
            viewport.ZoomExtents(0);
        }

        // The work envelope as a dotted green wireframe box - twelve edges, each chopped into dashes.
        // LinesVisual3D only draws solid strokes, so "dotted" is simply more, shorter segments in the
        // same point list. Green matches what the envelope has always been called in this product.
        private void AddWorkEnvelope(double xmin, double xmax, double ymin, double ymax, double zmin, double zmax)
        {
            var c = new Point3D[] {
                new Point3D(xmin, ymin, zmin), new Point3D(xmax, ymin, zmin),
                new Point3D(xmax, ymax, zmin), new Point3D(xmin, ymax, zmin),
                new Point3D(xmin, ymin, zmax), new Point3D(xmax, ymin, zmax),
                new Point3D(xmax, ymax, zmax), new Point3D(xmin, ymax, zmax)
            };
            int[,] edges = { {0,1},{1,2},{2,3},{3,0}, {4,5},{5,6},{6,7},{7,4}, {0,4},{1,5},{2,6},{3,7} };

            var pts = new Point3DCollection();
            for (int i = 0; i < edges.GetLength(0); i++)
                AddDashedEdge(pts, c[edges[i, 0]], c[edges[i, 1]], 4d, 4d);

            viewport.Children.Add(new LinesVisual3D { Color = Colors.Green, Thickness = 1d, Points = pts });
        }

        private static void AddDashedEdge(Point3DCollection pts, Point3D a, Point3D b, double dash, double gap)
        {
            var v = b - a;
            double len = v.Length;
            if (len < 0.01d)
                return;
            v.Normalize();
            for (double pos = 0d; pos < len; pos += dash + gap)
            {
                double end = Math.Min(pos + dash, len);
                pts.Add(a + v * pos);
                pts.Add(a + v * end);
            }
        }

        // Say so, rather than draw a board nobody described. Called from the two places that used to invent
        // one (a 150x150x19 block at the origin, or a 19 mm thickness under a real footprint).
        private void NoStockInfo(string why)
        {
            if (txtNoStock != null)
                txtNoStock.Visibility = Visibility.Visible;
            if (DebugLog.Enabled)
                DebugLog.Write("carve", "no stock block drawn - " + why);
        }

        // The stock block: the program's XY bounding box plus a margin, from the deepest cut up to work Z0.
        private void AddStock()
        {
            double margin = 6d, top, bottom, cx, cy, sx, sy;

            // Two independent facts, and the block needs BOTH: where the board is (declared, or inferred
            // from the program) and how thick it is (declared, or the depth of a real cut). Missing either,
            // there is nothing honest to draw - the stand-in block this replaces was a size the operator
            // never gave and could not tell apart from one they did.
            bool haveFootprint = (haveStockOrigin && stockX > 0d && stockY > 0d) || haveBox;
            bool haveThickness = stockZ > 0d || haveCutZ;
            if (!haveFootprint || !haveThickness)
            {
                NoStockInfo(string.Format("footprint={0} thickness={1}", haveFootprint, haveThickness));
                return;
            }

            if (haveStockOrigin && stockX > 0d && stockY > 0d)
            {
                // Declared stock (from the program, or Setup when it declares none): draw the real board
                // in its real place. Deliberately NOT gated on haveBox - with no program loaded this used
                // to fall through to a 150x150 stand-in at the origin, which is what an emptied Job tab
                // showed after a run finished: a placeholder easily mistaken for the real stock being
                // wrong. The board is on the table whether or not a program is open.
                top = 0d;
                bottom = stockZ > 0d ? -stockZ : cutMinZ;   // one of the two is known - see the guard above
                if (haveBox)
                    top = Math.Max(bMax.Z, 0d);
                if (haveCutZ)
                    bottom = Math.Min(bottom, cutMinZ);   // a through-CUT goes deeper than the stock - see InitHeightmap
                sx = stockX;
                sy = stockY;
                cx = stockOX + stockX / 2d;
                cy = stockOY + stockY / 2d;
            }
            else
            {
                // No declared board, but a program is loaded (the guard above required one or the other):
                // its own extents are the only statement about the material that exists.
                top = Math.Max(bMax.Z, 0d);
                bottom = Math.Min(stockZ > 0d ? -stockZ : cutMinZ, top - 1d);
                sx = (bMax.X - bMin.X) + 2d * margin;
                sy = (bMax.Y - bMin.Y) + 2d * margin;
                cx = (bMin.X + bMax.X) / 2d;
                cy = (bMin.Y + bMax.Y) / 2d;
            }

            double h = Math.Max(top - bottom, 1d);

            // Instrumentation only - which branch drew it, and off what numbers.
            if (DebugLog.Enabled)
                DebugLog.Write("carve", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "AddStock branch={0} | centre {1:0.##},{2:0.##} size {3:0.##} x {4:0.##} mm | z {5:0.##}..{6:0.##} | declared Z={7:0.##} cutMinZ={8}",
                    (haveStockOrigin && stockX > 0d && stockY > 0d) ? "DECLARED" : "cut-bbox+margin",
                    cx, cy, sx, sy, bottom, top, stockZ,
                    haveCutZ ? cutMinZ.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "none"));

            viewport.Children.Add(new BoxVisual3D
            {
                Center = new Point3D(cx, cy, bottom + h / 2d),
                Length = Math.Max(sx, 1d),
                Width = Math.Max(sy, 1d),
                Height = h,
                // Translucent, and the SAME colour as the carve mesh's top face - this is the no-program
                // stand-in for that block, so the two must not drift apart when the colour is changed.
                Fill = new SolidColorBrush(Color.FromArgb(90, AppConfig.Settings.CarveView.StockColor.R,
                                                              AppConfig.Settings.CarveView.StockColor.G,
                                                              AppConfig.Settings.CarveView.StockColor.B))
            });
        }

        // Build the ordered motion (segs) + the cut/rapid toolpath lines + bounding box from the loaded program.
        // Rebuilds only when the program (token list) changes; otherwise re-adds the cached line visuals.
        private void BuildToolpath()
        {
            var tokens = GCode.File.Tokens;
            int cnt = tokens?.Count ?? 0;
            string name = model?.FileName ?? string.Empty;

            if (cnt != builtCount || name != builtName)
            {
                builtCount = cnt;
                builtName = name;
                segs.Clear();
                haveBox = haveCutZ = false;
                StopPlayback();

                var cut = new Point3DCollection();
                var rapid = new Point3DCollection();

                ParseTools();
                double curRad = defaultToolRadius;
                int curShp = defaultToolShape;
                double curAng = defaultToolAngle;

                if (tokens != null)
                {
                    var emu = new GCodeEmulator(true);   // translate canned cycles / G28 / G30 into moves
                    emu.SetStartPosition(new CNC.Core.Point3D(0d, 0d, 0d));

                    foreach (var a in emu.Execute(tokens))
                    {
                        switch (a.Token.Command)
                        {
                            case Commands.ToolSelect:
                            case Commands.M61:
                                if (a.Token is GCToolSelect ts)
                                {
                                    var ti = CNC.Core.GCodeProgramComments.For(ts.Tool);
                                    if (ti.HasValue)
                                    {
                                        curRad = Math.Max(ti.Value.Diameter / 2d, 0.1d);
                                        curShp = ShapeId(ti.Value.Shape);
                                        curAng = ti.Value.Angle;
                                    }
                                }
                                break;
                            case Commands.G0:
                                AddSeg(a.Start.ToMedia3D(), a.End.ToMedia3D(), true, curRad, curShp, curAng, cut, rapid);
                                break;
                            case Commands.G1:
                                AddSeg(a.Start.ToMedia3D(), a.End.ToMedia3D(), false, curRad, curShp, curAng, cut, rapid);
                                // NOT every G1 that arrives here is a cut. The emulator reports a G38.x probe
                                // as a G1 (it draws like one), and a G53 move is in the MACHINE frame, not the
                                // work frame the stock lives in. Neither removes material: a Setup program,
                                // whose deepest motion is a toolsetter probe at Z-83 in G91, was drawing a
                                // 6.35 mm board as an 83 mm slab. Observed in the carve log, cutMinZ=-83
                                // against declared 6.35, 2026-08-12.
                                if (!a.IsProbe && !a.IsInMachineCoord)
                                    GrowCut(a.Start.ToMedia3D(), a.End.ToMedia3D());
                                break;
                            case Commands.G2:
                            case Commands.G3:
                                var pts = (a.Token as GCArc).GeneratePoints(emu.Plane, a.Start.ToArray(), 5, emu.DistanceMode == DistanceMode.Incremental);
                                var p = a.Start;
                                foreach (var q in pts)
                                {
                                    AddSeg(p.ToMedia3D(), q.ToMedia3D(), false, curRad, curShp, curAng, cut, rapid);
                                    GrowCut(p.ToMedia3D(), q.ToMedia3D());
                                    p = q;
                                }
                                break;
                            default:
                                if (!a.End.Equals(a.Start))
                                    AddSeg(a.Start.ToMedia3D(), a.End.ToMedia3D(), a.IsRetract, curRad, curShp, curAng, cut, rapid);
                                break;
                        }
                    }
                }

                cutLines = new LinesVisual3D { Color = AppConfig.Settings.CarveView.CutColor, Thickness = 1.4d, Points = cut };
                rapidLines = new LinesVisual3D { Color = AppConfig.Settings.CarveView.RapidColor, Thickness = 0.6d, Points = rapid };

                InitHeightmap();   // fresh stock surface sized to the new program
                framed = false;    // re-frame the camera to the new program/stock on the next build
            }

            // Colours are applied HERE, not where the visuals are created: those are cached and only rebuilt
            // when the program changes, so a colour set while a program is loaded would not have taken until
            // the next file was opened.
            var opt = AppConfig.Settings.CarveView;
            if (cutLines != null)
                cutLines.Color = opt.CutColor;
            if (rapidLines != null)
                rapidLines.Color = opt.RapidColor;

            // The rapids are still BUILT when hidden - they are part of the segment list playback walks, and
            // they size the stock. Only the lines are left out of the scene.
            if (rapidLines != null && opt.ShowRapids)
                viewport.Children.Add(rapidLines);
            if (cutLines != null)
                viewport.Children.Add(cutLines);
        }

        private static int ShapeId(string shape)
        {
            if (shape == "BALL") return ShapeBall;
            if (shape == "VBIT") return ShapeVbit;
            return ShapeFlat;
        }

        private void AddSeg(Point3D a, Point3D b, bool rapid, double radius, int shape, double angle, Point3DCollection cut, Point3DCollection rapidColl)
        {
            double len = (b - a).Length;
            segs.Add(new Seg { A = a, B = b, Rapid = rapid, Len = len, Radius = radius, Shape = shape, Angle = angle });

            var coll = rapid ? rapidColl : cut;
            coll.Add(a);
            coll.Add(b);

            Grow(a);
            Grow(b);
        }

        // Both tool geometry and declared stock size now come from the shared CNC.Core.GCodeProgramComments
        // parser (already rebuilt by the time this runs - it's refreshed synchronously on the same Load
        // File/Load Folder completion this view's poll-on-render eventually notices), no local re-scan needed.
        // defaultToolRadius is the lowest-numbered tool's radius (used before the first tool change and for
        // the live cone).
        private void ParseTools()
        {
            defaultToolRadius = 3d;
            defaultToolShape = ShapeFlat;
            defaultToolAngle = 0d;

            var stock = CNC.Core.GCodeProgramComments.Stock;
            stockX = stock?.X ?? 0d;
            stockY = stock?.Y ?? 0d;
            stockZ = stock?.Z ?? 0d;
            haveStockOrigin = stock?.HasOrigin ?? false;
            stockOX = stock?.OX ?? 0d;
            stockOY = stock?.OY ?? 0d;

            // Nothing declared? Fall back to the Setup tab's stock. It describes the board physically on
            // the table, which for anything generated here is the same board the program was laid out
            // against - and it beats the alternative, which is inventing a block from the toolpath's own
            // bounding box. Same origin convention as a Work Order: Setup's corner probe puts work (0,0)
            // at the stock's minimum corner.
            //
            // The program's own declaration still WINS when it has one, and that ordering matters: a
            // posted file (Fusion) may have been made for entirely different material from whatever is
            // clamped down now, so its own statement about itself is the better authority.
            if (stock == null)
            {
                var sec = StartJobConfig.Section;
                if (sec != null && sec.Width > 0d && sec.Height > 0d)
                {
                    stockX = sec.Width;
                    stockY = sec.Height;
                    stockZ = sec.Thickness;
                    stockOX = stockOY = 0d;
                    haveStockOrigin = true;
                }
            }

            int lowest = int.MaxValue;
            foreach (var kv in CNC.Core.GCodeProgramComments.All)
                if (kv.Key < lowest)
                {
                    lowest = kv.Key;
                    defaultToolRadius = Math.Max(kv.Value.Diameter / 2d, 0.1d);
                    defaultToolShape = ShapeId(kv.Value.Shape);
                    defaultToolAngle = kv.Value.Angle;
                }
        }

        // Record a cutting move's depth - called ONLY from the G1/G2/G3 arms of BuildToolpath's switch, never
        // from the default arm (probes, retracts, emulator-expanded parks) and never for a rapid.
        private void GrowCut(Point3D a, Point3D b)
        {
            double z = Math.Min(a.Z, b.Z);
            cutMinZ = haveCutZ ? Math.Min(cutMinZ, z) : z;
            haveCutZ = true;
        }

        // Cut moves define the part footprint; rapids (often above the stock at safe Z) don't grow the stock.
        private void Grow(Point3D p)
        {
            if (!haveBox)
            {
                bMin = bMax = p;
                haveBox = true;
                return;
            }
            bMin = new Point3D(Math.Min(bMin.X, p.X), Math.Min(bMin.Y, p.Y), Math.Min(bMin.Z, p.Z));
            bMax = new Point3D(Math.Max(bMax.X, p.X), Math.Max(bMax.Y, p.Y), Math.Max(bMax.Z, p.Z));
        }

        // ---- dexel material removal ----

        // Allocate the stock heightmap (cells start at the stock top) + the surface mesh, sized to the program.
        private void InitHeightmap()
        {
            carveVisual = null;
            carveMesh = null;
            meshPos = null;
            hmap = null;
            haveLast = false;
            dirtyCells.Clear();
            if (!haveBox)
                return;

            // How thick is the board? Nothing declared it, and no cutting move went below Z0 to imply it -
            // this program is all rapids and probes. Leave carveVisual null so BuildScene falls through to
            // AddStock, which says "No stock size information" instead of inventing a 19 mm slab.
            if (stockZ <= 0d && !haveCutZ)
            {
                NoStockInfo("no declared thickness, and no cutting move to infer one from");
                return;
            }

            // Footprint: the real (STOCK X Y) when the program gives it (centred on the cut), else the toolpath
            // bbox + margin. Never smaller than the cut extents so the toolpath always stays on the stock.
            const double margin = 6d;
            double x0, x1, y0, y1;

            if (haveStockOrigin && stockX > 0d && stockY > 0d)
            {
                // The program said where the material actually is, so draw THAT rather than a block
                // inferred from the cut. Centring on the toolpath put a correctly-sized board around
                // whatever was being engraved instead of where the operator's stock sits - a 368x232
                // board rendered as a block the size of the lettering on it.
                // EXACTLY the declared board - no union with the toolpath's bounding box. That union was
                // meant to keep an over-running cut on the mesh, but the box is grown by Grow() from
                // rapids as well as cuts (AddSeg), so a program opening with "G53 G0 X.. Y.. Z0" - which
                // every Work Order does - dragged a corner of the stock out to a MACHINE coordinate and
                // rendered the board with a huge slab attached. It was never a cut-extent signal.
                //
                // Nothing is lost by dropping it: material outside the declared stock does not exist, and
                // a cut that leaves the board simply carves nothing (the heightmap indices clamp).
                x0 = stockOX; x1 = stockOX + stockX;
                y0 = stockOY; y1 = stockOY + stockY;
            }
            else
            {
                // Size-only (Fusion) or nothing declared: the origin could be any point on the block, so
                // centring on the cut is the least-wrong guess available.
                double cx = (bMin.X + bMax.X) / 2d, cy = (bMin.Y + bMax.Y) / 2d;
                double sx = (bMax.X - bMin.X) + 2d * margin, sy = (bMax.Y - bMin.Y) + 2d * margin;
                if (stockX > 0d) sx = Math.Max(sx, stockX);
                if (stockY > 0d) sy = Math.Max(sy, stockY);
                x0 = cx - sx / 2d; x1 = cx + sx / 2d; y0 = cy - sy / 2d; y1 = cy + sy / 2d;
            }
            htop = 0d;                                       // stock top = work Z0 (the material top); rapids above don't cut
            // The declared thickness is the board, full stop. Only a real CUT is allowed to argue with it -
            // a through-cut genuinely does go deeper than the stock, and the mesh has to reach that far or
            // the trail runs off the bottom of the block. cutMinZ, not bMin.Z: the bounding box counts
            // rapids, probe approaches and expanded G28/G30 parks, none of which remove material. That is
            // what drew a 6.35 mm board as an ~80 mm slab on a Setup job, whose deepest motion is a
            // toolsetter probe. A program with no cutting moves at all leaves the declared thickness alone.
            hbot = stockZ > 0d ? -stockZ : Math.Min(cutMinZ, -1d);   // one of the two is known - see the guard at the top
            if (haveCutZ)
                hbot = Math.Min(hbot, cutMinZ);
            if (hbot >= htop) hbot = htop - 1d;

            // Instrumentation only: the numbers the block is ACTUALLY built from, and which branch chose
            // them - the one thing that separates "the stock was never declared" from "it was declared and
            // something downstream ignored it".
            if (DebugLog.Enabled)
                DebugLog.Write("carve", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "InitHeightmap branch={0} | x {1:0.##}..{2:0.##} y {3:0.##}..{4:0.##} ({5:0.##} x {6:0.##} mm) | z {7:0.##}..{8:0.##} | declared {9:0.##}x{10:0.##}x{11:0.##} origin={12} | cut x {13:0.##}..{14:0.##} y {15:0.##}..{16:0.##} | cutMinZ={17} boxMinZ={18:0.##}",
                    (haveStockOrigin && stockX > 0d && stockY > 0d) ? "DECLARED" : "centred-on-cut",
                    x0, x1, y0, y1, x1 - x0, y1 - y0, hbot, htop,
                    stockX, stockY, stockZ, haveStockOrigin,
                    bMin.X, bMax.X, bMin.Y, bMax.Y,
                    // The pair that decides the thickness: what the CUTS reached, against what the whole
                    // bounding box reached. "none" means no G1/G2/G3 in the program at all - a Setup or
                    // probing job - and the declared thickness stands untouched.
                    haveCutZ ? cutMinZ.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "none",
                    bMin.Z));

            double w = Math.Max(x1 - x0, 1d), h = Math.Max(y1 - y0, 1d);
            const int maxCells = 320;                       // finer grid -> sharper carve (was 150)
            hcell = Math.Max(Math.Max(w, h) / maxCells, 0.3d);
            hnx = Math.Max(1, (int)Math.Ceiling(w / hcell));
            hny = Math.Max(1, (int)Math.Ceiling(h / hcell));
            hx0 = x0;
            hy0 = y0;

            hmap = new double[hnx + 1, hny + 1];
            for (int i = 0; i <= hnx; i++)
                for (int j = 0; j <= hny; j++)
                    hmap[i, j] = htop;

            // A solid block: the (nx+1)x(ny+1) deforming top grid + 4 bottom corners, with side walls and a
            // bottom face so it reads as a solid stock (no see-through). Indices are fixed; only Positions change.
            int stride = hnx + 1;
            int topN = stride * (hny + 1);
            int B0 = topN, B1 = topN + 1, B2 = topN + 2, B3 = topN + 3;   // bottom corners (x0y0,x1y0,x0y1,x1y1)
            int TL = 0, TR = hnx, BL = hny * stride, BR = hny * stride + hnx;

            var tris = new Int32Collection(hnx * hny * 6 + 36);
            for (int j = 0; j < hny; j++)
                for (int i = 0; i < hnx; i++)
                {
                    int a = j * stride + i, b = a + 1, c = a + stride, d = c + 1;
                    tris.Add(a); tris.Add(c); tris.Add(b);
                    tris.Add(b); tris.Add(c); tris.Add(d);
                }
            AddQuad(tris, TL, TR, B1, B0);   // front side (y0)
            AddQuad(tris, BR, BL, B2, B3);   // back side  (y1)
            AddQuad(tris, BL, TL, B0, B2);   // left side  (x0)
            AddQuad(tris, TR, BR, B3, B1);   // right side (x1)
            AddQuad(tris, B0, B1, B3, B2);   // bottom

            // Live positions: the deforming top grid + 4 bottom corners. Mutated in place as cells are carved
            // (no per-frame reallocation), so the grid can stay fine without GC churn during playback.
            meshPos = new Point3DCollection(topN + 4);
            for (int j = 0; j <= hny; j++)
                for (int i = 0; i <= hnx; i++)
                    meshPos.Add(new Point3D(hx0 + i * hcell, hy0 + j * hcell, hmap[i, j]));   // hmap == htop here
            double mx1 = hx0 + hnx * hcell, my1 = hy0 + hny * hcell;
            meshPos.Add(new Point3D(hx0, hy0, hbot));   // B0
            meshPos.Add(new Point3D(mx1, hy0, hbot));   // B1
            meshPos.Add(new Point3D(hx0, my1, hbot));   // B2
            meshPos.Add(new Point3D(mx1, my1, hbot));   // B3

            carveMesh = new MeshGeometry3D { TriangleIndices = tris, Positions = meshPos };
            var model = new GeometryModel3D
            {
                Geometry = carveMesh,
                // Front/back were too close in value (214,184,140 / 178,150,110) - with only one light and no
                // vertex colors, a carved pocket's near-vertical walls read almost the same tan as the flat
                // top and the whole surface looked muddy. Pushed apart: a brighter, more saturated top and a
                // markedly darker back so back-facing normals (pocket walls, the underside of an overhang)
                // stand out clearly instead of blending in. Light cherry/tan tone, genuinely brighter than the
                // original (230,193,138)/(96,74,54) pair - not just more saturated - so the carve trail color
                // reads clearly against it instead of both going muddy-dark together.
                Material = MaterialHelper.CreateMaterial(AppConfig.Settings.CarveView.StockColor),
                BackMaterial = MaterialHelper.CreateMaterial(Shade(AppConfig.Settings.CarveView.StockColor))
            };
            carveVisual = new ModelVisual3D { Content = model };
        }

        /// <summary>
        /// The darker back-face shade, derived from the one stock colour rather than chosen separately. The
        /// per-channel factors are exactly the ratio of the original hand-picked pair, so the shipped colour
        /// still produces the shipped pair - and any other colour gets the same warm falloff instead of a
        /// flat grey multiply, which turned blues muddy.
        /// </summary>
        private static Color Shade(Color c)
        {
            return Color.FromRgb((byte)(c.R * 0.827d), (byte)(c.G * 0.756d), (byte)(c.B * 0.693d));
        }

        private static void AddQuad(Int32Collection t, int a, int b, int c, int d)
        {
            t.Add(a); t.Add(b); t.Add(c);
            t.Add(a); t.Add(c); t.Add(d);
        }

        // Push carved cells into the mesh positions in place (no reallocation); only the cells changed since the
        // last push are written, so it stays cheap. WPF recomputes normals on the change, hence the throttle.
        private void PushMesh()
        {
            if (meshPos == null || dirtyCells.Count == 0)
                return;
            int stride = hnx + 1;
            foreach (int idx in dirtyCells)
            {
                int i = idx % stride, j = idx / stride;
                meshPos[idx] = new Point3D(hx0 + i * hcell, hy0 + j * hcell, hmap[i, j]);
            }
            dirtyCells.Clear();
        }

        // Reset the stock to an uncut block (e.g. on Stop, before a replay) - in place.
        private void ResetStock()
        {
            if (hmap == null || meshPos == null)
                return;
            int stride = hnx + 1;
            for (int j = 0; j <= hny; j++)
                for (int i = 0; i <= hnx; i++)
                {
                    hmap[i, j] = htop;
                    meshPos[j * stride + i] = new Point3D(hx0 + i * hcell, hy0 + j * hcell, htop);
                }
            dirtyCells.Clear();
            haveLast = false;
        }

        // Carve the swept path from the previous cutter position to p, using the current cutter geometry
        // (curR / curShape / curAngle, set by the caller per segment or to the default for live motion).
        private void CarveTo(Point3D p)
        {
            if (hmap != null && haveLast)
                CarveSegment(lastPos, p);
            lastPos = p;
            haveLast = true;
        }

        private void CarveSegment(Point3D a, Point3D b)
        {
            double dist = (b - a).Length;
            int steps = Math.Max(1, (int)(dist / (hcell * 0.5d)));
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps;
                double pz = a.Z + (b.Z - a.Z) * t;
                if (pz >= htop)
                    continue;   // above the stock - no cut
                CarveDisc(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, Math.Max(pz, hbot));
            }
        }

        // Lower stock cells under the cutter to its bottom profile at the tip depth pz:
        //   flat  -> pz across the whole radius
        //   ball  -> pz + (r - sqrt(r^2 - d^2))   (rounded bottom)
        //   v-bit -> pz + d / tan(included/2)     (cone)
        private void CarveDisc(double px, double py, double pz)
        {
            double r = curR;
            int i0 = (int)Math.Floor((px - r - hx0) / hcell), i1 = (int)Math.Ceiling((px + r - hx0) / hcell);
            int j0 = (int)Math.Floor((py - r - hy0) / hcell), j1 = (int)Math.Ceiling((py + r - hy0) / hcell);
            if (i0 < 0) i0 = 0;
            if (j0 < 0) j0 = 0;
            if (i1 > hnx) i1 = hnx;
            if (j1 > hny) j1 = hny;

            double r2 = r * r;
            double vk = (curShape == ShapeVbit && curAngle > 0d) ? 1d / Math.Tan(curAngle * 0.5d * Math.PI / 180d) : 0d;

            for (int i = i0; i <= i1; i++)
                for (int j = j0; j <= j1; j++)
                {
                    double dx = (hx0 + i * hcell) - px, dy = (hy0 + j * hcell) - py;
                    double d2 = dx * dx + dy * dy;
                    if (d2 > r2)
                        continue;

                    double zc;
                    if (curShape == ShapeBall)
                        zc = pz + (r - Math.Sqrt(Math.Max(0d, r2 - d2)));
                    else if (curShape == ShapeVbit)
                        zc = pz + Math.Sqrt(d2) * vk;
                    else
                        zc = pz;
                    if (zc < hbot) zc = hbot;

                    if (hmap[i, j] > zc)
                    {
                        hmap[i, j] = zc;
                        dirtyCells.Add(j * (hnx + 1) + i);   // pushed to the mesh (in place) on the next throttle
                    }
                }
        }

        // The marker tile, in millimetres. A real 100 mm square on the bed, so it reads against the 50 mm
        // grid as an area you could point at on the actual table - not a screen-sized badge that means a
        // different amount of table at every zoom.
        private const double MarkerTileSize = 100d;

        // A sign, not a label: the glyph carries the meaning at any zoom where the tile is still legible.
        // G30 is the park, so it gets the international parking P; G59.3 is where the tool gets measured,
        // so TS for toolsetter.
        private static string MarkerGlyph(string code)
        {
            return code == "G30" ? "P" : "TS";
        }

        /// <summary>
        /// Draw each taught stored position as a flat tile lying ON the bed. The earlier version put a pin
        /// at the taught Z, which is up near the top of travel - so the marker floated beside the tool cone
        /// with nothing under it, and its XY (the only part anyone wants from it) had to be traced down a
        /// dropline to be read at all. Both of these positions are over clear air by definition, so their
        /// Z carries no information worth the confusion: the tile shows where on the TABLE they are.
        /// </summary>
        private int AddPositionMarkers(double bedZ)
        {
            int drawn = 0;
            foreach (string code in MarkedPositions)
            {
                var cs = GrblWorkParameters.CoordinateSystems.FirstOrDefault(c => c.Code == code);
                if (!IsTaught(cs))
                    continue;
                drawn++;

                var p = MarkerPoint(cs);
                // G30 is where you stand to change a tool; G59.3 is where the tool gets measured. Two
                // colours so they are told apart at a glance rather than by reading the caption.
                var colour = code == "G30" ? Colors.SteelBlue : Colors.DarkOrange;

                // Just clear of the bed: co-planar with the grid lines is a z-fight, and the loser is
                // whichever the depth buffer feels like that frame.
                AddMarkerTile(p.X, p.Y, bedZ + 0.25d, MakeMarkerIcon(MarkerGlyph(code), code, colour));
            }

            return drawn;
        }

        /// <summary>
        /// Machine zero - a dot where the machine homes to. Work space is machine minus the work offset,
        /// so machine zero lands at minus the WCO.
        ///
        /// It also quietly answers the one thing the envelope wireframe was drawing: machine zero sits at
        /// the top of Z travel, so the gap between this dot and the stock IS the headroom, read against
        /// something real instead of against twelve grey lines.
        ///
        /// Only when homing is enabled. Without it, machine zero is wherever the controller happened to
        /// power up - not a place, and drawing a "home" dot there would be a straight lie on a machine
        /// like the laser.
        /// </summary>
        private void AddHomeMarker()
        {
            if (!GrblInfo.HomingEnabled)
                return;

            viewport.Children.Add(new SphereVisual3D
            {
                Center = new Point3D(-Wco(0), -Wco(1), -Wco(2)),
                Radius = 6d,
                Fill = Brushes.LimeGreen
            });
        }

        /// <summary>
        /// Render the sign face once into a bitmap. Text as geometry would need a font tessellator this
        /// toolkit build does not ship (no TextVisual3D), and a billboard would keep a fixed pixel size -
        /// neither gives a mark that is 100 mm of table.
        /// </summary>
        private static ImageBrush MakeMarkerIcon(string glyph, string caption, Color colour)
        {
            const int px = 256;
            var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var dv = new DrawingVisual();

            using (var dc = dv.RenderOpen())
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(colour), new Pen(Brushes.White, 12d),
                                        new Rect(8d, 8d, px - 16d, px - 16d), 30d, 30d);

                // Two glyph sizes: "TS" is twice as wide as "P" and would otherwise run off the tile.
                var big = new FormattedText(glyph, System.Globalization.CultureInfo.InvariantCulture,
                                            FlowDirection.LeftToRight, face,
                                            glyph.Length > 1 ? 112d : 150d, Brushes.White, 1d);
                dc.DrawText(big, new Point((px - big.Width) / 2d, 26d));

                var small = new FormattedText(caption, System.Globalization.CultureInfo.InvariantCulture,
                                              FlowDirection.LeftToRight, face, 38d, Brushes.White, 1d);
                dc.DrawText(small, new Point((px - small.Width) / 2d, px - small.Height - 24d));
            }

            var bmp = new RenderTargetBitmap(px, px, 96d, 96d, PixelFormats.Pbgra32);
            bmp.Render(dv);
            bmp.Freeze();

            var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
            brush.Freeze();

            return brush;
        }

        /// <summary>
        /// A textured quad flat on the bed. Emissive over black rather than diffuse: this is a sign, and a
        /// sign that dims when the scene light rakes across it has stopped being one.
        /// </summary>
        private void AddMarkerTile(double cx, double cy, double z, ImageBrush icon)
        {
            const double half = MarkerTileSize / 2d;

            var mesh = new MeshGeometry3D();
            mesh.Positions.Add(new Point3D(cx - half, cy - half, z));
            mesh.Positions.Add(new Point3D(cx + half, cy - half, z));
            mesh.Positions.Add(new Point3D(cx + half, cy + half, z));
            mesh.Positions.Add(new Point3D(cx - half, cy + half, z));

            // V runs down the image, so the +Y edge of the tile is the top of the glyph: the sign reads
            // right way up from the default overhead-ish view.
            mesh.TextureCoordinates.Add(new Point(0d, 1d));
            mesh.TextureCoordinates.Add(new Point(1d, 1d));
            mesh.TextureCoordinates.Add(new Point(1d, 0d));
            mesh.TextureCoordinates.Add(new Point(0d, 0d));

            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 })
                mesh.TriangleIndices.Add(i);

            var material = new MaterialGroup();
            material.Children.Add(new DiffuseMaterial(Brushes.Black));
            material.Children.Add(new EmissiveMaterial(icon));

            viewport.Children.Add(new ModelVisual3D
            {
                Content = new GeometryModel3D(mesh, material) { BackMaterial = material }
            });
        }

        // The cone follows the live work position when not simulating; playback owns it while playing.
        private void UpdateTool()
        {

            if (playing || toolCone == null || wpos == null)
                return;

            // The 3D simulation is OFF while a real job streams. Every update here - even moving the tool cone -
            // runs on the UI thread, which is also the job line-pump: serial acks arrive via Dispatcher.BeginInvoke
            // (SerialStream), so ResponseReceived -> SendNextLine executes on the dispatcher. Any per-report work
            // here competes with it, the controller's planner buffer drains, and motion stutters. Freeze the whole
            // view for the duration of the job; it resumes on the next report once the job ends. The Play button
            // still gives the full offline carve simulation.
            // ...but a JOG is not a streaming job, and the flag does not distinguish them: IsJobRunning
            // reads true while jogging (logged on hardware 2026-09-21 - 57 position notifications arrived
            // across an 11-second jog, every one of them with jobRunning=True, and every one bailed here).
            // So the cone froze during exactly the motion it exists to show, then jumped to the
            // destination when the machine went Idle and the guard let go.
            //
            // The condition this guard actually wants is "the sender is pumping program lines", and
            // during a jog it is not - there is no file streaming, nothing to starve. Excluding Jog
            // restores live tracking without weakening the protection a real job gets.
            //
            // NOT fixed by changing IsJobRunning itself, though it is arguably wrong there too: that flag
            // is read by the filesystem-listing guard, the Home button and the Peek gate among others, and
            // narrowing a shared safety flag is not a change to make from a symptom in a viewer.
            //
            // View options > "Update tool position in 3D view during a carve" lifts this. Off by default,
            // so everything above stands unless the operator asked for it.
            bool jobStreaming = model != null && model.IsJobRunning && model.GrblState.State != GrblStates.Jog;

            if (jobStreaming && !AppConfig.Settings.CarveView.TrackToolDuringCarve)
            {
                haveLast = false;        // resume cleanly later - no false cut from a stale last position
                return;
            }

            double x = wpos.X, y = wpos.Y, z = wpos.Z;
            if (double.IsNaN(x)) x = 0d;
            if (double.IsNaN(y)) y = 0d;
            if (double.IsNaN(z)) z = 0d;

            var p = new Point3D(x, y, z);
            toolCone.Origin = p;         // track the live cutter (cheap) when idle


            // Live material removal (CarveTo mutates the stock mesh, PushMesh re-publishes it) is the expensive
            // part - only do it when the view is actually on screen.
            if (!IsVisible)
            {
                haveLast = false;
                return;
            }

            // The tool cone tracked (the line above); the expensive half below is a second, separate
            // option because the two cost wildly different amounts - this method's own comments call them
            // "cheap" and "the expensive part". An operator who wants to see where the cutter is should
            // not have to pay for mesh rebuilds to get it.
            if (jobStreaming && !AppConfig.Settings.CarveView.TrackRemovalDuringCarve)
            {
                haveLast = false;
                return;
            }

            curR = defaultToolRadius;    // live motion uses the default (lowest) tool geometry
            curShape = defaultToolShape;
            curAngle = defaultToolAngle;

            CarveTo(p);                  // live machine motion carves the stock too
            PushMesh();                  // status-poll rate is low, so push each update
        }

        // ---- playback control ----

        private void Play_Click(object sender, RoutedEventArgs e)
        {
            if (segs.Count == 0)
                return;
            playing = true;
            // Toolpath trail stays visible during playback now - it used to hide here, but the trail's
            // points sit at the actual cut Z (below the stock top), so while the stock starts flat/uncut
            // the trail is buried inside it and invisible either way; the only moment it's actually exposed
            // is exactly where/when the heightmap carve reveals it, which is DURING playback - hiding it here
            // meant the colored trail was never visible in any state. Leaving it visible lets it poke through
            // as the carve progresses instead.
            if (timer == null)
            {
                timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(TickSeconds * 1000d) };
                timer.Tick += (s, ev) => StepPlayback();
            }
            timer.Start();
        }

        private void Pause_Click(object sender, RoutedEventArgs e)
        {
            playing = false;
            timer?.Stop();
        }

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            StopPlayback();
            ResetStock();                       // uncut block again, ready for a fresh replay
            SetToolpathVisible(true);           // show the toolpath again
            if (segs.Count > 0 && toolCone != null)
                toolCone.Origin = segs[0].A;    // back to the program start
        }

        // Show/hide the cut + rapid toolpath lines (hidden during playback so the carve is unobstructed).
        private void SetToolpathVisible(bool show)
        {
            SetChild(cutLines, show);
            // "Show again after playback" must not override the option that says not to: this runs on every
            // Stop, so without the check the rapids would come back the first time a replay ended.
            SetChild(rapidLines, show && AppConfig.Settings.CarveView.ShowRapids);
        }

        private void SetChild(System.Windows.Media.Media3D.Visual3D v, bool show)
        {
            if (v == null || viewport == null)
                return;
            bool present = viewport.Children.Contains(v);
            if (show && !present)
                viewport.Children.Add(v);
            else if (!show && present)
                viewport.Children.Remove(v);
        }

        private void StopPlayback()
        {
            playing = false;
            timer?.Stop();
            segIdx = 0;
            segPos = 0d;
        }

        private void StepPlayback()
        {
            if (!playing || segIdx >= segs.Count)
            {
                playing = false;
                timer?.Stop();
                return;
            }

            double dist = BaseSpeed * speedMul * TickSeconds;
            while (dist > 0d && segIdx < segs.Count)
            {
                double left = segs[segIdx].Len - segPos;
                if (left <= 1e-9d)
                {
                    segIdx++;
                    segPos = 0d;
                    continue;
                }
                if (dist < left)
                {
                    segPos += dist;
                    dist = 0d;
                }
                else
                {
                    dist -= left;
                    segIdx++;
                    segPos = 0d;
                }
            }

            if (segIdx >= segs.Count)
            {
                var end = segs[segs.Count - 1].B;
                if (toolCone != null)
                    toolCone.Origin = end;
                CarveTo(end);
                PushMesh();              // final refresh so the last cut shows
                playing = false;
                timer?.Stop();
                return;
            }

            var cs = segs[segIdx];
            double t = cs.Len > 0d ? segPos / cs.Len : 0d;
            var pos = new Point3D(cs.A.X + (cs.B.X - cs.A.X) * t,
                                  cs.A.Y + (cs.B.Y - cs.A.Y) * t,
                                  cs.A.Z + (cs.B.Z - cs.A.Z) * t);
            curR = cs.Radius > 0d ? cs.Radius : defaultToolRadius;   // active tool's geometry for the carve
            curShape = cs.Shape;
            curAngle = cs.Angle;
            if (toolCone != null)
            {
                toolCone.Origin = pos;
                toolCone.TopRadius = Math.Max(curR, 0.1d);
            }

            CarveTo(pos);
            if (++rebuildSkip >= 3)   // push carved cells to the mesh a few times/sec
            {
                rebuildSkip = 0;
                PushMesh();
            }
        }

        private void Speed_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            switch (cbxSpeed.SelectedIndex)
            {
                case 1: speedMul = 2d; break;
                case 2: speedMul = 5d; break;
                case 3: speedMul = 10d; break;
                default: speedMul = 1d; break;
            }
        }

        private void ResetView_Click(object sender, RoutedEventArgs e)
        {
            ResetView();
        }

        private void ResetView()
        {
            // Restore the default orientation (the XAML iso view) so Reset always lands in the same place,
            // even after switching to a side/top view, then zoom to fit.
            if (viewport.Camera is PerspectiveCamera cam)
            {
                cam.LookDirection = new Vector3D(-1d, 1d, -1d);
                cam.UpDirection = new Vector3D(0d, 0d, 1d);
            }
            viewport.ZoomExtents(0);
        }

        /// <summary>
        /// The view's own options, on the view. They used to live in Settings -> App -> G Code -> GCode
        /// Viewer, three levels from the picture they describe - and worse, that page drove the OLD
        /// renderer, so changing anything on it did nothing at all to what you were looking at.
        /// </summary>
        private void ViewOptions_Click(object sender, RoutedEventArgs e)
        {
            new ViewOptionsDialog(AppConfig.Settings.CarveView)
            {
                Owner = Window.GetWindow(this)
            }.ShowDialog();
        }
    }
}
