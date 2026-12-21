namespace RitsukageGif.Core
{
    public static class HdrAnimationEncoder
    {
        public static Task EncodeAsync(IAsyncEnumerable<HdrAnimationFrame> frames, string output, int width, int height,
            CancellationToken token)
        {
            return Task.Run(async () =>
            {
                await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamingPngWriter(stream, width, height, token, hdr: true);
                byte[]? previous = null;
                CaptureAlphaMode? previousAlpha = null;
                var count = 0;
                await foreach (var frame in frames.WithCancellation(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (frame.DelayMs <= 0)
                        throw new ArgumentException(UiText.Get("InvalidFrameBuffer"));
                    var bounds = FrameDelta.Bounds(previousAlpha == frame.AlphaMode ? previous : null,
                        frame.Pixels, width, height, token, 8);
                    writer.Add(frame.Pixels, bounds, frame.DelayMs, frame.AlphaMode);
                    previous = frame.Pixels;
                    previousAlpha = frame.AlphaMode;
                    count++;
                }

                if (count == 0) throw new InvalidOperationException(UiText.Get("NoFrames"));
                writer.Complete();
            }, token);
        }
    }
}
