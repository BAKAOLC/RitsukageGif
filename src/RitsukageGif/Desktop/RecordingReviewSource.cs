using Avalonia;

namespace RitsukageGif.Desktop
{
    internal abstract class RecordingReviewSource : IAsyncDisposable
    {
        internal abstract int Width { get; }

        internal abstract int Height { get; }

        internal abstract double Duration { get; }
        internal virtual double FrameRate => 0;
        internal virtual bool IsHdr => false;
        internal virtual bool HasAudio => false;
        internal virtual int NativeAudioTracks => 0;
        internal virtual IReadOnlyList<RecordingAudioTrack> AudioTracks => [];
        internal virtual int OriginalWidth => Width;
        internal virtual int OriginalHeight => Height;

        public abstract ValueTask DisposeAsync();

        protected PixelSize Scale(PixelSize viewport)
        {
            var factor = Math.Min(1, Math.Min(Math.Max(1, viewport.Width) / (double)OriginalWidth,
                Math.Max(1, viewport.Height) / (double)OriginalHeight));
            return new(Math.Max(1, (int)Math.Round(OriginalWidth * factor)),
                Math.Max(1, (int)Math.Round(OriginalHeight * factor)));
        }

        internal virtual Task SetViewportAsync(PixelSize viewport, CancellationToken token)
        {
            return Task.CompletedTask;
        }

        internal abstract Task<PreviewFrame> FrameAtAsync(double position, CancellationToken token);

        internal static async Task<RecordingReviewSource> OpenAsync(string path, bool video, PixelSize viewport,
            CancellationToken token)
        {
            if (video)
            {
                // The lossless Matroska intermediate stores scRGB half bits and custom audio tags.
                if (!Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                {
                    var native = await Task.Run(() => NativeVideoReader.TryOpen(path), token).ConfigureAwait(false);
                    if (native is not null) return new NativeReviewSource(native, viewport);
                }

                return await RecordingReviewVideoSource.CreateAsync(path, viewport, token).ConfigureAwait(false);
            }

            var info = await new MediaProcessingService().InspectAsync(path, token);

            return new RecordingReviewAnimationSource(path, info.Width, info.Height, info.DurationSeconds,
                PngAnimation.HasHdrPqMetadata(path, token), token);
        }
    }
}
