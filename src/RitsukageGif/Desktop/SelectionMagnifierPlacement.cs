using Avalonia;

namespace RitsukageGif.Desktop
{
    internal static class SelectionMagnifierPlacement
    {
        internal static Rect Place(Size viewport, Size size, Point pointer, double scale,
            (Rect Vertical, Rect Horizontal) guides)
        {
            var horizontalGap = Math.Round(10 * scale, MidpointRounding.AwayFromZero) / scale;
            var verticalGap = Math.Round(20 * scale, MidpointRounding.AwayFromZero) / scale;
            var pixel = 1 / scale;
            var x = pointer.X + horizontalGap;
            var y = pointer.Y + verticalGap;
            if (x + size.Width >= viewport.Width - pixel) x = pointer.X - horizontalGap - size.Width;
            if (y + size.Height >= viewport.Height - pixel) y = pointer.Y - verticalGap - size.Height;
            var best = new Rect(Math.Clamp(x, 0, Math.Max(0, viewport.Width - size.Width)),
                Math.Clamp(y, 0, Math.Max(0, viewport.Height - size.Height)), size.Width, size.Height);
            if (guides.Vertical.Height <= 0 && guides.Horizontal.Width <= 0) return best;
            var covered = Coverage(best);
            if (covered <= 0) return best;
            var oppositeX = x > pointer.X ? pointer.X - horizontalGap - size.Width : pointer.X + horizontalGap;
            var oppositeY = y > pointer.Y ? pointer.Y - verticalGap - size.Height : pointer.Y + verticalGap;
            Consider(oppositeX, y);
            Consider(x, oppositeY);
            Consider(oppositeX, oppositeY);
            return best;

            void Consider(double left, double top)
            {
                if (covered <= 0 || left < 0 || top < 0 || left + size.Width > viewport.Width ||
                    top + size.Height > viewport.Height) return;
                var candidate = new Rect(left, top, size.Width, size.Height);
                var overlap = Coverage(candidate);
                if (overlap >= covered) return;
                covered = overlap;
                best = candidate;
            }

            double Coverage(Rect frame)
            {
                var bounds = frame.Inflate(pixel);
                return bounds.Intersect(guides.Vertical).Height + bounds.Intersect(guides.Horizontal).Width;
            }
        }
    }
}
