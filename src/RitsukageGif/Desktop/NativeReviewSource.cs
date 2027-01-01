using System.Buffers;
using Avalonia;

namespace RitsukageGif.Desktop
{
    internal sealed class NativeReviewSource : RecordingReviewSource
    {
        private readonly NativeVideoReader _reader;
        private PixelSize _size;

        internal NativeReviewSource(NativeVideoReader reader, PixelSize viewport)
        {
            _reader = reader;
            _size = Scale(viewport);
        }

        internal override int Width => _size.Width;
        internal override int Height => _size.Height;
        internal override double Duration => _reader.Duration;
        internal override double FrameRate => _reader.FrameRate;
        internal override int OriginalWidth => _reader.Width;
        internal override int OriginalHeight => _reader.Height;
        internal override bool IsHdr => _reader.IsHdr;
        internal override bool HasAudio => NativeAudioTracks > 0;
        internal override int NativeAudioTracks => _reader.AudioTracks;

        public override ValueTask DisposeAsync()
        {
            return new(Task.Run(_reader.Dispose));
        }

        internal override Task SetViewportAsync(PixelSize viewport, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _size = Scale(viewport);
            return Task.CompletedTask;
        }

        internal override Task<PreviewFrame> FrameAtAsync(double position, CancellationToken token)
        {
            var size = _size;
            return Task.Run(() => ReadFrame(position, size, token), token);
        }

        private PreviewFrame ReadFrame(double position, PixelSize size, CancellationToken token)
        {
            var count = checked(size.Width * size.Height);
            var pixels = ArrayPool<byte>.Shared.Rent(checked(count * 4));
            byte[]? linear = null;
            try
            {
                if (IsHdr) linear = ArrayPool<byte>.Shared.Rent(checked(count * 8));
                _reader.ReadFrame(position, size.Width, size.Height, pixels, linear, token);
                return new(pixels, size.Width, size.Height, 0, linear);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(pixels);
                if (linear is not null) ArrayPool<byte>.Shared.Return(linear);
                throw;
            }
        }
    }
}
