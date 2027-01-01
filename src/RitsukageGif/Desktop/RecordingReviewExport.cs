using System.Globalization;
using System.Runtime.CompilerServices;
using ImageMagick;

namespace RitsukageGif.Desktop
{
    internal static class RecordingReviewExport
    {
        internal static async Task<IReadOnlyList<string>> WriteAsync(RecordingReviewDocument document, string output,
            RecordingReviewExportOptions options, CancellationToken token, IProgress<double>? progress = null)
        {
            Validate(document, options);
            token.ThrowIfCancellationRequested();
            progress?.Report(0);
            var outputs = GetOutputPaths(document, output, options.Format);
            var directory = Path.GetDirectoryName(outputs[0])!;
            Directory.CreateDirectory(directory);
            var workspace = Path.Combine(directory, ".recording-review-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
            var cleanup = true;
            try
            {
                using var trace = RecordingInputTraceDocument.TryOpenForMedia(document.Paths[0]);
                var staged = new List<string>(outputs.Count);
                for (var index = 0; index < outputs.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var pathProgress =
                        new RecordingReviewProgressSlice(progress, .99 * index / outputs.Count, .99 / outputs.Count);
                    var hdrOutput = document.Colors == OutputColorMode.Hdr ||
                                    (document.Colors == OutputColorMode.Both && index == 1);
                    var sourceIndex = document.Colors == OutputColorMode.Both ? index : 0;
                    await using var source = await RecordingReviewSource.OpenAsync(document.Paths[sourceIndex],
                        document.Video,
                        new(int.MaxValue, int.MaxValue), token).ConfigureAwait(false);
                    if (hdrOutput && !source.IsHdr)
                        throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable"));
                    var animationHdr = hdrOutput && options.Format != "mp4";
                    var temporary = Path.Combine(workspace,
                        "output-" + index + (animationHdr ? ".png" : "." + options.Format));
                    if (animationHdr)
                    {
                        await HdrAnimationEncoder.EncodeAsync(
                            RenderHdrFramesAsync(source, trace, document, options, token, pathProgress),
                            temporary, source.Width, source.Height, token).ConfigureAwait(false);
                    }
                    else if (options.Format == "mp4")
                    {
                        var input = document.Paths[sourceIndex];
                        using var writer = !source.HasAudio || source.NativeAudioTracks > 0
                            ? NativeVideoWriter.TryCreate(temporary, source.Width, source.Height,
                                document.FramesPerSecond, options.EncodingQuality, hdrOutput, source.HasAudio ? 1 : 0)
                            : null;
                        if (writer is not null)
                            await EncodeNativeVideoAsync(input, source, trace, document, options, writer,
                                hdrOutput, token, pathProgress).ConfigureAwait(false);
                        else
                            await EncodeVideoAsync(input, source, trace, document, options, temporary,
                                hdrOutput, token, pathProgress).ConfigureAwait(false);
                    }
                    else
                    {
                        await EncodeAnimationAsync(source, trace, document, options, temporary, token, pathProgress)
                            .ConfigureAwait(false);
                    }

                    staged.Add(temporary);
                    pathProgress.Report(1);
                }

                token.ThrowIfCancellationRequested();
                Publish(staged, outputs, workspace, options.Overwrite, token, ref cleanup);
                progress?.Report(1);
                return outputs;
            }
            finally
            {
                if (cleanup && Directory.Exists(workspace)) Directory.Delete(workspace, true);
            }
        }

        internal static IReadOnlyList<string> GetOutputPaths(RecordingReviewDocument document, string output,
            string format)
        {
            output = Path.GetFullPath(output);
            var hdr = Path.Combine(Path.GetDirectoryName(output)!,
                Path.GetFileNameWithoutExtension(output) + ".hdr" + (format == "mp4" ? ".mp4" : ".png"));
            return document.Colors switch
            {
                OutputColorMode.Sdr => [output],
                OutputColorMode.Hdr => [output],
                OutputColorMode.Both => [output, hdr],
                _ => throw new ArgumentOutOfRangeException(nameof(document)),
            };
        }

        private static async Task EncodeNativeVideoAsync(string input, RecordingReviewSource source,
            RecordingInputTraceDocument? trace, RecordingReviewDocument document, RecordingReviewExportOptions options,
            NativeVideoWriter writer, bool hdr, CancellationToken token, IProgress<double> progress)
        {
            const int sampleRate = 48000;
            var fps = document.FramesPerSecond;
            using var audio = source.HasAudio
                ? new NativeReviewAudio(input, options.Start, options.End, options.Speed, source.NativeAudioTracks,
                    options.AudioMix)
                : null;
            var samples = audio is null ? [] : new float[(sampleRate + fps - 1) / fps * 2];
            long index = 0;
            long written = 0;
            await foreach (var (frame, _) in RenderSamplesAsync(source, trace, document, options, token,
                               progress).ConfigureAwait(false))
            {
                var pixels = hdr
                    ? (frame.HdrPixels ?? throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable")))
                    .AsMemory(0, checked(frame.Width * frame.Height * 8))
                    : StraightPixels(frame, token);
                writer.WriteVideo(pixels.Span, index++);
                if (audio is null) continue;
                var target = index * sampleRate / fps;
                var block = samples.AsSpan(0, checked((int)(target - written) * 2));
                var read = 0;
                while (read < block.Length)
                {
                    token.ThrowIfCancellationRequested();
                    var count = audio.Read(block[read..]);
                    if (count == 0)
                    {
                        block[read..].Clear();
                        break;
                    }

                    read += count;
                }

                writer.WriteAudio(0, block, block.Length / 2);
                written = target;
            }

            token.ThrowIfCancellationRequested();
            writer.Finish();
        }

        private static async Task EncodeAnimationAsync(RecordingReviewSource source, RecordingInputTraceDocument? trace,
            RecordingReviewDocument document, RecordingReviewExportOptions options, string output,
            CancellationToken token, IProgress<double> progress)
        {
            await using var stream = File.Create(output);
            using var writer = new AnimationFrameWriter(stream, source.Width, source.Height, options.Format,
                new()
                {
                    Quality = options.EncodingQuality, Colors = options.Colors, Dither = options.Dither,
                    Lossless = false,
                },
                token);
            PreviewFrame? previous = null;
            var duration = 0;
            try
            {
                await foreach (var (frame, delay) in RenderSamplesAsync(source, trace, document, options, token,
                                   progress).ConfigureAwait(false))
                {
                    if (previous is not null && previous.Pixels.AsSpan(0, checked(frame.Width * frame.Height * 4))
                            .SequenceEqual(frame.Pixels.AsSpan(0, checked(frame.Width * frame.Height * 4))))
                    {
                        duration = checked(duration + delay);
                        continue;
                    }

                    if (previous is not null) Write(previous);
                    previous?.Dispose();
                    previous = frame.Retain();
                    duration = delay;
                }

                if (previous is not null) Write(previous);
                writer.Complete();
            }
            catch (MagickException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            finally
            {
                previous?.Dispose();
            }

            return;

            void Write(PreviewFrame frame)
            {
                using var image = new MagickImage();
                ReadPixels(image, frame, token);
                writer.Add(image, duration);
            }
        }

        private static async IAsyncEnumerable<HdrAnimationFrame> RenderHdrFramesAsync(RecordingReviewSource source,
            RecordingInputTraceDocument? trace, RecordingReviewDocument document, RecordingReviewExportOptions options,
            [EnumeratorCancellation] CancellationToken token, IProgress<double>? progress)
        {
            await foreach (var (frame, delay) in RenderSamplesAsync(source, trace, document, options, token, progress)
                               .ConfigureAwait(false))
            {
                if (frame.HdrPixels is not { } linear)
                    throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable"));
                yield return new([.. linear.AsSpan(0, checked(frame.Width * frame.Height * 8))], delay,
                    frame.HdrAlphaMode);
            }
        }

        private static async IAsyncEnumerable<(PreviewFrame Frame, int Delay)> RenderSamplesAsync(
            RecordingReviewSource source,
            RecordingInputTraceDocument? trace, RecordingReviewDocument document, RecordingReviewExportOptions options,
            [EnumeratorCancellation] CancellationToken token, IProgress<double>? progress)
        {
            var range = RecordingReviewSampling.Range(document, options.Start, options.End);
            var fps = options.Format == "gif" ? Math.Min(document.FramesPerSecond, 50) : document.FramesPerSecond;
            var count = FrameCount(options, fps);
            var quantum = options.Format == "gif" ? 100 : 1000;
            var multiplier = options.Format == "gif" ? 10 : 1;
            var written = 0L;
            var step = options is { Format: "gif", Quality: RecordingReviewQuality.Economy } ? 2 : 1;
            for (var index = 0L; index < count; index += step)
            {
                token.ThrowIfCancellationRequested();
                var sourceIndex = range.Start + (count == 1
                    ? 0
                    : (long)Math.Floor((range.End - range.Start) * (double)index / (count - 1) + .5));
                var position = sourceIndex / (double)document.FramesPerSecond;
                PreviewFrame frame;
                using (var original = await source.FrameAtAsync(position, token).ConfigureAwait(false))
                    frame = RecordingEffectsComposition.Render(original, TimeSpan.FromSeconds(position), trace,
                        options.InputEffects, sourceIndex, range, options.Speed, source.OriginalWidth,
                        options.ProgressEffects, document.FramesPerSecond, token);

                using (frame)
                {
                    var next = Math.Min(index + step, count);
                    var target = (long)Math.Floor(next * (double)quantum / fps + .5) * multiplier;
                    yield return (frame, checked((int)(target - written)));
                    written = target;
                    progress?.Report(next / (double)count);
                }
            }
        }

        private static long FrameCount(RecordingReviewExportOptions options, int fps)
        {
            var start = (long)(options.Start * 1000);
            var end = (long)(options.End * 1000);
            return Math.Max(1, (long)((end - start) / options.Speed * fps / 1000));
        }

        private static ReadOnlyMemory<byte> StraightPixels(PreviewFrame frame, CancellationToken token)
        {
            var pixels = frame.Pixels.AsMemory(0, checked(frame.Width * frame.Height * 4));
            for (var index = 3; index < pixels.Length; index += 4)
            {
                if (pixels.Span[index] == 255) continue;
                var captured = new CapturedFrame(frame.Width, frame.Height, frame.Width * 4,
                    CapturePixelFormat.Bgra8Srgb, pixels,
                    new(false), CaptureAlphaMode.Premultiplied, 0, []);
                return CapturedFramePixels.ToStraightBgra(captured, token);
            }

            return pixels;
        }

        private static void ReadPixels(MagickImage image, PreviewFrame frame, CancellationToken token)
        {
            image.ReadPixels(StraightPixels(frame, token).Span,
                new PixelReadSettings((uint)frame.Width, (uint)frame.Height, StorageType.Char, PixelMapping.BGRA));
            image.ColorSpace = ColorSpace.sRGB;
            image.SetProfile(ColorProfiles.SRGB);
        }

        private static async Task EncodeVideoAsync(string input, RecordingReviewSource source,
            RecordingInputTraceDocument? trace, RecordingReviewDocument document, RecordingReviewExportOptions options,
            string output, bool hdr, CancellationToken token, IProgress<double> progress)
        {
            var executable = FfmpegEncoder.FindExecutable() ??
                             throw new IOException(UiText.Get("VideoEncoderUnavailable"));
            if (hdr && !(await VideoRecordingCapabilities.ProbeExternalAsync(executable, token)
                    .ConfigureAwait(false)).Mp4Hdr)
                throw new NotSupportedException(UiText.Get("VideoHdrOutputUnavailable"));
            var framesPerSecond = document.FramesPerSecond;
            var count = FrameCount(options, framesPerSecond);
            var mix = options.AudioMix;
            if (mix.Count == 0 && source.HasAudio)
                mix = source.NativeAudioTracks > 0
                    ?
                    [
                        .. Enumerable.Range(1, source.NativeAudioTracks).Select(index =>
                            new RecordingAudioTrackMix(index, false, 1)),
                    ]
                    : [.. source.AudioTracks.Select(track => new RecordingAudioTrackMix(track.StreamIndex, false, 1))];
            var hasAudio = mix.Count > 0;
            List<string> arguments =
            [
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-nostats",
                "-f", hdr ? "image2pipe" : "rawvideo",
            ];
            if (hdr) arguments.AddRange(["-vcodec", "png"]);
            else arguments.AddRange(["-pixel_format", "bgra", "-video_size", $"{source.Width}x{source.Height}"]);
            arguments.AddRange(["-framerate", framesPerSecond.ToString(CultureInfo.InvariantCulture), "-i", "pipe:0"]);
            if (hasAudio)
            {
                var start = (long)(options.Start * 1000) / 1000d;
                var end = (long)(options.End * 1000) / 1000d;
                arguments.AddRange(["-ss", Number(start), "-t", Number(end - start), "-i", input]);
            }

            var format = hdr ? "yuv420p10le" : "yuv420p";
            var matrix = hdr ? "bt2020" : "bt709";
            var primaries = hdr ? "bt2020" : "bt709";
            var transfer = hdr ? "smpte2084" : "iec61966-2-1";
            var colorSpace = hdr ? "bt2020nc" : "bt709";
            arguments.AddRange([
                "-map", "0:v:0", "-vf",
                $"pad=ceil(iw/2)*2:ceil(ih/2)*2,scale=in_range=full:out_range=limited:out_color_matrix={matrix},format={format},setparams=range=limited:color_primaries={primaries}:color_trc={transfer}:colorspace={colorSpace}",
                "-c:v", hdr ? "libx265" : "libx264", "-preset", "veryfast", "-tune", "zerolatency", "-crf",
                options.VideoCrf.ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", format, "-color_range", "tv", "-color_primaries", primaries,
                "-color_trc", transfer, "-colorspace", colorSpace, "-movflags", "+faststart",
            ]);
            if (hdr)
                arguments.AddRange([
                    "-profile:v", "main10", "-tag:v", "hvc1", "-x265-params",
                    "hdr10=1:repeat-headers=1:log-level=error",
                ]);
            else arguments.AddRange(["-refs", "1", "-rc-lookahead", "0"]);
            if (hasAudio)
            {
                var filters = new List<string>();
                var remaining = options.Speed;
                while (remaining < .5)
                {
                    filters.Add("atempo=0.5");
                    remaining *= 2;
                }

                while (remaining > 2)
                {
                    filters.Add("atempo=2");
                    remaining /= 2;
                }

                if (!remaining.Equals(1d)) filters.Add("atempo=" + Number(remaining));
                filters.Add("apad");
                var tracks = mix.Select((track, index) =>
                    $"[1:{track.StreamIndex}]aresample=async=1:first_pts=0,volume={Number(track.Muted ? 0 : track.Gain)}[a{index}]");
                var labels = string.Concat(mix.Select((_, index) => $"[a{index}]"));
                var graph = string.Join(';', tracks) + ";" + labels +
                            $"amix=inputs={mix.Count}:normalize=0:duration=longest," + string.Join(',', filters) +
                            "[mix]";
                arguments.AddRange(["-filter_complex", graph, "-map", "[mix]", "-c:a", "aac", "-b:a", "192k"]);
            }
            else
            {
                arguments.Add("-an");
            }

            arguments.AddRange([
                "-r", framesPerSecond.ToString(CultureInfo.InvariantCulture), "-fps_mode", "cfr",
                "-frames:v", count.ToString(CultureInfo.InvariantCulture),
                "-t", Number(count / (double)framesPerSecond), "-f", "mp4", output,
            ]);
            await RecordingReviewProcess.RunAsync(executable, arguments, async stream =>
            {
                await foreach (var (frame, _) in RenderSamplesAsync(source, trace, document, options, token, progress)
                                   .ConfigureAwait(false))
                {
                    if (!hdr)
                    {
                        await stream.WriteAsync(StraightPixels(frame, token), token).ConfigureAwait(false);
                        continue;
                    }

                    if (frame.HdrPixels is not { } linear)
                        throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable"));
                    var captured = new CapturedFrame(frame.Width, frame.Height, frame.Width * 8,
                        CapturePixelFormat.Rgba16FloatScRgb,
                        linear.AsMemory(0, checked(frame.Width * frame.Height * 8)),
                        new(true, frame.HdrReferenceWhiteLevel * FrameColorInfo.ScRgbReferenceWhiteNits),
                        frame.HdrAlphaMode, 0, []);
                    var png = await HdrImageService.EncodePngAsync(captured, token).ConfigureAwait(false);
                    await stream.WriteAsync(png, token).ConfigureAwait(false);
                }
            }, token).ConfigureAwait(false);
        }

        private static void Publish(List<string> staged, IReadOnlyList<string> outputs, string workspace,
            bool overwrite,
            CancellationToken token, ref bool cleanup)
        {
            var backups = new string?[outputs.Count];
            var published = 0;
            try
            {
                for (var index = 0; index < outputs.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (!overwrite || !File.Exists(outputs[index])) continue;
                    backups[index] = Path.Combine(workspace, "backup-" + index);
                    File.Copy(outputs[index], backups[index]!);
                }

                for (var index = 0; index < outputs.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    File.Move(staged[index], outputs[index], overwrite);
                    published++;
                }

                token.ThrowIfCancellationRequested();
            }
            catch (Exception failure)
            {
                var failures = new List<Exception>();
                for (var index = published - 1; index >= 0; index--)
                    try
                    {
                        if (backups[index] is { } backup) File.Move(backup, outputs[index], true);
                        else File.Delete(outputs[index]);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(error);
                    }

                if (failures.Count > 0)
                {
                    cleanup = false;
                    throw new AggregateException("Recording output rollback failed; backups remain in " + workspace,
                        [failure, .. failures]);
                }

                throw;
            }
        }

        private static void Validate(RecordingReviewDocument document, RecordingReviewExportOptions options)
        {
            if (document.RecordedDuration.TotalMilliseconds < 1 || document.AcceptedCaptures < 1 ||
                document.FramesPerSecond is < 1 or > 100)
                throw new ArgumentOutOfRangeException(nameof(document));
            if (options.Format is not ("gif" or "webp" or "mp4") || !Enum.IsDefined(options.Quality) ||
                !double.IsFinite(options.Start) || !double.IsFinite(options.End) || options.Start < 0 ||
                options.End <= options.Start || options.End > document.RecordedDuration.TotalSeconds ||
                !double.IsFinite(options.Speed) || options.Speed <= 0 ||
                options.AudioMix.Any(track =>
                    track.StreamIndex < 0 || !double.IsFinite(track.Gain) || track.Gain is < 0 or > 5))
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        private static string Number(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
