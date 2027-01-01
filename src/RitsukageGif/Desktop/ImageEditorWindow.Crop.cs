namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private static CapturedFrame? CropHdr(CapturedFrame? source, PixelRect region, CancellationToken token)
        {
            if (source is null) return null;
            var bytes = source.PixelFormat switch
            {
                CapturePixelFormat.Bgra8Srgb => 4,
                CapturePixelFormat.Rgba16FloatScRgb => 8,
                _ => throw new ArgumentException(UiText.Get("InvalidFrameBuffer"), nameof(source)),
            };
            var stride = checked(region.Width * bytes);
            var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * region.Height));
            for (var row = 0; row < region.Height; row++)
            {
                token.ThrowIfCancellationRequested();
                var start = checked((row + region.Y) * source.Stride + region.X * bytes);
                source.Pixels.Span.Slice(start, stride).CopyTo(pixels.AsSpan(row * stride));
            }

            var regions = new List<FrameColorRegion>();
            foreach (var color in source.ColorRegions)
            {
                var clipped = color.Region.Intersect(region);
                if (!clipped.IsEmpty)
                    regions.Add(color with
                    {
                        Region = clipped with { X = clipped.X - region.X, Y = clipped.Y - region.Y },
                    });
            }

            return source with
            {
                Width = region.Width, Height = region.Height, Stride = stride, Pixels = pixels,
                ColorRegions = regions,
            };
        }
    }
}
