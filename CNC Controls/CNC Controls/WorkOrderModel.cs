/*
 * WorkOrderModel.cs - part of CNC Controls library
 *
 * Odd Jobs "Work Order" data model. The unit of work is a TOOLPATH: a named piece of geometry (one of the
 * open/closed loops this tab can handle) with an ordered list of OPERATIONS underneath describing how to cut
 * it - pocket the enclosed area, follow the outline, drill or bore a hole, finish the wall or floor, break the
 * top edge.
 *
 * The split: a toolpath says WHAT and WHERE (shape, position, size). An operation says HOW - which includes
 * how deep, since depth is a property of the cut rather than of the shape: one circle can be contoured through
 * the stock while another is pocketed 3 mm deep. So depth, the through-cut flag and the tabs that go with it
 * all live on the operations that actually pay attention to them (Contour, Drill, Bore for through; Pocket for
 * depth), not on the geometry.
 *
 * Note there is no tool NUMBER anywhere in this model: the tool lives in the Feeds and Speeds dialog, each
 * operation records which tool was picked there, and WorkOrderCompiler.ToolNumberFor derives the T-number.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CNC.Core;
using CNC.Svg;

namespace CNC.Controls
{
    // Every geometry this tab can handle. Line is the only OPEN one - the rest are closed loops. Indirect is
    // not really a shape at all - it carries no dimensions of its own and no operations; it borrows both,
    // live, from another toolpath named in IndirectSource (see WorkOrderToolpath), and only supplies a
    // different X/Y (and optionally its own Pattern) to run them at. Editing the source's geometry or
    // operations is reflected the next time this one generates - that's the whole point versus Duplicate,
    // which forks an independent copy instead. Surface is a facing pass over a Width x Depth area (reuses
    // those two fields, same as Oval/Rect) - it isn't cut relative to any enclosed shape, so it only ever
    // carries the one Surface operation (see WorkOrderRules.AvailableOperations).
    // Svg is appended, never inserted: these persist to the work order file by NAME through
    // XmlSerializer, but Indirect/Text ordinals also reach App.config through older fragments, and
    // renumbering them would silently re-point saved toolpaths at a different geometry.
    public enum WorkOrderGeometryKind { Line, Circle, Oval, Square, Rect, Surface, Indirect, Text, Svg }

    // Which point of a toolpath's own bounding box its X/Y names. Front is -Y and back is +Y, matching the
    // corner order OddJobsGeometry.RectPoints already walks and the front/back sense pcorner.macro uses for
    // its corner ids - so "front left" means the same thing here as it does when probing one.
    public enum WorkOrderAnchor { Center, FrontLeft, FrontRight, BackLeft, BackRight }

    // Indirect only: how that toolpath's X/Y are to be read. An Indirect toolpath borrows its geometry from
    // a source and has no shape of its own, so there is no bounding box for an Anchor to name a corner of -
    // HalfWidth/HalfDepth return 0 for it and the anchor has never done anything. This replaces that row
    // rather than sitting beside it, because the useful choice for an Indirect toolpath isn't WHICH point of
    // a shape X/Y names, it's what they are measured FROM.
    //
    //   Absolute - a position in the work order's WCS: where the source's geometry ends up centered.
    //              What Indirect has always done, so it stays the default and no saved work order moves.
    //   Relative - an offset from the SOURCE's own position. Moving the source moves this one with it,
    //              which is what makes a row of copies stay a row when the first one is nudged.
    public enum WorkOrderOffsetMode { Absolute, Relative }

    // Repeats a whole toolpath - geometry AND every operation on it - at a set of offsets.
    public enum WorkOrderPatternKind { None, Grid, Circular }

    // ClearFloor: an end mill flattens the floor a V-carve leaves at its depth cap - see
    // WorkOrderRules.CarveFloor and VCarve.FloorRings. Only offered where the toolpath V-carves.
    // Mark: a V-bit's tip traces the geometry's outline itself (no offset), as deep as the requested
    // groove width makes it on that bit - a Contour offsets by an end mill's radius and cuts to a total
    // depth, which is the wrong tool for a 1 mm marking line around a badge.
    public enum WorkOrderOpKind { Pocket, Contour, Drill, Bore, SideFinish, BottomFinish, Chamfer, Countersink, Surface, Engrave, ClearFloor, Mark }

    // Where fitted text sits inside its shape when it is smaller than the space available (see
    // WorkOrderTextFit). Vertical is +Y ("Top" = the back of the machine as drawn, the top on screen).
    public enum WorkOrderTextHAlign { Left, Center, Right }
    public enum WorkOrderTextVAlign { Top, Center, Bottom }

    // What bounds a NEGATIVE artwork carve (see WorkOrderToolpath.SvgNegative). Rectangle: a frame
    // SvgBorder mm outside the ink on every side, everything within it inverts. Outline: the artwork's
    // own single enclosing contour is the boundary - a badge logo's border circle - and only what is
    // inside it inverts; nothing outside is touched. Outline needs such a contour to exist, which
    // Validate checks; bare lettering has none.
    public enum SvgPanelKind { Rectangle, Outline }

    /// <summary>What a V-carve's floor is - see WorkOrderRules.CarveFloorOf.</summary>
    public class CarveFloor
    {
        public double DepthMm;
        public double HalfAngleRad;
        public double IncludedDeg;
        public WorkOrderOperation Engrave;
    }

    // Conventional cuts against the cutter's rotation (chip thins to nothing at the end of the cut) - more
    // forgiving of a machine with backlash/flex, since the cutter is always being pushed away from new
    // material rather than pulled into it. Climb cuts with the rotation (chip starts thick, thins to zero) -
    // generally a cleaner finish and less tearout in wood, but a machine with any backlash can let the
    // cutter grab and self-feed into the material. See WorkOrderCompiler.OrderForDirection/BoreArcCommand
    // for how this translates into actual G-code direction (which raw CW/CCW orbit means "climb" flips
    // between an internal feature like a pocket/bore and an external one like a Contour cut).
    public enum WorkOrderCutDirection { Conventional, Climb }

    // Which side of a closed shape's line a Contour runs on. Inside: the opening is the typed size, and the
    // piece that comes out is two bit widths smaller. Outside: the piece is the typed size.
    public enum WorkOrderContourSide { Inside, Outside }

    // A machine-level fact, not a per-work-order one - lives in AppConfig.Config.SpindleDirectionCapability
    // (Settings:App > Work Order), read by WorkOrderCompiler to get Climb/Conventional's raw CW/CCW orbit
    // math right for hardware that can't actually run bidirectional. Some VFD/spindle setups only have a
    // single relay/direction wired, and - as with a real one found 2026-08-01 - the one direction they DO
    // run isn't necessarily the one the M3/"CW" label implies; ioSender's Work Order g-code always sends M3
    // (AppendToolStart never emits M4), so what matters here is which way the spindle ACTUALLY turns when
    // that M3 lands, not the label. FixedCW: M3 physically spins CW as expected (same as Bidirectional for
    // this purpose - the difference only matters to code that would otherwise offer M4 as a live option, see
    // SpindleControl). FixedCCW: M3 physically spins CCW - flips which raw orbit direction is climb.
    public enum SpindleDirectionCapability { Bidirectional, FixedCW, FixedCCW }

    // How to cut the parent toolpath's geometry. Carries no geometry of its own and no tool number.
    public class WorkOrderOperation
    {
        public WorkOrderOpKind Kind = WorkOrderOpKind.Contour;

        // Contour on a closed shape only. The default has to stay Inside: every work order saved before this
        // existed cut inside the line, and a file without the element reads as whatever is written here.
        public WorkOrderContourSide Side = WorkOrderContourSide.Inside;

        // Unchecked in the tree = authored but held back from Generate, so a subset can be run on its own
        // (the "I forgot the finishing passes" case - re-run just those without recutting the pocket).
        // Deliberately persisted: a held-back operation stays held back until it's checked again, rather
        // than quietly coming back on the next launch.
        public bool Enabled = true;

        // Which tool the Feeds and Speeds dialog was left on - the only place a tool is chosen. A CustomTool.Id
        // (see CustomTool.cs) - 0 is the factory-default "1/4" 2-flute endmill" seeded in Default-App.config.
        // Tool is the real identity (stable even across a rename - see CustomTool.Id's own comment); ToolName
        // is a save-time snapshot of that tool's Name, kept purely so the saved file is self-describing and
        // so WorkOrder.ReconcileToolIds can tell "Id still means the same tool" apart from "Id now means a
        // DIFFERENT tool" on load - see that method's own comment for why that distinction matters.
        public int Tool = 0;
        public string ToolName = string.Empty;

        public double BitDiameter = 6.35d;

        // Drill/Bore only: the hole this operation makes, concentric with the toolpath's center but NOT tied
        // to the geometry's own diameter - that's what lets one centerline carry a wide shallow counterbore
        // and a narrow through hole as two operations instead of two toolpaths whose X/Y have to be kept in
        // step by hand. Seeded from the geometry diameter when the operation is added.
        public double HoleDiameter = 6d;

        // How deep this operation cuts. Through takes its depth from the stock thickness instead, and is only
        // offered on the operations it means something for (Contour/Drill/Bore - see WorkOrderRules.SupportsThrough).
        public double TotalDepth = 10d;
        public bool Through = false;

        // Tabs hold a through CONTOUR's cutoff piece in place. Nothing else releases a piece that needs it.
        public double NumTabs = 4d, TabWidth = 6d, TabHeight = 1.5d;

        public double DepthOfCut = 2d;      // axial step per pass - milling operations
        public double Stepover = 40d;       // radial engagement, % of bit diameter - area clearing
        public double PeckDepth = 2d;       // Drill
        public bool DrillHss = false;       // Drill - false = brad point/twist (default), true = HSS
        public double BoreStepDown = 1d;    // Bore - depth gained per helical revolution

        public double WallStockToLeave = 0.3d;    // SideFinish
        public double FloorStockToLeave = 0.3d;   // BottomFinish
        // ClearFloor: how far BELOW the V-carve's floor the mill cuts. At exactly the carve's depth the
        // mill's end face rides a surface the V-bit already finished, removing nothing but the ridge
        // tops, and a face that rubs instead of cutting burns hardwood - seen as scorched channel
        // bottoms on the first maple badge. A tenth below means a continuous thin chip across the
        // whole face; the step it leaves at the wall toe is invisible.
        public double FloorBelow = 0.1d;
        // Mark: a dashed line instead of a continuous one - a "cut here", a fold line, a decorative
        // border. Dash and gap are lengths along the outline; on a closed shape the pitch is stretched a
        // hair so a whole number of periods closes on itself (see OddJobsGeometry.Dashes).
        public bool MarkDashed = false;
        public double MarkDash = 4d, MarkGap = 2d;
        public double ChamferDepth = 0.5d;        // Chamfer

        // Engrave - the WIDTH of the cut stroke in mm, which is what an operator can see and measure. The
        // plunge depth is derived from it and the tool's own included angle (see
        // WorkOrderCompiler.BuildEngrave), because depth is the number that produces the width rather than
        // the one anybody wants to specify: the same 0.8 mm line needs 0.40 mm of depth on a 90-degree bit
        // and 0.69 mm on a 60. Getting that backwards is how the same job cuts differently after a bit
        // change.
        public double EngraveWidth = 0.8d;        // Engrave

        // V-carve ONLY - a ceiling on how deep the carve may go, mm. 0 = automatic, meaning the deepest
        // the bit itself can cut, which is the behaviour this had before the field existed and is why
        // every saved work order is unaffected.
        //
        // A carve has no depth setting - depth is a consequence of the shape's own local width - so this
        // caps nothing that is already shallower. Narrow detail is untouched; only areas wide enough to
        // want more get flattened off at this depth and cleared. That is what makes a very narrow bit
        // usable on artwork containing both: a 15-degree bit takes the Snorkel logo's widest feature to
        // 10.29 mm while its 0.5 mm tagline strokes only ever ask for 1.88 mm, so a 2-3 mm cap buys the
        // fine lettering its full depth and stops the emblem trenching a 38 mm cedar stave.
        // Clamped to the bit's own limit by CustomTool.CarveDepthFor - a cap may lower, never raise.
        public double CarveMaxDepth = 0d;         // Engrave (carve)

        // Countersink - the FINISHED diameter the operator wants (e.g. to seat a specific screw head), not a
        // raw plunge depth - WorkOrderCompiler.BuildCountersink converts it (depth = diameter / 2, same
        // 45-deg-per-side cone math as Chamfer's V-bit, just specified the other way around since a
        // countersink bit's whole point is being sized to a target diameter).
        public double CountersinkDiameter = 12.5d;   // Countersink

        public double Feed = 800d, PlungeFeed = 200d, SpindleRPM = 15000d, BitMaxRPM = 18000d;

        // Meaningless for Drill/Countersink (a straight on-center plunge has no path to reverse) - defaults
        // to Conventional, the safer choice on a machine with any backlash/flex (see the enum's own comment).
        public WorkOrderCutDirection Direction = WorkOrderCutDirection.Conventional;
    }

    // Excludes one field from the blanket field copy that WorkOrderView's Duplicate uses (see CopyFields
    // there). Duplicate clones every public instance field REFLECTIVELY rather than from a hand-written
    // list, because a hand-written list silently loses every field added after it: a Text toolpath once
    // duplicated back to the "TEXT" defaults, and later an SVG toolpath duplicated with no SvgFile at all.
    // Both failures were invisible, because an uncopied field reads back as a plausible default instead of
    // as an error - it surfaces as a wrong cut, not as a bug.
    //
    // So the default is now "copy it", and the exclusions are declared HERE, on the field itself, where
    // anyone adding or reading a field can see the decision. Adding a field needs no thought at all; the
    // only thing that needs thinking about is the rare field that must NOT be copied verbatim.
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class NoCloneAttribute : Attribute { }

    // One placed instance of borrowed geometry - see WorkOrderRules.Expand. Geometry is the toolpath that
    // supplies the shape, its size, its pattern and its operations; X/Y is where that shape's CENTER goes.
    // Never the Indirect toolpath itself: an Indirect has no geometry, which is the whole point of it.
    public struct WorkOrderPlacement
    {
        public WorkOrderToolpath Geometry;
        public double X, Y;
    }

    // A named piece of geometry plus the operations that cut it.
    public class WorkOrderToolpath
    {
        // Not cloned: a duplicate needs its own unique name - WorkOrderView.NextDuplicateName derives it.
        [NoClone] public string Name = "Toolpath";

        // Optional grouping label; empty means ungrouped. Purely an AUTHORING construct - it collects
        // toolpaths under one header in the tree so a set can be enabled or disabled together, and it gives
        // an Indirect toolpath something to point at other than a single toolpath (see
        // WorkOrderRules.GroupMembers). Nothing downstream of Generate knows groups exist: Schedule,
        // EnabledOperations and the tool-change grouping all still see plain toolpaths.
        //
        // Members are kept CONTIGUOUS in Toolpaths (WorkOrderView moves a toolpath next to its groupmates
        // when you set this). That is not cosmetic - Schedule's default program order IS tree order, so a
        // tree drawing a grouping that the cut order doesn't follow would be showing you a lie.
        public string Group = string.Empty;
        public WorkOrderGeometryKind Geometry = WorkOrderGeometryKind.Circle;

        // Surface only: face the whole in-bounds machine travel envelope (spoilboard resurfacing) instead of
        // this toolpath's own Width/Depth/X/Y - which have no meaning here, since there's no fixture/WCS that
        // covers the whole envelope. Machine-referenced (G53) with its own fresh Z0 touch-off, borrowing G54
        // as scratch space and restoring the Work Order's own WCS afterward - see WorkOrderCompiler.BuildSurface.
        // WorkOrderRules.Validate warns if this isn't the work order's only enabled operation.
        public bool EntireSpoilboard = false;

        // Entire Spoilboard only: trust the work origin that is already set instead of establishing a fresh
        // one. The default (false) keeps the self-contained behaviour - park machine-referenced, jog-to-touch
        // a new Z0, borrow a scratch WCS - which is right when nothing is set up.
        //
        // Set it when the Height Map tab's "Full work surface" has just run: that plants X0 Y0 on the table
        // corner and Z0 on the HIGHEST point probed across the board, which is a strictly better reference
        // than one eyeballed touch at one spot - a single touch cannot tell you whether you touched a high
        // spot or a low one, and that is exactly what decides whether the first pass cuts air.
        //
        // The two must not both happen: the touch-off would overwrite the mapped Z0 with a worse number.
        public bool UseExistingOrigin = false;

        // Unchecked = the whole toolpath sits out of Generate, whatever its operations are set to. Their own
        // Enabled flags are left alone so re-checking the toolpath restores exactly what was set before.
        public bool Enabled = true;

        // Position: the point X/Y names is chosen by Anchor below - the shape's center by default (and for
        // Line, its midpoint, which has no corners to name).
        public double X = 0d, Y = 0d;

        // Which point of the shape X/Y actually refers to. Center is the default, so every .workorder saved
        // before this existed - where the element is simply absent and deserializes to the default - keeps
        // its exact previous meaning, and nothing needs migrating.
        //
        // Changing this RE-INTERPRETS X/Y rather than recomputing it: the shape moves, the numbers you typed
        // stay put. That is the behaviour asked for, and it is the one that makes the field useful for what
        // it is for - typing a corner coordinate read off the previous operation so a follow-on pass lines up
        // against a known edge, instead of doing the half-width arithmetic in your head every time.
        public WorkOrderAnchor Anchor = WorkOrderAnchor.Center;

        // Indirect only - see WorkOrderOffsetMode. Ignored entirely for every other geometry, which uses
        // Anchor above instead; the two rows swap places in the editor on IsIndirect.
        //
        // Read it through WorkOrderRules.ResolvedCenter, never directly. X/Y alone are not a position under
        // Relative, and a caller that reads them as one gets the right answer only while the mode happens to
        // be Absolute - which is exactly the kind of agreement that holds until someone changes a setting.
        public WorkOrderOffsetMode OffsetMode = WorkOrderOffsetMode.Absolute;

        // Dimensions - which of these matter depends on Geometry.
        public double Length = 50d;      // Line
        public double Angle = 0d;        // Line - degrees from +X; a line without a direction is no line at all
        public double Diameter = 30d;    // Circle
        public double Width = 40d;       // Oval, Rect
        public double Depth = 25d;       // Oval, Rect (the Y dimension - "D" in the picker)
        public double Size = 30d;        // Square

        // Text only. CapHeight is the height of a capital letter in mm - the size an operator actually
        // means by "10 mm lettering" - and the baseline direction reuses Angle above, same meaning as it
        // has for a Line (degrees from +X). Multi-line text is a plain newline in Text.
        public string Text = "TEXT";
        public double CapHeight = 10d;

        // Empty = the built-in single-stroke engraving font (a pen path - the cut IS the letter), which is
        // both the default and what every work order saved before this field existed gets from the
        // XmlSerializer. Any other value names an installed TrueType family, and the letters are V-CARVED:
        // the bit follows the glyph's filled outline at depth varying with local width, sharp corners and
        // tapered strokes, the way carved lettering looks. One field carries the mode choice AND the font,
        // because "which font" and "stroke vs carve" are not independent - the stroke font IS a font.
        public string FontFamily = "";
        public bool FontBold = false;
        public bool FontItalic = false;

        // Shape text (Line/Circle/Oval/Square/Rect): engrave Text INSIDE the geometry, fitted to it.
        // The shape still cuts exactly as before - this adds an Engrave operation on top (see
        // WorkOrderRules.AvailableOperations). CapHeight here goes dual-purpose: 0 = auto-size to the
        // largest that fits (WorkOrderTextFit), a value = that size, refused at Generate if it can't
        // fit. On a Line the line is the baseline (text runs along it at its angle); closed shapes fit
        // the text's measured block inside their interior. Alignment applies when the block is smaller
        // than the room it has; Circle/Oval are center-only (sliding a rectangle inside a curve stops
        // being a fit guarantee).
        public bool HasText = false;
        public WorkOrderTextHAlign TextHAlign = WorkOrderTextHAlign.Center;
        public WorkOrderTextVAlign TextVAlign = WorkOrderTextVAlign.Center;

        // Svg only: artwork from a file, carved or engraved exactly the way Text is - the carve engine
        // takes polygon contours and does not care whether a glyph or a logo produced them (see
        // SvgOutlines, and docs/Architecture-SVG-Import.md).
        //
        // The path is stored as the operator chose it, NOT copied into the work order: artwork gets
        // re-exported from Inkscape/Illustrator, and a work order that silently kept a stale snapshot
        // would cut last week's logo while showing this week's filename. The cost is that a moved file
        // breaks the toolpath - which is a visible, nameable failure rather than a silent wrong cut.
        public string SvgFile = string.Empty;

        // Width the artwork's INK bounding box occupies, in mm; the height follows from the file's own
        // aspect (SvgOutlines.AspectOf). Width rather than a scale factor because "the logo is 150 mm
        // across the stave" is the measurement an operator actually has.
        public double SvgWidth = 100d;

        // Carve the NEGATIVE: the background around the artwork is cut away and the logo stands proud,
        // inside a rectangular panel SvgBorder mm outside the ink on every side. Done by handing the
        // carve engine one more contour - the panel's frame - which flips its even-odd inside test for
        // everything within (see SvgOutlines.Negative). The panel floor is the carve depth cap, or the
        // bit's own limit if no cap is set, so a negative without a cap goes as deep as the bit can.
        public bool SvgNegative = false;
        public SvgPanelKind SvgPanel = SvgPanelKind.Rectangle;
        public double SvgBorder = 5d;   // Rectangle panel only

        /// <summary>The negative's extra reach past the ink on each side: the border for a Rectangle panel, nothing for Outline.</summary>
        public double SvgNegativeReach { get { return SvgNegative && SvgPanel == SvgPanelKind.Rectangle ? SvgBorder : 0d; } }

        /// <summary>
        /// The contour set an Engrave operation actually carves for this artwork: the file's own,
        /// framed, or bounded by its outline - the ONE place the panel choice is applied, asked by the
        /// compiler and the preview alike so they cannot disagree. Null (with <paramref name="why"/>
        /// set) when the choice cannot be honoured, which the caller must report, never paper over.
        /// </summary>
        public List<OutlineContour> CarveContours(SvgImportResult svg, out string why)
        {
            why = null;
            if (!SvgNegative)
                return svg.Contours;
            if (SvgPanel == SvgPanelKind.Rectangle)
                return SvgOutlines.Negative(svg.Contours, SvgBorder);
            var r = SvgOutlines.NegativeWithinOutline(svg.Contours);
            if (r == null)
                why = "the artwork has no single outline enclosing all of it, so a negative bounded by its outline is not possible - choose the Rectangle panel";
            return r;
        }

        // Corner reliefs ("dogbones") - Square/Rect only. A round cutter leaves a radiused inside corner,
        // so a square-cornered part will not seat in the pocket it was cut for. Ticking this pokes the
        // cutter out along each corner's diagonal far enough that its circle passes through the true
        // corner point, clearing the material a square peg needs. Costs a visible round nick in both
        // walls at each corner - that is the trade, and it is why this is opt-in rather than always on.
        // Only concave corners can be relieved, so this is read by the INTERNAL wall passes (Pocket,
        // Side finish) and ignored by Contour, whose corners are convex and already cut exactly.
        // See OddJobsGeometry.RectPoints' dogboneReach for the geometry.
        public bool CornerReliefs = false;

        /// <summary>True when this toolpath's text is drawable at all (its own Text kind, or shape text).</summary>
        public bool UsesText { get { return Geometry == WorkOrderGeometryKind.Text || (HasText && WorkOrderRules.SupportsShapeText(Geometry)); } }

        /// <summary>True when this toolpath's text V-carves a TrueType outline rather than engraving the stroke font.</summary>
        /// <remarks>
        /// TEXT ONLY - it asks about the font, so it is false for artwork. Use <see cref="CarvesOutlines"/>
        /// for "does an Engrave operation on this toolpath v-carve", which is a different question.
        /// </remarks>
        public bool IsCarved { get { return UsesText && !string.IsNullOrEmpty(FontFamily); } }

        /// <summary>
        /// True when an Engrave operation on this toolpath V-CARVES filled outlines rather than tracing
        /// stroke-font pen paths - the one answer both the compiler and the editor ask.
        /// </summary>
        /// <remarks>
        /// An SVG has no stroke-font equivalent (artwork IS outlines), so it always carves whatever the
        /// engrave width says; text carves only when a real font family is chosen. The compiler had both
        /// of those as separate branches and the editor asked only IsCarved, so the two disagreed about
        /// every SVG toolpath: the editor showed it a Stroke width field that BuildVCarve ignores, quoted
        /// it a stroke plunge depth for a cut whose depth actually follows the artwork, and hid the carve
        /// depth cap - on the one geometry kind that needs it most, since a logo is exactly where thick
        /// and hairline detail share a bit. One property so they cannot drift apart again.
        /// </remarks>
        public bool CarvesOutlines { get { return Geometry == WorkOrderGeometryKind.Svg || IsCarved; } }

        // Pattern: the whole toolpath repeats at each instance position. The X/Y above is instance one, and
        // stays the anchor - a Grid grows from it, a Circular pattern orbits it.
        public WorkOrderPatternKind Pattern = WorkOrderPatternKind.None;
        public double Columns = 2d, RowSpacing = 50d, ColumnSpacing = 32d, Rows = 1d;   // Grid
        public double PatternCount = 6d, PatternRadius = 40d, PatternStartAngle = 0d, PatternArcSpan = 360d;   // Circular

        // Indirect only: the Name of another toolpath whose geometry and operations run here instead. A plain
        // name rather than an object reference or id because the model is otherwise entirely value-based (see
        // .workorder save/load) - the cost is that renaming the source breaks the link, which
        // WorkOrderRules.Validate flags rather than something the compiler can silently paper over.
        public string IndirectSource = null;

        // Indirect only: the NAMES of borrowed toolpaths this copy skips. Everything it borrows and does not
        // name here runs.
        //
        // The copy needs enable state of its own because it has a fate of its own - it cuts what the source
        // DEFINES, not what the source has ticked (see WorkOrderCompiler.ResolveIndirect), so the source's
        // own switches can't stand in for these. Unticking the group of originals must not silently empty
        // the copy, and holding one member back in the copy must not touch the original.
        //
        // Held-back rather than enabled-list, deliberately, and the direction is the safety property: a
        // member added to the source group is ABSENT from this list and therefore runs, so the copy tracks
        // its group without anyone maintaining this. A member renamed or removed leaves a stale name behind,
        // which does nothing at all. The failure mode is only ever "didn't hold something back" - never
        // "silently dropped geometry", which is the direction that costs material.
        //
        // Not cloned: a blanket field copy would hand the duplicate the SAME List instance, so holding a
        // member back in one copy would hold it back in the other. Same reason Operations is [NoClone];
        // WorkOrderView.DuplicateToolpath gives the duplicate its own list with the same contents.
        [NoClone] public List<string> HeldBack = new List<string>();

        // Not cloned: copying this field verbatim hands the duplicate the SAME List instance, so editing
        // either copy's operations would edit both. That shared-reference behaviour is exactly what an
        // Indirect toolpath is for, and exactly what Duplicate must not do - it forks. WorkOrderView's
        // DuplicateToolpath builds a fresh list of cloned operations instead.
        [NoClone] public List<WorkOrderOperation> Operations = new List<WorkOrderOperation>();

        // Text is OPEN, like a Line. This matters more than it looks: IsClosed gates the operations a
        // toolpath is offered (Pocket and Bottom finish need an enclosed area) and whether a Contour gets
        // tabs. A stroke font's glyphs are pen strokes, not loops - there is no interior to clear - so
        // letting Text read as closed would have offered to pocket the inside of the letter "S".
        // Svg joins them: artwork is carved/engraved by the same machinery, and "pocket the inside of the
        // logo" is the same nonsense as pocketing the inside of an "S". Its contours ARE closed loops, but
        // what IsClosed gates is whether an enclosed area is the operator's to clear - and here it is not.
        public bool IsClosed
        {
            get
            {
                return Geometry != WorkOrderGeometryKind.Line
                    && Geometry != WorkOrderGeometryKind.Text
                    && Geometry != WorkOrderGeometryKind.Svg;
            }
        }
        public bool IsIndirect { get { return Geometry == WorkOrderGeometryKind.Indirect; } }

        // X/Y resolved to the shape's CENTER, whatever Anchor names. Everything downstream - the compiler's
        // geometry builders, the pattern expansion, the stock-canvas preview - is written in terms of a
        // center, so the anchor is converted away exactly once, here. Adding a new consumer of the position
        // that reads X/Y directly would silently ignore the anchor; read these instead.
        public double CenterX { get { return X + HalfWidth * AnchorSignX; } }
        public double CenterY { get { return Y + HalfDepth * AnchorSignY; } }

        // Half-extents of the bounding box, per geometry. A Line has none (it is positioned by its midpoint
        // and has no corners), and Indirect carries no geometry of its own, so both stay put under any
        // anchor rather than being nudged by a dimension that means nothing to them.
        private double HalfWidth
        {
            get
            {
                switch (Geometry)
                {
                    case WorkOrderGeometryKind.Circle: return Diameter / 2d;
                    case WorkOrderGeometryKind.Square: return Size / 2d;
                    case WorkOrderGeometryKind.Oval:
                    case WorkOrderGeometryKind.Rect:
                    case WorkOrderGeometryKind.Surface: return Width / 2d;
                    // Text has no Width/Depth of its own - its extent is whatever the string renders to at
                    // this cap height, so ask the font. Measured on the UNROTATED text deliberately: the
                    // baseline angle rotates the result about the anchor, and taking extents after rotation
                    // would make the anchor drift sideways every time the text was edited.
                    case WorkOrderGeometryKind.Text:
                        return (IsCarved ? TrueTypeOutlines.Measure(Text, FontFamily, CapHeight, FontBold, FontItalic)
                                         : CNC.Core.StrokeFont.Measure(Text, CapHeight)).X / 2d;
                    // The operator names the artwork's width outright, so no measuring needed here. A
                    // negative's extent is the panel, not the ink - the border is cut too.
                    case WorkOrderGeometryKind.Svg: return SvgWidth / 2d + SvgNegativeReach;
                    default: return 0d;
                }
            }
        }

        private double HalfDepth
        {
            get
            {
                switch (Geometry)
                {
                    case WorkOrderGeometryKind.Circle: return Diameter / 2d;
                    case WorkOrderGeometryKind.Square: return Size / 2d;
                    case WorkOrderGeometryKind.Oval:
                    case WorkOrderGeometryKind.Rect:
                    case WorkOrderGeometryKind.Surface: return Depth / 2d;
                    case WorkOrderGeometryKind.Text:
                        return (IsCarved ? TrueTypeOutlines.Measure(Text, FontFamily, CapHeight, FontBold, FontItalic)
                                         : CNC.Core.StrokeFont.Measure(Text, CapHeight)).Y / 2d;
                    // Height comes from the file's own ink aspect (cached) - the artwork decides its
                    // proportions, the operator decides its width. Aspect 0 (unreadable file) yields 0
                    // rather than a guessed square, so an anchor never shifts by an invented dimension.
                    case WorkOrderGeometryKind.Svg: return SvgWidth * SvgOutlines.AspectOf(SvgFile) / 2d + SvgNegativeReach;
                    default: return 0d;
                }
            }
        }

        // Which way the center lies FROM the named corner: a front-left anchor has its center up and to the
        // right (+X, +Y), and so on round. Center yields 0 and so is exactly a no-op.
        private double AnchorSignX
        {
            get
            {
                switch (Anchor)
                {
                    case WorkOrderAnchor.FrontLeft:
                    case WorkOrderAnchor.BackLeft: return 1d;
                    case WorkOrderAnchor.FrontRight:
                    case WorkOrderAnchor.BackRight: return -1d;
                    default: return 0d;
                }
            }
        }

        private double AnchorSignY
        {
            get
            {
                switch (Anchor)
                {
                    case WorkOrderAnchor.FrontLeft:
                    case WorkOrderAnchor.FrontRight: return 1d;
                    case WorkOrderAnchor.BackLeft:
                    case WorkOrderAnchor.BackRight: return -1d;
                    default: return 0d;
                }
            }
        }

        // Every position this toolpath's geometry is cut at, instance one first. A None pattern yields exactly
        // the anchor point, so callers never need to special-case the unpatterned toolpath.
        public IEnumerable<double[]> PatternPositions() { return PatternPositions(CenterX, CenterY); }

        // Same pattern, laid out around a center supplied by the caller.
        //
        // An Indirect toolpath's center can depend on its SOURCE's position (WorkOrderRules.ResolvedCenter),
        // which this type has no way to reach - it knows the source only by name, and names are resolved
        // against the work order. So the editor's preview resolves the center and passes it in here.
        // The compiler never needs this overload: ResolveIndirect has already baked the resolved position
        // into the shadow toolpath's own X/Y before anything asks it for positions.
        public IEnumerable<double[]> PatternPositions(double cx, double cy)
        {
            switch (Pattern)
            {
                case WorkOrderPatternKind.Grid:
                {
                    int cols = Math.Max(1, (int)Math.Round(Columns));
                    int rows = Math.Max(1, (int)Math.Round(Rows));
                    for (int r = 0; r < rows; r++)
                        for (int c = 0; c < cols; c++)
                            yield return new[] { cx + c * ColumnSpacing, cy + r * RowSpacing };
                    break;
                }
                case WorkOrderPatternKind.Circular:
                {
                    int n = Math.Max(1, (int)Math.Round(PatternCount));
                    // A full turn divides evenly by count (the last instance would otherwise land back on the
                    // first); a partial arc spreads across it inclusive of both ends, which is what "from here
                    // to there" means for a 3-hole 90-degree arc.
                    bool fullCircle = Math.Abs(Math.Abs(PatternArcSpan) - 360d) < 1e-9;
                    double stepDeg = n <= 1 ? 0d : (fullCircle ? PatternArcSpan / n : PatternArcSpan / (n - 1));
                    for (int i = 0; i < n; i++)
                    {
                        double a = (PatternStartAngle + i * stepDeg) * Math.PI / 180d;
                        yield return new[] { cx + PatternRadius * Math.Cos(a), cy + PatternRadius * Math.Sin(a) };
                    }
                    break;
                }
                default:
                    yield return new[] { cx, cy };
                    break;
            }
        }

        public int InstanceCount { get { return PatternPositions().Count(); } }

        // The smallest across-dimension the shape has - bounds what bit can cut it. A line is only ever as
        // wide as the bit itself, so nothing constrains it.
        public double MinSpan
        {
            get
            {
                switch (Geometry)
                {
                    case WorkOrderGeometryKind.Line: return double.MaxValue;
                    // Nothing constrains the cutter: a V-bit engraves with its TIP, and the stroke width is
                    // chosen by depth rather than limited by the bit's nominal diameter. Artwork carves the
                    // same way, so it is unconstrained for the same reason.
                    case WorkOrderGeometryKind.Text:
                    case WorkOrderGeometryKind.Svg: return double.MaxValue;
                    case WorkOrderGeometryKind.Circle: return Diameter;
                    case WorkOrderGeometryKind.Square: return Size;
                    default: return Math.Min(Width, Depth);
                }
            }
        }
    }

    public class WorkOrder
    {
        public List<WorkOrderToolpath> Toolpaths = new List<WorkOrderToolpath>();

        // The blank this work order was authored for. A work order IS a recipe for a known piece of stock -
        // you feed it a blank of a given size and run it - so the size belongs in the file, not borrowed
        // from whatever Setup happens to be showing. Without it the diagram drew every toolpath against
        // some unrelated stock and the layout looked wrong for no reason the operator could see.
        //
        // 0 = NOT RECORDED, which is what an already-saved work order predating these fields gets for free
        // (XmlSerializer leaves an absent element at its C# default - the same way Wcs below picked up its
        // default). That case is shown as unknown rather than quietly falling back to Setup's numbers: a
        // drawing of the right toolpaths on the wrong stock is a drawing that lies.
        //
        // Deliberately NOT a material: material is one shared value on StartJobConfig.Section, already
        // edited from both the Setup tab and this one, and a per-file copy would make a second authority
        // over it. Size is different - it is a property of the blank this recipe expects.
        public double StockWidth = 0d;
        public double StockDepth = 0d;
        public double StockThickness = 0d;

        public bool HasStock { get { return StockWidth > 0d && StockDepth > 0d; } }

        // Which WCS slot this work order's origin/TLO reference lives in - Setup is the only vehicle that
        // ever writes a real origin into a WCS slot (StartJobConfig.Section.Wcs, same 1-6 = G54-G59 range -
        // see StartJobView.WcsCode). 0 = FOLLOW Setup's current selection live, resolved fresh every time a
        // program is built (WorkOrderCompiler.ResolveWcs) rather than cached - the default, and what an
        // already-saved work order that predates this field gets for free (XmlSerializer leaves an absent
        // element at its C# default). 1-6 = PINNED to that specific slot regardless of what Setup is set to
        // right now - the operator's explicit override (cbxWcs on the Work Order tab) for the case Setup gets
        // reused for a different job on a different WCS after this one's origin was actually established.
        public int Wcs = 0;

        // Emit operations grouped by tool rather than strictly in tree order, to cut down tool changes. On by
        // default (2026-12-30): with one tool it changes nothing, and with several nobody wants the extra tool
        // changes. Saved work orders carry their own answer. Grouping NEVER reorders operations within a
        // toolpath - see WorkOrderCompiler.Schedule.
        public bool GroupByTool = true;

        // Assume the program's FIRST tool is already in the spindle, so its M6 is left out. The usual case:
        // that tool was just used to establish the Setup reference, so making tc.macro rapid to G30, prompt for
        // a swap and re-probe it is pure ceremony.
        //
        // The cost of being wrong is real though, and it isn't just the wrong cutter: the M6 is also what
        // re-probes the toolsetter and applies the tool length offset, so a skipped first change runs on
        // whatever TLO is currently in force. Hence off by default and stated in the program header.
        public bool SkipFirstToolChange = false;

        // MARK ONLY - generate a program that dimples the CENTRES of every hole this work order defines
        // and cuts nothing else.
        //
        // The machine this runs on is too flexible to drill aluminium properly, so the job splits in two:
        // the router marks where the holes go, the marks get deepened with a punch, and the holes are
        // drilled on a mag drill. The work order still has to carry the REAL sizes and depths, because it
        // is the thing that says what gets drilled at each dimple - stripping it down to 1.4 mm dimples by
        // hand would destroy exactly the information the second half of the job needs.
        //
        // So this is a property of the RUN, not of the work order's content: the authored work order is
        // untouched and every drill keeps its real size, and WorkOrderCompiler.ResolveMarkOnly substitutes
        // dimples on the way to the program. See it for what survives and what does not.
        //
        // Persisted with everything else, which is deliberate but not free: an operator who marks a part in
        // the morning and presses Generate in the afternoon would get dimples again. Two things say so, and
        // neither is the run strip: the summary line under the checkbox (WorkOrderView.UpdateMarkOnlySummary,
        // which states the hole count and the dimple) and the program's own header, which opens with
        // "*** MARK ONLY" and "The holes are NOT drilled here" - the .macro outlives the UI state that
        // produced it, so the warning has to travel in the file.
        //
        // This comment used to claim the Run bar's button reads "Generate (mark only)" while this is set.
        // It does not and never did: JobControl.UpdateRunButtonLabel takes the button's text from the
        // GenerateLabel resource and nothing in the run strip reads this flag. Corrected 2026-09-18 after
        // the claim was nearly copied into the manual. If that label IS wanted, it is a real change - not
        // something to describe as already true.
        public bool MarkOnly = false;

        // Apply the height map Setup probed to this work order's generated program.
        //
        // SAVED with the work order, like every other option here, because a job that needs compensation
        // needs it every time it is cut - and because the alternative, asking at each Generate, is a
        // question most operators answer the same way every day until the one day they do not read it.
        //
        // What makes that safe is that the map carries the setup it was probed against (SetupHeightMap's
        // stamp) and Generate REFUSES when they no longer agree, rather than warning. A stale map is not a
        // degraded result, it is a wrong one: every Z shifted by a surface that is no longer under the
        // cutter, in a program that still reads correctly. Nothing about the emitted g-code would show it.
        public bool ApplyHeightMap = false;

        // The dimple, stored as a real operation rather than as a handful of loose Mark* fields.
        //
        // That shape is what lets the ordinary Feeds and Speeds dialog edit it - tool, diameter, RPM, feed,
        // plunge and depth, with the advisor's own recommendations and highlighting - instead of this
        // growing a second, poorer editor of the same six numbers. The tool picker in particular was the
        // thing Mark only could not otherwise offer, which had already produced one warning naming a bit
        // the operator was given no way to change.
        //
        // It also fixes what the loose fields got wrong by omission: they carried no speeds at all, so the
        // dimple inherited WorkOrderOperation's own field initializer of 15000 RPM - a general-purpose
        // number that was never about drilling. A 1/8" drill in aluminium wants about 8000 (the advisor's
        // 80 m/min over pi x 3.175), and nothing in the old path was ever going to say so.
        //
        // -1 for Tool: ids start at 0, so 0 is a REAL tool - using it as "unset" is what made Mark only cut
        // its dimples with a 1/4" two-flute END MILL, the first tool in the list.
        public WorkOrderOperation MarkOp = new WorkOrderOperation {
            Kind = WorkOrderOpKind.Drill,
            Tool = -1,
            HoleDiameter = 3.175d,   // 1/8"
            BitDiameter = 3.175d,
            TotalDepth = 1.4d,
            Through = false,
            // 8000 RPM and 400 mm/min, NOT WorkOrderOperation's own 15000/200 initializers, which are
            // general-purpose milling numbers that were never about a drill. Both come straight out of
            // FeedsSpeedsAdvisor's aluminium drill reference, so they agree with what the dialog will
            // recommend the moment it is opened rather than arguing with it:
            //
            //   RPM    = 80 m/min (its ideal surface speed) / (pi x 3.175 mm) = 8020, called 8000
            //   plunge = 0.05 mm/rev (its feed-per-rev at 3 mm) x 8000        = 400 mm/min
            //
            // A 1/8" drill at 15000 in aluminium is roughly twice the reference speed - it rubs and welds
            // rather than cutting. Reported by the operator, who proposed 8000 before anyone had looked at
            // the table that already said so.
            SpindleRPM = 8000d,
            Feed = 400d,
            PlungeFeed = 400d
        };

        // The operations a toolpath OWNS and has ticked. Everything downstream of the compiler (the
        // scheduler, the tool declarations, the tool-change count) goes through here, so a held-back
        // operation can't leak into one of them and not the others.
        //
        // This used to describe itself as "what Generate will actually cut". It isn't, and hasn't been since
        // an Indirect toolpath stopped inheriting its source's ticks: an Indirect OWNS no operations at all
        // and still cuts everything its source defines. By the time the COMPILER asks this question that
        // distinction is gone - it runs on the resolved work order, where every Indirect toolpath has become
        // a shadow that owns its operations - but on the authored work order the two differ, and asking this
        // one there reports zero for a toolpath about to cut seventeen instances. Use
        // ContributedOperationCount for "what will be emitted".
        public IEnumerable<WorkOrderOperation> EnabledOperations(WorkOrderToolpath tp)
        {
            return tp.Enabled ? tp.Operations.Where(o => o.Enabled) : Enumerable.Empty<WorkOrderOperation>();
        }

        // How many operations a toolpath will actually put in the program, Indirect toolpaths included -
        // mirroring WorkOrderCompiler.ResolveIndirect, which gives a shadow enabled copies of everything its
        // source defines. Only meaningful on the AUTHORED work order; on the resolved one every toolpath
        // owns what it cuts and EnabledOperations is the right question.
        public int ContributedOperationCount(WorkOrderToolpath tp)
        {
            if (!tp.IsIndirect)
                return EnabledOperations(tp).Count();

            return tp.Enabled
                ? WorkOrderRules.Expand(this, tp).Sum(p => p.Geometry.Operations.Count)
                : 0;
        }

        // Owned and ticked, across the work order. Pairs with TotalOperationCount to say how much of what
        // you AUTHORED is currently held back - which is a question about your own ticks, so borrowed
        // operations have no business in either number.
        public int EnabledOperationCount { get { return Toolpaths.Sum(t => EnabledOperations(t).Count()); } }
        public int TotalOperationCount { get { return Toolpaths.Sum(t => t.Operations.Count); } }
        public bool AnyHeldBack { get { return EnabledOperationCount != TotalOperationCount; } }

        // What Generate will emit, across the work order. The number to test against zero before telling
        // anyone there is nothing to generate.
        public int GeneratedOperationCount { get { return Toolpaths.Sum(t => ContributedOperationCount(t)); } }

        private IEnumerable<WorkOrderOperation> AllOperations => Toolpaths.SelectMany(t => t.Operations);

        // Refreshes every operation's ToolName snapshot from its CURRENT tool - called right before every
        // save (see AppConfig.RegisterSections' OddJobsWorkOrder registration) so the saved file always
        // reflects whatever the tool was actually named at save time, regardless of which UI path set
        // op.Tool (NewOperation, the Feeds and Speeds dialog, a countersink diameter edit, ...). A tool that
        // no longer resolves (already-invalidated by ReconcileToolIds, or deleted since this operation was
        // last touched) keeps its last-known name rather than being blanked - that's the name ReconcileToolIds
        // needs to have any chance of finding it again on a future load.
        public void SyncToolNames()
        {
            foreach (var op in AllOperations)
            {
                var name = CustomTools.Find(op.Tool)?.Name;
                if (name != null)
                    op.ToolName = name;
            }
        }

        // Runs once right after load (AppConfig.RegisterSections' OddJobsWorkOrder registration) to catch
        // the case a bare numeric Tool can't: the Id on disk now resolves to a DIFFERENT tool than what was
        // actually saved (e.g. this file was authored against a different install's tool list, or a tool was
        // deleted and a new one happened to land on the same Id later). Trusting the number alone there would
        // silently run the wrong bit; this compares it against the saved ToolName and repairs or invalidates
        // as needed. Returns whether anything changed (the caller resaves so the fix - and the ToolName
        // backfill for a pre-existing file that predates this field - becomes durable, same idiom as
        // AppConfig._migratedFormat).
        public bool ReconcileToolIds()
        {
            bool changed = false;
            var entries = CustomTools.SectionConfig?.Entries ?? new List<CustomTool>();

            foreach (var op in AllOperations)
            {
                var current = CustomTools.Find(op.Tool);

                if (string.IsNullOrEmpty(op.ToolName))
                {
                    // Pre-existing file from before ToolName existed (or a never-yet-saved operation) - no
                    // saved name to compare the Id against, so there's nothing to reconcile. Just backfill
                    // the name if resolvable, so the file upgrades to the self-describing format next save.
                    if (current != null)
                    {
                        op.ToolName = current.Name;
                        changed = true;
                    }
                    continue;
                }

                if (current != null && current.Name == op.ToolName)
                    continue;   // Id still means the same tool it did when this was saved - all good.

                // Id is stale (deleted) or now means something ELSE - look the tool up by its saved name
                // instead. Self-heal only on an unambiguous single match.
                var byName = entries.Where(t => t.Name == op.ToolName).ToList();
                if (byName.Count == 1)
                {
                    op.Tool = byName[0].Id;
                    changed = true;
                }
                else if (op.Tool != -1)
                {
                    // No (or ambiguous) match by name - do NOT silently keep using `current` (a tool with a
                    // DIFFERENT name than what was actually saved). Invalidate instead, so
                    // WorkOrderView.ParameterWarnings flags it and the operator picks a substitute, the same
                    // path already used for a tool deleted outright.
                    op.Tool = -1;
                    changed = true;
                }
            }

            return changed;
        }
    }

    // Resolves shape text (WorkOrderToolpath.HasText) to a concrete cap height, placement and baseline
    // angle - or an error that WorkOrderRules.Validate surfaces to BLOCK Generate. One resolver used by
    // both validation and the compiler, so what Generate refuses and what the g-code does can't drift.
    //
    // Measurement scales linearly with cap height (both fonts lay out as cap-height multiples), so
    // everything reduces to unit extents: measure once at a reference size, divide, and the fit answer
    // is arithmetic rather than search.
    public class WorkOrderTextFit
    {
        public bool Fits;
        public string Error;
        public double CapHeight;          // resolved size; == tp.CapHeight when explicit and it fits
        public double OffsetX, OffsetY;   // block-center offset from the shape center, in the TEXT frame (pre-rotation)
        public double Angle;              // baseline angle: the Line's angle; 0 inside closed shapes

        // Clear space kept between the text block and the shape's edge, per side. A cut edge right
        // against a letter reads as a mistake; 1 mm reads as intent. A Line has no edge to stand off.
        public const double Margin = 1.0d;

        public static WorkOrderTextFit Resolve(WorkOrderToolpath tp)
        {
            var fit = new WorkOrderTextFit();

            // Unit extents: mm of text width/height per mm of cap height.
            const double refCap = 10d;
            var size = tp.IsCarved ? TrueTypeOutlines.Measure(tp.Text, tp.FontFamily, refCap, tp.FontBold, tp.FontItalic)
                                   : CNC.Core.StrokeFont.Measure(tp.Text, refCap);
            double uw = size.X / refCap, uh = size.Y / refCap;
            if (uw <= 0d || uh <= 0d)
                return fit.Fail("the text has nothing drawable in it");

            // The room the shape offers, and the largest cap height that fills it.
            double boxW, boxH, capMax;
            switch (tp.Geometry)
            {
                case WorkOrderGeometryKind.Line:
                    // The line is the baseline: only its length constrains, and the text runs at its angle.
                    boxW = tp.Length; boxH = double.PositiveInfinity;
                    capMax = boxW / uw;
                    fit.Angle = tp.Angle;
                    break;
                case WorkOrderGeometryKind.Square:
                    boxW = boxH = tp.Size - 2d * Margin;
                    capMax = Math.Min(boxW / uw, boxH / uh);
                    break;
                case WorkOrderGeometryKind.Rect:
                    boxW = tp.Width - 2d * Margin; boxH = tp.Depth - 2d * Margin;
                    capMax = Math.Min(boxW / uw, boxH / uh);
                    break;
                case WorkOrderGeometryKind.Circle:
                {
                    // Inscribed: the block's corners stay inside the circle, not inside its bounding
                    // square - (w/2)^2 + (h/2)^2 <= r^2 for the fitted radius.
                    double r = tp.Diameter / 2d - Margin;
                    boxW = boxH = 2d * r;   // reported room; the corner test below is the real gate
                    capMax = r <= 0d ? 0d : r / Math.Sqrt(uw * uw + uh * uh) * 2d;
                    break;
                }
                case WorkOrderGeometryKind.Oval:
                {
                    // Same idea against the ellipse: (w/2a)^2 + (h/2b)^2 <= 1.
                    double a = tp.Width / 2d - Margin, b = tp.Depth / 2d - Margin;
                    boxW = 2d * a; boxH = 2d * b;
                    double q = a <= 0d || b <= 0d ? 0d
                             : Math.Sqrt(uw * uw / (4d * a * a) + uh * uh / (4d * b * b));
                    capMax = q <= 0d ? 0d : 1d / q;
                    break;
                }
                default:
                    return fit.Fail("this geometry cannot carry text");
            }

            if (capMax <= 0.05d)
                return fit.Fail("the shape is too small to hold any text (after the 1 mm margin)");

            const double eps = 1e-6;
            if (tp.CapHeight <= 0d)
                fit.CapHeight = capMax;                      // auto: the largest that fits
            else if (tp.CapHeight <= capMax + eps)
                fit.CapHeight = tp.CapHeight;                // explicit, and it fits
            else
                return fit.Fail(string.Format(CultureInfo.InvariantCulture,
                    "{0:0.0##} mm lettering does not fit this shape - {1:0.0##} mm is the largest that does (or leave the size 0 to fit automatically)",
                    tp.CapHeight, capMax));

            // Alignment: only meaningful room left over gets distributed. Circle/Oval are center-only
            // (validated in Validate; sliding the block off-center voids the inscribed-corner guarantee).
            double w = uw * fit.CapHeight, h = uh * fit.CapHeight;
            if (tp.Geometry == WorkOrderGeometryKind.Square || tp.Geometry == WorkOrderGeometryKind.Rect)
            {
                double freeX = Math.Max(0d, boxW - w), freeY = Math.Max(0d, boxH - h);
                fit.OffsetX = tp.TextHAlign == WorkOrderTextHAlign.Left ? -freeX / 2d
                            : tp.TextHAlign == WorkOrderTextHAlign.Right ? freeX / 2d : 0d;
                fit.OffsetY = tp.TextVAlign == WorkOrderTextVAlign.Top ? freeY / 2d
                            : tp.TextVAlign == WorkOrderTextVAlign.Bottom ? -freeY / 2d : 0d;
            }
            else if (tp.Geometry == WorkOrderGeometryKind.Line)
            {
                // Along the line: H distributes the leftover length; V sets the block against the
                // baseline - Top sits the block on the line, Bottom hangs it below, Center straddles.
                double freeX = Math.Max(0d, boxW - w);
                fit.OffsetX = tp.TextHAlign == WorkOrderTextHAlign.Left ? -freeX / 2d
                            : tp.TextHAlign == WorkOrderTextHAlign.Right ? freeX / 2d : 0d;
                fit.OffsetY = tp.TextVAlign == WorkOrderTextVAlign.Top ? h / 2d
                            : tp.TextVAlign == WorkOrderTextVAlign.Bottom ? -h / 2d : 0d;
            }

            fit.Fits = true;
            return fit;
        }

        private WorkOrderTextFit Fail(string why)
        {
            Fits = false;
            Error = why;
            return this;
        }
    }

    public static class WorkOrderRules
    {
        public static readonly WorkOrderGeometryKind[] AllGeometries =
            { WorkOrderGeometryKind.Line, WorkOrderGeometryKind.Circle, WorkOrderGeometryKind.Oval,
              WorkOrderGeometryKind.Square, WorkOrderGeometryKind.Rect, WorkOrderGeometryKind.Surface,
              WorkOrderGeometryKind.Text, WorkOrderGeometryKind.Svg, WorkOrderGeometryKind.Indirect };

        public static readonly WorkOrderAnchor[] AllAnchors =
            { WorkOrderAnchor.Center, WorkOrderAnchor.FrontLeft, WorkOrderAnchor.FrontRight,
              WorkOrderAnchor.BackLeft, WorkOrderAnchor.BackRight };

        #region Standard drill sizes

        // The sizes a shop actually has bits for: a metric index (1-13 mm in 0.5 mm steps), the common
        // imperial fractions, and the metric TAPPING and CLEARANCE series - which are not in any index and
        // are exactly what a machine build is full of. A hole matching one of these can be DRILLED with a bit
        // that size; anything else has to be BORED helically with a smaller end mill (see AvailableOperations).
        //
        // This is a list of what EXISTS, not of what the operator owns, and it gates Generate outright - so
        // being wrong here stops a legitimate job rather than merely advising against it. Err towards
        // including a size.
        private static readonly List<KeyValuePair<double, string>> StandardDrills = BuildDrillList();

        private static List<KeyValuePair<double, string>> BuildDrillList()
        {
            var list = new List<KeyValuePair<double, string>>();
            // 0.1 mm, not 0.5. Metric jobber drills are SOLD in tenths - 5.2 is exactly as ordinary a bit as
            // 5.0, and the 0.5 series rejected it as "not a size this build knows", which is a statement
            // about this list rather than about drills. Reported 2026-09-15 by someone holding the 5.2.
            //
            // This is the second report of the same shape: the tapping and clearance sizes below were added
            // after 4.2 (the M5 tap drill, the commonest hole in a machine build) was refused the same way.
            // Patching in individual sizes as they are reported treats each one as a special case when the
            // actual fault is the step - so the step is fixed, and the named entries below stay only for
            // the NAME they give a match, never for whether it is accepted.
            for (double d = 1.0d; d <= 13.0d + 1e-9; d += 0.1d)
                list.Add(new KeyValuePair<double, string>(Math.Round(d, 1), string.Format(CultureInfo.InvariantCulture, "{0:0.#} mm", d)));

            list.Add(new KeyValuePair<double, string>(1.588d, "1/16\""));
            list.Add(new KeyValuePair<double, string>(3.175d, "1/8\""));
            list.Add(new KeyValuePair<double, string>(4.763d, "3/16\""));
            list.Add(new KeyValuePair<double, string>(6.35d, "1/4\""));
            list.Add(new KeyValuePair<double, string>(7.938d, "5/16\""));
            list.Add(new KeyValuePair<double, string>(9.525d, "3/8\""));
            list.Add(new KeyValuePair<double, string>(12.7d, "1/2\""));

            // Metric TAPPING drills. The 0.5 mm series above is a drill INDEX - what a set contains - and a
            // metric shop's most-used bits are not in it: every one of these is bought individually, for
            // threading. 4.2 for an M5 is the commonest hole in a machine build (NEMA mounts, rail bolts,
            // bearing blocks), and it read as "not a standard drill size - use a Bore operation instead",
            // which hard-blocks Generate. Reported against a real work order whose FIVE toolpaths were all
            // 4.2, by someone holding the 4.2 mm bit.
            list.Add(new KeyValuePair<double, string>(1.6d, "M2 tap"));
            list.Add(new KeyValuePair<double, string>(2.05d, "M2.5 tap"));
            list.Add(new KeyValuePair<double, string>(2.5d, "M3 tap"));
            list.Add(new KeyValuePair<double, string>(3.3d, "M4 tap"));
            list.Add(new KeyValuePair<double, string>(4.2d, "M5 tap"));
            list.Add(new KeyValuePair<double, string>(5.0d, "M6 tap"));
            list.Add(new KeyValuePair<double, string>(6.8d, "M8 tap"));
            list.Add(new KeyValuePair<double, string>(8.5d, "M10 tap"));
            list.Add(new KeyValuePair<double, string>(10.2d, "M12 tap"));

            // Metric CLEARANCE drills (close fit) - the other half of the same job: the bolt passes through
            // this hole and threads into the tapped one. Equally standard, equally absent from a 0.5 mm index.
            list.Add(new KeyValuePair<double, string>(2.4d, "M2.2 clear"));
            list.Add(new KeyValuePair<double, string>(3.2d, "M3 clear"));
            list.Add(new KeyValuePair<double, string>(4.3d, "M4 clear"));
            list.Add(new KeyValuePair<double, string>(5.3d, "M5 clear"));
            list.Add(new KeyValuePair<double, string>(6.4d, "M6 clear"));
            list.Add(new KeyValuePair<double, string>(8.4d, "M8 clear"));
            list.Add(new KeyValuePair<double, string>(10.5d, "M10 clear"));

            // A duplicate diameter is possible between the series above (5.0 is both the 0.5 index and the M6
            // tap; 12.7 is 1/2" and near nothing else). TryMatchDrill takes the FIRST within tolerance and the
            // list is sorted, so a duplicate only ever changes which NAME is reported, never whether the size
            // is accepted. Left rather than deduplicated: the names are what make a match readable.
            return list.OrderBy(e => e.Key).ToList();
        }

        // Tolerance for calling a diameter "a standard size" - tight enough that 6.4 doesn't silently become a
        // 1/4" bit, loose enough to absorb the rounding in an imperial-to-metric conversion.
        private const double DrillMatchToleranceMm = 0.05d;

        public static bool TryMatchDrill(double diameterMm, out string name)
        {
            foreach (var entry in StandardDrills)
                if (Math.Abs(entry.Key - diameterMm) <= DrillMatchToleranceMm)
                {
                    name = entry.Value;
                    return true;
                }
            name = null;
            return false;
        }

        // The hole a toolpath's geometry describes - only a circle has one.
        public static bool TryHoleDiameter(WorkOrderToolpath tp, out double diameter)
        {
            diameter = tp.Diameter;
            return tp.Geometry == WorkOrderGeometryKind.Circle;
        }

        #endregion

        // Whether `name` is a group anyone is actually in. Empty is never a group - it means ungrouped, and
        // an Indirect toolpath with no source selected must not silently resolve to "every ungrouped
        // toolpath in the work order".
        public static bool IsGroup(WorkOrder wo, string name)
        {
            return !string.IsNullOrEmpty(name)
                && wo.Toolpaths.Any(t => string.Equals(t.Group, name, StringComparison.OrdinalIgnoreCase));
        }

        // Every toolpath in a group, in work-order order.
        //
        // Only LEAF toolpaths can be in a group - an Indirect one never carries a Group, which WorkOrderView
        // enforces by hiding the row for it and clearing the field when a toolpath is switched to Indirect.
        // That single rule is what makes a group unable to contain a reference to itself, directly or round
        // a chain, so nothing here or in Expand needs cycle detection or a filter: it is impossible to build
        // the cycle in the first place. It also means the membership the TREE shows and the membership that
        // EXPANDS are the same set, rather than two notions that could drift apart.
        public static IEnumerable<WorkOrderToolpath> GroupMembers(WorkOrder wo, string name)
        {
            if (string.IsNullOrEmpty(name))
                return Enumerable.Empty<WorkOrderToolpath>();
            return wo.Toolpaths.Where(t => string.Equals(t.Group, name, StringComparison.OrdinalIgnoreCase));
        }

        // Every group name in use, in the order the groups first appear.
        public static IEnumerable<string> GroupNames(WorkOrder wo)
        {
            return wo.Toolpaths.Where(t => !string.IsNullOrEmpty(t.Group))
                               .Select(t => t.Group)
                               .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        // The toolpath an Indirect one actually borrows geometry and operations from, or null if the reference
        // is broken (missing, renamed, or itself Indirect - see Validate). Everything else resolves to itself,
        // so a caller that always goes through this method never needs to special-case "not Indirect".
        public static WorkOrderToolpath ResolveIndirectSource(WorkOrder wo, WorkOrderToolpath tp)
        {
            if (!tp.IsIndirect)
                return tp;
            var source = wo.Toolpaths.FirstOrDefault(t => string.Equals(t.Name, tp.IndirectSource, StringComparison.OrdinalIgnoreCase));
            return source != null && !source.IsIndirect ? source : null;
        }

        // Copies every public instance field from source to target except those marked [NoClone], and
        // returns target.
        //
        // Reflection rather than a hand-written initialiser, deliberately, and used by BOTH places that
        // build one toolpath from another - WorkOrderView's Duplicate and WorkOrderCompiler.ResolveIndirect.
        // Both of them used to list their fields by hand, and both silently lost every field added
        // afterwards: a Text toolpath duplicated back to the "TEXT" defaults, an SVG toolpath duplicated
        // with no SvgFile at all, and an Indirect toolpath resolving with no SvgFile, no SvgWidth, no text
        // block and no corner reliefs. The failure is always SILENT - a field nobody copied reads back as a
        // plausible default rather than as an error, so it surfaces as a wrong cut, not as a bug.
        //
        // Inverting the default is the actual fix: copying is automatic, and the rare field that must not be
        // copied verbatim says so on itself. Adding a field to WorkOrderToolpath now needs no thought in
        // either caller.
        //
        // Instance-only, so the static readonly tables on these types are untouched. Computed members
        // (UsesText, CarvesOutlines, IsIndirect, CenterX/Y) are properties, which GetFields never returns.
        public static T CopyFields<T>(T source, T target)
        {
            foreach (var f in typeof(T).GetFields(System.Reflection.BindingFlags.Public |
                                                  System.Reflection.BindingFlags.Instance))
            {
                if (!f.IsDefined(typeof(NoCloneAttribute), false))
                    f.SetValue(target, f.GetValue(source));
            }
            return target;
        }

        // The toolpath a GROUP is positioned by: its first non-Indirect member. Everything else in the group
        // keeps its offset from this one, so an Indirect pointing at the group places this member at its X/Y
        // and the rest fall in around it, rigidly.
        //
        // The first member rather than the group's bounding-box center, deliberately. A bounding box would
        // need every member's true extents - measured SVG artwork, measured TrueType text, each member's own
        // pattern folded in - and would MOVE the whole copy whenever any single member was resized. Anchoring
        // on one named toolpath is a rule that fits in a sentence and stays put.
        //
        // No Indirect filter needed: a group only ever holds leaf toolpaths - see GroupMembers.
        public static WorkOrderToolpath GroupAnchor(WorkOrder wo, string name)
        {
            return GroupMembers(wo, name).FirstOrDefault();
        }

        // WHERE a toolpath's geometry actually ends up, centered, in work coordinates - and the only place
        // that knows how that is arrived at.
        //
        // This exists as one method rather than as a property on the toolpath because a Relative Indirect
        // position cannot be computed from the toolpath alone - it needs the work order to find its source.
        // Both consumers of a position go through here (WorkOrderCompiler.ResolveIndirect builds the shadow
        // toolpath from it, and the stock-canvas preview draws at it) specifically so the editor and the
        // compiler cannot end up disagreeing about where something is. They each did their own arithmetic
        // before this, which was survivable only while the answer was "X/Y, unchanged".
        //
        // A broken source reference falls back to Absolute rather than throwing or guessing an origin: the
        // toolpath is already invalid and Validate is what reports that, but the preview still has to draw
        // something and the compiler still has to reach its own drop-the-toolpath path intact.
        public static double[] ResolvedCenter(WorkOrder wo, WorkOrderToolpath tp)
        {
            if (tp == null)
                return new[] { 0d, 0d };

            if (!tp.IsIndirect || tp.OffsetMode != WorkOrderOffsetMode.Relative)
                return new[] { tp.CenterX, tp.CenterY };

            // ResolveIndirectSource never returns an Indirect toolpath (a chained reference is a broken one),
            // and GroupAnchor skips Indirect members for the same reason, so the origin's own center is a
            // plain anchor resolution either way and this cannot recurse.
            var origin = ResolveIndirectSource(wo, tp) ?? GroupAnchor(wo, tp.IndirectSource);
            if (origin == null)
                return new[] { tp.CenterX, tp.CenterY };

            return new[] { origin.CenterX + tp.X, origin.CenterY + tp.Y };
        }

        // Everything `tp` actually puts on the stock: which toolpath supplies each shape, and where that
        // shape's center goes. One placement for an ordinary toolpath, one for an Indirect pointing at a
        // single toolpath, and N for an Indirect pointing at a GROUP.
        //
        // This is the one expansion, and both consumers go through it - WorkOrderCompiler.ResolveIndirect
        // builds a shadow toolpath per placement, and the editor's preview draws one per placement. They
        // each had their own version of this before, which held together only while the answer was "one
        // shape, at X/Y". A group makes it one-to-many, and two independent implementations of one-to-many
        // would disagree the first time either changed.
        //
        // Pattern is deliberately NOT handled here: each placement's Geometry carries its own, and the
        // caller lays it out around the placement (PatternPositions takes a center for exactly this). So a
        // group of patterned toolpaths copies as a group of patterned toolpaths, with no cross-product to
        // define - an Indirect toolpath has no pattern of its own to multiply by (WorkOrderView forces it
        // to None and hides the section).
        public static List<WorkOrderPlacement> Expand(WorkOrder wo, WorkOrderToolpath tp)
        {
            var placed = new List<WorkOrderPlacement>();
            if (tp == null)
                return placed;

            if (!tp.IsIndirect)
            {
                placed.Add(new WorkOrderPlacement { Geometry = tp, X = tp.CenterX, Y = tp.CenterY });
                return placed;
            }

            var at = ResolvedCenter(wo, tp);
            var borrowed = BorrowedBy(wo, tp);
            if (borrowed.Count == 0)
                return placed;      // broken or empty reference - the tree marks it, see RebuildTree

            // Rigid: the anchor - the single source, or a group's FIRST member - lands on the resolved
            // position and everything else keeps its offset from it. The anchor stays the anchor whether or
            // not this copy holds it back, so holding one member back cannot slide the rest sideways.
            //
            // A single-toolpath source is the same arithmetic with one member: its own offset from itself is
            // zero, so it lands exactly on `at`. Worth not special-casing - two branches computing a
            // position is how they end up disagreeing.
            double ox = borrowed[0].CenterX, oy = borrowed[0].CenterY;
            foreach (var m in borrowed)
            {
                if (IsHeldBack(tp, m))
                    continue;
                placed.Add(new WorkOrderPlacement { Geometry = m, X = at[0] + (m.CenterX - ox), Y = at[1] + (m.CenterY - oy) });
            }

            return placed;
        }

        // Everything an Indirect toolpath borrows, held back or not, in order.
        //
        // This is the membership the EDITOR lists, so a held-back member still has a row to tick back on.
        // Expand is the filtered view - what actually cuts. Keeping them as two calls over one resolution
        // is the point: the tree shows all of it, the compiler and preview take the subset, and neither
        // decides for itself what "borrowed" means.
        //
        // No cycle detection needed: a group holds only leaf toolpaths (see GroupMembers), so it cannot
        // contain a reference back to itself however the references are arranged.
        public static List<WorkOrderToolpath> BorrowedBy(WorkOrder wo, WorkOrderToolpath tp)
        {
            if (tp == null || !tp.IsIndirect)
                return new List<WorkOrderToolpath>();

            var single = ResolveIndirectSource(wo, tp);
            if (single != null)
                return new List<WorkOrderToolpath> { single };

            return GroupMembers(wo, tp.IndirectSource).ToList();
        }

        // Whether `borrowed` is one this Indirect toolpath skips - see WorkOrderToolpath.HeldBack. Anything
        // not named there runs, so a member added to the source group needs no bookkeeping here to appear.
        public static bool IsHeldBack(WorkOrderToolpath indirect, WorkOrderToolpath borrowed)
        {
            return indirect.HeldBack != null
                && indirect.HeldBack.Any(n => string.Equals(n, borrowed.Name, StringComparison.OrdinalIgnoreCase));
        }

        // Adds or removes `borrowed` from an Indirect toolpath's held-back set.
        public static void SetHeldBack(WorkOrderToolpath indirect, WorkOrderToolpath borrowed, bool held)
        {
            if (indirect.HeldBack == null)
                indirect.HeldBack = new List<string>();

            indirect.HeldBack.RemoveAll(n => string.Equals(n, borrowed.Name, StringComparison.OrdinalIgnoreCase));
            if (held)
                indirect.HeldBack.Add(borrowed.Name);
        }

        public static readonly WorkOrderOffsetMode[] AllOffsetModes =
            { WorkOrderOffsetMode.Absolute, WorkOrderOffsetMode.Relative };

        public static string OffsetModeLabel(WorkOrderOffsetMode mode)
        {
            switch (mode)
            {
                case WorkOrderOffsetMode.Relative: return "Relative to source toolpath";
                default: return "Absolute (work coordinates)";
            }
        }

        public static readonly WorkOrderPatternKind[] AllPatterns =
            { WorkOrderPatternKind.None, WorkOrderPatternKind.Grid, WorkOrderPatternKind.Circular };

        public static string PatternLabel(WorkOrderPatternKind kind)
        {
            switch (kind)
            {
                case WorkOrderPatternKind.Grid: return "Grid (columns x rows)";
                case WorkOrderPatternKind.Circular: return "Circular (bolt circle)";
                default: return "None (single)";
            }
        }

        public static string GeometryLabel(WorkOrderGeometryKind kind)
        {
            switch (kind)
            {
                case WorkOrderGeometryKind.Line: return "Line (length)";
                case WorkOrderGeometryKind.Circle: return "Circle (diameter)";
                case WorkOrderGeometryKind.Oval: return "Oval (width, depth)";
                case WorkOrderGeometryKind.Square: return "Square (size)";
                case WorkOrderGeometryKind.Rect: return "Rectangle (width, depth)";
                case WorkOrderGeometryKind.Surface: return "Surface (width, depth) - face the whole area";
                case WorkOrderGeometryKind.Indirect: return "Indirect (repeat another toolpath here)";
                case WorkOrderGeometryKind.Text: return "Text (engrave or V-carve with a V-bit)";
                case WorkOrderGeometryKind.Svg: return "SVG artwork (engrave or V-carve a logo)";
                default: return kind.ToString();
            }
        }

        // Front is -Y, back is +Y - stated in the label rather than left to be worked out, because "front"
        // is only obvious once you know which way the machine's Y runs.
        public static string AnchorLabel(WorkOrderAnchor a)
        {
            switch (a)
            {
                case WorkOrderAnchor.Center: return "Center";
                case WorkOrderAnchor.FrontLeft: return "Front left corner (-X, -Y)";
                case WorkOrderAnchor.FrontRight: return "Front right corner (+X, -Y)";
                case WorkOrderAnchor.BackLeft: return "Back left corner (-X, +Y)";
                case WorkOrderAnchor.BackRight: return "Back right corner (+X, +Y)";
                default: return a.ToString();
            }
        }

        public static string OpLabel(WorkOrderOpKind kind)
        {
            switch (kind)
            {
                case WorkOrderOpKind.Engrave: return "Engrave (V-bit - stroke font, or V-carve an outline font)";
                case WorkOrderOpKind.Pocket: return "Pocket (clear the enclosed area)";
                case WorkOrderOpKind.Contour: return "Contour (follow the outline)";
                case WorkOrderOpKind.Drill: return "Drill (straight peck)";
                case WorkOrderOpKind.Bore: return "Bore (helical)";
                case WorkOrderOpKind.SideFinish: return "Side finishing pass";
                case WorkOrderOpKind.BottomFinish: return "Bottom finishing pass";
                case WorkOrderOpKind.Chamfer: return "Chamfer the top edge";
                case WorkOrderOpKind.Countersink: return "Countersink (plunge to a target diameter)";
                case WorkOrderOpKind.Surface: return "Surface (face the whole area)";
                case WorkOrderOpKind.ClearFloor: return "Clear floor (end mill flattens the V-carve's floor)";
                case WorkOrderOpKind.Mark: return "Mark (a V-bit traces the outline as a shallow groove)";
                default: return kind.ToString();
            }
        }

        // Through only means something where the point is to get to the other side: cutting a piece out
        // (Contour) or making a hole (Drill/Bore). A pocket that went through would have no floor left to
        // clear, and a finishing pass or chamfer just follows whatever the roughing operation did.
        public static bool SupportsThrough(WorkOrderOpKind kind)
        {
            return kind == WorkOrderOpKind.Contour || kind == WorkOrderOpKind.Drill || kind == WorkOrderOpKind.Bore;
        }

        // Only a through cutout releases a piece that has to be held in place.
        public static bool SupportsTabs(WorkOrderToolpath tp, WorkOrderOperation op)
        {
            return op.Kind == WorkOrderOpKind.Contour && op.Through && tp.IsClosed;
        }

        // The shape's contour runs outside its line, so the typed size is the part's and the finishing pass
        // follows it round the outside.
        public static bool CutsOutside(WorkOrderToolpath tp)
        {
            return tp.IsClosed && tp.Operations.Any(o => o.Kind == WorkOrderOpKind.Contour && o.Side == WorkOrderContourSide.Outside);
        }

        // The operation whose depth the finishing passes follow.
        public static WorkOrderOperation RoughingOp(WorkOrderToolpath tp)
        {
            return tp.Operations.FirstOrDefault(o => o.Kind == WorkOrderOpKind.Pocket
                                                  || o.Kind == WorkOrderOpKind.Contour
                                                  || o.Kind == WorkOrderOpKind.Bore);
        }

        // Drill and Bore are diameter-specific, so several of them on one centerline is a normal thing to want
        // (a counterbore plus a through hole, a pilot then a finish size). Every other kind would be
        // meaningless twice over on the same geometry.
        public static bool IsRepeatable(WorkOrderOpKind kind)
        {
            return kind == WorkOrderOpKind.Drill || kind == WorkOrderOpKind.Bore;
        }

        /// <summary>
        /// The floor a Clear floor operation flattens: the depth the toolpath's Engrave operation
        /// V-carves to (its cap, clamped to what its V-bit can do) and that bit's half angle - resolved
        /// from the Engrave operation and its tool, never stored on the Clear floor operation, so the
        /// mill's floor and the V-bit's floor are the same number by construction. Null when the
        /// toolpath has no Engrave operation with a V-bit to follow.
        /// </summary>
        /// <summary>
        /// The bit that will actually make the dimples, resolved the ONE way - the operator's explicit
        /// choice when it is pointed, otherwise the first drill, otherwise anything else with a point.
        /// Null only when the tool list holds nothing pointed at all.
        /// </summary>
        /// <remarks>
        /// Shared because it was written three times - compiler, validator, and the editor's summary - and
        /// they disagreed. The validator read WorkOrder.MarkTool RAW and named whatever it found there; the
        /// compiler resolved past it. So a work order saved with the old MarkTool = 0 default (0 being a
        /// real tool id, the first in the list) produced "1/4" 2-flute endmill has no point" against a
        /// program that was going to use the drill anyway - a warning about a tool the operator was never
        /// shown and cannot change, since Mark only exposes a diameter and no picker.
        ///
        /// A check the reader cannot act on is worse than no check: it trains them to scroll past the panel
        /// that also carries the real ones.
        /// </remarks>
        public static CustomTool MarkBitFor(WorkOrder wo)
        {
            var entries = CustomTools.SectionConfig?.Entries ?? new List<CustomTool>();
            var chosen = wo == null || wo.MarkOp == null ? null : CustomTools.Find(wo.MarkOp.Tool);
            if (chosen != null && IsPointed(chosen))
                return chosen;
            return entries.FirstOrDefault(t => t.Kind == CustomToolKind.Drill)
                ?? entries.FirstOrDefault(IsPointed);
        }

        /// <summary>Can this bit make a dimple - i.e. does it come to a point?</summary>
        public static bool IsPointed(CustomTool t)
        {
            return t != null && (t.Kind == CustomToolKind.Drill ||
                                 t.Kind == CustomToolKind.VBitOrChamfer ||
                                 t.Kind == CustomToolKind.Countersink);
        }

        public static CarveFloor CarveFloorOf(WorkOrderToolpath tp)
        {
            if (tp == null || !tp.CarvesOutlines)
                return null;
            var engrave = tp.Operations.FirstOrDefault(o => o.Kind == WorkOrderOpKind.Engrave);
            if (engrave == null)
                return null;
            var vtool = CustomTools.Find(engrave.Tool);
            if (vtool == null || vtool.Kind != CustomToolKind.VBitOrChamfer)
                return null;
            var depth = vtool.CarveDepthFor(engrave.CarveMaxDepth);
            return new CarveFloor { DepthMm = depth.Depth, HalfAngleRad = vtool.HalfAngleRad, IncludedDeg = vtool.IncludedAngleDeg, Engrave = engrave };
        }

        // Pocket and Contour are two answers to the same question - clear the area, or just follow its
        // outline - so having both on one geometry is contradictory, not additive.
        private static bool HasRoughing(WorkOrderToolpath tp)
        {
            return tp.Operations.Any(o => o.Kind == WorkOrderOpKind.Pocket || o.Kind == WorkOrderOpKind.Contour);
        }

        // Which operations make sense for a toolpath's geometry:
        //  - an OPEN loop has no enclosed area to clear and no floor to finish, so Pocket/BottomFinish are out;
        //  - Pocket/Contour are mutually exclusive, and neither is offered once either is present;
        //  - Drill and Bore need a round hole, so they're Circle-only, and each carries its own diameter.
        public static IEnumerable<WorkOrderOpKind> AvailableOperations(WorkOrderToolpath tp)
        {
            // Indirect carries no operations of its own - it runs whatever the source toolpath currently has.
            if (tp.IsIndirect)
                yield break;

            // Surface faces the whole Width x Depth area - it isn't cut relative to an enclosed shape, so none
            // of the outline-based operations (pocket, contour, drill, finishing, chamfer...) apply to it.
            if (tp.Geometry == WorkOrderGeometryKind.Surface)
            {
                yield return WorkOrderOpKind.Surface;
                yield break;
            }

            // Text is engraved and nothing else. Its glyphs are pen strokes along a centreline, so there is
            // no outline to contour, no interior to pocket and no edge to chamfer - every other operation
            // here would be tracing a path that does not describe the letter's shape.
            // Svg is the same case: artwork is engraved or V-carved from its outlines, and contouring or
            // pocketing "the logo" would be tracing something that does not describe it either.
            if (tp.Geometry == WorkOrderGeometryKind.Text || tp.Geometry == WorkOrderGeometryKind.Svg)
            {
                yield return WorkOrderOpKind.Engrave;
                // A V-carve floors any region wider than its cone with ridged tip passes; an end mill can
                // flatten that. A stroke-font engrave has no floor, so it is not offered one.
                if (tp.CarvesOutlines)
                    yield return WorkOrderOpKind.ClearFloor;
                yield break;
            }

            if (!HasRoughing(tp))
            {
                if (tp.IsClosed)
                    yield return WorkOrderOpKind.Pocket;
                yield return WorkOrderOpKind.Contour;
            }

            if (tp.Geometry == WorkOrderGeometryKind.Circle)
            {
                yield return WorkOrderOpKind.Drill;
                yield return WorkOrderOpKind.Bore;
                // Plunges a countersink bit straight down the hole's centerline - only makes sense on a
                // round hole, unlike Chamfer's outline trace which works on any shape.
                yield return WorkOrderOpKind.Countersink;
            }

            yield return WorkOrderOpKind.SideFinish;
            if (tp.IsClosed && !CutsOutside(tp))      // it clears everything inside the line, which is the part
                yield return WorkOrderOpKind.BottomFinish;
            yield return WorkOrderOpKind.Chamfer;
            // A marking line along the outline - the tip on the line, width from the bit's angle.
            yield return WorkOrderOpKind.Mark;

            // Shape text: the checkbox on the geometry is what makes Engrave meaningful here - the
            // engraved thing is the fitted text, cut by this op's own V-bit and stroke width.
            if (tp.HasText && SupportsShapeText(tp.Geometry))
                yield return WorkOrderOpKind.Engrave;
        }

        /// <summary>The geometries that can carry fitted text (see WorkOrderToolpath.HasText).</summary>
        public static bool SupportsShapeText(WorkOrderGeometryKind kind)
        {
            return kind == WorkOrderGeometryKind.Line || kind == WorkOrderGeometryKind.Circle
                || kind == WorkOrderGeometryKind.Oval || kind == WorkOrderGeometryKind.Square
                || kind == WorkOrderGeometryKind.Rect;
        }

        // What the picker offers for an existing toolpath: everything its geometry allows, minus the
        // once-only kinds it already has.
        public static IEnumerable<WorkOrderOpKind> OfferableOperations(WorkOrderToolpath tp)
        {
            var present = tp.Operations.Select(o => o.Kind).ToList();
            return AvailableOperations(tp).Where(k => IsRepeatable(k) || !present.Contains(k));
        }

        // Whether boring this hole with this bit needs more than one helical pass. A single helix at the final
        // radius only reaches the centre when the bit is at least half the hole; below that the bore steps
        // outward through several radii instead (see WorkOrderCompiler.BoreRadii) - not a limitation, just
        // worth surfacing since it changes how long the operation takes.
        public static bool NeedsSteppedBore(double holeDiameter, double bitDiameter)
        {
            return (holeDiameter - bitDiameter) / 2d > bitDiameter / 2d + 1e-9;
        }

        // Bogus combinations - flagged on Generate, not merely filtered out of the picker.
        // Blocking problems only - see the two-list overload. Kept for callers that just want "may this
        // generate", which is every caller except the editor's own warnings panel.
        public static List<string> Validate(WorkOrder wo)
        {
            List<string> ignored;
            return Validate(wo, out ignored);
        }

        /// <summary>
        /// Everything wrong with this work order, split by whether it should STOP Generate.
        ///
        /// The distinction exists because one check could not honestly block: a hole diameter is compared
        /// against a list of standard drill sizes, and that list can never be complete - fractional, number
        /// and letter drills, and whatever a particular shop actually owns. It told an operator holding a
        /// 4.2 mm bit that 4.2 mm was not a drill size, and refused to generate. A rule that cannot be right
        /// about the world has no business being the one that says no.
        ///
        /// So: advisories are shown, and ignored if the operator knows better. Everything else still blocks.
        /// </summary>
        public static List<string> Validate(WorkOrder wo, out List<string> advisories)
        {
            var warnings = new List<string>();
            advisories = new List<string>();

            // A rotated WCS (G10 L2 R, grblHAL ROTATION_ENABLE) is a real hazard here: WorkOrderCompiler
            // computes every toolpath's X/Y assuming the active WCS's axes are aligned with the machine's
            // physical axes - it has no rotation compensation anywhere in it. This used to be prevented
            // structurally (Odd Jobs' Setup was pinned to its own G59, always left unrotated) - now that Setup
            // is one shared thing with a free WCS choice (job-flow unification, 2026-07-31), this check is the
            // ONLY thing standing between a rotation set via ordinary Setup use and a Work Order silently
            // cutting skewed. Checked once for the whole work order, not per-toolpath. Resolves THIS work
            // order's own effective WCS (WorkOrderCompiler.ResolveWcs - follows Setup live if wo.Wcs is 0,
            // otherwise the pinned slot) rather than whatever happens to be active on the DRO right now -
            // see WorkOrder.Wcs's own comment on why those can differ.
            // A rotated WCS no longer REFUSES the run, and the old claim behind that refusal was wrong.
            //
            // It said "Work Order toolpaths don't account for WCS rotation and would cut skewed". They do
            // not need to: every cutting move this compiler emits is a WORK-coordinate move, and the
            // firmware rotates those itself - which is the entire point of measuring a skewed stock. The
            // G53 retract and G30 park are machine moves and the firmware exempts G53 from rotation
            // (NonModal_AbsoluteOverride, gcode.c), so they are unaffected too.
            //
            // The one operation that genuinely could not tolerate it was Entire spoilboard, which mixes
            // frames - and that is fixed at its source now, by clearing the rotation on the scratch slot it
            // claims (see WorkOrderCompiler.BuildSurfaceEntireSpoilboard) rather than by forbidding the
            // whole feature.
            //
            // What remains is worth SAYING and not worth blocking: the stock canvas and the 3D preview draw
            // unrotated, so with a rotation set the picture no longer matches what the machine will cut.
            string wcs = WorkOrderCompiler.WcsCode(wo);
            var wcsData = GrblWorkParameters.GetCoordinateSystem(wcs);
            if (wcsData != null && Math.Abs(wcsData.Rotation) > 1e-6)
                advisories.Add(string.Format(CultureInfo.InvariantCulture,
                    "{0} has a {1:0.###} deg rotation set. The cut follows it - that is what it is for - but the preview and stock drawing are shown unrotated, so they will not match the finished part.",
                    wcs, wcsData.Rotation));

            // Mark only resolves to dimples at hole centres and NOTHING else, so a work order with no
            // enabled Drill or Bore anywhere resolves to an empty program. Refuse here rather than letting
            // Generate produce a file that parks at G30 and does nothing - which reads exactly like a
            // machine that failed to start, and sends the operator looking at the controller.
            // Checked once for the whole work order, like the rotation rule above.
            if (wo.MarkOnly && !wo.Toolpaths.Any(t => wo.EnabledOperations(t).Any(o =>
                    o.Kind == WorkOrderOpKind.Drill || o.Kind == WorkOrderOpKind.Bore)))
                warnings.Add("Mark only is set, but this work order has no enabled Drill or Bore operation - there are no hole centres to dimple.");

            // A dimple is made by a POINT. An end mill plunged 1.4 mm leaves a flat-bottomed counterbore
            // that a punch slides around in, which is the opposite of a locating mark - so this is a
            // requirement about the bit's geometry, not a preference. Same lesson as the Clear floor guard
            // written yesterday: check the property the job actually needs (here: a point; there: a flat),
            // not the failure someone happened to imagine.
            // ONE case, and it is the only one the operator can act on: the tool list holds nothing that
            // comes to a point. Anything else resolves silently (see MarkBitFor) rather than complaining
            // about a tool this screen never offered to let them change.
            if (wo.MarkOnly && MarkBitFor(wo) == null)
                warnings.Add("Mark only: no bit in your tool list comes to a point - add a twist drill under Tools. An end mill leaves a flat bottom a punch cannot find.");

            foreach (var tp in wo.Toolpaths)
            {
                string label = tp.Name + ": ";

                if (tp.IsIndirect)
                {
                    // A source may name a GROUP as well as a single toolpath, so what this borrows is
                    // whatever Expand says it borrows - the same call the compiler, the preview and the tree
                    // all use. Resolving by toolpath name here instead reported every valid group reference
                    // as "no longer exists", in red, beside a preview drawing it perfectly correctly.
                    // BorrowedBy, not Expand: Expand drops the members this copy holds back, and holding
                    // every member back is a deliberate "don't cut this one" - the same thing as unticking
                    // the toolpath - not a broken reference to report in red.
                    var borrowed = BorrowedBy(wo, tp);
                    var named = wo.Toolpaths.FirstOrDefault(t => string.Equals(t.Name, tp.IndirectSource, StringComparison.OrdinalIgnoreCase));

                    if (string.IsNullOrEmpty(tp.IndirectSource))
                        warnings.Add(label + "no source selected.");
                    else if (string.Equals(tp.IndirectSource, tp.Name, StringComparison.OrdinalIgnoreCase))
                        warnings.Add(label + "can't reference itself.");
                    else if (named != null && named.IsIndirect)
                        warnings.Add(label + "an Indirect toolpath can't point at another Indirect toolpath.");
                    else if (borrowed.Count == 0)
                        warnings.Add(string.Format("{0}source \"{1}\" no longer exists - the toolpath or group was renamed, removed, or emptied.", label, tp.IndirectSource));
                    else if (borrowed.Sum(b => b.Operations.Count) == 0)
                        warnings.Add(string.Format("{0}source \"{1}\" has no operations of its own yet.", label, tp.IndirectSource));
                    continue;
                }

                if (tp.Operations.Count == 0)
                {
                    warnings.Add(label + "no operations - add at least one.");
                    continue;
                }

                // Artwork is the only geometry whose shape lives OUTSIDE the work order, so it is the only
                // one that can become invalid without anything in this file changing - the .svg gets moved,
                // renamed, or re-exported with features this build cannot read. Checked here, at Generate,
                // rather than only at compile time, so the operator is told before a job starts instead of
                // finding a "(VCARVE skipped ...)" comment inside 30,000 lines of g-code.
                if (tp.Geometry == WorkOrderGeometryKind.Svg)
                {
                    if (string.IsNullOrWhiteSpace(tp.SvgFile))
                        warnings.Add(label + "no SVG file chosen.");
                    else if (!System.IO.File.Exists(tp.SvgFile))
                        warnings.Add(string.Format("{0}SVG file not found: {1}", label, tp.SvgFile));
                    else
                    {
                        var probe = SvgOutlines.Load(tp.SvgFile, tp.SvgWidth);
                        if (probe.Error != null)
                            warnings.Add(label + probe.Error);
                        else if (!probe.IsComplete)
                            warnings.Add(string.Format("{0}{1} uses features this build cannot import ({2}) - the cut would be missing part of the artwork.",
                                                       label, System.IO.Path.GetFileName(tp.SvgFile), probe.Describe()));
                        else if (tp.SvgWidth <= 0d)
                            warnings.Add(label + "SVG width must be greater than zero.");
                        else if (tp.SvgNegative && tp.SvgPanel == SvgPanelKind.Rectangle && tp.SvgBorder < 0d)
                            warnings.Add(label + "negative border cannot be less than zero.");
                        else if (tp.SvgNegative && tp.SvgPanel == SvgPanelKind.Outline
                                 && SvgOutlines.EnclosingContour(probe.Contours) < 0)
                            warnings.Add(string.Format("{0}{1} has no single outline enclosing all of it, so a negative bounded by its outline is not possible - choose the Rectangle panel.",
                                                       label, System.IO.Path.GetFileName(tp.SvgFile)));
                    }
                }

                var allowed = AvailableOperations(tp).ToList();
                foreach (var op in tp.Operations)
                {
                    if (op.Kind == WorkOrderOpKind.BottomFinish && CutsOutside(tp))
                        warnings.Add(label + "a bottom finishing pass clears everything inside the line, which here is the part. Remove it, or set the Contour to cut inside the line.");
                    else if (!allowed.Contains(op.Kind) && !(op.Kind == WorkOrderOpKind.Pocket || op.Kind == WorkOrderOpKind.Contour))
                        warnings.Add(label + OpLabel(op.Kind) + " is not possible on this geometry.");

                    // Clear floor follows the Engrave's V-bit and cap for its depth, so without one there is
                    // no floor to flatten; and its own tool has to be able to cut a flat.
                    if (op.Kind == WorkOrderOpKind.ClearFloor)
                    {
                        if (CarveFloorOf(tp) == null)
                            warnings.Add(label + "Clear floor needs an Engrave operation with a V-bit on this toolpath - it flattens that carve's floor.");
                        // BallEnd belongs in this list and was missing, which is why the wrong default
                        // above went unreported by the thing whose job is to report it. A ball nose is not
                        // a pointed bit, so it reads as harmless - and it is the one profile that CANNOT
                        // leave a flat floor, only a field of scallops.
                        var mill = CustomTools.Find(op.Tool);
                        if (mill != null && (mill.Kind == CustomToolKind.VBitOrChamfer || mill.Kind == CustomToolKind.Countersink || mill.Kind == CustomToolKind.Drill))
                            warnings.Add(label + "Clear floor: pick an end mill - a pointed bit cannot flatten a floor.");
                        else if (mill != null && mill.Kind == CustomToolKind.BallEnd)
                            warnings.Add(label + "Clear floor: pick a flat end mill - a ball nose leaves scallops, not a flat floor.");
                    }

                    // A groove's depth comes from its width and the bit's angle, so it needs an angle.
                    if (op.Kind == WorkOrderOpKind.Mark)
                    {
                        var vee = CustomTools.Find(op.Tool);
                        if (vee != null && vee.Kind != CustomToolKind.VBitOrChamfer)
                            warnings.Add(label + "Mark: pick a V-bit - the groove's depth follows from its width and the bit's angle.");
                        if (op.EngraveWidth <= 0d)
                            warnings.Add(label + "Mark width must be greater than zero.");
                    }

                    // ADVISORY, not blocking - see the overload's own comment. The size list is a list of
                    // what usually exists, not of what is in this operator's rack, so it can say "use a
                    // Bore instead" about a bit they are holding. Worth saying, never worth refusing.
                    if (op.Kind == WorkOrderOpKind.Drill && !TryMatchDrill(op.HoleDiameter, out _))
                        advisories.Add(string.Format("{0}Ø{1:0.###} mm is not a size this build knows as a standard drill - if you don't have that bit, use a Bore operation instead.", label, op.HoleDiameter));
                }

                if (tp.Operations.Count(o => o.Kind == WorkOrderOpKind.Pocket || o.Kind == WorkOrderOpKind.Contour) > 1)
                    warnings.Add(label + "Pocket and Contour are alternatives - keep only one.");

                // A finishing pass only has meaning alongside the roughing operation that left stock for it.
                if (RoughingOp(tp) == null && tp.Operations.Any(o => o.Kind == WorkOrderOpKind.SideFinish || o.Kind == WorkOrderOpKind.BottomFinish))
                    warnings.Add(label + "a finishing pass needs a Pocket, Contour or Bore operation to leave stock for it.");

                foreach (var kind in tp.Operations.GroupBy(o => o.Kind).Where(g => g.Count() > 1 && !IsRepeatable(g.Key)).Select(g => g.Key))
                    warnings.Add(label + OpLabel(kind) + " appears more than once.");

                // Entire-spoilboard touches off its own Z0 and temporarily borrows G54, machine-referenced -
                // it resets the work origin, which would corrupt any operation that runs after it in the same
                // program. Safe only as the work order's one and only enabled operation.
                // GeneratedOperationCount, because an Indirect toolpath's copies run in this program too and
                // the origin reset would corrupt them exactly as it would anything else. Counting only owned
                // operations left this silent when the other output was a copy - and WorkOrderView leans on
                // this rule holding to decide it can SKIP the cached-origin confirmation before Generate, so
                // the miss would have suppressed that prompt for a program that did depend on the cache.
                if (tp.EntireSpoilboard && wo.EnabledOperations(tp).Any() && wo.GeneratedOperationCount > 1)
                    warnings.Add(label + "Entire spoilboard resets the work origin - it must be the only enabled operation in this work order.");

                // Shape text: the fit is resolved here with the SAME resolver the compiler uses, so a
                // size that can't fit is refused at Generate rather than engraving clipped or lying.
                if (tp.HasText && SupportsShapeText(tp.Geometry))
                {
                    if (!tp.Operations.Any(o => o.Kind == WorkOrderOpKind.Engrave))
                        warnings.Add(label + "text is enabled but there is no Engrave operation to cut it - add one (or untick Text).");

                    var fit = WorkOrderTextFit.Resolve(tp);
                    if (!fit.Fits)
                        warnings.Add(label + "text: " + fit.Error + ".");

                    if ((tp.Geometry == WorkOrderGeometryKind.Circle || tp.Geometry == WorkOrderGeometryKind.Oval)
                        && (tp.TextHAlign != WorkOrderTextHAlign.Center || tp.TextVAlign != WorkOrderTextVAlign.Center))
                        warnings.Add(label + "text in a circle or oval is center-aligned only.");
                }
            }

            // Everything above deliberately checks what's AUTHORED, not what's enabled: holding an operation
            // back shouldn't hide a mistake in it, and a subset run of just the finishing passes still wants
            // the "needs a roughing op" rule satisfied by the roughing op sitting there unchecked.
            // GeneratedOperationCount, not EnabledOperationCount: an Indirect toolpath owns no operations, so
            // the owned count is zero for a work order whose entire output is a copy. Unticking the source
            // group therefore greyed Generate out with "nothing to generate" beside a preview drawing all 17
            // instances of a copy that was still ticked and would have cut perfectly well.
            if (wo.TotalOperationCount > 0 && wo.GeneratedOperationCount == 0)
                warnings.Add("Every operation is unchecked - nothing to generate.");

            return warnings;
        }

        public static string DescribeGeometry(WorkOrderToolpath tp)
        {
            // Shape text rides along in the summary so the tree says what the cut will actually be.
            string withText = "";
            if (tp.HasText && SupportsShapeText(tp.Geometry))
            {
                string txt = (tp.Text ?? string.Empty).Replace((char)13, ' ').Replace((char)10, ' ');
                if (txt.Length > 12)
                    txt = txt.Substring(0, 11) + "…";
                withText = string.Format(" + \"{0}\"", txt);
            }

            switch (tp.Geometry)
            {
                case WorkOrderGeometryKind.Line:
                    return string.Format("line {0:0.#} mm @ {1:0}°{2}", tp.Length, tp.Angle, withText);
                case WorkOrderGeometryKind.Circle:
                    return string.Format("circle Ø{0:0.###}{1}", tp.Diameter, withText);
                case WorkOrderGeometryKind.Oval:
                    return string.Format("oval {0:0.#}x{1:0.#}{2}", tp.Width, tp.Depth, withText);
                case WorkOrderGeometryKind.Square:
                    return string.Format("square {0:0.#}{1}", tp.Size, withText);
                case WorkOrderGeometryKind.Surface:
                    return string.Format("surface {0:0.#}x{1:0.#}", tp.Width, tp.Depth);
                case WorkOrderGeometryKind.Indirect:
                    return string.IsNullOrEmpty(tp.IndirectSource)
                        ? "indirect (no source selected)"
                        : string.Format("indirect -> {0}", tp.IndirectSource);
                case WorkOrderGeometryKind.Text:
                    // Was falling to the rect default below, so the tree summarized a Text toolpath as
                    // "rect 40x25" - the toolpath's unused Width/Depth defaults, nothing to do with text.
                    string t = (tp.Text ?? string.Empty).Replace((char)13, ' ').Replace((char)10, ' ');
                    if (t.Length > 15)
                        t = t.Substring(0, 14) + "…";
                    return tp.IsCarved
                        ? string.Format("\"{0}\" {1:0.#} mm caps, {2}", t, tp.CapHeight, tp.FontFamily)
                        : string.Format("\"{0}\" {1:0.#} mm caps", t, tp.CapHeight);
                case WorkOrderGeometryKind.Svg:
                    // Same reason Text has its own case: falling through would summarize a logo as the
                    // toolpath's unused rect defaults. Names the FILE, since that is the identity here.
                    string f = string.IsNullOrEmpty(tp.SvgFile)
                             ? "(no file)" : System.IO.Path.GetFileName(tp.SvgFile);
                    return string.Format("{0} {1:0.#} mm wide{2}", f, tp.SvgWidth,
                                         !tp.SvgNegative ? string.Empty
                                         : tp.SvgPanel == SvgPanelKind.Outline ? ", negative within outline"
                                         : string.Format(", negative +{0:0.#} mm", tp.SvgBorder));
                default:
                    return string.Format("rect {0:0.#}x{1:0.#}{2}", tp.Width, tp.Depth, withText);
            }
        }

        // Takes the work order because the pattern an Indirect toolpath actually cuts is its SOURCE's (see
        // WorkOrderCompiler.ResolveIndirect), and a source is reachable only by name through the work order.
        // Counting tp's own instances instead would print "1" beside a toolpath about to cut six - the tree
        // disagreeing with the g-code about the same toolpath.
        public static string Summarize(WorkOrder wo, WorkOrderToolpath tp)
        {
            var geom = ResolveIndirectSource(wo, tp) ?? tp;
            int n = geom.InstanceCount;
            string pattern = n > 1
                ? string.Format(", {0} {1}", n, geom.Pattern == WorkOrderPatternKind.Grid ? "in a grid" : "on a bolt circle")
                : string.Empty;
            return string.Format("{0}  ({1} @ X{2:0.0} Y{3:0.0}{4})", tp.Name, DescribeGeometry(tp), tp.X, tp.Y, pattern);
        }

        public static string Summarize(WorkOrderOperation op)
        {
            string depth = op.Through ? "through" : string.Format("{0:0.#} mm deep", op.TotalDepth);
            switch (op.Kind)
            {
                case WorkOrderOpKind.Pocket:
                    return string.Format("Pocket - {0}, Ø{1:0.##} bit, {2:0}% stepover", depth, op.BitDiameter, op.Stepover);
                case WorkOrderOpKind.Contour:
                    return string.Format("Contour - {0}{3}, Ø{1:0.##} bit{2}", depth, op.BitDiameter,
                        op.Through ? string.Format(", {0:0} tabs", op.NumTabs) : string.Empty,
                        op.Side == WorkOrderContourSide.Outside ? ", outside the line" : string.Empty);
                case WorkOrderOpKind.Drill:
                    return string.Format("Drill Ø{0:0.###} - {1}, {2:0.#} mm peck", op.HoleDiameter, depth, op.PeckDepth);
                case WorkOrderOpKind.Bore:
                    return string.Format("Bore Ø{0:0.###} - {1}, Ø{2:0.##} bit", op.HoleDiameter, depth, op.BitDiameter);
                case WorkOrderOpKind.SideFinish:
                    return string.Format("Side finish - Ø{0:0.##}, leaves {1:0.0##} mm", op.BitDiameter, op.WallStockToLeave);
                case WorkOrderOpKind.BottomFinish:
                    return string.Format("Bottom finish - Ø{0:0.##}, leaves {1:0.0##} mm", op.BitDiameter, op.FloorStockToLeave);
                case WorkOrderOpKind.ClearFloor:
                    return string.Format("Clear floor - Ø{0:0.##}, {1:0.0##} mm below the carve floor", op.BitDiameter, op.FloorBelow);
                case WorkOrderOpKind.Mark:
                    return string.Format("Mark - {0:0.0##} mm wide", op.EngraveWidth);
                case WorkOrderOpKind.Chamfer:
                    return string.Format("Chamfer - {0:0.0#} mm deep", op.ChamferDepth);
                case WorkOrderOpKind.Countersink:
                    return string.Format("Countersink - Ø{0:0.##} mm target", op.CountersinkDiameter);
                case WorkOrderOpKind.Surface:
                    return string.Format("Surface - {0}, Ø{1:0.##} bit, {2:0}% stepover", depth, op.BitDiameter, op.Stepover);
                default:
                    return op.Kind.ToString();
            }
        }
    }
}
