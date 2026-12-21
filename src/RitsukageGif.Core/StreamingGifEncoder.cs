using ImageMagick;

namespace RitsukageGif.Core
{
    public static class StreamingGifEncoder
    {
        public static Task EncodeAsync(IAsyncEnumerable<RawFrame> frames, string output,
            RecordingOptions options, IProgress<RecordingProgress>? progress, CancellationToken token)
        {
            return Task.Run(async () =>
            {
                await using var stream = File.Create(output);
                using var writer = new GifWriter(stream, options.Width, options.Height, options.Transparent);
                RawFrame? previous = null;
                byte[]? lastEncoded = null;
                var lastBounds = new PixelRect(0, 0, options.Width, options.Height);
                var timing = new GifTiming(options.Fps);
                long duration = 0;
                var count = 0;
                await foreach (var frame in frames.WithCancellation(token))
                {
                    token.ThrowIfCancellationRequested();
                    var delay = timing.Next(frame.DelayMs);
                    count++;
                    if (delay == 0)
                    {
                        frame.Release();
                        progress?.Report(new(RecordingStage.Live, count, count));
                        continue;
                    }

                    var bounds = FrameDelta.Bounds(previous?.Pixels, frame.Pixels, options.Width, options.Height,
                        token);
                    previous?.Release();
                    if (options.Transparent && !bounds.IsEmpty)
                        bounds = new(0, 0, options.Width, options.Height);
                    if (!bounds.IsEmpty)
                    {
                        if (lastEncoded is not null) writer.Add(lastEncoded, lastBounds, duration);
                        duration = 0;
                        var pixels = Crop(frame.Pixels, options.Width, bounds);
                        using var image = new MagickImage(pixels,
                            new PixelReadSettings((uint)bounds.Width, (uint)bounds.Height, StorageType.Char,
                                PixelMapping.BGRA));
                        image.Progress += (_, value) => value.Cancel = token.IsCancellationRequested;
                        image.SetArtifact("dither:diffusion-amount",
                            options.Quality == GifQuality.Balanced ? "35%" : "100%");
                        try
                        {
                            image.Quantize(new QuantizeSettings
                            {
                                Colors = 256,
                                DitherMethod = options.Quality == GifQuality.Fast
                                    ? DitherMethod.No
                                    : DitherMethod.FloydSteinberg,
                            });
                            token.ThrowIfCancellationRequested();
                            lastEncoded = image.ToByteArray(MagickFormat.Gif);
                        }
                        catch (Exception error) when (token.IsCancellationRequested &&
                                                      error is MagickException or ObjectDisposedException)
                        {
                            throw new OperationCanceledException(token);
                        }

                        lastBounds = bounds;
                        token.ThrowIfCancellationRequested();
                    }

                    duration += delay;
                    previous = frame;
                    progress?.Report(new(RecordingStage.Live, count, count));
                }

                if (lastEncoded is null) throw new InvalidOperationException(UiText.Get("NoFrames"));
                token.ThrowIfCancellationRequested();
                writer.Add(lastEncoded, lastBounds, duration);
                progress?.Report(new(RecordingStage.Complete, count, count));
            }, token);
        }

        private static byte[] Crop(byte[] input, int width, PixelRect bounds)
        {
            if (bounds.X == 0 && bounds.Width == width && bounds.Y == 0 &&
                bounds.Height * width * 4 == input.Length) return input;
            var result = GC.AllocateUninitializedArray<byte>(checked(bounds.Width * bounds.Height * 4));
            for (var y = 0; y < bounds.Height; y++)
                input.AsSpan(((y + bounds.Y) * width + bounds.X) * 4, bounds.Width * 4)
                    .CopyTo(result.AsSpan(y * bounds.Width * 4));
            return result;
        }
    }
}
