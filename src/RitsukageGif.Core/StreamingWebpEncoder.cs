using System.Runtime.InteropServices;
using ImageMagick;

namespace RitsukageGif.Core
{
    public static class StreamingWebpEncoder
    {
        public static Task EncodeAsync(IAsyncEnumerable<RawFrame> frames, string output,
            RecordingOptions options, IProgress<RecordingProgress>? progress, CancellationToken token)
        {
            return Task.Run(async () =>
            {
                options.Validate();
                if (options.Width > 16383 || options.Height > 16383)
                    throw new ArgumentException(UiText.Get("RecordingTooLarge"));
                await using var stream = new FileStream(output, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                var writer = new WebpAnimationWriter(stream, options.Width, options.Height);
                RawFrame? previous = null;
                byte[]? encoded = null;
                var lastBounds = default(PixelRect);
                var count = 0;
                var lastBlend = false;
                long duration = 0;
                await foreach (var frame in frames.WithCancellation(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (frame.DelayMs < 0) throw new ArgumentOutOfRangeException(nameof(frames));
                    var bounds = FrameDelta.Bounds(previous?.Pixels, frame.Pixels, options.Width, options.Height,
                        token);
                    if (!bounds.IsEmpty)
                    {
                        if (encoded is not null) writer.Add(encoded, lastBounds, duration, lastBlend);
                        duration = 0;
                        // ANMF stores offsets in units of two pixels.
                        var left = bounds.X & ~1;
                        var top = bounds.Y & ~1;
                        bounds = new(left, top, bounds.Right - left, bounds.Bottom - top);
                        var blend = IsSparseDelta(frame.Pixels, previous?.Pixels, options.Width, bounds, token);
                        var pixels = Crop(frame.Pixels, blend ? previous?.Pixels : null, options.Width, bounds, token);
                        using var image = new MagickImage(pixels,
                            new PixelReadSettings((uint)bounds.Width, (uint)bounds.Height, StorageType.Char,
                                PixelMapping.BGRA));
                        image.Progress += (_, value) => value.Cancel = token.IsCancellationRequested;
                        image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
                        image.Settings.SetDefine(MagickFormat.WebP, "exact", true);
                        image.Settings.SetDefine(MagickFormat.WebP, "method", 3);
                        try
                        {
                            encoded = image.ToByteArray(MagickFormat.WebP);
                        }
                        catch (MagickException) when (token.IsCancellationRequested)
                        {
                            throw new OperationCanceledException(token);
                        }

                        token.ThrowIfCancellationRequested();
                        lastBounds = bounds;
                        lastBlend = blend;
                    }

                    duration += frame.DelayMs;
                    previous?.Release();
                    previous = frame;
                    count++;
                    progress?.Report(new(RecordingStage.Live, count, count));
                }

                token.ThrowIfCancellationRequested();
                if (encoded is null) throw new InvalidOperationException(UiText.Get("NoFrames"));
                writer.Add(encoded, lastBounds, duration, lastBlend);
                writer.Complete();
                progress?.Report(new(RecordingStage.Complete, count, count));
            }, token);
        }

        private static bool IsSparseDelta(byte[] current, byte[]? previous, int width, PixelRect bounds,
            CancellationToken token)
        {
            if (previous is null) return false;
            // Transparent holes skip unchanged pixels. Only opaque replacements can blend exactly.
            var before = MemoryMarshal.Cast<byte, uint>(previous);
            var after = MemoryMarshal.Cast<byte, uint>(current);
            var unchanged = 0;
            var threshold = bounds.Width * bounds.Height / 4;
            for (var y = 0; y < bounds.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var offset = (y + bounds.Y) * width + bounds.X;
                var a = before.Slice(offset, bounds.Width);
                var b = after.Slice(offset, bounds.Width);
                if (a.SequenceEqual(b)) unchanged += b.Length;
                else
                    for (var x = 0; x < b.Length; x++)
                        if (a[x] == b[x]) unchanged++;
                        else if (current[(offset + x) * 4 + 3] != 255) return false;
                if (unchanged + (bounds.Height - y - 1) * bounds.Width < threshold) return false;
            }

            return true;
        }

        private static byte[] Crop(byte[] input, byte[]? previous, int width, PixelRect bounds,
            CancellationToken token)
        {
            if (previous is null && bounds.X == 0 && bounds.Width == width && bounds.Y == 0 &&
                bounds.Height * width * 4 == input.Length) return input;
            var result = GC.AllocateUninitializedArray<byte>(checked(bounds.Width * bounds.Height * 4));
            var before = MemoryMarshal.Cast<byte, uint>(previous);
            var after = MemoryMarshal.Cast<byte, uint>(input);
            var output = MemoryMarshal.Cast<byte, uint>(result.AsSpan());
            for (var y = 0; y < bounds.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var offset = (y + bounds.Y) * width + bounds.X;
                var row = after.Slice(offset, bounds.Width);
                var target = output.Slice(y * bounds.Width, bounds.Width);
                if (previous is null)
                {
                    row.CopyTo(target);
                }
                else
                {
                    var old = before.Slice(offset, bounds.Width);
                    if (row.SequenceEqual(old)) target.Clear();
                    else
                        for (var x = 0; x < row.Length; x++)
                            target[x] = row[x] == old[x] ? 0 : row[x];
                }
            }

            return result;
        }
    }
}
