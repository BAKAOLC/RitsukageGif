using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace RitsukageGif.Core
{
    // A pull-driven file timeline. Backpressure bounds decoded memory independently of file duration.
    public sealed class FfmpegFileSource : IDisposable
    {
        private readonly SemaphoreSlim _access = new(1);
        private readonly int _decodeWidth, _decodeHeight;
        private readonly FfmpegFileInfo? _info;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly NativeVideoReader? _native;
        private FfmpegVideoFrame? _current;
        private double _decodeStart;
        private CancellationTokenSource _decoderStop = null!;
        private int _disposed;
        private double _duration;
        private bool _ended;
        private Channel<FfmpegVideoFrame> _frames = null!;
        private FfmpegVideoFrame? _next;
        private Task _reader = Task.CompletedTask;

        private FfmpegFileSource(FfmpegFileInfo info, int width, int height)
        {
            Width = width;
            Height = height;
            _info = info;
            _decodeWidth = info.Color.IsHdr ? info.Width : width;
            _decodeHeight = info.Color.IsHdr ? info.Height : height;
            StartDecoder();
        }

        private FfmpegFileSource(NativeVideoReader native, int width, int height)
        {
            Width = width;
            Height = height;
            _native = native;
        }

        public int Width { get; }
        public int Height { get; }
        public bool IsHdrSource => _native?.IsHdr ?? _info!.Color.IsHdr;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _lifetime.Cancel();
            _access.Wait();
            _reader.GetAwaiter().GetResult();
            if (_native is null) _decoderStop.Dispose();
            else _native.Dispose();
            _lifetime.Dispose();
            _access.Dispose();
        }

        public static async Task<FfmpegFileSource> CreateAsync(FfmpegInputOptions options,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (!options.Live && File.Exists(options.Input))
            {
                var reader = await Task.Run(() => NativeVideoReader.TryOpen(options.Input), token)
                    .ConfigureAwait(false);
                if (reader is not null)
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        var width = options.Width == 0 ? reader.Width : options.Width;
                        var height = options.Height == 0 ? reader.Height : options.Height;
                        ValidateSize(width, height);
                        return new(reader, width, height);
                    }
                    catch
                    {
                        reader.Dispose();
                        throw;
                    }
            }

            var info = await ProbeAsync(options.Input, token).ConfigureAwait(false);
            return Create(info, options.Width == 0 ? info.Width : options.Width,
                options.Height == 0 ? info.Height : options.Height);
        }

        public static FfmpegFileSource Create(FfmpegFileInfo info, int width, int height)
        {
            ValidateSize(width, height);
            return new(info, width, height);
        }

        private static void ValidateSize(int width, int height)
        {
            if (width is <= 0 or > 16384 || height is <= 0 or > 16384 || (long)width * height > 33554432)
                throw new ArgumentOutOfRangeException(nameof(width));
        }

        public static async Task<FfmpegFileInfo> ProbeAsync(string path, CancellationToken token)
        {
            var executable = FfmpegEncoder.FindExecutable()
                             ?? throw new FfmpegDependencyException(UiText.Get("FfmpegMissing"));
            var probe = Path.Combine(Path.GetDirectoryName(executable)!,
                OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
            if (!File.Exists(probe)) throw new FfmpegDependencyException(UiText.Get("FfprobeMissing"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var process = new Process();
            process.StartInfo = FfmpegInputSource.StartInfo(probe);
            foreach (var argument in new[]
                     {
                         "-v", "error", "-show_entries",
                         "stream=index,codec_type,width,height,avg_frame_rate,start_time,duration,color_transfer,color_primaries,color_space,pix_fmt:stream_tags=rg_source_kind,rg_pixel_encoding,rg_alpha_mode,RG_SOURCE_KIND,RG_PIXEL_ENCODING,RG_ALPHA_MODE:format=start_time,duration",
                         "-of", "json", "-i", path,
                     }) process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            await using var registration =
                timeout.Token.Register(static value => FfmpegInputSource.Kill((Process)value!), process);
            var errors = FfmpegInputSource.DrainAsync(process.StandardError, timeout.Token);
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token)
                    .ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var detail = await errors.ConfigureAwait(false);
                if (process.ExitCode != 0) throw new IOException(detail);
                using var document = JsonDocument.Parse(output);
                var streams = document.RootElement.GetProperty("streams");
                var stream = streams.EnumerateArray().FirstOrDefault(item =>
                    item.GetProperty("codec_type").GetString() == "video");
                if (stream.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException();
                var tracks = streams.EnumerateArray()
                    .Where(item => item.GetProperty("codec_type").GetString() == "audio")
                    .Select(item => (item.GetProperty("index").GetInt32(), AudioKind(item))).ToArray();
                var fallback = 0.04;
                if (stream.TryGetProperty("avg_frame_rate", out var rate))
                {
                    var parts = (rate.GetString() ?? "").Split('/');
                    if (parts.Length == 2 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var numerator)
                                          && double.TryParse(parts[1], CultureInfo.InvariantCulture,
                                              out var denominator)
                                          && numerator > 0 && denominator > 0) fallback = denominator / numerator;
                }

                var startTime = JsonNumber(stream, "start_time");
                document.RootElement.TryGetProperty("format", out var format);
                var seekBase = startTime - JsonNumber(format, "start_time");
                var duration = JsonNumber(stream, "duration");
                if (duration <= 0) duration = Math.Max(0, JsonNumber(format, "duration") - Math.Max(0, startTime));
                return new(executable, path, stream.GetProperty("width").GetInt32(),
                    stream.GetProperty("height").GetInt32(), fallback, startTime, seekBase, duration,
                    FfmpegFrameColor.Read(stream), tracks);
            }
            finally
            {
                FfmpegInputSource.Kill(process);
                try
                {
                    await errors.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        private static VideoAudioTrackKind AudioKind(JsonElement stream)
        {
            if (!stream.TryGetProperty("tags", out var tags)) return VideoAudioTrackKind.Other;
            var kind = tags.EnumerateObject()
                .Where(tag => tag.Name.Equals("rg_source_kind", StringComparison.OrdinalIgnoreCase))
                .Select(tag => tag.Value.GetString()).FirstOrDefault();
            return kind switch
            {
                "system-audio" => VideoAudioTrackKind.SystemAudio,
                "microphone" => VideoAudioTrackKind.Microphone,
                _ => VideoAudioTrackKind.Other,
            };
        }

        public async Task<byte[]?> FrameAtAsync(double position, bool loop, bool holdLast,
            CancellationToken token = default)
        {
            var frame = await FrameAtCoreAsync(position, loop, holdLast, false, token).ConfigureAwait(false);
            if (_native is not null) return frame?.Pixels;
            if (frame is null) return null;
            return frame.AlphaMode == CaptureAlphaMode.Straight
                ? (byte[])frame.Pixels.Clone()
                : CapturedFramePixels.ToStraightBgra(new(Width, Height, Width * 4, CapturePixelFormat.Bgra8Srgb,
                    frame.Pixels, new(IsHdrSource), frame.AlphaMode, 0, []), token);
        }

        public async Task<CapturedFrameSet?> FrameAtPlanesAsync(double position, bool loop, bool holdLast,
            CancellationToken token = default)
        {
            var frame = await FrameAtCoreAsync(position, loop, holdLast, true, token).ConfigureAwait(false);
            if (frame is null) return null;
            // Decoder buffers are immutable and CapturedFrame exposes them as ReadOnlyMemory.
            var pixels = frame.Pixels;
            // ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
            switch (frame.AlphaMode)
            {
                case CaptureAlphaMode.Premultiplied:
                    break;
                case CaptureAlphaMode.Straight:
                    for (var offset = 0; offset < pixels.Length; offset += 4)
                    {
                        if (pixels[offset + 3] == 255) continue;
                        if (ReferenceEquals(pixels, frame.Pixels)) pixels = (byte[])pixels.Clone();
                        var alpha = pixels[offset + 3];
                        for (var channel = 0; channel < 3; channel++)
                            pixels[offset + channel] = (byte)((pixels[offset + channel] * alpha + 127) / 255);
                    }

                    break;
                case CaptureAlphaMode.Opaque:
                    pixels = CapturedFramePixels.ToStraightBgra(new(Width, Height, Width * 4,
                        CapturePixelFormat.Bgra8Srgb, pixels, new(IsHdrSource), frame.AlphaMode, 0, []), token);
                    break;
            }

            var sdr = new CapturedFrame(Width, Height, Width * 4, CapturePixelFormat.Bgra8Srgb, pixels,
                new(IsHdrSource), CaptureAlphaMode.Premultiplied, 0, []);
            var hdr = frame.HdrPixels is null
                ? null
                : new CapturedFrame(Width, Height, Width * 8,
                    CapturePixelFormat.Rgba16FloatScRgb, frame.HdrPixels, new(true),
                    _info?.Color.Alpha ?? CaptureAlphaMode.Opaque, 0,
                    []);
            return new(sdr, hdr, Stopwatch.GetTimestamp());
        }

        private async Task<FfmpegVideoFrame?> FrameAtCoreAsync(double position, bool loop, bool holdLast,
            bool includeHdr, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (!double.IsFinite(position) || position < 0) throw new ArgumentOutOfRangeException(nameof(position));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await _access.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (_native is not null)
                {
                    if (_native.Duration > 0 && position >= _native.Duration)
                    {
                        if (loop) position %= _native.Duration;
                        else if (holdLast) position = Math.Max(0, _native.Duration - .001);
                        else return null;
                    }

                    var pixels = new byte[checked(Width * Height * 4)];
                    var linear = includeHdr && IsHdrSource ? new byte[checked(Width * Height * 8)] : null;
                    _native.ReadFrame(position, Width, Height, pixels, linear, timeout.Token);
                    return new(position, 0, pixels, linear, CaptureAlphaMode.Premultiplied);
                }

                switch (loop)
                {
                    case true when _duration > 0: position %= _duration; break;
                    case false when _ended && position >= _duration:
                        return holdLast && _current is not null ? _current : null;
                }

                if ((_current is not null && position < _current.Time)
                    || position - (_current?.Time ?? 0) > 5)
                {
                    var end = _duration > 0 ? _duration : _info!.Duration;
                    var seek = end > 0 ? Math.Min(position, Math.Max(0, end - 1)) : position;
                    await RestartAsync(seek).ConfigureAwait(false);
                }

                while (true)
                {
                    _current ??= await ReadFrameAsync(timeout.Token).ConfigureAwait(false);
                    if (_current is null)
                    {
                        if (_decodeStart <= 0) return null;
                        await RestartAsync(0).ConfigureAwait(false);
                        continue;
                    }

                    if (_current.Time > position + 0.0000001 && _decodeStart > 0)
                    {
                        await RestartAsync(0).ConfigureAwait(false);
                        continue;
                    }

                    _next ??= await ReadFrameAsync(timeout.Token).ConfigureAwait(false);
                    while (_next is not null && _next.Time <= position + 0.0000001)
                    {
                        _current = _next;
                        _next = await ReadFrameAsync(timeout.Token).ConfigureAwait(false);
                    }

                    if (!_ended || position < _duration) return _current;
                    if (!loop) return holdLast ? _current : null;
                    position %= _duration;
                    await RestartAsync(position).ConfigureAwait(false);
                }
            }
            finally
            {
                _access.Release();
            }
        }

        private async Task<FfmpegVideoFrame?> ReadFrameAsync(CancellationToken token)
        {
            if (_ended) return null;
            if (await _frames.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                return await _frames.Reader.ReadAsync(token).ConfigureAwait(false);
            _ended = true;
            if (_current is not null)
                _duration = _current.Time + (_current.Duration > 0 ? _current.Duration
                    : _info!.Duration > _current.Time ? _info.Duration - _current.Time : _info.FrameDuration);
            return null;
        }

        private void StartDecoder(double position = 0)
        {
            _decoderStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _frames = Channel.CreateBounded<FfmpegVideoFrame>(new BoundedChannelOptions(1)
                { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
            _decodeStart = position;
            var writer = _frames.Writer;
            var token = _decoderStop.Token;
            _reader = DecodeAsync(writer, position, token);
        }

        private async Task RestartAsync(double position)
        {
            await _decoderStop.CancelAsync().ConfigureAwait(false);
            await _reader.ConfigureAwait(false);
            _decoderStop.Dispose();
            _current = null;
            _next = null;
            _ended = false;
            StartDecoder(position);
        }

        private async Task DecodeAsync(ChannelWriter<FfmpegVideoFrame> frames, double position, CancellationToken token)
        {
            var info = _info!;
            var times = Channel.CreateBounded<(double Time, double Duration)>(16);
            using var process = new Process();
            process.StartInfo = FfmpegInputSource.StartInfo(info.Executable);
            foreach (var argument in new[]
                     {
                         "-hide_banner", "-nostats", "-loglevel", "info", "-nostdin", "-copyts",
                         "-noaccurate_seek", "-ss",
                         Math.Max(0, position + info.SeekBase).ToString("R", CultureInfo.InvariantCulture), "-i",
                         info.Path,
                         "-map", "0:v:0", "-an", "-sn", "-dn", "-vf",
                         $"scale={_decodeWidth}:{_decodeHeight}:in_color_matrix={(info.Color.Matrix.StartsWith("bt2020", StringComparison.Ordinal) ? "bt2020" : "auto")},setpts=PTS-({info.StartTime.ToString("R", CultureInfo.InvariantCulture)})/TB,showinfo=checksum=0",
                         "-fps_mode", "passthrough", "-pix_fmt", IsHdrSource ? "rgba64le" : "bgra", "-f", "rawvideo",
                         "pipe:1",
                     })
                process.StartInfo.ArgumentList.Add(argument);
            using var parsingStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<string>? errors = null;
            try
            {
                token.ThrowIfCancellationRequested();
                process.Start();
                await using var registration =
                    token.Register(static value => FfmpegInputSource.Kill((Process)value!), process);
                errors = ReadTimesAsync(process.StandardError, times.Writer, parsingStop.Token);
                while (true)
                {
                    var pixels = new byte[checked(_decodeWidth * _decodeHeight * (IsHdrSource ? 8 : 4))];
                    var read = 0;
                    while (read < pixels.Length)
                    {
                        var count = await process.StandardOutput.BaseStream.ReadAsync(pixels.AsMemory(read), token)
                            .ConfigureAwait(false);
                        if (count == 0) break;
                        read += count;
                    }

                    if (read == 0) break;
                    if (read != pixels.Length) throw new EndOfStreamException();
                    var timing = await times.Reader.ReadAsync(token).ConfigureAwait(false);
                    byte[]? hdrPixels = null;
                    var alpha = info.Color.Alpha;
                    if (IsHdrSource)
                    {
                        hdrPixels = info.Color.DecodeLinear(pixels, _decodeWidth, _decodeHeight, Width, Height, token);
                        var hdrFrame = new CapturedFrame(Width, Height, Width * 8,
                            CapturePixelFormat.Rgba16FloatScRgb, hdrPixels, new(true), alpha, 0, []);
                        var mapped = HdrToneMapping.Map(hdrFrame, token: token);
                        pixels = CapturedFramePixels.ToStraightBgra(mapped, token);
                        alpha = mapped.AlphaMode;
                    }

                    await frames.WriteAsync(new(timing.Time, timing.Duration, pixels, hdrPixels, alpha), token)
                        .ConfigureAwait(false);
                }

                await process.WaitForExitAsync(token).ConfigureAwait(false);
                var detail = await errors.ConfigureAwait(false);
                if (process.ExitCode != 0) throw new IOException(detail);
                if (times.Reader.TryRead(out _)) throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
                frames.TryComplete();
            }
            catch (Exception error)
            {
                frames.TryComplete(error);
            }
            finally
            {
                await parsingStop.CancelAsync().ConfigureAwait(false);
                FfmpegInputSource.Kill(process);
                if (errors is not null)
                    try
                    {
                        await errors.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
            }
        }

        private static async Task<string> ReadTimesAsync(StreamReader reader,
            ChannelWriter<(double Time, double Duration)> times, CancellationToken token)
        {
            var detail = new StringBuilder();
            try
            {
                var state = (Frame: 0, TimeBase: 0d);
                var buffer = new char[1024];
                var line = new StringBuilder();
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
                    for (var index = 0; index < count; index++)
                        if (buffer[index] == '\n')
                        {
                            state = await ParseLineAsync(line.ToString(), state, times, detail, token)
                                .ConfigureAwait(false);
                            line.Clear();
                        }
                        else if (line.Length < 8192)
                        {
                            line.Append(buffer[index]);
                        }

                if (line.Length > 0)
                    await ParseLineAsync(line.ToString(), state, times, detail, token)
                        .ConfigureAwait(false);
                times.TryComplete();
                return detail.ToString();
            }
            catch (Exception error)
            {
                times.TryComplete(error);
                throw;
            }
        }

        private static async Task<(int Frame, double TimeBase)> ParseLineAsync(string line,
            (int Frame, double TimeBase) state,
            ChannelWriter<(double Time, double Duration)> times,
            StringBuilder detail, CancellationToken token)
        {
            const string timeBaseKey = "config in time_base: ";
            var timeBaseIndex = line.IndexOf(timeBaseKey, StringComparison.Ordinal);
            if (timeBaseIndex >= 0)
            {
                var fraction = line.AsSpan(timeBaseIndex + timeBaseKey.Length);
                var comma = fraction.IndexOf(',');
                if (comma >= 0) fraction = fraction[..comma];
                var slash = fraction.IndexOf('/');
                if (slash > 0 && double.TryParse(fraction[..slash], CultureInfo.InvariantCulture, out var numerator)
                              && double.TryParse(fraction[(slash + 1)..], CultureInfo.InvariantCulture,
                                  out var denominator)
                              && numerator > 0 && denominator > 0) state.TimeBase = numerator / denominator;
                return state;
            }

            if (line.Contains("Parsed_showinfo_", StringComparison.Ordinal) &&
                TryValue(line, "pts_time:", out var time))
            {
                if (!TryInteger(line, " n:", out var number) || number != state.Frame)
                    throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
                TryValue(line, "duration_time:", out var duration);
                // pts_time is rounded for human-readable logs; integer PTS preserves frame boundaries in long files.
                if (state.TimeBase > 0)
                {
                    if (TryValue(line, " pts:", out var pts)) time = pts * state.TimeBase;
                    if (TryValue(line, " duration:", out var ticks)) duration = ticks * state.TimeBase;
                }

                await times.WriteAsync((time, duration), token).ConfigureAwait(false);
                state.Frame++;
            }
            else
            {
                detail.AppendLine(line);
                if (detail.Length > 8192) detail.Remove(0, detail.Length - 8192);
            }

            return state;
        }

        private static double JsonNumber(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
                                                             && double.TryParse(value.ToString(), NumberStyles.Float,
                                                                 CultureInfo.InvariantCulture, out var number)
                                                             && double.IsFinite(number)
                ? number
                : 0;
        }

        private static bool TryInteger(string line, string key, out long value)
        {
            value = 0;
            var index = line.IndexOf(key, StringComparison.Ordinal);
            if (index < 0) return false;
            var text = line.AsSpan(index + key.Length).TrimStart();
            var end = text.IndexOf(' ');
            if (end >= 0) text = text[..end];
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryValue(string line, string key, out double value)
        {
            value = 0;
            var index = line.IndexOf(key, StringComparison.Ordinal);
            if (index < 0) return false;
            var text = line.AsSpan(index + key.Length).TrimStart();
            var end = text.IndexOf(' ');
            if (end >= 0) text = text[..end];
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                   double.IsFinite(value);
        }
    }
}
