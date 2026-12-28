/*
 * ShrinkToFitWidth.cs - part of CNC Controls library
 *
 * Scales its child DOWN (never up) when the space offered is narrower than the child's natural width;
 * otherwise the child simply fills the space, star columns and all.
 *
 * Exists for the run strip: its right-hand groups are content-sized, so on a narrow screen (a 2880x1920
 * tablet at 200% is only 1440 units wide) the button column was squeezed below its content and the DRO was
 * drawn over MDI, Status and the State field. Not a Viewbox, because that never lets the child stretch.
 *
 * The child is measured unconstrained ONLY. Measuring it at the available width as well would clamp its
 * DesiredSize, and WPF re-measures a parent only when that size CHANGES - so buttons that appear when a job
 * starts (Feed Hold, Stop) would never trigger a re-fit.
 */

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CNC.Controls
{
    public class ShrinkToFitWidth : Decorator
    {
        // Whole steps, so a block counter gaining a digit does not make the buttons creep.
        private const double Step = 0.02d, MinScale = 0.5d;

        private double _scale = 1d;

        public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(ShrinkToFitWidth),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure));

        /// <summary>False = plain pass-through, for content that trims itself to the width it is given.</summary>
        public bool IsActive
        {
            get { return (bool)GetValue(IsActiveProperty); }
            set { SetValue(IsActiveProperty, value); }
        }

        protected override Size MeasureOverride(Size constraint)
        {
            if (Child == null)
                return new Size();

            _scale = 1d;

            if (!IsActive || double.IsInfinity(constraint.Width))
            {
                Child.Measure(constraint);
                return Child.DesiredSize;
            }

            Child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            Size natural = Child.DesiredSize;
            if (natural.Width > constraint.Width)
                _scale = Math.Max(MinScale, Math.Floor(constraint.Width / natural.Width / Step) * Step);

            return new Size(Math.Min(constraint.Width, natural.Width * _scale), natural.Height * _scale);
        }

        protected override Size ArrangeOverride(Size arrangeSize)
        {
            if (Child != null)
            {
                Child.RenderTransform = _scale == 1d ? Transform.Identity : new ScaleTransform(_scale, _scale);
                Child.Arrange(new Rect(0d, 0d, arrangeSize.Width / _scale, arrangeSize.Height / _scale));
            }

            return arrangeSize;
        }
    }
}
