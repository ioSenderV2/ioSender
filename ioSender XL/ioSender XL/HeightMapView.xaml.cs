/*
 * HeightMapView.xaml.cs - part of ioSender XL
 *
 * "Height Map" top-level tab. Probe a grid over the work surface and apply the resulting map to the loaded
 * job so every move follows the surface. The probing is driven by ioSender's dedicated Probing engine
 * (CNC.Controls.Probing.Program) - one synchronised probe at a time, capturing each result - exactly as the
 * original Probing > Height map tab did, which is robust for a whole grid of probes (the job streamer is not).
 *
 * The map is relative: heights are stored as the delta from the first probed point, so set the work origin on
 * the stock and park Z at a safe clearance first - the engine probes down from there and retracts back to it.
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using CNC.Core;
using CNC.GCode;
using CNC.Controls;
using CNC.Controls.Probing;
using HelixToolkit.Wpf;

namespace GCode_Sender
{
    public partial class HeightMapView : UserControl, ICNCView
    {
        // Where the probe grid is referenced (work-coordinate area). Program = the loaded job's XY extent;
        // FullTravel = the in-bounds machine envelope expressed in the current work frame.
        public enum AreaSource { Program, FullTravel }

        private GrblViewModel model = null;
        private ProbingViewModel probing = null;     // the Probing engine + its view model (created lazily)

        // The map/area/grid/viewport bindings (the Probing library's sub-VM, reused).
        public HeightMapViewModel HeightMap { get; } = new HeightMapViewModel();

        private AreaSource _area = AreaSource.Program;
        public AreaSource Area
        {
            get { return _area; }
            set
            {
                if (value == _area)
                    return;
                _area = value;
                // Full work surface is the movable-touch-plate case: a spoilboard cannot close a circuit, so
                // something conductive has to go under the bit at every point. Set only on the transition, so
                // an explicit untick survives.
                //
                // Asks which probe is selected, because a 3D probe does not care - it triggers mechanically
                // and reaches a bare spoilboard on its own. Forcing the hold on for one was asking the
                // operator to stand at the machine sixteen times for nothing.
                if (_area == AreaSource.FullTravel && NeedsPlateByHand(cbxProbe.SelectedItem as ProbeDefinition))
                    HeightMap.AddPause = true;
                DefaultArea();
                RefreshPreview();
                UpdateAreaModeUi();
            }
        }

        // ---- Full work surface: grid stated as DIVISIONS, not millimetres ----
        //
        // Over a whole table a spacing in mm is the wrong unit to think in: what you want to say is "sample it
        // four by four", and the spacing that implies depends on a table size you should not have to look up.
        // Divisions are POINTS PER AXIS - 4 x 4 is 16 probes, not 25 - so the number typed is the number of
        // probes per side, which is what is actually being decided.
        //
        // Only used when Area is FullTravel; the program-extent path keeps the mm spacing, where the job's
        // size is known and the spacing is the thing that matters to the surface.
        //
        // Plain CLR properties, deliberately: the bindings are TwoWay and driven by the operator typing, so
        // they need no change notification back the other way, and this view is not an INotifyPropertyChanged
        // (its bindings otherwise go through the HeightMap sub-VM, which is).

        // Straight through to the persisted section - see HeightMapConfig. Held there rather than in fields
        // so a choice made once survives the session, and so the Area radio cannot end up disagreeing with
        // the numbers beside it.
        public int DivisionsX
        {
            get { return HeightMapConfig.Current.DivisionsX; }
            set { HeightMapConfig.Current.DivisionsX = Math.Max(2, value); SaveConfig(); UpdateAreaModeUi(); }
        }

        public int DivisionsY
        {
            get { return HeightMapConfig.Current.DivisionsY; }
            set { HeightMapConfig.Current.DivisionsY = Math.Max(2, value); SaveConfig(); UpdateAreaModeUi(); }
        }

        /// <summary>
        /// Write the whole panel back to the config and flush it.
        /// </summary>
        /// <remarks>
        /// It used to only flush: Divisions and Drop allowance write straight into HeightMapConfig.Current
        /// through their own setters, so those survived, while the hold checkbox, the grid size and the
        /// probe selection did not - the checkbox was saved only as a SIDE EFFECT of changing the area
        /// radio, and the other two were never persisted at all. Reported from the machine 2026-09-18.
        ///
        /// Copying the lot here, from one place, is what stops that pattern coming back: a new control on
        /// this page is remembered by being read here, rather than by someone remembering to add a handler.
        /// </remarks>
        private void SaveConfig()
        {
            if (loadingConfig)
                return;

            var cfg = HeightMapConfig.Current;
            cfg.HoldAtEachPoint = HeightMap.AddPause;
            if (HeightMap.GridSizeX > 0d) cfg.GridSizeX = HeightMap.GridSizeX;
            if (HeightMap.GridSizeY > 0d) cfg.GridSizeY = HeightMap.GridSizeY;

            var probe = cbxProbe.SelectedItem as ProbeDefinition;
            if (probe != null)
                cfg.ProbeName = probe.Name;

            AppConfig.Settings.Save();
        }

        // True from the start: the XAML ticks an Area radio while the page is being built, and its handler
        // then saved the page's built-in 5 mm grid over the remembered one, and the area mode with it.
        private bool loadingConfig = true;

        /// <summary>
        /// Put the page back the way it was left, including the Area radio - which is the one control here
        /// that XAML re-asserts on every build, and so the one that silently reverted while everything
        /// beside it appeared to be remembered.
        /// </summary>
        private void LoadConfig()
        {
            var cfg = HeightMapConfig.Current;

            loadingConfig = true;
            try
            {
                // Read, then overridden by ApplyHoldForProbe on the very next line of Activate. Kept because
                // it is what holds the value across a probe run within one visit; it is no longer a
                // preference that outlives the visit - the probe class decides that. See ApplyHoldForProbe.
                HeightMap.AddPause = cfg.HoldAtEachPoint;
                SetGrid(cfg.GridSizeX > 0d ? cfg.GridSizeX : 25d, cfg.GridSizeY > 0d ? cfg.GridSizeY : 25d);

                // By NAME - see the config's own note on why not an index.
                if (!string.IsNullOrEmpty(cfg.ProbeName))
                {
                    var want = cbxProbe.Items.OfType<ProbeDefinition>()
                                       .FirstOrDefault(x => x.Name == cfg.ProbeName);
                    if (want != null)
                        cbxProbe.SelectedItem = want;
                }

                if (cfg.FullWorkSurface)
                {
                    rbAreaTable.IsChecked = true;   // drives Area through its Checked handler
                    Area = AreaSource.FullTravel;
                }
                else
                {
                    rbAreaProgram.IsChecked = true;
                    Area = AreaSource.Program;
                }
            }
            finally { loadingConfig = false; }
        }

        /// <summary>
        /// How much of the probe distance is held back as headroom for the board being proud at the next
        /// point. The retract between points sits this far inside the probe depth, so a high spot still
        /// triggers instead of being driven into.
        /// </summary>
        private const double ProbeVariationMargin = 3d;

        /// <summary>
        /// How far the tool lifts between points: enough for a touch plate to go under it, and no more.
        ///
        /// Deliberately a small constant rather than a fraction of the probe's search distance. What this
        /// height has to clear is the plate, which does not get thicker because the probe searches further -
        /// and everything above the plate is search range spent before the probe starts looking.
        ///
        /// The gap the plate actually slides through is this PLUS its own thickness, because the plate was
        /// what held the tool up at the previous point.
        /// </summary>
        private const double PlateClearance = 10d;

        /// <summary>
        /// How much LOWER than the previous point the next one may be and still be found, in mm.
        ///
        /// This is the ONLY margin a later probe has. Its search is the lift plus this, so an allowance of
        /// zero - a search equal to the lift - stops the probe exactly at the height the last point triggered
        /// and finds nothing the moment the board falls away at all. Point 15 of 16 failed on 2026-08-19 with
        /// 3mm of it; zero would fail on the first downward slope. Floored at 0.5mm for that reason: it is an
        /// operator input, and the one value it must never take is the one that guarantees a miss.
        ///
        /// It absorbs two things, and the board is the smaller: how far the surface drops between adjacent
        /// points, and how differently the plate is seated from one point to the next. 5mm against a board
        /// measured at 0.884mm across its whole width is roughly a five-fold margin, and every millimetre of
        /// it costs only travel at search speed.
        /// </summary>
        public double DropAllowance
        {
            get { return HeightMapConfig.Current.DropAllowance; }
            set { HeightMapConfig.Current.DropAllowance = Math.Max(0.5d, value); SaveConfig(); UpdateAreaModeUi(); }
        }

        /// <summary>
        /// Thickness to take off every probed Z, in mm.
        ///
        /// A touch plate triggers at its OWN top face, so the board is one plate-thickness below where the
        /// probe stopped. The relative map does not care - the same constant is in every point, so it cancels
        /// out of the deltas - but the absolute Z0 this mode sets very much does, and without this it sits a
        /// whole plate high, which is a surfacing pass that cuts nothing.
        ///
        /// Gated on the probe TYPE, not on the number: ProbingViewModel copies PlateThickness off whatever
        /// definition is selected regardless of type, so a 3D probe would otherwise inherit a plate thickness
        /// it does not have and be corrected by a plate that is not there. Same test FixtureEditDialog makes.
        /// </summary>
        private double PlateThickness()
        {
            var p = cbxProbe.SelectedItem as ProbeDefinition;
            return p != null && p.ProbeType == ProbeType.TouchPlate ? p.PlateThickness : 0d;
        }

        /// <summary>
        /// The mm spacing that yields exactly <paramref name="points"/> points across <paramref name="span"/>.
        ///
        /// HeightMap's constructor derives its point count as ceil(span / spacing) + 1, so the exact quotient
        /// span/(points-1) sits one floating-point rounding away from producing an extra row: any result a
        /// hair above the true value makes that ceil round up. Shrinking the spacing very slightly biases the
        /// ceil downward, so the count comes out as asked rather than occasionally one too many.
        /// </summary>
        private static double SpacingFor(double span, int points)
        {
            return span / (points - 1) * 1.000001d;
        }

        /// <summary>Points per axis over the stock until the operator types a spacing.</summary>
        private const int DefaultGridPoints = 5;

        private bool settingGrid, gridQueued;

        // Rounded UP to 0.1 mm: a hair under the exact quotient would add a sixth row.
        private static double DefaultSpacing(double span)
        {
            return Math.Ceiling(span / (DefaultGridPoints - 1) * 10d) / 10d;
        }

        /// <summary>Set the spacing without it counting as typed.</summary>
        private void SetGrid(double x, double y)
        {
            settingGrid = true;
            try
            {
                if (Math.Abs(x - y) > 0.001d)
                    HeightMap.GridSizeLockXY = false;   // locked, setting Y would overwrite X
                HeightMap.GridSizeX = x;
                HeightMap.GridSizeY = y;
            }
            finally { settingGrid = false; }
        }

        private void MarkGridTyped()
        {
            var cfg = HeightMapConfig.Current;
            cfg.GridTyped = true;
            cfg.GridForWidth = HeightMap.MaxX - HeightMap.MinX;
            cfg.GridForHeight = HeightMap.MaxY - HeightMap.MinY;
            SaveConfig();
        }

        /// <summary>
        /// Spacing that gives 5 x 5 points over the stock, unless one was typed for this same stock. The size
        /// is compared to 1 mm, since measuring one piece twice differs by a few tenths.
        /// </summary>
        private void DefaultGrid()
        {
            double w = HeightMap.MaxX - HeightMap.MinX, h = HeightMap.MaxY - HeightMap.MinY;
            if (Area != AreaSource.Program || !(w > 0d && h > 0d))
                return;

            var cfg = HeightMapConfig.Current;
            if (cfg.GridTyped && Math.Abs(cfg.GridForWidth - w) <= 1d && Math.Abs(cfg.GridForHeight - h) <= 1d)
                return;

            cfg.GridTyped = false;
            var min = new Vector2(HeightMap.MinX, HeightMap.MinY);
            var max = new Vector2(HeightMap.MaxX, HeightMap.MaxY);
            CNC.Controls.Probing.HeightMap.InsetArea(ref min, ref max, TipDiameter());
            double x = DefaultSpacing(max.X - min.X), y = DefaultSpacing(max.Y - min.Y);
            if (HeightMap.GridSizeLockXY && Math.Abs(x - y) <= 1d && Math.Max(x, y) < Math.Min(max.X - min.X, max.Y - min.Y) / (DefaultGridPoints - 2))
                x = y = Math.Max(x, y);     // square stock: one number, and the lock stays on
            SetGrid(x, y);
        }

        public HeightMapView()
        {
            InitializeComponent();
            loadingConfig = false;
            DataContextChanged += (s, e) => { if (e.NewValue is GrblViewModel m) model = m; };
            HeightMap.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(HeightMapViewModel.MinX) || e.PropertyName == nameof(HeightMapViewModel.MaxX) ||
                    e.PropertyName == nameof(HeightMapViewModel.MinY) || e.PropertyName == nameof(HeightMapViewModel.MaxY) ||
                    e.PropertyName == nameof(HeightMapViewModel.GridSizeX) || e.PropertyName == nameof(HeightMapViewModel.GridSizeY))
                    RefreshPreview();

                if (e.PropertyName == nameof(HeightMapViewModel.GridSizeX) || e.PropertyName == nameof(HeightMapViewModel.GridSizeY))
                {
                    if (!settingGrid && !loadingConfig)
                        MarkGridTyped();
                }
                // Deferred, so a new area that arrives as four separate values is judged once, when complete.
                else if (!gridQueued && (e.PropertyName == nameof(HeightMapViewModel.MinX) || e.PropertyName == nameof(HeightMapViewModel.MaxX) ||
                                         e.PropertyName == nameof(HeightMapViewModel.MinY) || e.PropertyName == nameof(HeightMapViewModel.MaxY)))
                {
                    gridQueued = true;
                    Dispatcher.BeginInvoke(new System.Action(() => { gridQueued = false; DefaultGrid(); }));
                }
            };
        }

        #region ICNCView

        public ViewType ViewType { get { return ViewType.HeightMap; } }
        public bool CanEnable { get { return true; } }

        public void Activate(bool activate, ViewType chgMode)
        {
            if (activate)
            {
                if (model == null)
                    model = DataContext as GrblViewModel;
                // Status polling is turned off when the Grbl tab is left; the probe run (WaitForIdle) needs
                // realtime reports, and the DRO/preview want them too - so turn it back on while this tab is up.
                model?.Poller.SetState(AppConfig.Settings.Base.PollInterval);
                RefreshProbes();
                LoadConfig();
                ApplyHoldForProbe();
                DefaultArea();
                DefaultGrid();
                RefreshPreview();
                if (primaryStyle == null)
                {
                    primaryStyle = btnStart.Style;     // PrimaryButtonStyle, from the XAML
                    plainStyle = btnStop.Style;        // an ordinary button in this same bar
                }

                UpdateAreaModeUi();
                UpdateRunUi();
                UpdateWarnings();
            }
            else
            {
                // Leaving the view with the Continue handler still registered would have a remote press
                // call back into a view nobody is looking at. UpdateRunUi asserts the same thing on every
                // refresh; this covers the case where the view goes away without one.
                RemoteActions.HoldContinue = null;
                SaveConfig();
            }
        }

        public void CloseFile() { }
        public void Setup(UIViewModel m, AppConfig profile) { }

        #endregion

        // Setup's "Probe height map" hands over to THIS view, filled in and ready for the operator to
        // press Start. It does NOT probe by itself.
        //
        // It used to: Setup built a HeightMapView with new(), never showed it, and drove its probing engine
        // from a post-run continuation. That failed silently on real hardware twice in a row, and the reason
        // it could is the shape - an unshown view has no realized UI, so its own probe dropdown has nothing
        // selected and StartProbing refuses with a message box; a continuation with six silent exits and no
        // logging then looks exactly like "nothing happened". Two guesses at which exit it took were both
        // wrong.
        //
        // As a visible step in the real tab there is nothing to guess about: the operator sees the area, the
        // grid and the probe, presses Start, and watches the Steps/Program/Surface panes do it. The map is
        // stored for the work order however it was probed - see StoreForWorkOrder.
        public void PrepareForSetup(GrblViewModel m, double width, double height)
        {
            model = m;
            RefreshProbes();
            ApplyHoldForProbe();

            rbAreaProgram.IsChecked = true;          // an explicit area, not the whole table
            HeightMap.MinX = 0d; HeightMap.MaxX = width;
            HeightMap.MinY = 0d; HeightMap.MaxY = height;
            DefaultGrid();
            UpdateAreaModeUi();

            setupWidth = width;
            setupHeight = height;

            tabView.SelectedItem = tabSteps;
            CNC.Core.DebugLog.Write("heightmap", string.Format(
                "PrepareForSetup: {0:0.###} x {1:0.###} mm, grid {2:0.##} x {3:0.##}, probes offered {4}",
                width, height, HeightMap.GridSizeX, HeightMap.GridSizeY, cbxProbe.Items.Count));

            if (model != null)
                model.Message = "Setup done - press Start here to probe the height map over the measured stock.";
        }

        // The stock area Setup measured, remembered so the stored map can be stamped with it even though the
        // operator presses Start themselves.
        private double setupWidth, setupHeight;

        // Keep whatever was just probed for a work order to apply. Runs for EVERY completed map, not only a
        // Setup-initiated one: a map is a map, and an operator who probed one from this tab on purpose has
        // no reason to expect it to be unavailable to the work order they are about to generate.
        private void StoreForWorkOrder()
        {
            if (!HeightMap.HasHeightMap || model == null)
                return;

            double w = setupWidth > 0d ? setupWidth : HeightMap.MaxX - HeightMap.MinX;
            double h = setupHeight > 0d ? setupHeight : HeightMap.MaxY - HeightMap.MinY;
            SetupHeightMap.Store(HeightMap.Map, model, w, h);
            model.Message = "Height map probed and kept - tick 'Apply height map' on the work order to use it.";
        }

        // Create (once) the Probing engine view model bound to the live controller model.
        private ProbingViewModel EnsureProbing()
        {
            if (model == null)
                return null;
            if (probing == null)
            {
                probing = new ProbingViewModel(model);   // params come from the shared probe library now

                // Light up Continue while the run is holding. The engine signals a hold by setting IsPaused
                // and waits for it to be cleared (Cycle Start does the same); without something bound to it
                // this view would hold with no way to resume from the app at all - the old Probing tab had a
                // button for exactly this and the port here never brought one across.
                probing.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName != nameof(ProbingViewModel.IsPaused))
                        return;
                    if (probing.IsPaused)
                        holdPoint++;    // here, not in the deferred refresh: exactly once per hold
                    // Property changes arrive off the engine's own pump, not necessarily the UI thread.
                    Dispatcher.BeginInvoke(new System.Action(() => UpdateRunUi()));
                };
            }
            return probing;
        }

        // The travel envelope and the board's extent both live in WorkSurface now - this view had its own
        // copy of the envelope maths, and so did WorkOrderCompiler, which is part of how the two came to
        // disagree about what area they were covering.

        // Size/position the probe area for the current source. Both are work-coordinate regions (the engine
        // probes in work coordinates); Full travel converts the machine envelope via the current work offset.
        private void DefaultArea()
        {
            if (Area == AreaSource.FullTravel)
            {
                var surface = WorkSurface.Current;
                double w = surface.UsableSpan(0), h = surface.UsableSpan(1);
                if (w > 0d && h > 0d && model != null)
                {
                    HeightMap.MinX = surface.UsableMin(0) - model.WorkPositionOffset.X;
                    HeightMap.MaxX = HeightMap.MinX + w;
                    HeightMap.MinY = surface.UsableMin(1) - model.WorkPositionOffset.Y;
                    HeightMap.MaxY = HeightMap.MinY + h;
                }
            }
            else if (!AreaFromSetup() && model != null && model.IsFileLoaded)
            {
                // Only when Setup has nothing to say. A program's extent is where the CUTS happen, which is
                // a subset of the stock and not always a centred one, so a grid built from it can leave the
                // edges of the workpiece unprobed and the interpolation extrapolating past its own data.
                HeightMap.MinX = model.ProgramLimits.MinX;
                HeightMap.MaxX = model.ProgramLimits.MaxX;
                HeightMap.MinY = model.ProgramLimits.MinY;
                HeightMap.MaxY = model.ProgramLimits.MaxY;
            }
        }

        /// <summary>
        /// Fill the area from Setup's stock size - the authoritative one. Returns false when Setup has no
        /// size yet, so the caller can fall back.
        /// </summary>
        /// <remarks>
        /// Setup's stock is the same StartJobConfig.Section that Work Order reads and writes, so the grid,
        /// the job and the compensation all describe one piece of material. The area is 0,0 to Width,Height
        /// because that IS the stock in Setup's work coordinates: Setup puts work zero on the front-left
        /// corner.
        /// </remarks>
        private bool AreaFromSetup()
        {
            var s = StartJobConfig.Section;
            if (s == null || s.Width <= 0d || s.Height <= 0d)
                return false;

            HeightMap.MinX = 0d; HeightMap.MaxX = s.Width;
            HeightMap.MinY = 0d; HeightMap.MaxY = s.Height;
            return true;
        }

        private void RefreshProbes()
        {
            var usable = ProbeDefinitions.Items
                .Where(p => p.ProbeType == ProbeType.ThreeDProbe || p.ProbeType == ProbeType.TouchPlate || p.ProbeType == ProbeType.EdgeFinder)
                .ToList();

            var sel = cbxProbe.SelectedItem as ProbeDefinition;
            settingProbeSelection = true;
            try
            {
                cbxProbe.ItemsSource = usable;
                if (sel != null && usable.Contains(sel))
                    cbxProbe.SelectedItem = sel;
                else
                    cbxProbe.SelectedItem = usable.FirstOrDefault(p => p.ProbeType == ProbeType.ThreeDProbe) ?? usable.FirstOrDefault();
            }
            finally
            {
                settingProbeSelection = false;
            }

            // Baseline for the transition test below, recorded WITHOUT acting on it: this selection is this
            // view's own choice, not the operator's.
            lastProbeNeedsPlate = NeedsPlateByHand(cbxProbe.SelectedItem as ProbeDefinition);

            UpdateWarnings();
        }

        private void UpdateWarnings()
        {
            txtNoProbe.Visibility = cbxProbe.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- preview: show the planned grid (points + boundary) before probing ----

        private double TipDiameter()
        {
            var p = cbxProbe?.SelectedItem as ProbeDefinition;
            return p == null ? 0d : p.ProbeDiameter;
        }

        private void RefreshPreview()
        {
            if (HeightMap.HasHeightMap)   // a probed surface is showing - don't overwrite it with the bare grid
                return;
            try
            {
                var border = new LinesVisual3D();
                var points = new PointsVisual3D();
                Vector2 areaMin = new Vector2(HeightMap.MinX, HeightMap.MinY), areaMax = new Vector2(HeightMap.MaxX, HeightMap.MaxY);
                Vector2 gridMin = areaMin, gridMax = areaMax;
                double pitch = Math.Min(HeightMap.GridSizeX, HeightMap.GridSizeY);
                CNC.Controls.Probing.HeightMap.InsetArea(ref gridMin, ref gridMax, TipDiameter());
                // Border from the stock, points from where the probe will really go.
                CNC.Controls.Probing.HeightMap.GetPreviewModel(areaMin, areaMax, pitch, border, new PointsVisual3D());
                CNC.Controls.Probing.HeightMap.GetPreviewModel(gridMin, gridMax, pitch, new LinesVisual3D(), points);
                HeightMap.BoundaryPoints = border.Points;
                HeightMap.MapPoints = points.Points;
                HeightMap.MeshGeometry = null;
            }
            catch { /* degenerate area - leave the previous preview */ }
        }

        private void RefreshSurface()
        {
            if (HeightMap.Map == null)
                return;
            var border = new LinesVisual3D();
            var points = new PointsVisual3D();
            var mesh = new MeshGeometryVisual3D();
            HeightMap.Map.GetModel(mesh);
            HeightMap.Map.GetPreviewModel(border, points);
            HeightMap.MeshGeometry = mesh.MeshGeometry;
            HeightMap.BoundaryPoints = border.Points;
            HeightMap.MapPoints = points.Points;

            // What the surface actually amounts to. Written because "the tab is empty" is the one report
            // that cannot be told apart from "the tab is fine and the camera is elsewhere" without knowing
            // whether any geometry was built at all.
            CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                "surface: mesh {0} positions / {1} triangle indices, {2} boundary points, {3} map points; map {4}x{5}, height {6:0.###} to {7:0.###}",
                mesh.MeshGeometry == null ? -1 : mesh.MeshGeometry.Positions.Count,
                mesh.MeshGeometry == null ? -1 : mesh.MeshGeometry.TriangleIndices.Count,
                border.Points == null ? -1 : border.Points.Count,
                points.Points == null ? -1 : points.Points.Count,
                HeightMap.Map.SizeX, HeightMap.Map.SizeY, HeightMap.Map.MinHeight, HeightMap.Map.MaxHeight));

            RememberHighPoint();
            UpdateLegend();
            FrameSurface();
        }

        /// <summary>
        /// Record where the board is highest, so surfacing can take its test cut there.
        ///
        /// Here rather than in the probe run because it must cover a map that was LOADED as well as one just
        /// measured - both arrive through this method, and a map read back from a file describes the board
        /// just as well as one probed a minute ago.
        ///
        /// The high point is the interesting place to test a depth of cut: it is where the cutter takes the
        /// most material, and where Z0 is defined, so a plunge there measures exactly what the pass will
        /// remove. A plunge at a low point can fail to touch the board at all on a shallow pass and prove
        /// nothing either way.
        /// </summary>
        private void RememberHighPoint()
        {
            var map = HeightMap.Map;
            if (map == null || map.SizeX < 1 || map.SizeY < 1)
                return;

            double best = double.MinValue;
            int bx = 0, by = 0;

            for (int x = 0; x < map.SizeX; x++)
                for (int y = 0; y < map.SizeY; y++)
                    if (map.Points[x, y].HasValue && map.Points[x, y].Value > best)
                    {
                        best = map.Points[x, y].Value;
                        bx = x; by = y;
                    }

            if (best == double.MinValue)
                return;

            var cfg = HeightMapConfig.Current;
            cfg.HighPointX = map.Min.X + (map.SizeX > 1 ? bx * (map.Max.X - map.Min.X) / (map.SizeX - 1) : 0d);
            cfg.HighPointY = map.Min.Y + (map.SizeY > 1 ? by * (map.Max.Y - map.Min.Y) / (map.SizeY - 1) : 0d);
            cfg.HasHighPoint = true;
            AppConfig.Settings.Save();

            CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                "high point [{0},{1}] at work X{2:0.###} Y{3:0.###} - surfacing will test-cut there",
                bx, by, cfg.HighPointX, cfg.HighPointY));
        }

        /// <summary>
        /// Label the colour ramp with the heights it actually represents.
        ///
        /// The ramp is relative to THIS map - blue is always its lowest point and purple its highest - so
        /// without the numbers a colour says nothing about how far anything is from anything. On a board
        /// flat to under a millimetre the full spread of colour is genuinely alarming until the labels
        /// show it spans 0.8mm.
        ///
        /// Stated as depth BELOW the highest point, because that is the number that matters when surfacing:
        /// the high point is where the cutter touches first, and everything else is how much further it has
        /// to go.
        /// </summary>
        private void UpdateLegend()
        {
            if (pnlLegend == null)
                return;

            var map = HeightMap.Map;
            if (map == null)
            {
                pnlLegend.Visibility = Visibility.Collapsed;
                return;
            }

            double range = map.MaxHeight - map.MinHeight;

            txtLegendHigh.Text = "0.000 (high)";
            txtLegendLow.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.###} (low)", -range);
            txtLegendRange.Text = string.Format(CultureInfo.InvariantCulture, "range{0}{1:0.###} mm",
                                                char.ConvertFromUtf32(10), range);
            pnlLegend.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Point the camera at the surface that was just built.
        ///
        /// ZoomExtentsWhenLoaded only fires when the viewport loads, which happens once and long before any
        /// geometry exists - so a freshly built surface sits wherever the default camera is not looking. It
        /// went unnoticed while the viewport was always on screen and became obvious the moment it moved
        /// into a tab: a completed run showed an empty view with only Helix's coordinate indicator in it.
        ///
        /// Deferred to Loaded priority because a tab's content is not measured until the tab is shown, and
        /// zooming to the extents of something with no size does nothing at all. Guarded rather than
        /// assumed - this runs on every refresh, including ones where the tab has never been opened.
        /// </summary>
        private void FrameSurface()
        {
            if (viewport == null || HeightMap.Map == null)
                return;

            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                bool sized = viewport != null && viewport.ActualWidth > 0d && viewport.ActualHeight > 0d;

                CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                    "frame: viewport {0:0} x {1:0}, children {2}, {3}",
                    viewport == null ? 0d : viewport.ActualWidth,
                    viewport == null ? 0d : viewport.ActualHeight,
                    viewport == null ? -1 : viewport.Children.Count,
                    sized ? "zooming to extents" : "NOT sized - nothing to frame yet"));

                if (!sized)
                    return;

                ZoomAndReport("first");

                // Again, later. The first attempt can run before the mesh visual has picked up its geometry:
                // the binding is only evaluated once the tab's content enters the visual tree, which on the
                // first showing of the tab happens in the SAME layout pass this callback belongs to. Zooming
                // to the extents of a scene whose geometry has not landed yet frames nothing, and leaves the
                // camera pointing at empty space when it does land moments later.
                //
                // ContextIdle runs after layout and rendering have finished, so by then the bounds are real.
                // Cheap enough to do unconditionally rather than trying to detect which case this was.
                Dispatcher.BeginInvoke(new System.Action(() => ZoomAndReport("settled")),
                                       System.Windows.Threading.DispatcherPriority.ContextIdle);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// Zoom to the scene, recording where the camera ended up.
        ///
        /// The camera position is the tell: ZoomExtents on a scene with no bounds leaves it exactly where it
        /// was (0,0,100 from the XAML), while a real zoom moves it out to frame an 839 x 773 board. Two
        /// identical "zooming to extents" log lines could not distinguish those; the position can.
        /// </summary>
        private void ZoomAndReport(string when)
        {
            if (viewport == null)
                return;

            viewport.ZoomExtents();

            var cam = viewport.Camera as System.Windows.Media.Media3D.ProjectionCamera;
            CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                "frame ({0}): camera now at {1:0.###},{2:0.###},{3:0.###}",
                when,
                cam == null ? 0d : cam.Position.X,
                cam == null ? 0d : cam.Position.Y,
                cam == null ? 0d : cam.Position.Z));
        }

        /// <summary>
        /// Frame the surface when its tab is opened. A map built while another tab was showing was never
        /// measured, so this is the first moment the camera can be aimed at it meaningfully.
        /// </summary>
        private void tabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.OriginalSource == tabView && tabView.SelectedItem == tabSurface)
                FrameSurface();
        }

        // ---- run: probe the grid through the Probing engine (mirrors the original Height map tab) ----

        // Localized string via LibStrings, with \n expanded to real newlines. Empty (missing key) is harmless
        // for these transient messages; the keys are added alongside in LibStrings.xaml.
        private static string Loc(string key) => CNC.Controls.LibStrings.FindResource(key).Replace("\\n", "\n");

        // True for the WHOLE of a run, not just the engine's part of it.
        //
        // Start was bound to IsJobRunning, which the probing engine only sets once it begins executing - so
        // through the seconds of setup before that (writing the work origin, parking at machine Z0,
        // traversing to the first point) the button stayed live and a second press would have started a
        // second run on top of the first. Stop was bound to the same flag, so it was dead over exactly that
        // window - which is when the machine is making its longest unattended moves and Stop is most wanted.
        private bool runActive = false;

        // Captured once from the buttons themselves. plainStyle is whatever a button in this bar looks like
        // WITHOUT the primary treatment - an implicit style, not necessarily null - so swapping back cannot
        // strip styling the theme applied.
        private Style primaryStyle, plainStyle;

        /// <summary>Put the run bar in the state the run is actually in.</summary>
        private void UpdateRunUi()
        {
            if (btnStart == null)
                return;

            bool busy = runActive || (model != null && model.IsJobRunning);
            bool holding = busy && probing != null && probing.IsPaused;

            btnStart.IsEnabled = !busy;
            btnStop.IsEnabled = busy;
            ShowHold(holding);

            // While this view is holding for the plate, a remote press means Continue - which is more than
            // the generic "resume a held machine" the remote would otherwise do here (see RemoteActions).
            // Asserted from the current state on every UI refresh rather than toggled on transitions, so
            // there is no path through a stop, an alarm or a closed window that can leave it set.
            RemoteActions.HoldContinue = holding ? (System.Action)(() => Continue_Click(null, null)) : null;

            // Retry is offered only when there is something to resume INTO and the controller is in a state
            // it can be brought out of. An unrecoverable alarm - one that lost machine position - must not
            // be offered a resume: the readings already taken are referenced to an origin the machine can no
            // longer find, and continuing would build a map out of two different coordinate systems.
            btnRetry.IsEnabled = !busy && CanResume;

            // The blue button is whichever one the operator is meant to press next: Retry when there is a run
            // to pick up, Start otherwise. During a hold it is the pop-up's Continue.
            if (primaryStyle != null)
            {
                btnStart.Style = btnRetry.IsEnabled ? plainStyle : primaryStyle;
                btnRetry.Style = btnRetry.IsEnabled ? primaryStyle : plainStyle;
            }
        }

        private HeightMapHoldDialog holdDialog;

        /// <summary>Which point the run is holding at, 1-based, and how many there are - for the pop-up.</summary>
        private int holdPoint, holdTotal;

        // Opened and closed from the engine's own state, so however the hold ends - the pop-up, Cycle Start,
        // the shutter remote, Stop or an alarm - the pop-up goes with it.
        private void ShowHold(bool holding)
        {
            if (holding && holdDialog == null)
            {
                holdDialog = new HeightMapHoldDialog(holdPoint, holdTotal, () => Continue_Click(null, null), () => Stop_Click(null, null));
                holdDialog.Owner = AppDialogs.OwnerWindow();
                if (holdDialog.Owner == null)
                    holdDialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                holdDialog.Show();
            }
            else if (!holding && holdDialog != null)
            {
                var dlg = holdDialog;
                holdDialog = null;
                dlg.Dismiss();
            }
        }

        private void Start_Click(object sender, RoutedEventArgs e)
        {
            if (runActive)
                return;   // a second Start must not stack a run on top of the one already going

            // A fresh Start is a fresh map: readings kept for a Retry belong to the run that was
            // interrupted, and carrying them into a new one would mix two surveys.
            savedPositions.Clear();
            savedGrid = null;

            runActive = true;
            UpdateRunUi();
            SaveConfig();   // what was actually used is what should come back next time

            try
            {
                StartProbing();
            }
            catch (Exception ex)
            {
                AppDialogs.Show(Loc("HmStartError") + "\r\n\r\n" + ex.Message, "Height map", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                // In a finally so an early return, a cancelled run and a thrown exception all leave the bar
                // usable again. A Start button stuck disabled is its own kind of hang.
                runActive = false;
                UpdateRunUi();
            }
        }

        // ---- resume state, carried between attempts ----
        //
        // A run that dies at point 15 of 16 has fifteen good readings in it. Throwing them away and asking
        // the operator to place the plate fifteen more times is the difference between a recoverable
        // interruption and an afternoon.

        /// <summary>Readings kept from earlier attempts at THIS map, in point order.</summary>
        private readonly List<Position> savedPositions = new List<Position>();

        /// <summary>Grid the saved readings belong to - a retry must not resume into a different one.</summary>
        private CNC.Controls.Probing.HeightMap savedGrid;

        /// <summary>Machine XY of the saved grid's first point. A retry after the work origin has moved would
        /// put the rest of the points somewhere else on the stock.</summary>
        private double savedFirstX = double.NaN, savedFirstY = double.NaN;

        /// <summary>Tip the grid in progress was laid out for. A Retry keeps it, so picking another probe in
        /// between cannot shift the points still to come away from the ones already read.</summary>
        private double gridTipDiameter;

        /// <summary>One grid point: where it is in the map, and where that is on the table.</summary>
        private struct GridPoint
        {
            public int Col, Row;
            public double X, Y;
        }

        /// <summary>
        /// Every point in probe order - serpentine, flipping Y direction each column to keep the traverses
        /// short.
        ///
        /// ONE definition of that order, used by the program builder, the resume logic and the read-back
        /// alike. It was previously written out as a nested loop in the builder and again in BuildMap, which
        /// is a standing invitation for the two to disagree about which reading belongs in which cell - and
        /// a map whose readings are transposed looks entirely plausible right up until it cuts.
        /// </summary>
        private List<GridPoint> PointOrder(CNC.Controls.Probing.HeightMap map)
        {
            var order = new List<GridPoint>();

            for (int col = 0; col < map.SizeX; col++)
            {
                for (int i = 0; i < map.SizeY; i++)
                {
                    int row = (col % 2 == 0) ? i : map.SizeY - 1 - i;
                    order.Add(new GridPoint
                    {
                        Col = col,
                        Row = row,
                        X = map.Min.X + col * map.GridX,
                        Y = map.Min.Y + row * map.GridY
                    });
                }
            }

            return order;
        }

        // Homing is only asked for when the controller says it is needed: a soft limit alarm keeps the position.
        private string NotIdleText()
        {
            string step = model.GrblState.State != GrblStates.Alarm ? "HmStepReady"
                        : model.HomedState == HomedState.Homed ? "HmStepUnlock" : "HmStepHome";
            return string.Format(Loc("HmNotIdle"), model.GrblState.State, Loc(step));
        }

        /// <summary>
        /// The grid the current area, spacing and tip give. The GRID is inset so the whole tip is over the
        /// stock at the outer points; HeightMap's own area stays the stock, which is what the stored map is
        /// stamped and checked with.
        /// </summary>
        private void LayOutGrid(out Vector2 min, out Vector2 max, out double spacingX, out double spacingY)
        {
            min = new Vector2(HeightMap.MinX, HeightMap.MinY);
            max = new Vector2(HeightMap.MaxX, HeightMap.MaxY);
            CNC.Controls.Probing.HeightMap.InsetArea(ref min, ref max, gridTipDiameter);

            // Divisions -> spacing for the full-table mode; the stock mode keeps its mm spacing.
            bool full = Area == AreaSource.FullTravel;
            spacingX = full ? SpacingFor(max.X - min.X, DivisionsX) : HeightMap.GridSizeX;
            spacingY = full ? SpacingFor(max.Y - min.Y, DivisionsY) : HeightMap.GridSizeY;
        }

        /// <summary>Would a run started now probe the same points as the one that stopped?</summary>
        private bool IsSavedGrid()
        {
            try
            {
                LayOutGrid(out Vector2 min, out Vector2 max, out double sx, out double sy);
                var now = new CNC.Controls.Probing.HeightMap(sx, sy, min, max);
                return now.SizeX == savedGrid.SizeX && now.SizeY == savedGrid.SizeY
                    && Math.Abs(now.Min.X - savedGrid.Min.X) < 0.01d && Math.Abs(now.Min.Y - savedGrid.Min.Y) < 0.01d
                    && Math.Abs(now.Max.X - savedGrid.Max.X) < 0.01d && Math.Abs(now.Max.Y - savedGrid.Max.Y) < 0.01d;
            }
            catch
            {
                return false;   // no usable grid to compare
            }
        }

        /// <summary>
        /// Refuse before anything moves when a point of the grid is outside the machine's travel, or when a
        /// resume would land on a different part of the stock. True when the run may go ahead.
        /// </summary>
        private bool GridIsReachable(List<GridPoint> order, bool resuming, out double firstX, out double firstY)
        {
            firstX = firstY = double.NaN;

            if (!GrblWorkParameters.Get(model) || !model.TryWorkToMachine(order[0].X, order[0].Y, out firstX, out firstY))
            {
                CNC.Core.DebugLog.Write("heightmap", "StartProbing: REFUSED - work offsets not reported");
                AppDialogs.Show("The controller did not report its work offsets, so there is no way to tell where the height map would go. Nothing has moved. Press Start again.",
                                "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return false;
            }

            if (resuming && !(Math.Abs(firstX - savedFirstX) < 0.05d && Math.Abs(firstY - savedFirstY) < 0.05d))
            {
                CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                    "Retry: REFUSED - point 1 was at machine {0:0.###},{1:0.###}, now {2:0.###},{3:0.###}", savedFirstX, savedFirstY, firstX, firstY));
                AppDialogs.Show("The work origin has changed since this height map was started, so the points already taken no longer line up with it. Nothing has moved.\n\nPress Start to begin a new map.",
                                "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return false;
            }

            // Only a homed machine has a travel envelope to check against.
            if (model.HomedState != HomedState.Homed)
                return true;

            double x0 = GrblInfo.ReachableLimit(0, true), x1 = GrblInfo.ReachableLimit(0, false);
            double y0 = GrblInfo.ReachableLimit(1, true), y1 = GrblInfo.ReachableLimit(1, false);
            if (double.IsNaN(x0) || double.IsNaN(x1) || double.IsNaN(y0) || double.IsNaN(y1))
                return true;    // travel unknown - the controller's own soft limits still stand

            for (int i = 0; i < order.Count; i++)
            {
                double mx, my;
                model.TryWorkToMachine(order[i].X, order[i].Y, out mx, out my);
                if (mx >= Math.Min(x0, x1) && mx <= Math.Max(x0, x1) && my >= Math.Min(y0, y1) && my <= Math.Max(y0, y1))
                    continue;

                CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                    "StartProbing: REFUSED - point {0} at work {1:0.###},{2:0.###} is machine {3:0.###},{4:0.###}, outside X{5:0.###}..{6:0.###} Y{7:0.###}..{8:0.###}",
                    i + 1, order[i].X, order[i].Y, mx, my, x0, x1, y0, y1));
                AppDialogs.Show(string.Format(CultureInfo.CurrentCulture,
                        "The height map does not fit where the work origin is now. Point {0} would be at machine X{1:0.#} Y{2:0.#}, which the machine cannot reach. Nothing has moved.\n\n" +
                        "Run Setup again to set the work origin on the stock, then press Start.",
                        i + 1, mx, my),
                    "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return false;
            }

            return true;
        }

        /// <summary>How far above work Z0 the fast descent to the first point ends, and its feed. At that
        /// feed the tool needs about 2 mm to stop if it does touch something.</summary>
        private const double ApproachHeight = 30d, ApproachFeed = 2000d;

        /// <summary>
        /// How far down from machine Z0 the first point can be approached quickly, or 0 when the height of the
        /// surface is not known. From the $# reply GridIsReachable has just read.
        /// </summary>
        private double StockApproach(double searchZ)
        {
            var cs = Area == AreaSource.Program ? GrblWorkParameters.GetCoordinateSystem(model.WorkCoordinateSystem) : null;
            if (cs == null || model.HomedState != HomedState.Homed)
                return 0d;

            double top = cs.Z;
            var g92 = GrblWorkParameters.GetCoordinateSystem("G92");
            if (g92 != null && !double.IsNaN(g92.Z))
                top += g92.Z;
            if (!double.IsNaN(GrblWorkParameters.ToolLengtOffset.Z))
                top += GrblWorkParameters.ToolLengtOffset.Z;

            double down = -(top + ApproachHeight);
            return down >= 1d && down < searchZ ? Math.Floor(down) : 0d;    // false for NaN too
        }

        private void StartProbing(int fromPoint = 1)
        {
            if (model == null)
                model = DataContext as GrblViewModel ?? CNC.Core.Grbl.GrblViewModel;
            if (model == null)
            {
                CNC.Core.DebugLog.Write("heightmap", "StartProbing: REFUSED - no controller model");
                AppDialogs.Show(Loc("HmNoController"), "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            var p = cbxProbe.SelectedItem as ProbeDefinition;
            if (p == null)
            {
                CNC.Core.DebugLog.Write("heightmap", string.Format(
                    "StartProbing: REFUSED - no probe selected ({0} offered)", cbxProbe.Items.Count));
                AppDialogs.Show(Loc("HmSelectProbe"), "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            var pr = EnsureProbing();
            if (pr == null)
            {
                CNC.Core.DebugLog.Write("heightmap", "StartProbing: REFUSED - no probing engine");
                return;
            }

            // ---- Full work surface: anchor the origin FIRST, then map in it ----
            //
            // This is what makes the mode need no Setup. The probing engine works in work coordinates, so
            // rather than forking a machine-referenced copy of it, the work origin is planted at the table
            // corner up front - which is where this mode is going to leave it anyway. After that the grid is
            // simply 0..W by 0..H and the ordinary probe path below runs unchanged.
            //
            // Placing the XY origin before probing rather than after is not just convenience: the probed
            // points are recorded as machine coordinates (PRB:), so anchoring afterwards would mean holding
            // the grid in one frame and the results in another for the whole run.
            // Only on a fresh run: a resume continues in the frame the earlier attempt established, and
            // re-anchoring would move the origin out from under readings already taken against it.
            if (fromPoint <= 1 && Area == AreaSource.FullTravel && !AnchorWorkOriginToTable())
                return;

            // Watch the correct probe input for the chosen probe (main probe for height mapping), the same rule the
            // Probing page uses. Guards against a stale tool-setter selection (G65 P5 Q1 left by an interrupted
            // tc.macro) sending the descent to the wrong input. Only when the controller has a tool setter.
            if (GrblInfo.HasToolSetter)
                model.ExecuteCommand(string.Format(GrblCommand.ProbeSelect, p.ProbeType == ProbeType.ToolSetter ? 1 : 0));

            // Ensure realtime reports are flowing (WaitForIdle waits for one) - polling may be off on this tab.
            model.Poller.SetState(AppConfig.Settings.Base.PollInterval);

            // Feeds, search distance and latch come from the SELECTED PROBE, not from this tab.
            //
            // ProbingViewModel already copies all four off the probe definition when one is selected, and this
            // page then overrode three of them with its own boxes - so a probe carefully set up in Machine
            // Setup was ignored here, and the settings had to be kept in agreement by hand in two places.
            //
            // Forcing LatchDistance = 0 in particular removed the fast-search-then-slow-retouch the probe
            // definition asks for, which is why a touch produced no retract and no second pass: the tab had
            // disabled the behaviour, not the probe.
            //
            // The XY offset stays zeroed: that is an edge-finder's tip offset, and a height map probes
            // straight down on the spindle centreline, so applying it would shift the whole grid.
            pr.ProbeOffsetX = 0d;
            pr.ProbeOffsetY = 0d;
            if (fromPoint <= 1)
                gridTipDiameter = TipDiameter();
            LayOutGrid(out Vector2 gridMin, out Vector2 gridMax, out double spacingX, out double spacingY);
            pr.HeightMap.MinX = gridMin.X; pr.HeightMap.MaxX = gridMax.X;
            pr.HeightMap.MinY = gridMin.Y; pr.HeightMap.MaxY = gridMax.Y;
            // Break the X/Y grid-size lock on the ENGINE's copy before assigning. HeightMapViewModel couples
            // the two: setting GridSizeY writes GridSizeX as well while the lock is on, so assigning X then Y
            // left BOTH holding the Y value and the X axis silently gained a point - a 4x4 asked for came back
            // as 5x4, 20 probes (2026-08-19). The lock is a convenience for the operator typing one number
            // into two mm fields; it is meaningless for per-axis divisions, and for a spacing computed
            // separately for each axis it is actively wrong.
            //
            // Only the engine's instance, which nothing binds - the view's own HeightMap keeps the operator's
            // lock exactly as they set it.
            pr.HeightMap.GridSizeLockXY = false;

            pr.HeightMap.GridSizeX = spacingX;
            pr.HeightMap.GridSizeY = spacingY;

            // The map is built HERE, before anything moves: its grid is what says where the first point of
            // this attempt actually is, and on a resume that is not the map's corner.
            CNC.Controls.Probing.HeightMap map;
            try
            {
                map = new CNC.Controls.Probing.HeightMap(pr.HeightMap.GridSizeX, pr.HeightMap.GridSizeY,
                    new Vector2(pr.HeightMap.MinX, pr.HeightMap.MinY), new Vector2(pr.HeightMap.MaxX, pr.HeightMap.MaxY));
            }
            catch (Exception ex)
            {
                AppDialogs.Show(ex.Message, "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            // Where this attempt begins: the map's corner for a fresh run, or the point that failed for a
            // resume. Positioned ABSOLUTELY, which is what makes a resume safe - the relative chain that
            // carries the run from point to point is exactly what an alarm breaks, so it is not relied on to
            // get back.
            var order = PointOrder(map);
            int startIndex = Math.Max(0, Math.Min(fromPoint - 1, order.Count - 1));
            var startpos = new Position(order[startIndex].X, order[startIndex].Y, 0d);

            // Let the commands above be answered first, or one of their acks is taken for the $# reply's.
            if (!pr.WaitForIdle("G4P0"))
            {
                AppDialogs.Show(NotIdleText(), "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            double firstX, firstY;
            if (!GridIsReachable(order, fromPoint > 1, out firstX, out firstY))
                return;

            pr.IsPaused = false;
            holdPoint = startIndex;
            holdTotal = order.Count;

            // LIFT FIRST, to machine top. Two things below depend on starting there and neither enforced it:
            // the traverse to the first point, which otherwise crosses the work at whatever height the head
            // was left at, and the first probe's search distance, which is computed as the drop from machine
            // Z0 (see searchZ) and becomes a target beyond travel from anywhere lower.
            //
            // Both bit on real hardware 2026-09-18. A run alarmed part way, leaving the head at machine
            // Z-85.6, and the operator pressed Start again: the program traversed at that height and then
            // asked for 128 mm of search from it, targeting Z-213 against a 135 mm axis - ALARM:2 before
            // anything was touched. The comment on searchZ said "it starts at machine Z0 (the top)" and that
            // was an assumption, not a guarantee.
            //
            // A bare "G53 G0 Z0" is the app's standard safe lift and must stay bare - naming X/Y in it is a
            // mistake this codebase has made and reverted twice (see MacroRunner's park comment).
            if (!pr.WaitForIdle("G53G0Z0"))
            {
                AppDialogs.Show(NotIdleText(),
                    "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            if (!pr.WaitForIdle(string.Format("G90G0X{0}Y{1}", startpos.X.ToInvariantString(model.Format), startpos.Y.ToInvariantString(model.Format))))
            {
                AppDialogs.Show(NotIdleText(),
                    "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }
            if (!pr.Program.Init())
            {
                AppDialogs.Show(string.IsNullOrEmpty(pr.Message) ? Loc("HmInitFailed") : pr.Message,
                    "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            pr.HeightMap.Map = map;
            HeightMap.HasHeightMap = false;
            HeightMap.CanApply = false;

            // Relative probing, serpentine (flip Y direction each column) to minimise travel - the read-back
            // below matches that order.
            //
            // Two probe geometries here, and they are different problems.
            //
            // The FIRST point is a search: nothing yet knows where the board is, so it starts from the top of
            // travel and probes the whole way down, the same shape Setup uses for its first Z probe. That is
            // the only point that has to travel far.
            //
            // EVERY LATER point retracts RELATIVE to the height it just triggered at, rather than returning
            // to the parked Z. That is what lets the bit sit a fixed, small clearance above where the plate
            // will next be placed instead of climbing back to the top of travel each time - and it means the
            // subsequent probes are short, so a plate that never gets placed fails fast instead of driving
            // the full travel into bare board.
            //
            // The retract deliberately sits INSIDE the probe distance (by ProbeVariationMargin) so that a
            // board sitting proud at the next point still triggers rather than being crashed into.
            // The probe's own search distance is what each later point drops by.
            double probeDrop = pr.ProbeDistance > 0d ? pr.ProbeDistance : 5d;

            // How far to lift between points. This is a CLEARANCE - just enough for the touch plate to be
            // slid under the tool - and it must stay a small fraction of the search, because every
            // millimetre of it is a millimetre the next probe has already spent before it starts looking.
            //
            // It was probeDrop - 3, which reads sensibly for a 5mm probe depth and is nonsense for a real
            // probe definition: with the 50mm search this probe asks for, it lifted 47mm and then searched
            // 50mm, leaving three millimetres of margin for the whole board's variation plus wherever the
            // operator set the plate down. It survived fourteen points and missed the fifteenth entirely
            // (2026-08-19, PRB ...:0 after running the full 50mm without contact).
            double hover = Math.Max(2d, Math.Min(PlateClearance, probeDrop - ProbeVariationMargin));

            // How far the FIRST probe may travel down. It starts at machine Z0 (the top), so the distance
            // available is the drop from there to the safe floor - NOT the axis travel.
            //
            // It was the axis travel (135 on this machine), which from Z0 targets exactly Z-135: the far
            // limit itself. grblHAL rejects a target ON the boundary as readily as one past it, so the very
            // first probe of every run died with ALARM:2 before touching anything (2026-08-19,
            // "G38.3F70Z-135" from MPos Z 0.000). The full travel is the one distance that is guaranteed
            // unusable from the top of that travel.
            double searchZ = Math.Max(1d, -(WorkSurface.TravelMin(2) + WorkSurface.Inset()));

            // Over the stock, Setup's work Z0 says where the surface is: come down quickly to a little above it
            // and search only the rest. The search stops short of driving the tool into bare stock when the
            // plate is missing, by the same allowance as at every later point.
            double approach = StockApproach(searchZ);
            if (approach > 0d)
                searchZ = Math.Min(searchZ - approach, Math.Max(1d, ApproachHeight - PlateThickness() + DropAllowance));

            CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                "first point: fast descent {0:0.###} mm, then search {1:0.###} mm", approach, searchZ));
            CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                "run: {0} points ({1}x{2}), first probe searches {3:0.###} mm (Z travel {4:0.###}, inset {5:0.###}), " +
                "later probes {6:0.###} mm with {7:0.###} mm retract, feed {8:0.###}",
                map.TotalPoints, map.SizeX, map.SizeY, searchZ, WorkSurface.AxisTravel(2), WorkSurface.Inset(),
                probeDrop, hover, pr.ProbeFeedRate));

            pr.Program.Add(string.Format("G91F{0}", pr.ProbeFeedRate.ToInvariantString()));

            for (int i = startIndex; i < order.Count; i++)
            {
                int point = i + 1;
                var here = order[i];

                // Traverse to the point ABSOLUTELY, naming both X and Y, then back to G91 for the Z work
                // below. Not emitted for the first point of this attempt: the machine was positioned there
                // absolutely, above.
                //
                // This used to be a relative step per axis, and on a rotated WCS that is a crash waiting for
                // a machine without soft limits. grblHAL's rotation support does not handle G91: gcode.c's
                // rotation block (~3057) treats the block's axis values as an ABSOLUTE work coordinate - it
                // adds the G5x offset and rotates - and the distance-mode code below it then adds the
                // current position on top for an incremental block, with no rotation awareness at all. The
                // absolute branch right beside it HAS that awareness; the incremental one was never given
                // any.
                //
                // Measured here 2026-09-18 on a G54 carrying 0.38 degrees: "G0Y47.167" in G91 became
                // 47.167 + (-635.370) + (-634.365), about -1222, and grblHAL refused it with ALARM:2 on the
                // first retract of a height map. A Z-only move in the same program was fine, because Z is
                // not in the rotated plane and the rotation block is skipped for it - which is exactly how
                // the fault disguised itself as a Z problem.
                //
                // Naming both X and Y also keeps this on the well-tested branch of that rotation code (the
                // one where the block names every axis of the plane), rather than the branch that has to
                // synthesise the missing one.
                //
                // The firmware fix belongs in the incremental branch and is tracked for a firmware session.
                if (i > startIndex)
                {
                    pr.Program.Add("G90");
                    pr.Program.AddRapid(string.Format("X{0}Y{1}",
                        here.X.ToInvariantString(model.Format), here.Y.ToInvariantString(model.Format)));
                    pr.Program.Add(string.Format("G91F{0}", pr.ProbeFeedRate.ToInvariantString()));
                }

                // The first point of ANY attempt searches long: on a fresh run nothing knows where the board
                // is, and on a resume the relative chain that knew has been broken by whatever stopped it.
                // Search is the lift PLUS an allowance, never just the lift: a probe that stops exactly where
                // the last one triggered cannot find a point that is any lower at all.
                double thisSearch = i == startIndex ? searchZ : Math.Min(probeDrop, hover + DropAllowance);

                pr.Program.AddMessage(string.Format(CultureInfo.InvariantCulture,
                    "Probing point {0} of {1} at X{2:0.###} Y{3:0.###}, searching {4:0.###} mm down...",
                    point, order.Count, here.X, here.Y, thisSearch));

                CNC.Core.DebugLog.Write("heightmap", string.Format(CultureInfo.InvariantCulture,
                    "point {0}/{1}: grid [{2},{3}] target X{4:0.###} Y{5:0.###} (work), probe down {6:0.###} mm, retract {7:0.###} mm",
                    point, order.Count, here.Col, here.Row, here.X, here.Y, thisSearch, hover));

                // Hold so the plate can be placed - INCLUDING before the first point.
                //
                // It used to skip the first, on the reasoning that the operator was already standing at it
                // with the plate down. That was true when the only way here was to jog to the start and
                // press Start on this tab. It stopped being true when Setup began handing over: the head is
                // wherever Setup parked it, the operator is at the keyboard, and the machine would rapid to
                // point 1 and probe with nothing under it.
                //
                // And that is not a harmless miss. The first probe of any attempt searches LONG (see the
                // note above), so with no plate it reaches bare stock and records point 1 short by the
                // plate's thickness - one wrong corner in a surface every Z in the job is then shifted by,
                // with nothing on screen to say so. A resume is the same case for the same reason: whatever
                // interrupted the run took the operator away from the machine.
                //
                // The cost of holding when the plate IS already down is one press of Continue.
                if (HeightMap.AddPause)
                {
                    pr.Program.Add("G4P0");     // answered once the move is finished: no asking for a hand under a moving tool
                    pr.Program.AddPause();
                }

                // After the hold, so the plate is already there to stop it if the origin is wrong.
                if (i == startIndex && approach > 0d)
                    pr.Program.AddGuardedDescent(approach, ApproachFeed);

                // AddProbingAction composes the distance into the program text as it is added, so setting
                // ProbeDistance here varies it PER POINT even though it is a single view-model property.
                pr.ProbeDistance = thisSearch;
                pr.Program.AddProbingAction(AxisFlags.Z, true);

                // Relative retract from wherever this point triggered - NOT AddRapidToMPos(StartPosition),
                // which would climb back to the parked height after every single point.
                pr.Program.AddRapid(string.Format("Z{0}", hover.ToInvariantString(model.Format)));
            }

            // Publish the program so it can be READ before it moves anything - the Generate half of the
            // Generate/Run idiom, without changing how it runs. Same seam Start Job publishes its "Setup"
            // program through, so it lands in the same place, is saved as a generated copy alongside the
            // others, and needs no hosting of its own here.
            //
            // The listing is a RENDERING, not the literal program: the engine's own markers are not g-code
            // and would be dropped or mangled by the viewer's parser, and a preview that quietly omits lines
            // is worse than none. See PreviewText.
            ShowProgram(PreviewText(pr.Program.ToString()));

            // Show what is about to be sent, at the moment it is about to be sent. The operator pressed
            // Start looking at the Steps text; what matters from here is the program.
            if (tabView != null && tabProgram != null)
                tabView.SelectedItem = tabProgram;

            // The whole program, numbered, before a byte of it goes out.
            //
            // Written after being unable to say from the logs WHICH step a stalled run was sitting on: the
            // wire shows what was sent, and the response log shows what came back, but neither shows what the
            // engine INTENDED to send next - so a step that is consumed without reaching the wire (a message,
            // a pause, or a command that never made it) is invisible from both. With the program on record,
            // "step 4 produced no traffic" names the line instead of inviting a theory about it.
            var programLines = pr.Program.ToString().Split(new[] { char.ConvertFromUtf32(10) }, StringSplitOptions.None);
            for (int i = 0; i < programLines.Length; i++)
                CNC.Core.DebugLog.Write("heightmap", string.Format("program[{0}] = {1}", i, programLines[i]));

            pr.Program.Execute(true);
            model.Message = string.Empty;   // clear the stale "Probing point N of M..." progress line

            // Build the map BEFORE End(): End() unsubscribes the engine's probe handlers, and doing it first could
            // drop the final captured point. End() afterwards does the cleanup the engine skips on success - clears
            // IsJobRunning (UI was left locked), unsubscribes, and restores absolute mode (probing ran in G91).
            //
            // BuildMap must not TALK to the operator while that is still pending, though. It used to raise the
            // short-capture warning itself, which is modal - so a cancelled run sat with a dialog up, End()
            // unreached and IsJobRunning still set, and the app then refused to shut down for the build script
            // ("asked to close gracefully and is still up after 60s") long after the machine had gone idle.
            // A dialog nobody has dismissed is not a reason to still be busy.
            // Everything this map has, across every attempt: earlier readings first, this attempt's after.
            // The order list is the single authority on which cell each one belongs to, so a resumed run
            // cannot land its readings anywhere but where the interrupted one left off.
            var all = new List<Position>(savedPositions);
            all.AddRange(pr.Positions);

            string mapWarning;
            BuildMap(all, order, map, out mapWarning);
            pr.Program.End(string.Empty);

            // Keep what was gathered, so a Retry resumes instead of starting over.
            savedPositions.Clear();
            savedPositions.AddRange(all);
            savedGrid = map;
            savedFirstX = firstX;
            savedFirstY = firstY;
            pr.IsPaused = false;    // a hold ended by Stop or an alarm leaves it set; the run is over, so nothing resumes

            if (mapWarning != null)
                AppDialogs.Show(mapWarning, "Height map", MessageBoxButton.OK, MessageBoxImage.Warning);

            // Full work surface finishes the job it started: the origin it planted at the corner now gets its
            // Z, taken from the HIGHEST point measured. Surfacing can then be asked for a depth and run - the
            // thing this mode exists to make possible without a Setup pass or a touch-off.
            if (Area == AreaSource.FullTravel && HeightMap.HasHeightMap)
                SetWorkZeroToHighest(pr);

            // Here, so it covers Retry as well as Start, and only a map this run finished: a Start that is
            // refused leaves the previous map showing, and storing that again would stamp it as fresh.
            if (mapWarning == null)
                StoreForWorkOrder();
        }

        // ---- full work surface: origin handling ----

        /// <summary>
        /// Whether the active work offset already places X0 Y0 at the given machine position.
        ///
        /// Compared to the tolerance the offset is WRITTEN at (3 decimals), not to an exact double equality:
        /// the value makes a round trip through g-code text and back through the status report, so the bits
        /// that come home are not the bits that went out.
        /// </summary>
        private bool OriginMatches(double ox, double oy)
        {
            if (model == null)
                return false;
            return Math.Abs(model.WorkPositionOffset.X - ox) < 0.001d &&
                   Math.Abs(model.WorkPositionOffset.Y - oy) < 0.001d;
        }

        /// <summary>
        /// One probed point, as a line worth reading months later: where it is on the grid, where it is on
        /// the table, the board height there, and how far that sits below the highest point.
        ///
        /// The height has the touch plate taken off, so it is the BOARD, matching the Z0 this run sets - a
        /// log that disagreed with the origin by a plate thickness would be worse than no log.
        /// </summary>
        private string DescribeProbedPoint(int n, GridPoint at, double machineZ, double firstZ, double plateOff)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "point {0,2} [{1},{2}] X{3,8:0.###} Y{4,8:0.###}   Z {5,9:0.###}   {6,7:0.###} vs first",
                n, at.Col, at.Row, at.X, at.Y, machineZ - plateOff, machineZ - firstZ);
        }

        // Hosted in this page's own Program tab, NOT through MacroProcessor.PublishGenerated.
        //
        // PublishGenerated routes to MainWindow's overlay, which is right for a tab that lives in the main
        // window and wrong for this one: Height Map is menu-hostable, and when it opens in its own
        // ViewHostWindow the overlay renders on the main window - behind the window being looked at.
        private CNC.Controls.ProgramView programView;

        private void ShowProgram(string text)
        {
            if (programHost == null)
                return;

            if (programView == null)
            {
                programView = new CNC.Controls.ProgramView { Title = "Height map", AutoShow = false };
                programHost.Content = programView;
            }

            programView.SetProgramText(text);

            // Keep a generated copy alongside the other tabs' programs: a probing run that drives the length
            // of the Z axis should leave a record of exactly what it sent.
            CNC.Core.MacroRunner.SaveGeneratedCopy("Height map", text);
        }

        /// <summary>
        /// Render the probing engine's program as readable g-code.
        ///
        /// Three of its lines are engine markers rather than g-code, and handing them to a g-code viewer
        /// would get them dropped or misparsed - which in a PREVIEW is the worst failure available, because
        /// the operator reads it as "this is what will run":
        ///
        ///   "#text"   a status message      -&gt; shown as a comment
        ///   "pause"   hold for the operator -&gt; shown as a comment naming what it waits for
        ///   "!G0Z2"   a move whose captured position is discarded (the latch retract between the fast probe
        ///             and the slow re-touch) -&gt; shown as the move, annotated
        ///
        /// Everything else passes through untouched, so what is listed is what is sent.
        /// </summary>
        private static string PreviewText(string program)
        {
            var sb = new System.Text.StringBuilder();

            foreach (var raw in (program ?? string.Empty).Split(new[] { char.ConvertFromUtf32(10) }, StringSplitOptions.None))
            {
                string line = raw.TrimEnd();

                if (line.Length == 0)
                    continue;
                else if (line.StartsWith("#"))
                    sb.AppendLine("(" + line.Substring(1) + ")");
                else if (line == "pause")
                    sb.AppendLine("(HOLD - reposition the touch plate, then press Continue)");
                else if (line.StartsWith("!"))
                    sb.AppendLine(line.Substring(1) + " (retract between the fast probe and the slow re-touch)");
                else if (line.StartsWith("^"))
                    sb.AppendLine(line.Substring(1) + " (quick descent to above the stock - stops if it touches anything)");
                else
                    sb.AppendLine(line);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Whether a stopped run can be picked up where it left off.
        ///
        /// Three things have to hold: readings exist, the map they belong to is the one still configured,
        /// and the machine has not lost its position. The last is the one that matters - grblHAL's own alarm
        /// text says which alarms retain position ("Machine position retained") and which recommend
        /// re-homing, and a resume across a lost position would merge readings from two different frames
        /// into one map that looks entirely plausible.
        /// </summary>
        private bool CanResume
        {
            get
            {
                if (savedPositions.Count == 0 || savedGrid == null)
                    return false;
                if (savedPositions.Count >= savedGrid.TotalPoints)
                    return false;   // nothing left to do
                if (!IsSavedGrid())
                    return false;   // the grid was changed after the failure - those readings are of another map

                return PositionIsTrusted;
            }
        }

        /// <summary>
        /// True when the machine still knows where it is: either no alarm at all, or one of the alarms
        /// grblHAL retains position through. Soft limit (2) is the one this run hits; door (7) and the
        /// probe-fail pair (4, 5) also stop without moving the machine anywhere it did not know about.
        /// </summary>
        private bool PositionIsTrusted
        {
            get
            {
                // Deliberately NOT gated on IsMachinePosition: that reports whether the status line carries
                // MPos, not whether the machine still knows where it is, and it stays true through a hard
                // limit. The alarm code is the documented signal - grblHAL's own text distinguishes
                // "Machine position retained" from "position is likely lost".
                if (model == null)
                    return false;
                if (model.GrblState.State != GrblStates.Alarm)
                    return true;

                switch (model.GrblState.LastAlarm)
                {
                    case 2:     // soft limit - "Machine position retained"
                    case 4:     // probe not in expected initial state
                    case 5:     // probe did not contact
                    case 7:     // safety door
                        return true;
                    default:
                        return false;   // hard limit, reset while moving, homing faults - position is suspect
                }
            }
        }

        /// <summary>
        /// Clear the alarm and carry on from where the run stopped.
        ///
        /// The resumed attempt re-parks Z at the top and positions ABSOLUTELY over the point that failed, so
        /// nothing depends on the relative chain the interruption broke - see StartProbing.
        /// </summary>
        private void Retry_Click(object sender, RoutedEventArgs e)
        {
            if (runActive || !CanResume)
                return;

            int from = savedPositions.Count + 1;

            if (AppDialogs.Show(string.Format(CultureInfo.InvariantCulture,
                    "Carry on from point {0} of {1}?\n\n" +
                    "The {2} readings already taken are kept. The alarm is cleared first, then Z lifts to the top and " +
                    "the machine moves over point {0} before probing again.\n\n" +
                    "Make sure the touch plate is at point {0} before continuing.",
                    from, savedGrid.TotalPoints, savedPositions.Count),
                    "Height map", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
                return;

            if (model.GrblState.State == GrblStates.Alarm)
            {
                model.ExecuteCommand(GrblConstants.CMD_UNLOCK);
                if (probing != null)
                    probing.WaitForIdle(string.Empty);
            }

            if (model.GrblState.State == GrblStates.Alarm)
            {
                AppDialogs.Show("The alarm did not clear, so nothing has been probed. Clear it from the Grbl tab and try again.",
                                "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            runActive = true;
            UpdateRunUi();
            try
            {
                StartProbing(from);
            }
            catch (Exception ex)
            {
                AppDialogs.Show(Loc("HmStartError") + "\r\n\r\n" + ex.Message, "Height map", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                runActive = false;
                UpdateRunUi();
            }
        }

        /// <summary>The WCS the controller currently has active, e.g. "G54"; G54 if it has not reported one.</summary>
        private string ActiveWcs()
        {
            string wcs = model?.WorkCoordinateSystem;
            return string.IsNullOrEmpty(wcs) ? "G54" : wcs;
        }

        /// <summary>G10 L2's P number for a WCS code - P1 is G54 ... P6 is G59.</summary>
        private int ActiveWcsP()
        {
            int n;
            string wcs = ActiveWcs();
            if (!int.TryParse(wcs.Length >= 3 ? wcs.Substring(1, 2) : "54", out n) || n < 54 || n > 59)
                n = 54;
            return n - 53;
        }

        /// <summary>
        /// Put the active WCS's XY origin on the spoilboard corner - the in-bounds minimum of the travel
        /// envelope - and re-express the probe area as 0..W by 0..H in that new frame.
        ///
        /// Asks first. This overwrites a stored work origin, which for anyone who has a workpiece set up is
        /// the most destructive thing this tab can do, and it is not recoverable by undo.
        /// </summary>
        private bool AnchorWorkOriginToTable()
        {
            // The BOARD's extent, which is not the machine's reach whenever something (a toolsetter) is
            // mounted off the edge of the board - see WorkSurface. Undefined means the whole table.
            var surface = WorkSurface.Current;
            double w = surface.UsableSpan(0), h = surface.UsableSpan(1);
            if (w <= 0d || h <= 0d)
            {
                AppDialogs.Show("The work surface does not describe a usable area. Check the machine travel limits ($130-$132), and the work surface size in Machine Setup if one is set.",
                                "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return false;
            }

            double ox = surface.UsableMin(0), oy = surface.UsableMin(1);
            string wcs = ActiveWcs();

            if (AppDialogs.Show(string.Format(CultureInfo.InvariantCulture,
                    "Full work surface will set the {0} work origin.\n\n" +
                    "X0 Y0 moves to the table corner (machine X{1:0.###} Y{2:0.###}), and after probing, Z0 is set to the " +
                    "highest point found.\n\n" +
                    "Any work origin {0} is holding now will be overwritten. Continue?",
                    wcs, ox, oy),
                    "Height map", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return false;

            // Whether the origin is ALREADY where this run wants it - which it is on every run after the
            // first, and which decides whether there is anything to wait for below.
            bool already = OriginMatches(ox, oy);

            // A rotation left by Setup would turn the whole grid about machine zero, and writing the offset
            // while one is live corrupts the position the next Z-only lift relies on. See EmitWcsWrite.
            string anchor = string.Format(CultureInfo.InvariantCulture, "G10L2P{0}X{1:0.###}Y{2:0.###}", ActiveWcsP(), ox, oy);
            if (GrblInfo.RotationSupported)
                MacroProcessor.EmitWcsWrite(l => model.ExecuteCommand(l), anchor + "R0");
            else
                model.ExecuteCommand(anchor);

            // The offset has to be in effect before the area below is read in the new frame - a grid computed
            // against the OLD offset would be placed off the table by however far the origin just moved.
            //
            // Wait only when the value is actually going to CHANGE. OnWCOUpdated fires on change, not on
            // write, so re-writing an origin that already holds the wanted value produces no event at all -
            // and waiting for one then failed the whole run after a four second pause, on the very case
            // where nothing was wrong (2026-08-19: WCO 7.000,-780.000 written again as 7,-780).
            var pr = EnsureProbing();
            if (!already && pr != null)
                pr.WaitForWcoUpdate();

            // Then gate on the VALUE, never on the event. This is the question actually being asked - "is
            // the origin where I need it" - and it answers correctly whether the write changed anything,
            // changed it before the wait was armed, or had nothing to change.
            if (!OriginMatches(ox, oy))
            {
                AppDialogs.Show(string.Format(CultureInfo.InvariantCulture,
                        "The work origin did not take: {0} still reads X{1:0.###} Y{2:0.###}, not X{3:0.###} Y{4:0.###}. Nothing has been probed.",
                        wcs, model.WorkPositionOffset.X, model.WorkPositionOffset.Y, ox, oy),
                        "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return false;
            }

            HeightMap.MinX = 0d; HeightMap.MaxX = w;
            HeightMap.MinY = 0d; HeightMap.MaxY = h;
            return true;
        }

        /// <summary>
        /// Set work Z0 to the highest point probed. The probed positions are machine coordinates (PRB:), so
        /// G10 L2 can place the offset directly - no need to drive the tool back to that point to zero on it.
        /// </summary>
        private void SetWorkZeroToHighest(ProbingViewModel pr)
        {
            if (pr.Positions.Count == 0)
                return;

            // The probe stopped on the plate's top face; the board is a plate-thickness below that. See
            // PlateThickness() - zero for a 3D probe, which touches the surface itself.
            double plate = PlateThickness();
            double zHigh = pr.Positions.Max(x => x.Z) - plate, zLow = pr.Positions.Min(x => x.Z) - plate;
            string wcs = ActiveWcs();

            model.ExecuteCommand(string.Format(CultureInfo.InvariantCulture, "G10L2P{0}Z{1:0.###}", ActiveWcsP(), zHigh));
            model.ResponseLog.Add(string.Format(CultureInfo.InvariantCulture,
                "HeightMap: {0} origin set - XY at the table corner, Z0 at machine Z {1:0.###} (highest of {2} points, range {3:0.###})",
                wcs, zHigh, pr.Positions.Count, zHigh - zLow));

            // The range is the number that decides the surfacing pass, and the one a single touch-off can
            // never tell you: a cutting plane only flattens the board where it sits BELOW the existing
            // surface, so this is how deep the job has to go to clean up the whole table rather than just
            // skim the high spots.
            AppDialogs.Show(string.Format(CultureInfo.InvariantCulture,
                    "{0} points probed.\n\n" +
                    "Work origin {1} is now set:\n" +
                    "    X0 Y0 at the table corner\n" +
                    "    Z0 at the highest point (machine Z {2:0.###})\n\n" +
                    "Lowest point is {3:0.###} mm below that, so a surfacing pass has to go at least that deep " +
                    "to clean up the whole board rather than only the high spots.",
                    pr.Positions.Count, wcs, zHigh, zHigh - zLow),
                "Height map", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>
        /// Show the inputs the chosen area actually uses: divisions for the full table (its extent is derived,
        /// so the X/W/Y/H boxes would be describing something the operator cannot change), mm spacing and the
        /// explicit area for the program extent.
        /// </summary>
        private void UpdateAreaModeUi()
        {
            if (txtAreaNote == null || pnlDivisions == null)
                return;

            bool full = Area == AreaSource.FullTravel;

            pnlDivisions.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
            pnlGridMm.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
            pnlAreaXW.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
            pnlAreaYH.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
            btnFromLimits.Visibility = full ? Visibility.Collapsed : Visibility.Visible;

            txtAreaNote.Text = full
                ? "No Setup needed. The origin is set from the table: X0 Y0 at the corner before probing, Z0 at the highest point after."
                : string.Empty;
            txtAreaNote.Text = (txtAreaNote.Text + string.Format(CultureInfo.CurrentCulture,
                " The outer points are {0:0.#} mm in from the edges, so the whole probe tip is over the stock.",
                TipDiameter() / 2d + CNC.Controls.Probing.HeightMap.EdgeMargin)).Trim();

            if (stepsProgram != null)
                stepsProgram.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
            if (stepsFullSurface != null)
                stepsFullSurface.Visibility = full ? Visibility.Visible : Visibility.Collapsed;

            if (txtAllowanceNote != null)
                txtAllowanceNote.Text = string.Format(CultureInfo.InvariantCulture,
                    "Between points the tool lifts {0:0.###} mm and then searches {1:0.###} mm, so a point up to {2:0.###} mm lower than the one before it is still found.",
                    PlateClearance, PlateClearance + DropAllowance, DropAllowance);

            txtDivisionsNote.Text = full
                ? string.Format("{0} probes ({1} x {2} points across the table).", DivisionsX * DivisionsY, DivisionsX, DivisionsY)
                : string.Empty;
        }

        /// <summary>Release a hold between probe points - the operator has moved the touch plate.</summary>
        private void Continue_Click(object sender, RoutedEventArgs e)
        {
            if (probing != null && probing.IsPaused)
                probing.IsPaused = false;   // the engine resumes on the property changing, not on a command
        }

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            probing?.Program.Cancel();
        }

        // Build the height map from the probed positions (delta from the first point). The read-back order
        // mirrors the serpentine probe order above so each result lands in the right grid cell.
        private void BuildMap(List<Position> readings, List<GridPoint> order,
                              CNC.Controls.Probing.HeightMap map, out string warning)
        {
            warning = null;
            model.ResponseLog.Add(string.Format("HeightMap: {0} of {1} points captured", readings.Count, map.TotalPoints));

            if (readings.Count != map.TotalPoints)
            {
                // Handed back rather than shown - see the call site. Telling the operator has to wait until
                // the run has actually been ended.
                //
                // The {2} slot is for WHY, and it used to be passed string.Empty - so a run that stopped
                // because the probe never made contact said only that the map could not be built, and the
                // operator was left to work out the rest at the machine. The controller had already said it:
                // a probe that triggers reports PRB:...:1 and one that does not reports :0, which is exactly
                // what GrblViewModel.IsProbeSuccess carries. Reported 2026-09-18, after a magnetic probe
                // lead fell off at point 7 of 77.
                string why;
                if (probing.Program.DescentHitSomething)
                    why = string.Format(CultureInfo.CurrentCulture,
                        "{0}{0}The tool touched something on the way down to point {1}, more than {2:0} mm above where Setup found the stock, so it stopped."
                        + "{0}{0}Check what is under the tool. If the stock or the tool has changed, run Setup again.",
                        Environment.NewLine, readings.Count + 1, ApproachHeight);
                else if (!model.IsProbeSuccess)
                    why = string.Format(CultureInfo.CurrentCulture,
                        "{2}{2}Point {0} never made contact - the probe did not trigger within its search distance."
                        + "{2}{2}Check the probe is plugged in and its lead is not snagged; for a touch plate, that it is"
                        + " actually under the tool and the magnet is attached. Then use Retry to carry on from point {0}"
                        + " - the {1} readings already taken are kept.",
                        readings.Count + 1, readings.Count, Environment.NewLine);
                else
                    why = string.Format(CultureInfo.CurrentCulture,
                        "{2}{2}The run stopped after point {0}. Retry carries on from point {1}, keeping what was taken.",
                        readings.Count, readings.Count + 1, Environment.NewLine);

                warning = string.Format(Loc("HmCaptureShort"), readings.Count, map.TotalPoints, why);
                return;
            }

            // Readings are in probe order and so is the order list, so index i of one IS cell order[i] of the
            // other. That is the whole reason the order exists in one place: the previous version walked the
            // serpentine a second time here, and two independent walks agreeing is a thing you have to keep
            // being lucky about.
            double z0 = readings[0].Z;
            double plateOff = PlateThickness();
            var probed = new List<string>();

            for (int i = 0; i < order.Count; i++)
            {
                probed.Add(DescribeProbedPoint(i + 1, order[i], readings[i].Z, z0, plateOff));
                map.AddPoint(order[i].Col, order[i].Row, Math.Round(readings[i].Z - z0, model.Precision));
            }

            double hi = readings.Max(q => q.Z) - plateOff, lo = readings.Min(q => q.Z) - plateOff;
            CNC.Core.StatusLog.Write("info", "heightmap", string.Format(CultureInfo.InvariantCulture,
                "{0} points probed, {1} x {2} grid{3}", map.TotalPoints, map.SizeX, map.SizeY,
                plateOff > 0d ? string.Format(CultureInfo.InvariantCulture, " (touch plate {0:0.###} mm removed from every reading)", plateOff) : string.Empty));

            foreach (var line in probed)
                CNC.Core.StatusLog.Write("info", "heightmap", line);

            CNC.Core.StatusLog.Write("info", "heightmap", string.Format(CultureInfo.InvariantCulture,
                "highest {0:0.###}, lowest {1:0.###}, range {2:0.###} mm", hi, lo, hi - lo));

            HeightMap.Map = map;
            HeightMap.HasHeightMap = true;
            HeightMap.CanApply = model.IsFileLoaded;
            RefreshSurface();

            // A finished run has nothing more to say about the program - the result is the surface. Only on
            // SUCCESS: a run that fell short leaves the program up, which is where the failure is legible.
            if (tabView != null && tabSurface != null)
                tabView.SelectedItem = tabSurface;
            model.Message = string.Format(Loc("HmComplete"),
                map.TotalPoints, Math.Round(map.MinHeight, model.Precision).ToInvariantString(), Math.Round(map.MaxHeight, model.Precision).ToInvariantString());
        }

        // ---- apply / save / load ----

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (model == null || HeightMap.Map == null || !HeightMap.HasHeightMap)
                return;
            if (!model.IsFileLoaded)
            {
                AppDialogs.Show(Loc("HmApplyNeedsJob"), "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                return;
            }

            using (new UIUtils.WaitCursor())
            {
                try
                {
                    new GCodeTransform().ApplyHeightMap(model, HeightMap.Map);
                }
                catch (Exception ex)
                {
                    AppDialogs.Show(ex.Message, "Height map", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                }
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (HeightMap.Map == null)
                return;

            var file = new SaveFileDialog { AddExtension = true, Title = Loc("HmSaveTitle"), Filter = Loc("HmFileFilter") };
            if (file.ShowDialog() == true)
            {
                // Stamped, so the file records the setup it was probed against - see SetupHeightMap. A map
                // kept beside a job and reopened weeks later is the whole reason Save exists, and without
                // the stamp it would be adopted as belonging to whatever setup was in front of you.
                SetupHeightMap.SaveMapWithStamp(HeightMap.Map, file.FileName, model,
                    HeightMap.MaxX - HeightMap.MinX, HeightMap.MaxY - HeightMap.MinY);
                if (model != null)
                    model.Message = "Height map saved to " + file.FileName;
            }
        }

        private void Load_Click(object sender, RoutedEventArgs e)
        {
            var file = new OpenFileDialog { Title = Loc("HmLoadTitle"), Filter = Loc("HmFileFilter") };
            if (file.ShowDialog() == true)
                LoadMap(file.FileName);
        }

        private void LoadMap(string fileName)
        {
            HeightMap.HasHeightMap = false;
            HeightMap.Map = CNC.Controls.Probing.HeightMap.Load(fileName);
            SetGrid(HeightMap.Map.GridX, HeightMap.Map.GridY);
            SetAreaFromMap(HeightMap.Map.Delta.X, HeightMap.Map.Delta.Y);
            MarkGridTyped();    // the loaded map's own grid, not one to recalculate
            RefreshSurface();
            HeightMap.HasHeightMap = true;
            HeightMap.CanApply = model != null && model.IsFileLoaded;

            // Adopt it for the work order WITH THE STAMP THE FILE CARRIES, rather than re-stamping it with
            // the live origin. Re-stamping made every loaded map look like it belonged to the setup in
            // front of you, which is exactly the state the staleness refusal exists to catch. A file
            // written before stamping existed is adopted with its origin marked unknown, and refused rather
            // than trusted.
            string why = SetupHeightMap.LoadMapWithStamp(fileName);
            if (why != null)
                AppDialogs.Show(why, "Height map", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
            {
                SetAreaFromMap(SetupHeightMap.Width, SetupHeightMap.Height);
                MarkGridTyped();
            }
        }

        // The stock a loaded map covers: its grid plus the inset it was probed with, equal on both sides.
        // Taking the grid itself as the stock would inset it again on the next Start.
        private void SetAreaFromMap(double width, double height)
        {
            var map = HeightMap.Map;
            double mx = Math.Max(0d, (width - map.Delta.X) / 2d), my = Math.Max(0d, (height - map.Delta.Y) / 2d);
            HeightMap.MinX = map.Min.X - mx; HeightMap.MaxX = map.Max.X + mx;
            HeightMap.MinY = map.Min.Y - my; HeightMap.MaxY = map.Max.Y + my;
        }

        private void Limits_Click(object sender, RoutedEventArgs e)
        {
            Area = AreaSource.Program;
            DefaultArea();
            RefreshPreview();
        }

        private void AreaProgram_Checked(object sender, RoutedEventArgs e)
        {
            Area = AreaSource.Program;
            RememberArea(false);
            // Picking the mode re-reads Setup: choosing "From setup" and being shown last week's numbers
            // would make the label a lie. Falls back to the loaded program's extent when Setup has no size.
            if (!loadingConfig)
            {
                DefaultArea();
                UpdateAreaModeUi();
                RefreshPreview();
            }
        }
        private void AreaTable_Checked(object sender, RoutedEventArgs e) { Area = AreaSource.FullTravel; RememberArea(true); }

        private void RememberArea(bool full)
        {
            if (loadingConfig)
                return;
            HeightMapConfig.Current.FullWorkSurface = full;
            SaveConfig();
        }

        /// <summary>
        /// Whether the selected probe has to be carried to each point by hand. A touch plate does - it is a
        /// loose object that closes a circuit, and a spoilboard will not. A 3D probe and an edge finder
        /// trigger mechanically and reach the surface on their own.
        /// </summary>
        private static bool NeedsPlateByHand(ProbeDefinition p)
        {
            return p != null && p.ProbeType == ProbeType.TouchPlate;
        }

        /// <summary>
        /// The CLASS of the last selection acted on - not the probe itself. Swapping one plate for another is
        /// not a transition worth re-asserting a hold the operator has since unticked; going from a plate to
        /// a 3D probe is. Null until something has been selected.
        /// </summary>
        private bool? lastProbeNeedsPlate;

        /// <summary>
        /// Set while this view is choosing the combo's selection itself, so a programmatic pick never moves
        /// the hold.
        ///
        /// This is load-bearing rather than tidy. Activate() calls RefreshProbes BEFORE LoadConfig, and
        /// PrepareForSetup - the handoff from Setup's "Probe height map" - calls it with no LoadConfig at
        /// all. RefreshProbes prefers a 3D probe when it has to choose, so without this guard arriving from
        /// Setup would silently turn the hold OFF. That is the shape of the 2026-09-18 fault recorded on the
        /// Area setter above: a height map probed with no holds and no plate under the bit.
        /// </summary>
        private bool settingProbeSelection;

        /// <summary>
        /// Put the hold where the selected probe says it belongs, and record that class as the baseline.
        ///
        /// Called on every activation, NOT only when the probe changes. The change-only version shipped on
        /// 2026-09-21 and did nothing at all on the machine it was written for: that operator owns two touch
        /// plates and no 3D probe, so the selection STARTS in the plate class and never transitions into it -
        /// RefreshProbes records the baseline without acting, and plate-to-plate is ignored on purpose. A rule
        /// that only fires on a transition cannot fire on a machine that has nowhere to transition from.
        ///
        /// So the probe decides, every time this view is opened. The cost is that an untick lasts for the
        /// visit rather than for ever, and that is the right way round: a hold you did not want costs one walk
        /// to the machine, while a missing hold wastes the whole map - or drives a bit at a board that was
        /// never going to close a circuit.
        /// </summary>
        private void ApplyHoldForProbe()
        {
            lastProbeNeedsPlate = NeedsPlateByHand(cbxProbe.SelectedItem as ProbeDefinition);
            HeightMap.AddPause = lastProbeNeedsPlate.Value;
        }

        private void cbxProbe_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Nothing to SEED: feeds, search distance and latch are read from the selected probe at run time
            // (see StartProbing) rather than copied into fields on this page that then had to be kept in
            // agreement with it by hand.
            //
            // What does follow from the probe is whether the plate has to be moved by hand between points,
            // which is the one thing on this page the operator would otherwise have to remember to change
            // every time they swap probe - and forgetting it in either direction wastes a run.
            if (settingProbeSelection || loadingConfig)
                return;

            UpdateAreaModeUi();   // the inset depends on the probe
            DefaultGrid();
            RefreshPreview();

            bool needs = NeedsPlateByHand(cbxProbe.SelectedItem as ProbeDefinition);
            if (lastProbeNeedsPlate == needs)
                return;

            lastProbeNeedsPlate = needs;
            HeightMap.AddPause = needs;
            SaveConfig();
        }
    }
}
