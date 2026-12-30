/*
 * WorkOrderGuide.cs - part of CNC Controls library
 *
 * The Work Order tab's opening page: what can be cut, as buttons.
 *
 */

/*

An empty work order used to show "<Add Toolpath>" in small type and a blank middle panel. Phil, who knows
CNC, could not see from that what the tab was for (2026-12-29). What was missing is the idea the whole tab
rests on: a SHAPE, and then what to DO with it. So the middle panel says exactly that, in two steps, and
each step is the buttons that do it:

  nothing selected        -> the shapes, each with what it is good for
  a shape with no cuts    -> what can be done with that shape, in shop words, next to the operation's name

Both lists come from WorkOrderRules, so the page cannot offer something the tree's own menus would not.

*/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CNC.Controls
{
    internal static class WorkOrderGuide
    {
        private const double IconWidth = 52d, IconHeight = 36d;

        private static readonly Brush Wood = Frozen(0xE8, 0xD3, 0xA9), Edge = Frozen(0x6B, 0x4F, 0x23), Cut = Frozen(0x1F, 0x6F, 0xB2),
                                      Hint = Frozen(0x4A, 0x52, 0x5A);

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        // ---- what the buttons say ----------------------------------------------------------------------

        private static readonly WorkOrderGeometryKind[] shapes =
        {
            WorkOrderGeometryKind.Rect, WorkOrderGeometryKind.Circle, WorkOrderGeometryKind.Square, WorkOrderGeometryKind.Oval,
            WorkOrderGeometryKind.Line, WorkOrderGeometryKind.Text, WorkOrderGeometryKind.Svg, WorkOrderGeometryKind.Surface,
            WorkOrderGeometryKind.Indirect
        };

        private static string ShapeName(WorkOrderGeometryKind kind)
        {
            switch (kind)
            {
                case WorkOrderGeometryKind.Rect: return "Rectangle";
                case WorkOrderGeometryKind.Svg: return "Logo or artwork";
                case WorkOrderGeometryKind.Surface: return "Flatten a surface";
                case WorkOrderGeometryKind.Indirect: return "Repeat a toolpath";
                default: return kind.ToString();
            }
        }

        private static string ShapeUse(WorkOrderGeometryKind kind)
        {
            switch (kind)
            {
                case WorkOrderGeometryKind.Rect: return "Cut out a part or an opening, pocket a recess.";
                case WorkOrderGeometryKind.Circle: return "Drill or bore a hole, counterbore it, cut out a disc.";
                case WorkOrderGeometryKind.Square: return "Like a rectangle, with one size to set.";
                case WorkOrderGeometryKind.Oval: return "Cut a handle hole, pocket a recess.";
                case WorkOrderGeometryKind.Line: return "Cut a slot or groove at any angle.";
                case WorkOrderGeometryKind.Text: return "Engrave lettering, or V-carve any font.";
                case WorkOrderGeometryKind.Svg: return "V-carve or engrave an SVG file.";
                case WorkOrderGeometryKind.Surface: return "Face the stock or the whole spoilboard.";
                case WorkOrderGeometryKind.Indirect: return "The same shape and cuts again, somewhere else.";
                default: return string.Empty;
            }
        }

        // The first cut on a shape. The finishing passes are left to the tree's menu: they follow a pocket or
        // contour, so on a shape with no cuts yet they have nothing to finish.
        private static readonly WorkOrderOpKind[] firstCuts =
        {
            WorkOrderOpKind.Drill, WorkOrderOpKind.Bore, WorkOrderOpKind.Contour, WorkOrderOpKind.Pocket, WorkOrderOpKind.Surface,
            WorkOrderOpKind.Engrave, WorkOrderOpKind.Countersink, WorkOrderOpKind.Chamfer, WorkOrderOpKind.Mark
        };

        private static string CutName(WorkOrderOpKind kind, bool closed)
        {
            switch (kind)
            {
                case WorkOrderOpKind.Drill: return "Drill a hole";
                case WorkOrderOpKind.Bore: return "Bore a hole";
                case WorkOrderOpKind.Contour: return closed ? "Cut it out" : "Cut a slot";
                case WorkOrderOpKind.Pocket: return "Make a recess";
                case WorkOrderOpKind.Surface: return "Flatten it";
                case WorkOrderOpKind.Engrave: return "Engrave the text";
                case WorkOrderOpKind.Countersink: return "Countersink a hole";
                case WorkOrderOpKind.Chamfer: return "Chamfer the edge";
                case WorkOrderOpKind.Mark: return "Mark the outline";
                default: return WorkOrderRules.OpLabel(kind);
            }
        }

        private static string CutUse(WorkOrderOpKind kind, bool closed)
        {
            switch (kind)
            {
                case WorkOrderOpKind.Drill: return "Drill: pecks straight down with a drill bit of that size.";
                case WorkOrderOpKind.Bore: return "Bore: an end mill spirals down, for any size you have no drill for.";
                case WorkOrderOpKind.Contour: return closed ? "Contour: all the way through, just outside the line, held by tabs. The part is the size you typed. For an opening, change it to Inside."
                                                            : "Contour: follows the line, one bit wide, to the depth you set.";
                case WorkOrderOpKind.Pocket: return "Pocket: clears everything inside the shape to the depth you set.";
                case WorkOrderOpKind.Surface: return "Surface: one skim pass over the whole area.";
                case WorkOrderOpKind.Engrave: return "Engrave: a V-bit cuts the text inside the shape.";
                case WorkOrderOpKind.Countersink: return "Countersink: a cone for a screw head.";
                case WorkOrderOpKind.Chamfer: return "Chamfer: a V-bit bevels the top edge.";
                case WorkOrderOpKind.Mark: return "Mark: a shallow V-bit line, nothing cut out.";
                default: return string.Empty;
            }
        }

        // ---- the lists ---------------------------------------------------------------------------------

        public static void FillShapes(Panel panel, WorkOrder workOrder, Action<WorkOrderGeometryKind> add)
        {
            panel.Children.Clear();
            foreach (var kind in shapes.Where(k => k != WorkOrderGeometryKind.Indirect || workOrder.Toolpaths.Any(t => !t.IsIndirect)))
            {
                var chosen = kind;
                panel.Children.Add(Choice("woAdd" + kind, ShapeIcon(kind), ShapeName(kind), ShapeUse(kind), () => add(chosen)));
            }
        }

        public static bool HasCuts(WorkOrderToolpath tp)
        {
            return Cuts(tp).Any();
        }

        private static IEnumerable<WorkOrderOpKind> Cuts(WorkOrderToolpath tp)
        {
            var offered = WorkOrderRules.OfferableOperations(tp).ToList();
            return firstCuts.Where(offered.Contains);
        }

        public static void FillCuts(Panel panel, WorkOrderToolpath tp, Action<WorkOrderOpKind> add)
        {
            panel.Children.Clear();
            foreach (var kind in Cuts(tp))
            {
                var chosen = kind;
                panel.Children.Add(Choice("woCut" + kind, CutIcon(kind, tp.IsClosed), CutName(kind, tp.IsClosed), CutUse(kind, tp.IsClosed), () => add(chosen)));
            }
        }

        private static Button Choice(string id, UIElement icon, string name, string use, Action click)
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            text.Children.Add(new TextBlock { Text = name, FontSize = 15d, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = use, FontSize = 12.5d, Foreground = Hint, TextWrapping = TextWrapping.Wrap });

            var row = new DockPanel();
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(text);

            var button = new Button
            {
                Uid = id,
                Content = row,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 6, 6),
                MinHeight = 58d,
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xC8))
            };
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += (s, e) => click();
            return button;
        }

        // ---- the pictures ------------------------------------------------------------------------------

        // The shape as it lies on the stock, seen from above.
        private static UIElement ShapeIcon(WorkOrderGeometryKind kind)
        {
            var c = NewIcon();
            Add(c, "M1,1 H51 V35 H1 Z", Wood, Edge, 1d);
            switch (kind)
            {
                case WorkOrderGeometryKind.Rect: Add(c, "M11,9 H41 V27 H11 Z", null, Cut, 2d); break;
                case WorkOrderGeometryKind.Square: Add(c, "M17,9 H35 V27 H17 Z", null, Cut, 2d); break;
                case WorkOrderGeometryKind.Circle: Add(c, "M16,18 A10,10 0 1 1 36,18 A10,10 0 1 1 16,18 Z", null, Cut, 2d); break;
                case WorkOrderGeometryKind.Oval: Add(c, "M9,18 A17,10 0 1 1 43,18 A17,10 0 1 1 9,18 Z", null, Cut, 2d); break;
                case WorkOrderGeometryKind.Line: Add(c, "M11,27 L41,9", null, Cut, 3d); break;
                case WorkOrderGeometryKind.Surface: Add(c, "M6,7 H46 V13 H6 V19 H46 V25 H6 V30 H46", null, Cut, 2d); break;
                case WorkOrderGeometryKind.Indirect: Add(c, "M7,12 H20 V24 H7 Z M32,12 H45 V24 H32 Z", null, Cut, 2d); Add(c, "M22,18 H29 M26,15 L29,18 L26,21", null, Edge, 1.5d); break;
                case WorkOrderGeometryKind.Svg: Add(c, "M26,6 L29.5,14 L38,14.7 L31.5,20.2 L33.6,28.6 L26,24 L18.4,28.6 L20.5,20.2 L14,14.7 L22.5,14 Z", null, Cut, 2d); break;
                case WorkOrderGeometryKind.Text:
                    var t = new TextBlock { Text = "Abc", FontFamily = new FontFamily("Georgia"), FontSize = 18d, FontWeight = FontWeights.Bold, Foreground = Cut, Width = IconWidth, TextAlignment = TextAlignment.Center };
                    Canvas.SetTop(t, 6d);
                    c.Children.Add(t);
                    break;
            }
            return c;
        }

        // What the cut leaves behind, as a slice through the stock.
        private static UIElement CutIcon(WorkOrderOpKind kind, bool closed)
        {
            var c = NewIcon();
            string stock;
            switch (kind)
            {
                case WorkOrderOpKind.Drill: stock = "M1,8 H22 V30 H1 Z M30,8 H51 V30 H30 Z"; break;
                case WorkOrderOpKind.Bore: stock = "M1,8 H16 V30 H1 Z M36,8 H51 V30 H36 Z"; break;
                case WorkOrderOpKind.Contour: stock = closed ? "M1,8 H9 V30 H1 Z M14,8 H38 V30 H14 Z M43,8 H51 V30 H43 Z" : "M1,8 H23 V22 H29 V8 H51 V30 H1 Z"; break;
                case WorkOrderOpKind.Pocket: stock = "M1,8 H11 V20 H41 V8 H51 V30 H1 Z"; break;
                case WorkOrderOpKind.Surface: stock = "M1,12 H34 V8 H51 V30 H1 Z"; break;
                case WorkOrderOpKind.Countersink: stock = "M1,8 H14 L23,17 V30 H1 Z M51,8 H38 L29,17 V30 H51 Z"; break;
                case WorkOrderOpKind.Chamfer: stock = "M14,8 H38 L45,15 V30 H7 V15 Z"; break;
                default: stock = "M1,8 H10 L13,13 L16,8 H36 L39,13 L42,8 H51 V30 H1 Z"; break;     // Mark, Engrave
            }
            Add(c, stock, Wood, Edge, 1d);
            return c;
        }

        private static Canvas NewIcon()
        {
            return new Canvas { Width = IconWidth, Height = IconHeight, VerticalAlignment = VerticalAlignment.Center };
        }

        private static void Add(Canvas canvas, string data, Brush fill, Brush stroke, double thickness)
        {
            canvas.Children.Add(new Path { Data = Geometry.Parse(data), Fill = fill, Stroke = stroke, StrokeThickness = thickness });
        }
    }
}
