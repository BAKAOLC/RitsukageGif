using Avalonia;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class OverlayCanvas
    {
        private static readonly IBrush SnapOutline = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0));
        private IBrush? _snapPreviewBrush;

        internal CapturePreferences CapturePreferences { get; set; } = new();
        internal bool AuxiliaryVisible { get; set; }
        internal (int? X, int? Y) SnapEdges { get; set; }

        private (Rect Vertical, Rect Horizontal) SnapGuideBounds()
        {
            if (Mode == 0 || SnapEdges is (null, null) || IsDrawing || IsEditing || PointerOverCaptureControls ||
                CodePopupVisible || Snapshot is not
                {
                    Shape: null, ShapeMode: SelectionShapeMode.Rectangle,
                    Phase: SelectionPhase.Candidate or SelectionPhase.Pressed or SelectionPhase.Dragging,
                }) return default;
            var dragging = Snapshot.Phase == SelectionPhase.Dragging;
            var reach = (int)Math.Round(24 * Scale);
            var thickness = Scale >= 1.5 ? 2 : 1;
            var vertical = (Mode & 2) != 0 && SnapEdges.X is { } x &&
                           (!dragging || x == Selected.X || x == Selected.Right)
                ? Segment(x, Mouse.Y, Selected.Y, Selected.Bottom, true)
                : default;
            var horizontal = (Mode & 1) != 0 && SnapEdges.Y is { } y &&
                             (!dragging || y == Selected.Y || y == Selected.Bottom)
                ? Segment(y, Mouse.X, Selected.X, Selected.Right, false)
                : default;
            return (vertical, horizontal);

            Rect Segment(int edge, int center, int min, int max, bool alongY)
            {
                if (dragging) center = Math.Clamp(center, min, max);
                var start = dragging ? Math.Max(min, center - reach) : center - reach;
                var end = dragging ? Math.Min(max, center + reach) : center + reach;
                var axis = edge - (alongY ? _monitor.X : _monitor.Y) - thickness / 2;
                var cross = start - (alongY ? _monitor.Y : _monitor.X);
                return alongY
                    ? new(axis / Scale, cross / Scale, thickness / Scale, (end - start) / Scale)
                    : new(cross / Scale, axis / Scale, (end - start) / Scale, thickness / Scale);
            }
        }

        private void DrawSnapGuides(DrawingContext context, (Rect Vertical, Rect Horizontal) guides)
        {
            var (vertical, horizontal) = guides;
            if (vertical.Height <= 0 && horizontal.Width <= 0) return;
            var brush = (IsCandidate ? _snapPreviewBrush : _candidatePen.Brush) ?? _selectionBrush;
            using var clip = context.PushClip(new(Bounds.Size));
            if (vertical.Height > 0) context.FillRectangle(SnapOutline, vertical.Inflate(1 / Scale));
            if (horizontal.Width > 0) context.FillRectangle(SnapOutline, horizontal.Inflate(1 / Scale));
            if (vertical.Height > 0) context.FillRectangle(brush, vertical);
            if (horizontal.Width > 0) context.FillRectangle(brush, horizontal);
        }

        private void DrawAuxiliaryLines(DrawingContext context, Point mouse)
        {
            if (!AuxiliaryVisible) return;
            using var clip = context.PushClip(new(Bounds.Size));
            if (CapturePreferences.GuideCursor) DrawGuideCross(context, mouse);
            if (Selected.IsEmpty) return;
            var local = Selected.ToLocal(_monitor, Scale);
            var region = new Rect(local.X, local.Y, local.Width, local.Height);
            if (CapturePreferences.GuideMeasurements) DrawMeasurements(context);
            if (CapturePreferences.GuideSelectionCenter) DrawGuideCross(context, region.Center);
            if (CapturePreferences.GuideSelectionBorder)
            {
                DrawGuideCross(context, region.TopLeft);
                DrawGuideCross(context, region.BottomRight);
            }

            if (!CapturePreferences.GuideThirds) return;
            for (var step = 1; step <= 2; step++)
            {
                var x = region.Left + region.Width * step / 3;
                var y = region.Top + region.Height * step / 3;
                context.DrawLine(CursorPen, new(x, region.Top), new(x, region.Bottom));
                context.DrawLine(CursorPen, new(region.Left, y), new(region.Right, y));
            }
        }

        private void DrawGuideCross(DrawingContext context, Point point)
        {
            context.DrawLine(CursorPen, new(point.X, 0), new(point.X, Bounds.Height));
            context.DrawLine(CursorPen, new(0, point.Y), new(Bounds.Width, point.Y));
        }
    }
}
