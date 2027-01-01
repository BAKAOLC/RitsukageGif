using System.Buffers;
using Avalonia;

namespace RitsukageGif.Desktop
{
    internal sealed class RecordingReviewVideoSource : RecordingReviewSource
    {
        private readonly FfmpegFileInfo _info;
        private FfmpegFileSource _source;

        private RecordingReviewVideoSource(FfmpegFileInfo info, PixelSize viewport)
        {
            _info = info;
            var size = Scale(viewport);
            _source = FfmpegFileSource.Create(info, size.Width, size.Height);
            AudioTracks = [.. info.AudioTracks.Select(track => new RecordingAudioTrack(track.StreamIndex, track.Kind))];
        }

        internal override int Width => _source.Width;
        internal override int Height => _source.Height;
        internal override double Duration => _info.Duration;
        internal override double FrameRate => 1 / _info.FrameDuration;
        internal override bool IsHdr => _source.IsHdrSource;
        internal override bool HasAudio => AudioTracks.Count > 0;
        internal override IReadOnlyList<RecordingAudioTrack> AudioTracks { get; }
        internal override int OriginalWidth => _info.Width;
        internal override int OriginalHeight => _info.Height;

        internal static async Task<RecordingReviewVideoSource> CreateAsync(string path, PixelSize viewport,
            CancellationToken token)
        {
            var info = await FfmpegFileSource.ProbeAsync(path, token).ConfigureAwait(false);
            return new(info, viewport);
        }

        internal override async Task SetViewportAsync(PixelSize viewport, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var size = Scale(viewport);
            if (_source.Width == size.Width && _source.Height == size.Height) return;
            var previous = _source;
            _source = FfmpegFileSource.Create(_info, size.Width, size.Height);
            await Task.Run(previous.Dispose, CancellationToken.None).ConfigureAwait(false);
        }

        internal override async Task<PreviewFrame> FrameAtAsync(double position, CancellationToken token)
        {
            var (sdr, hdrFrame, _) = await _source.FrameAtPlanesAsync(position, false, true, token)
                                     ?? throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
            var length = checked(sdr.Width * sdr.Height * 4);
            var pixels = ArrayPool<byte>.Shared.Rent(length);
            byte[]? hdrPixels = null;
            try
            {
                for (var row = 0; row < sdr.Height; row++)
                {
                    token.ThrowIfCancellationRequested();
                    sdr.Pixels.Span.Slice(row * sdr.Stride, sdr.Width * 4)
                        .CopyTo(pixels.AsSpan(row * sdr.Width * 4));
                }

                if (hdrFrame is not null)
                {
                    hdrPixels = ArrayPool<byte>.Shared.Rent(checked(hdrFrame.Width * hdrFrame.Height * 8));
                    for (var row = 0; row < hdrFrame.Height; row++)
                    {
                        token.ThrowIfCancellationRequested();
                        hdrFrame.Pixels.Span.Slice(row * hdrFrame.Stride, hdrFrame.Width * 8)
                            .CopyTo(hdrPixels.AsSpan(row * hdrFrame.Width * 8));
                    }
                }

                return new(pixels, sdr.Width, sdr.Height, 0, hdrPixels,
                    (hdrFrame?.ColorInfo.SdrWhiteNits ?? FrameColorInfo.ScRgbReferenceWhiteNits) /
                    FrameColorInfo.ScRgbReferenceWhiteNits, hdrFrame?.AlphaMode ?? CaptureAlphaMode.Opaque);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(pixels);
                if (hdrPixels is not null) ArrayPool<byte>.Shared.Return(hdrPixels);
                throw;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await Task.Run(_source.Dispose).ConfigureAwait(false);
        }
    }
}
