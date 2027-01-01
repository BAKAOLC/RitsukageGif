using ImageMagick;

namespace RitsukageGif.Core
{
    public sealed class AnimationFrameWriter : IDisposable
    {
        private readonly PixelRect _bounds;
        private readonly GifWriter? _gif;
        private readonly MediaProcessOptions _options;
        private readonly StreamingPngWriter? _png;
        private readonly CancellationToken _token;
        private readonly WebpAnimationWriter? _webp;
        private long _elapsedMs;
        private long _writtenCentiseconds;

        public AnimationFrameWriter(Stream stream, int width, int height, string format, MediaProcessOptions options,
            CancellationToken token, uint iterations = 0)
        {
            _bounds = new(0, 0, width, height);
            _options = options;
            _token = token;
            switch (format)
            {
                case "gif":
                    _gif = new(stream, width, height, true, iterations);
                    break;
                case "webp":
                    if (width > 16383 || height > 16383) throw new ArgumentException(UiText.Get("RecordingTooLarge"));
                    _webp = new(stream, width, height, iterations);
                    break;
                case "apng":
                    _png = new(stream, width, height, token, iterations);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(format));
            }
        }

        public void Dispose()
        {
            _gif?.Dispose();
            _png?.Dispose();
        }

        public void Add(MagickImage image, int delayMs)
        {
            _token.ThrowIfCancellationRequested();
            image.Progress += (_, progress) => progress.Cancel = _token.IsCancellationRequested;
            if (_gif is not null)
            {
                image.Quantize(new QuantizeSettings
                {
                    Colors = (uint)_options.Colors,
                    DitherMethod = _options.Dither ? DitherMethod.FloydSteinberg : DitherMethod.No,
                });
                _elapsedMs += delayMs;
                // GIF stores hundredths of a second. Round the cumulative time to avoid drift.
                var delay = checked((int)Math.Max(1, (_elapsedMs + 5) / 10 - _writtenCentiseconds));
                _writtenCentiseconds += delay;
                _gif.Add(image.ToByteArray(MagickFormat.Gif), _bounds, delay);
            }
            else if (_png is not null)
            {
                using var pixels = image.GetPixels();
                _png.Add(pixels.ToByteArray(PixelMapping.BGRA)!, _bounds, delayMs);
            }
            else
            {
                image.Quality = (uint)_options.Quality;
                image.Settings.SetDefine(MagickFormat.WebP, "lossless", _options.Lossless);
                image.Settings.SetDefine(MagickFormat.WebP, "exact", true);
                image.Settings.SetDefine(MagickFormat.WebP, "method", 3);
                _webp!.Add(image.ToByteArray(MagickFormat.WebP), _bounds, delayMs);
            }
        }

        public void Complete()
        {
            _webp?.Complete();
            _png?.Complete();
        }
    }
}
