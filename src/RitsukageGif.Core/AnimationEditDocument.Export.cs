using ImageMagick;

namespace RitsukageGif.Core
{
    // Instances are created by Open/Create in the main partial declaration.
    // ReSharper disable once ClassCannotBeInstantiated
    public sealed partial class AnimationEditDocument
    {
        // ReSharper disable once UnusedMember.Global
        public Task ExportAsync(string path, OutputFormat format, GifQuality quality = GifQuality.Balanced,
            CancellationToken token = default)
        {
            return ExportAsync(path, new MediaProcessOptions
            {
                Format = format switch
                {
                    OutputFormat.Gif => "gif", OutputFormat.WebP => "webp", OutputFormat.APng => "apng",
                    _ => throw new ArgumentOutOfRangeException(nameof(format)),
                },
                Dither = quality != GifQuality.Fast,
                Quality = quality == GifQuality.Fast ? 75 : 95,
                Overwrite = true,
            }, token: token);
        }

        public async Task ExportAsync(string path, MediaProcessOptions options, IProgress<double>? progress = null,
            CancellationToken token = default)
        {
            ThrowIfDisposed();
            ArgumentNullException.ThrowIfNull(options);
            var format = (options.Format ?? Path.GetExtension(path).TrimStart('.')).ToLowerInvariant();
            if (format is not ("gif" or "webp" or "apng") || options.Quality is < 1 or > 100 ||
                options.Colors is < 2 or > 256)
                throw new ArgumentOutOfRangeException(nameof(options));
            Logger.ZLogInformation(
                $"Animation document export started: format={format}, width={Width}, height={Height}, frames={Frames.Count}");
            var destination = Path.GetFullPath(path);
            if (!options.Overwrite && File.Exists(destination)) throw new IOException(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await Task.Run(() => WriteFrames(temporary, format, options, token, progress), token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, destination, options.Overwrite);
                Logger.ZLogInformation($"Animation document export completed: format={format}, frames={Frames.Count}");
            }
            catch (Exception error) when (token.IsCancellationRequested &&
                                          error is MagickException or ObjectDisposedException)
            {
                Logger.ZLogDebug($"Animation document export canceled during native encoding");
                throw new OperationCanceledException(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Logger.ZLogDebug($"Animation document export canceled");
                throw;
            }
            catch (Exception error)
            {
                Logger.ZLogError(error,
                    $"Animation document export failed: exceptionType={error.GetType().Name}, hResult={error.HResult}");
                throw;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        public void ExportFrame(int index, string path, CancellationToken token = default)
        {
            Select([index]);
            var destination = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                token.ThrowIfCancellationRequested();
                File.Copy(Frames[index].Path, temporary);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, destination, true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private void WriteFrames(string path, string format, MediaProcessOptions options, CancellationToken token,
            IProgress<double>? progress)
        {
            using var stream = File.Create(path);
            using var writer = new AnimationFrameWriter(stream, Width, Height, format, options, token, Iterations);
            var completed = 0;
            foreach (var frame in Frames)
            {
                token.ThrowIfCancellationRequested();
                using var image = new MagickImage(frame.Path);
                writer.Add(image, frame.DelayMs);
                progress?.Report(++completed / (double)Frames.Count);
            }

            writer.Complete();
        }
    }
}
