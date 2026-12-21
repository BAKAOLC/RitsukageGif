namespace RitsukageGif.Core
{
    internal static class FrameDelta
    {
        internal static PixelRect Bounds(byte[]? previous, byte[] current, int width, int height,
            CancellationToken token, int bytesPerPixel = 4)
        {
            var stride = checked(width * bytesPerPixel);
            if (current.Length != checked(stride * height))
                throw new ArgumentException(UiText.Get("InvalidFrameBuffer"));
            if (previous is null) return new(0, 0, width, height);

            var top = 0;
            while (top < height && EqualRow(top)) top++;
            if (top == height) return default;
            var bottom = height - 1;
            while (bottom > top && EqualRow(bottom)) bottom--;

            // Only pixels outside the rectangle found so far can expand it.
            var left = stride;
            var right = 0;
            for (var y = top; y <= bottom && (left != 0 || right != stride); y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                var before = previous.AsSpan(y * stride, stride);
                var after = current.AsSpan(y * stride, stride);
                left = before[..left].CommonPrefixLength(after[..left]) & -bytesPerPixel;
                if (right == stride || before[right..].SequenceEqual(after[right..])) continue;
                var end = stride;
                while (before[end - 1] == after[end - 1]) end--;
                right = (end + bytesPerPixel - 1) & -bytesPerPixel;
            }

            return new(left / bytesPerPixel, top, (right - left) / bytesPerPixel, bottom - top + 1);

            bool EqualRow(int row)
            {
                if ((row & 31) == 0) token.ThrowIfCancellationRequested();
                var offset = row * stride;
                return previous.AsSpan(offset, stride).SequenceEqual(current.AsSpan(offset, stride));
            }
        }
    }
}
