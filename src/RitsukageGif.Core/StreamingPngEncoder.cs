namespace RitsukageGif.Core
{
    public static class StreamingPngEncoder
    {
        public static Task EncodeAsync(IAsyncEnumerable<RawFrame> frames, string output, RecordingOptions options,
            IProgress<RecordingProgress>? progress, CancellationToken token)
        {
            options.Validate();
            return Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                await using var stream = File.Create(output);
                using var writer = new StreamingPngWriter(stream, options.Width, options.Height, token);
                RawFrame? previous = null;
                var count = 0;
                await foreach (var frame in frames.WithCancellation(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (frame.DelayMs <= 0)
                        throw new ArgumentException(UiText.Get("InvalidFrameBuffer"));
                    var bounds = FrameDelta.Bounds(previous?.Pixels, frame.Pixels, options.Width, options.Height,
                        token);
                    previous?.Release();
                    writer.Add(frame.Pixels, bounds, frame.DelayMs);
                    previous = frame;
                    count++;
                    progress?.Report(new(RecordingStage.Live, count, count));
                }

                if (count == 0) throw new InvalidOperationException(UiText.Get("NoFrames"));
                token.ThrowIfCancellationRequested();
                writer.Complete();
                progress?.Report(new(RecordingStage.Complete, count, count));
            }, token);
        }
    }
}
