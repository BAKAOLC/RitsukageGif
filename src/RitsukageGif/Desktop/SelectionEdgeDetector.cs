namespace RitsukageGif.Desktop
{
    /// <summary>Finds coherent axis-aligned boundaries in a bounded area of the frozen screen image.</summary>
    internal sealed class SelectionEdgeDetector
    {
        private readonly int _height;
        private readonly byte[] _pixels;
        private readonly int _width;

        public SelectionEdgeDetector(int width, int height, byte[] pixels)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentNullException.ThrowIfNull(pixels);
            if ((long)width * height * 4 != pixels.LongLength)
                throw new ArgumentException("The image must contain tightly packed BGRA pixels.", nameof(pixels));
            _width = width;
            _height = height;
            _pixels = pixels;
        }

        public int? Find(int primary, int secondary, bool vertical, int radius, int threshold, double scale)
        {
            var length = vertical ? _width : _height;
            var cross = vertical ? _height : _width;
            if (radius <= 0 || primary < 0 || primary > length || secondary < 0 || secondary > cross)
                return null;

            // Both the search radius and supporting line length are logical pixels, independently per monitor.
            scale = double.IsFinite(scale) ? Math.Clamp(scale, 0.5, 8) : 1;
            secondary = Math.Min(secondary, cross - 1);
            var reach = (int)Math.Ceiling(Math.Min(radius, 50) * scale);
            var halfSpan = (int)Math.Ceiling(32 * scale);
            var first = Math.Max(0, secondary - halfSpan);
            var last = Math.Min(cross - 1, secondary + halfSpan);
            var minimumRun = (int)Math.Ceiling(12 * scale);
            if (last - first + 1 < minimumRun) return null;
            var minimumWeakRun = (int)Math.Ceiling(24 * scale);
            var gap = Math.Min(2, (int)Math.Ceiling(scale));
            var step = vertical ? 4 : _width * 4;
            var stride = vertical ? _width * 4 : 4;
            threshold = Math.Clamp(threshold, 1, 765);
            var weak = Math.Max(6, threshold / 9);
            var strong = Math.Max(12, threshold / 3);
            for (var distance = 0; distance <= reach; distance++)
            {
                var lower = primary - distance;
                var upper = primary + distance;
                var left = lower > 0 && lower < length ? Score(lower) : 0;
                var right = distance != 0 && upper < length ? Score(upper) : 0;
                if (left > 0 || right > 0) return left >= right ? lower : upper;
            }

            return null;

            int Score(int p)
            {
                var best = 0;
                var start = first;
                var end = first;
                var support = 0;
                var magnitude = 0;
                var blue = 0;
                var green = 0;
                var red = 0;
                var nearPointer = false;
                // p is the boundary between p-1 and p, including for the exclusive right/bottom edge.
                var b = first * stride + p * step;
                for (var q = first; q <= last; q++, b += stride)
                {
                    var a = b - step;
                    var db = _pixels[b] - _pixels[a];
                    var dg = _pixels[b + 1] - _pixels[a + 1];
                    var dr = _pixels[b + 2] - _pixels[a + 2];
                    var strength = Math.Abs(db) + Math.Abs(dg) + Math.Abs(dr);
                    if (strength < weak) continue;
                    // Suppress the shoulders of a blurred step. The two sides of a one-pixel stroke
                    // have opposite gradients and must remain independently selectable.
                    if ((p > 1 && Dominates(a, strength, db, dg, dr)) ||
                        (p + 1 < length && Dominates(b + step, strength + 1, db, dg, dr))) continue;

                    if (support > 0 && q - end > gap + 1)
                    {
                        AssessSegment();
                        support = magnitude = blue = green = red = 0;
                        nearPointer = false;
                    }

                    if (support == 0) start = q;
                    end = q;
                    support++;
                    magnitude += strength;
                    blue += db;
                    green += dg;
                    red += dr;
                    nearPointer |= Math.Abs(q - secondary) <= reach;
                }

                AssessSegment();
                return best;

                void AssessSegment()
                {
                    if (!nearPointer || support < minimumRun) return;
                    var faint = magnitude < support * strong;
                    if (faint && support < minimumWeakRun) return;
                    if (support * 10 < (end - start + 1) * (faint ? 9 : 8)) return;
                    var coherent = Math.Abs(blue) + Math.Abs(green) + Math.Abs(red);
                    if (coherent * 5 >= magnitude * 4) best = Math.Max(best, coherent);
                }
            }

            bool Dominates(int offset, int minimum, int db, int dg, int dr)
            {
                var previous = offset - step;
                var blue = _pixels[offset] - _pixels[previous];
                var green = _pixels[offset + 1] - _pixels[previous + 1];
                var red = _pixels[offset + 2] - _pixels[previous + 2];
                return Math.Abs(blue) + Math.Abs(green) + Math.Abs(red) >= minimum &&
                       blue * db + green * dg + red * dr > 0;
            }
        }
    }
}
