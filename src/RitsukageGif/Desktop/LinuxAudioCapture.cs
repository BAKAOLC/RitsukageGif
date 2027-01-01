using System.Text.Json;

namespace RitsukageGif.Desktop
{
    internal static class LinuxAudioCapture
    {
        public static IAudioCaptureSource Create(bool systemAudio, string? deviceId, CancellationToken token)
        {
            var devices = EnumerateDevices(systemAudio, token);
            var device = string.IsNullOrEmpty(deviceId)
                ? devices.FirstOrDefault(candidate => candidate.IsDefault)
                : devices.FirstOrDefault(candidate => candidate.Id == deviceId);
            if (device is null || !device.Available) throw new IOException(UiText.Get("VideoAudioDeviceMissing"));
            if (PulseAudio.Available) return new Source(device.Id);
            var executable = FfmpegEncoder.FindExecutable() ??
                             throw new FfmpegDependencyException(UiText.Get("FfmpegMissing"));
            return new ProcessAudioCapture(ProcessAudioCapture.StartInfo(executable,
            [
                "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "pulse", "-i", device.Id,
                "-vn", "-ac", "2", "-ar", "48000", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1",
            ]), true);
        }

        public static IReadOnlyList<AudioCaptureDevice> EnumerateDevices(bool systemAudio,
            CancellationToken token = default)
        {
            if (PulseAudio.Available) return PulseAudio.Enumerate(systemAudio, token);
            var defaultName = ProcessAudioCapture.Query("pactl", token, false,
                systemAudio ? "get-default-sink" : "get-default-source").Trim();
            var sources = ProcessAudioCapture.Query("pactl", token, false, "--format=json", "list", "sources");
            var sinks = systemAudio
                ? ProcessAudioCapture.Query("pactl", token, false, "--format=json", "list", "sinks")
                : null;
            return ParseDevices(sources, sinks, defaultName, systemAudio);
        }

        private static List<AudioCaptureDevice> ParseDevices(string sources, string? sinks,
            string defaultName, bool systemAudio)
        {
            string? monitor = null;
            if (sinks is not null)
            {
                using var outputs = JsonDocument.Parse(sinks);
                foreach (var sink in outputs.RootElement.EnumerateArray())
                    if (sink.GetProperty("name").GetString() == defaultName)
                        monitor = sink.GetProperty("monitor_source").GetString();
            }

            using var document = JsonDocument.Parse(sources);
            var devices = new List<AudioCaptureDevice>();
            // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator
            foreach (var source in document.RootElement.EnumerateArray())
            {
                var monitorOfSink = source.GetProperty("monitor_source");
                var isMonitor = monitorOfSink.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrEmpty(monitorOfSink.GetString());
                if (systemAudio != isMonitor) continue;
                var id = source.GetProperty("name").GetString()!;
                var description = source.GetProperty("description").GetString() ?? id;
                devices.Add(new(id, description, IsDefault: id == (systemAudio ? monitor : defaultName)));
            }

            return devices;
        }

        private sealed class Source(string device) : IAudioCaptureSource
        {
            private readonly Lock _lifetime = new();
            private readonly CancellationTokenSource _stop = new();
            private bool _disposed;
            private bool _running;

            public AudioCaptureFormat Format { get; } = new(48000, 2, 32, true);

            public void Dispose()
            {
                lock (_lifetime)
                {
                    if (_disposed) return;
                    _disposed = true;
                    _stop.Cancel();
                    _stop.Dispose();
                }
            }

            public async Task RunAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> consume,
                CancellationToken token)
            {
                CancellationTokenSource capture;
                lock (_lifetime)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_running) throw new InvalidOperationException("Audio capture already started.");
                    _running = true;
                    capture = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
                }

                using (capture)
                {
                    var stop = capture.Token;
                    await Task.Factory.StartNew(() => PulseAudio.Capture(device, consume, stop), stop,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                }
            }
        }
    }
}
