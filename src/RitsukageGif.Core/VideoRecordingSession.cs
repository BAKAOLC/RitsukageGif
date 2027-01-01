using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RitsukageGif.Core
{
    public sealed class VideoRecordingSession(
        Func<RecordingOptions, IFrameSource> sourceFactory,
        Func<IReadOnlyList<IAudioCaptureSource>>? audioFactory = null)
    {
        private static readonly ILogger Logger = LogHub.GetLogger("Core.Video");

        public async Task<bool> RunAsync(VideoRecordingOptions options, string outputPath,
            IProgress<RecordingProgress>? progress, CancellationToken stop, CancellationToken cancel,
            RecordingControl? control = null)
        {
            options.Validate();
            ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
            var nativeReview = options.Profile == VideoRecordingProfile.ReviewIntermediate &&
                               Path.GetExtension(outputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
            if (options.AudioInputs.Count == 0 &&
                (options.Profile == VideoRecordingProfile.Standard || nativeReview) &&
                NativeVideoWriter.CanRecord(options.Container, options.ColorMode, false))
                try
                {
                    return await RunNativeAsync(options, outputPath, progress, control, stop, cancel);
                }
                catch (NativeVideoUnavailableException)
                {
                    // The device can reject a particular configuration even if the codecs are present.
                }

            if (nativeReview) throw new NotSupportedException(UiText.Get("VideoEncoderUnavailable"));
            return await RunFfmpegAsync(options, outputPath, progress, stop, cancel, control);
        }

        private async Task<bool> RunFfmpegAsync(VideoRecordingOptions options, string outputPath,
            IProgress<RecordingProgress>? progress, CancellationToken stop, CancellationToken cancel,
            RecordingControl? control = null)
        {
            control ??= new();
            control.SetCanPause(options.AudioInputs.Count == 0);
            await using var timelineStop = stop.Register(control.RecordStop);
            Logger.ZLogInformation(
                $"Video recording started: container={options.Container.ToString()}, colorMode={options.ColorMode.ToString()}, width={options.Capture.Width}, height={options.Capture.Height}, fps={options.Capture.Fps}, configuredAudioInputs={options.AudioInputs.Count}");
            if (options.Profile == VideoRecordingProfile.ReviewIntermediate &&
                !Path.GetExtension(outputPath).Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Review intermediates require a Matroska .mkv path.", nameof(outputPath));
            cancel.ThrowIfCancellationRequested();
            if (stop.IsCancellationRequested) return false;
            var executable = FfmpegEncoder.FindExecutable()
                             ?? throw new FfmpegDependencyException(UiText.Get("FfmpegMissing"));
            if (options.Profile == VideoRecordingProfile.Standard && options.ColorMode != OutputColorMode.Sdr)
            {
                var capabilities = await VideoRecordingCapabilities.ProbeExternalAsync(executable, cancel);
                if (!(options.Container == VideoContainer.Mp4 ? capabilities.Mp4Hdr : capabilities.WebMHdr))
                    throw new NotSupportedException(UiText.Get("VideoHdrOutputUnavailable"));
            }

            var destinations = options.GetOutputPaths(outputPath);
            var destination = destinations[0];
            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            var staging = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".recording");
            var hdrStaging = options.ColorMode == OutputColorMode.Both ? staging + ".hdr" : null;
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            using var captureStop = CancellationTokenSource.CreateLinkedTokenSource(stop, abort.Token);
            using var audioStop = CancellationTokenSource.CreateLinkedTokenSource(abort.Token);
            var audioSources = audioFactory?.Invoke() ?? [];
            var pipes = new List<VideoAudioPipe>();
            var audioTasks = new List<Task>();
            using var process = new Process();
            Task<string>? errors = null;
            Task<RecordingProgress>? pump = null;
            Task? audioObserver = null;
            IFrameSource? source = null;
            var started = false;
            try
            {
                if (audioSources.Count + options.AudioInputs.Count > 8)
                    throw new ArgumentOutOfRangeException(nameof(options));
                foreach (var audioSource in audioSources) pipes.Add(new(audioSource));

                var frameBytes = checked(options.Capture.Width * options.Capture.Height *
                                         options.ColorMode switch
                                         {
                                             OutputColorMode.Sdr => 4,
                                             OutputColorMode.Hdr => options.Profile ==
                                                                    VideoRecordingProfile.ReviewIntermediate
                                                 ? 8
                                                 : 6,
                                             OutputColorMode.Both => options.Profile ==
                                                                     VideoRecordingProfile.ReviewIntermediate
                                                 ? 16
                                                 : 12,
                                             _ => throw new ArgumentOutOfRangeException(nameof(options)),
                                         });

                var (frameSource, first) = await CaptureFirstAsync<byte[]>(options, control, CaptureFrame,
                    captureStop.Token);
                source = frameSource;
                Logger.ZLogInformation(
                    $"Video capture produced its first frame: bytes={first.Pixels.Length}, liveAudioSources={audioSources.Count}");
                process.StartInfo = BuildStartInfo(executable, options, pipes, staging, hdrStaging,
                    source as HdrVideoFrameSource);
                cancel.ThrowIfCancellationRequested();
                var clock = new RecordingClock(control);
                control.BindTimeline(clock.RawStartedAt, clock.Origin);
                process.Start();
                started = true;
                Logger.ZLogDebug($"Video encoder process started: processId={process.Id}");
                errors = ReadErrorsAsync(process.StandardError);
                // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator
                foreach (var pipe in pipes) audioTasks.Add(pipe.RunAsync(audioStop.Token, control));
                var input = process.StandardInput.BaseStream;
                var captureCancellation = captureStop.Token;
                var cancellation = abort.Token;
                pump = Task.Run(() => WriteFramesAsync(frameSource, first, CaptureFrame,
                    (pixels, _, token) => input.WriteAsync(pixels, token), options.Capture,
                    clock, control, progress, stop, captureCancellation, cancellation), cancellation);
                audioObserver = ObserveAudioAsync(audioTasks, audioStop.Token);
                var exited = process.WaitForExitAsync(abort.Token);
                var winner = await Task.WhenAny(pump, audioObserver, exited);
                if (winner == audioObserver) await audioObserver;
                if (winner == exited && !pump.IsCompleted)
                {
                    await exited;
                    throw new InvalidOperationException(UiText.Format("FfmpegFailed", process.ExitCode, await errors));
                }

                var recorded = await pump;
                Logger.ZLogInformation(
                    $"Video capture stopped; finalizing encoder: captured={recorded.Captured}, encoded={recorded.Encoded}, elapsedSeconds={recorded.ElapsedSeconds}");
                process.StandardInput.Close();
                progress?.Report(recorded with { Stage = RecordingStage.Encoding });
                await audioStop.CancelAsync();
                // Closing live PCM supplies EOF even when capture was paused; apad covers the final video tail.
                await exited.WaitAsync(TimeSpan.FromSeconds(30), cancel);
                var error = await errors;
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(UiText.Format("FfmpegFailed", process.ExitCode, error));
                cancel.ThrowIfCancellationRequested();
                if (!File.Exists(staging) || new FileInfo(staging).Length == 0 ||
                    (hdrStaging is not null && (!File.Exists(hdrStaging) || new FileInfo(hdrStaging).Length == 0)))
                    throw new InvalidDataException(UiText.Get("NoInputFrames"));
                if (audioSources.Count + options.AudioInputs.Count != 0)
                {
                    var duration = (double)recorded.Encoded / options.Capture.Fps;
                    await VideoMuxFinalizer.TrimAudioAsync(executable, staging, options.Container, duration, cancel,
                        options.Profile == VideoRecordingProfile.ReviewIntermediate);
                    if (hdrStaging is not null)
                        await VideoMuxFinalizer.TrimAudioAsync(executable, hdrStaging, options.Container, duration,
                            cancel, options.Profile == VideoRecordingProfile.ReviewIntermediate);
                }

                cancel.ThrowIfCancellationRequested();
                VideoOutputTransaction.Publish(hdrStaging is null ? [staging] : [staging, hdrStaging],
                    destinations, options.Overwrite);
                progress?.Report(recorded with { Stage = RecordingStage.Complete });
                Logger.ZLogInformation(
                    $"Video recording published: outputs={destinations.Count}, frames={recorded.Encoded}, container={options.Container.ToString()}, colorMode={options.ColorMode.ToString()}");
                return true;

                byte[] CaptureFrame(IFrameSource frameInput, byte[]? spare, CancellationToken token)
                {
                    return CapturePixels(frameInput, spare, frameBytes, token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancel.IsCancellationRequested &&
                                                     !started)
            {
                // Stopping during source initialization produces no empty recording.
                Logger.ZLogInformation($"Video recording stopped before its first frame");
                return false;
            }
            catch (Exception) when (cancel.IsCancellationRequested)
            {
                Logger.ZLogInformation($"Video recording canceled");
                throw new OperationCanceledException(cancel);
            }
            catch (Exception error)
            {
                Logger.ZLogError(error,
                    $"Video recording failed: exceptionType={error.GetType().Name}, hResult={error.HResult}");
                throw;
            }
            finally
            {
                await abort.CancelAsync();
                await audioStop.CancelAsync();
                if (started && !process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }

                if (pump is not null) await ObserveCleanupAsync(pump);
                source?.Dispose();
                foreach (var pipe in pipes) pipe.Dispose();
                foreach (var audioTask in audioTasks) await ObserveCleanupAsync(audioTask);
                if (audioObserver is not null) await ObserveCleanupAsync(audioObserver);
                foreach (var audioSource in audioSources) audioSource.Dispose();
                if (errors is not null) await errors;
                if (File.Exists(staging)) File.Delete(staging);
                if (hdrStaging is not null && File.Exists(hdrStaging)) File.Delete(hdrStaging);
            }
        }

        private async Task<bool> RunNativeAsync(VideoRecordingOptions options, string outputPath,
            IProgress<RecordingProgress>? progress, RecordingControl? control, CancellationToken stop,
            CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (stop.IsCancellationRequested) return false;
            var destinations = options.GetOutputPaths(outputPath);
            var extension = options.Container == VideoContainer.WebM ? ".webm" : ".mp4";
            if (!Path.GetExtension(destinations[0]).Equals(extension, StringComparison.OrdinalIgnoreCase))
                throw new NativeVideoUnavailableException();
            var directory = Path.GetDirectoryName(destinations[0])!;
            Directory.CreateDirectory(directory);
            var staging = options.GetOutputPaths(Path.Combine(directory, $".{Guid.NewGuid():N}.native{extension}"));
            control ??= new();
            control.SetCanPause(true);
            await using var timelineStop = stop.Register(control.RecordStop);
            using var captureStop = CancellationTokenSource.CreateLinkedTokenSource(stop, cancel);
            var audioSources = audioFactory?.Invoke() ?? [];
            var started = false;
            try
            {
                if (audioSources.Count > 8) throw new ArgumentOutOfRangeException(nameof(options));
                if (!NativeVideoWriter.CanRecord(options.Container, options.ColorMode, audioSources.Count != 0))
                    throw new NativeVideoUnavailableException();
                foreach (var audio in audioSources) audio.Format.Validate();

                var quality = 100 - options.Quality * 100 / 51;
                var mix = options.Profile == VideoRecordingProfile.Standard && audioSources.Count > 1;
                var tracks = mix ? 1 : audioSources.Count;
                var sdrBytes = checked(options.Capture.Width * options.Capture.Height * 4);
                RecordingProgress recorded;
                using (var sdr = options.ColorMode == OutputColorMode.Hdr ? null : Open(staging[0], false))
                using (var hdr = options.ColorMode == OutputColorMode.Sdr ? null : Open(staging[^1], true))
                {
                    var outputs = new NativeVideoOutputs(sdr, hdr, audioSources.Count, mix, options.Capture.Fps);
                    var (source, first) = await CaptureFirstAsync<NativeVideoWriter.Frame>(options, control,
                        CaptureFrame, captureStop.Token);
                    using var owner = source;
                    var clock = new RecordingClock(control);
                    control.BindTimeline(clock.RawStartedAt, clock.Origin);
                    started = true;
                    var audioTasks = new List<Task>(audioSources.Count);
                    try
                    {
                        for (var index = 0; index < audioSources.Count; index++)
                            audioTasks.Add(outputs.RunAudioAsync(audioSources[index], index, control, captureStop));
                        recorded = await WriteFramesAsync(source, first, CaptureFrame, outputs.WriteVideoAsync,
                            options.Capture, clock, control, progress, stop, captureStop.Token, cancel);
                    }
                    finally
                    {
                        await captureStop.CancelAsync();
                        await Task.WhenAll(audioTasks);
                    }

                    progress?.Report(recorded with { Stage = RecordingStage.Encoding });
                    outputs.Finish(recorded.Encoded, cancel);
                }

                cancel.ThrowIfCancellationRequested();
                if (staging.Any(path => !File.Exists(path) || new FileInfo(path).Length == 0))
                    throw new InvalidDataException(UiText.Get("NoInputFrames"));
                VideoOutputTransaction.Publish(staging, destinations, options.Overwrite);
                progress?.Report(recorded with { Stage = RecordingStage.Complete });
                return true;

                NativeVideoWriter Open(string path, bool highRange)
                {
                    return NativeVideoWriter.TryCreate(path, options.Capture.Width, options.Capture.Height,
                               options.Capture.Fps, quality, options.Container, highRange, tracks)
                           ?? throw new NativeVideoUnavailableException();
                }

                NativeVideoWriter.Frame CaptureFrame(IFrameSource input, NativeVideoWriter.Frame spare,
                    CancellationToken token)
                {
                    return input is HdrVideoFrameSource color
                        ? color.CaptureNative(spare, token)
                        : new(CapturePixels(input, spare.Sdr, sdrBytes, token), default);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancel.IsCancellationRequested &&
                                                     !started)
            {
                return false;
            }
            catch (Exception) when (cancel.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancel);
            }
            finally
            {
                foreach (var path in staging) File.Delete(path);
                foreach (var audio in audioSources) audio.Dispose();
            }
        }

        private static async Task ObserveCleanupAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception error)
            {
                Logger.ZLogDebug(
                    $"Video worker teardown observed: exceptionType={error.GetType().Name}, hResult={error.HResult}");
            }
        }

        private static async Task ObserveAudioAsync(List<Task> tasks, CancellationToken token)
        {
            if (tasks.Count == 0)
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            else
            {
                var completed = await Task.WhenAny(tasks);
                await completed;
                token.ThrowIfCancellationRequested();
                throw new EndOfStreamException(UiText.Get("VideoAudioEnded"));
            }
        }

        private static async Task<string> ReadErrorsAsync(StreamReader reader)
        {
            var buffer = new char[1024];
            var text = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer)) != 0)
            {
                text.Append(buffer, 0, count);
                if (text.Length > 16384) text.Remove(0, text.Length - 16384);
            }

            return text.ToString();
        }

        private static byte[] CapturePixels(IFrameSource source, byte[]? spare, int expectedLength,
            CancellationToken token)
        {
            var pixels = source is IReusableFrameSource reusable
                ? reusable.Capture(spare, token)
                : source.Capture(token);
            if (pixels.Length != expectedLength)
                throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
            return pixels;
        }

        private static VideoFrame<T> CaptureCompleted<T>(IFrameSource source, T pixels, RecordingControl control)
        {
            var (sequence, metadata) = control.CaptureCompleted(source);
            var timestamp = source is HdrVideoFrameSource hdr ? hdr.CaptureTimestamp : Stopwatch.GetTimestamp();
            return new(pixels, timestamp, sequence, metadata);
        }

        private Task<(IFrameSource, VideoFrame<T>)> CaptureFirstAsync<T>(VideoRecordingOptions options,
            RecordingControl control, Func<IFrameSource, T?, CancellationToken, T> capture, CancellationToken token)
        {
            return Task.Run(async () =>
            {
                await control.WaitWhilePausedAsync(token);
                var source = sourceFactory(options.Capture);
                try
                {
                    if (options.ColorMode != OutputColorMode.Sdr)
                    {
                        if (source is not IColorFrameSource color)
                            throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable"));
                        source = new HdrVideoFrameSource(source, color, options);
                    }

                    T? spare = default;
                    while (true)
                    {
                        await control.WaitWhilePausedAsync(token);
                        var generation = control.Generation;
                        if (control.IsPaused) continue;
                        var pixels = capture(source, spare, token);
                        token.ThrowIfCancellationRequested();
                        var frame = CaptureCompleted(source, pixels, control);
                        if (control.IsCurrentCapture(generation)) return (source, frame);
                        spare = pixels;
                    }
                }
                catch
                {
                    source.Dispose();
                    throw;
                }
            }, token);
        }

        private static async Task<RecordingProgress> WriteFramesAsync<T>(IFrameSource source, VideoFrame<T> first,
            Func<IFrameSource, T?, CancellationToken, T> capture, Func<T, int, CancellationToken, ValueTask> write,
            RecordingOptions options, RecordingClock clock, RecordingControl control,
            IProgress<RecordingProgress>? progress, CancellationToken stop,
            CancellationToken captureToken, CancellationToken cancel)
        {
            var previous = first;
            T? spare = default;
            var written = 0;
            var captured = 1;
            var period = 1000.0 / options.Fps;
            long stoppedTicks = -1;
            await using var registration =
                // ReSharper disable once AccessToModifiedClosure
                stop.Register(() => Interlocked.CompareExchange(ref stoppedTicks, clock.ElapsedTicks, -1));
            await WriteFrameAsync(previous);
            while (!stop.IsCancellationRequested)
                try
                {
                    await clock.WaitUntilAsync(written * period, captureToken);
                    if (stop.IsCancellationRequested) break;
                    var generation = control.Generation;
                    if (control.IsPaused) continue;
                    var next = CaptureCompleted(source, capture(source, spare, captureToken), control);
                    if (stop.IsCancellationRequested) break;
                    if (!control.IsCurrentCapture(generation))
                    {
                        spare = next.Pixels;
                        continue;
                    }

                    var slot = (int)Math.Min(int.MaxValue - 1, Math.Floor(clock.Elapsed.TotalMilliseconds / period));
                    while (written < slot) await WriteFrameAsync(previous);
                    spare = previous.Pixels;
                    previous = next;
                    await WriteFrameAsync(previous);
                    captured++;
                    var elapsed = clock.Elapsed.TotalSeconds;
                    progress?.Report(new(RecordingStage.Live, captured, written,
                        elapsed > 0 ? captured / elapsed : 0, elapsed));
                }
                catch (OperationCanceledException) when
                    (stop.IsCancellationRequested && !cancel.IsCancellationRequested)
                {
                    break;
                }

            cancel.ThrowIfCancellationRequested();
            var ticks = Interlocked.Read(ref stoppedTicks);
            var ended = ticks < 0 ? clock.Elapsed.TotalSeconds : ticks / (double)Stopwatch.Frequency;
            var finalCount = Math.Max(1, (long)Math.Ceiling(ended * options.Fps));
            while (written < finalCount) await WriteFrameAsync(previous);
            control.CompleteTimeline(TimeSpan.FromSeconds(ended));
            return new(RecordingStage.Live, captured, written, ended > 0 ? captured / ended : 0, ended);

            async ValueTask WriteFrameAsync(VideoFrame<T> frame)
            {
                await write(frame.Pixels, written, cancel);
                control.NotifyFrameAccepted(new(TimeSpan.FromSeconds(written / (double)options.Fps),
                    frame.Timestamp, options.Region, options.Width, options.Height,
                    CaptureSequence: frame.Sequence, SourceMetadata: frame.Metadata));
                written++;
            }
        }

        private static ProcessStartInfo BuildStartInfo(string executable, VideoRecordingOptions options,
            List<VideoAudioPipe> pipes, string output, string? hdrOutput, HdrVideoFrameSource? colorSource)
        {
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardError = true,
            };

            Add("-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-thread_queue_size", "8",
                "-f", "rawvideo", "-pixel_format", options.ColorMode == OutputColorMode.Sdr ? "bgra" :
                options.Profile == VideoRecordingProfile.ReviewIntermediate ? "rgba64le" : "rgb48le",
                "-video_size",
                $"{options.Capture.Width * (options.ColorMode == OutputColorMode.Both ? 2 : 1)}x{options.Capture.Height}",
                "-framerate", options.Capture.Fps.ToString(CultureInfo.InvariantCulture), "-i", "pipe:0");
            foreach (var pipe in pipes)
            {
                Add("-thread_queue_size", "64", "-f", pipe.Format.InputFormat, "-ar",
                    pipe.Format.SampleRate.ToString(CultureInfo.InvariantCulture), "-ac",
                    pipe.Format.Channels.ToString(CultureInfo.InvariantCulture));
                if (pipe.Format.ChannelMask != 0)
                    Add("-channel_layout", "0x" + pipe.Format.ChannelMask.ToString("X", CultureInfo.InvariantCulture));
                Add("-i", pipe.Path);
            }

            foreach (var audio in options.AudioInputs)
            {
                Add("-thread_queue_size", "64");
                if (!string.IsNullOrWhiteSpace(audio.Format)) Add("-f", audio.Format);
                Add("-i", audio.Input);
            }

            var audioCount = pipes.Count + options.AudioInputs.Count;
            var both = options.ColorMode == OutputColorMode.Both;
            var filters = new List<string>();
            if (both)
                filters.Add(
                    $"[0:v]split=2[hdrraw][sdrraw];[hdrraw]crop={options.Capture.Width}:{options.Capture.Height}:0:0[hdr];" +
                    $"[sdrraw]crop={options.Capture.Width}:{options.Capture.Height}:{options.Capture.Width}:0[sdr]");
            if (audioCount > 1 && options.Profile == VideoRecordingProfile.Standard)
            {
                var labels = string.Concat(Enumerable.Range(1, audioCount).Select(index => $"[{index}:a:0]"));
                filters.Add(
                    labels +
                    $"amix=inputs={audioCount}:duration=longest:normalize=1,aresample=48000:async=1000:first_pts=0,apad" +
                    (both ? ",asplit=2[asdr][ahdr]" : "[a]"));
            }

            if (filters.Count != 0) Add("-filter_complex", string.Join(';', filters));
            WriteOutput(output, options.ColorMode == OutputColorMode.Hdr, both ? "[sdr]" : "0:v:0",
                both ? "[asdr]" : "[a]");
            if (hdrOutput is not null) WriteOutput(hdrOutput, true, "[hdr]", "[ahdr]");

            return info;

            void WriteOutput(string path, bool hdr, string video, string audio)
            {
                Add("-map", video);
                if (options.Profile == VideoRecordingProfile.ReviewIntermediate)
                {
                    var alpha = hdr
                        ? colorSource?.HdrAlphaMode ?? CaptureAlphaMode.Straight
                        : colorSource?.SdrAlphaMode ?? CaptureAlphaMode.Straight;
                    Add("-c:v", "ffv1", "-level", "3", "-coder", "1", "-context", "1",
                        "-pix_fmt", hdr ? "rgba64le" : "bgra", "-metadata:s:v:0",
                        "rg_pixel_encoding=" + (hdr ? "scrgb-f16-bits" : "bgra8"),
                        "-metadata:s:v:0", "rg_alpha_mode=" + alpha,
                        "-metadata:s:v:0", "rg_scrgb_unit_nits=80");
                    for (var index = 0; index < audioCount; index++)
                    {
                        Add("-map", $"{index + 1}:a:0", $"-filter:a:{index}", "apad");
                        var kind = index < options.AudioTrackKinds.Count
                            ? options.AudioTrackKinds[index]
                            : VideoAudioTrackKind.Other;
                        var name = kind switch
                        {
                            VideoAudioTrackKind.SystemAudio => "system-audio",
                            VideoAudioTrackKind.Microphone => "microphone",
                            _ => "other",
                        };
                        Add($"-metadata:s:a:{index}", "rg_source_kind=" + name);
                    }

                    if (audioCount > 0) Add("-shortest", "-c:a", "pcm_f64le");
                    else Add("-an");
                    Add("-f", "matroska", path);
                    return;
                }

                var format = hdr ? "yuv420p10le" : "yuv420p";
                var matrix = hdr ? "bt2020" : "bt709";
                var filter =
                    $"pad=ceil(iw/2)*2:ceil(ih/2)*2,scale=in_range=full:out_range=limited:out_color_matrix={matrix},format={format},setparams=range=limited:color_primaries={(hdr ? "bt2020" : "bt709")}:color_trc={(hdr ? "smpte2084" : "iec61966-2-1")}:colorspace={(hdr ? "bt2020nc" : "bt709")}";
                // Cropped complex-graph outputs must keep their filters inside that graph.
                if (both)
                {
                    var inputLabel = hdr ? "[hdr]" : "[sdr]";
                    var outputLabel = hdr ? "[vhdr]" : "[vsdr]";
                    var filterIndex = info.ArgumentList.IndexOf("-filter_complex") + 1;
                    info.ArgumentList[filterIndex] += ";" + inputLabel + filter + outputLabel;
                    info.ArgumentList[^1] = outputLabel;
                }
                else
                {
                    Add("-vf", filter);
                }

                Add("-pix_fmt", format, "-color_range", "tv", "-color_primaries", hdr ? "bt2020" : "bt709",
                    "-color_trc", hdr ? "smpte2084" : "iec61966-2-1", "-colorspace", hdr ? "bt2020nc" : "bt709");
                switch (audioCount)
                {
                    case 1:
                        Add("-map", "1:a:0", "-af", "aresample=48000:async=1000:first_pts=0,apad");
                        break;
                    case > 1:
                        Add("-map", audio);
                        break;
                }

                if (audioCount > 0)
                    Add("-shortest", "-c:a", options.Container == VideoContainer.Mp4 ? "aac" : "libopus", "-b:a",
                        "192k");
                else Add("-an");
                Add("-c:v", options.Container == VideoContainer.Mp4 ? hdr ? "libx265" : "libx264" : "libvpx-vp9",
                    "-crf", options.Quality.ToString(CultureInfo.InvariantCulture));
                if (options.Container == VideoContainer.Mp4)
                {
                    Add("-preset", "veryfast", "-tune", "zerolatency", "-movflags", "+faststart");
                    if (hdr)
                        Add("-profile:v", "main10", "-tag:v", "hvc1", "-x265-params",
                            "hdr10=1:repeat-headers=1:log-level=error");
                    Add("-f", "mp4");
                }
                else
                {
                    Add("-b:v", "0", "-deadline", "realtime", "-cpu-used", "5", "-lag-in-frames", "0");
                    if (hdr) Add("-profile:v", "2");
                    Add("-f", "webm");
                }

                Add(path);
            }

            void Add(params string[] arguments)
            {
                foreach (var argument in arguments) info.ArgumentList.Add(argument);
            }
        }

        private sealed class NativeVideoOutputs(
            NativeVideoWriter? sdr,
            NativeVideoWriter? hdr,
            int inputs,
            bool mix,
            int fps)
        {
            private readonly NativeAudioTracks _audio = new(sdr, hdr, inputs, mix, fps);
            private readonly Lock _sync = new();

            internal ValueTask WriteVideoAsync(NativeVideoWriter.Frame frame, int index, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    sdr?.WriteVideo(frame.Sdr, index);
                    hdr?.WriteVideo(frame.Hdr.Span, index);
                    _audio.AdvanceVideo(index + 1, token);
                }

                return ValueTask.CompletedTask;
            }

            internal async Task RunAudioAsync(IAudioCaptureSource audio, int track, RecordingControl control,
                CancellationTokenSource captureStop)
            {
                try
                {
                    var converter = new NativeVideoWriter.AudioConverter(audio.Format);
                    await audio.RunAsync((bytes, token) =>
                    {
                        var generation = control.Generation;
                        if (control.IsPaused) return ValueTask.CompletedTask;
                        var stereo = converter.Convert(bytes.Span);
                        lock (_sync)
                            if (!token.IsCancellationRequested && control.IsCurrentCapture(generation))
                                _audio.Write(track, stereo, token);

                        return ValueTask.CompletedTask;
                    }, captureStop.Token);
                    if (!captureStop.IsCancellationRequested)
                        throw new EndOfStreamException(UiText.Get("VideoAudioEnded"));
                }
                catch (OperationCanceledException) when (captureStop.IsCancellationRequested)
                {
                }
                catch
                {
                    await captureStop.CancelAsync();
                    throw;
                }
            }

            internal void Finish(int frames, CancellationToken token)
            {
                lock (_sync)
                {
                    _audio.Finish(frames, token);
                    token.ThrowIfCancellationRequested();
                    sdr?.Finish();
                    token.ThrowIfCancellationRequested();
                    hdr?.Finish();
                }
            }
        }

        private sealed class NativeAudioTracks(
            NativeVideoWriter? sdr,
            NativeVideoWriter? hdr,
            int inputs,
            bool mix,
            int fps)
        {
            private const int Rate = NativeVideoWriter.AudioConverter.Rate;
            private readonly long[] _audioFrames = new long[inputs];
            private readonly float[] _mix = mix ? new float[Rate * 2] : [];
            private long _mixedFrames;
            private long _videoEnd;

            internal void AdvanceVideo(int frames, CancellationToken token)
            {
                if (_mix.Length == 0) return;
                _videoEnd = (long)frames * Rate / fps;
                FlushMix(Math.Min(_audioFrames.Min(), _videoEnd), token);
            }

            internal void Write(int track, ReadOnlySpan<float> stereo, CancellationToken token)
            {
                var position = _audioFrames[track];
                _audioFrames[track] += stereo.Length / 2;
                if (_mix.Length == 0)
                {
                    WritePcm(track, stereo);
                    return;
                }

                // The ring holds at most one second. A stalled input contributes silence, and late
                // samples are skipped so that the next packet keeps its position on the shared clock.
                if (position < _mixedFrames)
                {
                    var skip = (int)Math.Min(stereo.Length / 2, _mixedFrames - position);
                    stereo = stereo[(skip * 2)..];
                    position += skip;
                }

                var gain = 1f / _audioFrames.Length;
                while (!stereo.IsEmpty)
                {
                    if (position == _mixedFrames + Rate)
                        FlushMix(_mixedFrames + Math.Min(stereo.Length / 2, Rate), token);
                    var offset = (int)(position % Rate);
                    var space = (int)Math.Min(Rate - offset, _mixedFrames + Rate - position);
                    var count = Math.Min(stereo.Length, space * 2);
                    var destination = _mix.AsSpan(offset * 2, count);
                    for (var i = 0; i < count; i++) destination[i] += stereo[i] * gain;
                    stereo = stereo[count..];
                    position += count / 2;
                }

                FlushMix(Math.Min(_audioFrames.Min(), _videoEnd), token);
            }

            private void FlushMix(long end, CancellationToken token)
            {
                while (_mixedFrames < end)
                {
                    token.ThrowIfCancellationRequested();
                    var offset = (int)(_mixedFrames % Rate);
                    var count = (int)Math.Min(end - _mixedFrames, Math.Min(Rate / 10, Rate - offset));
                    var samples = _mix.AsSpan(offset * 2, count * 2);
                    WritePcm(0, samples);
                    samples.Clear();
                    _mixedFrames += count;
                }
            }

            private void WritePcm(int track, ReadOnlySpan<float> stereo)
            {
                var frames = stereo.Length / 2;
                sdr?.WriteAudio(track, stereo, frames);
                hdr?.WriteAudio(track, stereo, frames);
            }

            internal void Finish(int frames, CancellationToken token)
            {
                // Loopback devices may produce no PCM before a short recording stops.
                var target = (long)frames * Rate / fps;
                if (_mix.Length != 0)
                {
                    FlushMix(target, token);
                }
                else
                {
                    float[]? silence = null;
                    for (var track = 0; track < _audioFrames.Length; track++)
                        while (_audioFrames[track] < target)
                        {
                            token.ThrowIfCancellationRequested();
                            silence ??= new float[Rate / 10 * 2];
                            var count = (int)Math.Min(silence.Length / 2, target - _audioFrames[track]);
                            WritePcm(track, silence.AsSpan(0, count * 2));
                            _audioFrames[track] += count;
                        }
                }
            }
        }

        private sealed class NativeVideoUnavailableException : Exception;

        private readonly record struct VideoFrame<T>(T Pixels, long Timestamp, long Sequence, object? Metadata);
    }
}
