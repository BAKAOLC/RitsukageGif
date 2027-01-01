using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PulseAudio : IDisposable
    {
        private const int Rate = 48000;
        private const int FrameBytes = 8;
        private readonly nint _loop;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _wakeup;
        private nint _context;
        private nint _stream;

        private PulseAudio(CancellationToken token)
        {
            _token = token;
            _loop = MainloopNew();
            if (_loop == 0) throw Unavailable();
            _wakeup = token.Register(() => MainloopWakeup(_loop));
        }

        internal static bool Available { get; } = CheckLibrary();

        public void Dispose()
        {
            _wakeup.Dispose();
            if (_stream != 0)
            {
                _ = StreamDisconnect(_stream);
                StreamUnref(_stream);
            }

            if (_context != 0)
            {
                ContextDisconnect(_context);
                ContextUnref(_context);
            }

            MainloopFree(_loop);
        }

        private static bool CheckLibrary()
        {
            if (!OperatingSystem.IsLinux()) return false;
            try
            {
                return LibraryVersion() != 0;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        private static IOException Unavailable()
        {
            return new(UiText.Get("VideoAudioUnavailable"));
        }

        private void Connect()
        {
            _token.ThrowIfCancellationRequested();
            _context = ContextNew(MainloopApi(_loop), "RitsukageGif");
            if (_context == 0 || ContextConnect(_context, 0, 0, 0) < 0) throw Unavailable();
            while (ContextState(_context) < ContextReady) Pump();
        }

        private void Pump()
        {
            // prepare() drains the wakeup pipe. Recheck cancellation afterwards so
            // stopping an idle monitor cannot leave the capture worker in poll().
            if (MainloopPrepare(_loop, -1) < 0) throw Unavailable();
            if (_token.IsCancellationRequested) MainloopWakeup(_loop);
            if (MainloopPoll(_loop) < 0 || MainloopDispatch(_loop) < 0) throw Unavailable();
            _token.ThrowIfCancellationRequested();
            if (ContextState(_context) > ContextReady) throw Unavailable();
            if (_stream != 0 && StreamState(_stream) > StreamReady)
                throw new IOException(UiText.Get("VideoAudioEnded"));
        }

        internal static IReadOnlyList<AudioCaptureDevice> Enumerate(bool systemAudio, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var pulse = new PulseAudio(deadline.Token);
                pulse.Connect();
                return pulse.QueryDevices(systemAudio);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException(UiText.Get("VideoAudioUnavailable"));
            }
        }

        private unsafe List<AudioCaptureDevice> QueryDevices(bool systemAudio)
        {
            var catalog = new DeviceCatalog(systemAudio);
            var handle = GCHandle.Alloc(catalog);
            try
            {
                Wait(ServerQuery(_context, &ReadServer, GCHandle.ToIntPtr(handle)));
                Wait(SourcesQuery(_context, &ReadSource, GCHandle.ToIntPtr(handle)));
                if (!catalog.Complete) throw Unavailable();
                return catalog.Devices;
            }
            finally
            {
                handle.Free();
            }
        }

        private void Wait(nint operation)
        {
            if (operation == 0) throw Unavailable();
            try
            {
                while (OperationState(operation) == 0) Pump();
                if (OperationState(operation) != 1) throw Unavailable();
            }
            finally
            {
                if (OperationState(operation) == 0) OperationCancel(operation);
                OperationUnref(operation);
            }
        }

        [UnmanagedCallersOnly]
        private static unsafe void ReadServer(nint context, ServerInfo* info, nint data)
        {
            if (info == null) return;
            var catalog = (DeviceCatalog)GCHandle.FromIntPtr(data).Target!;
            catalog.Default = Marshal.PtrToStringUTF8(catalog.SystemAudio ? info->DefaultSink : info->DefaultSource);
        }

        [UnmanagedCallersOnly]
        private static unsafe void ReadSource(nint context, SourceInfo* info, int end, nint data)
        {
            var catalog = (DeviceCatalog)GCHandle.FromIntPtr(data).Target!;
            if (end != 0)
            {
                catalog.Complete = end > 0;
                return;
            }

            if (info->MonitorOfSink != uint.MaxValue != catalog.SystemAudio) return;
            var id = Marshal.PtrToStringUTF8(info->Name)!;
            var selected = catalog.SystemAudio ? Marshal.PtrToStringUTF8(info->MonitorOfSinkName) : id;
            catalog.Devices.Add(new(id, Marshal.PtrToStringUTF8(info->Description) ?? id,
                IsDefault: selected is not null && selected == catalog.Default));
        }

        internal static void Capture(string device, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> consume,
            CancellationToken token)
        {
            var started = Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var pulse = new PulseAudio(deadline.Token);
                pulse.Connect();
                pulse.OpenStream(device);
                deadline.CancelAfter(Timeout.Infinite);
                pulse.ReadPackets(started, consume);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException(UiText.Get("VideoAudioUnavailable"));
            }
        }

        private void OpenStream(string device)
        {
            var spec = new SampleSpec { Format = Float32Le, SampleRate = Rate, Channels = 2 };
            _stream = StreamNew(_context, "Recording", spec, 0);
            var attributes = new BufferAttributes
            {
                MaximumLength = uint.MaxValue, TargetLength = uint.MaxValue, PreBuffer = uint.MaxValue,
                MinimumRequest = uint.MaxValue, FragmentSize = Rate / 50 * FrameBytes,
            };
            if (_stream == 0 || StreamConnectRecord(_stream, device, attributes, AdjustLatency) < 0)
                throw Unavailable();
            while (StreamState(_stream) < StreamReady) Pump();
        }

        private void ReadPackets(long started, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> consume)
        {
            var buffer = new byte[Rate / 10 * FrameBytes];
            var first = true;
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                if (StreamPeek(_stream, out var data, out var bytes) < 0)
                    throw new IOException(UiText.Get("VideoAudioEnded"));
                if (bytes == 0)
                {
                    Pump();
                    continue;
                }

                var size = checked((int)bytes);
                if (first)
                {
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                    var missing = (int)(elapsed * Rate) - size / FrameBytes;
                    if (missing > 0) Write(0, missing * FrameBytes);
                    first = false;
                }

                // A hole is reported as a non-empty fragment without a data pointer.
                // Keep its duration so loopback and microphone tracks stay aligned.
                Write(data, size);
                if (StreamDrop(_stream) < 0) throw new IOException(UiText.Get("VideoAudioEnded"));
            }

            void Write(nint source, int size)
            {
                for (var offset = 0; offset < size; offset += buffer.Length)
                {
                    _token.ThrowIfCancellationRequested();
                    var length = Math.Min(size - offset, buffer.Length);
                    if (source == 0) buffer.AsSpan(0, length).Clear();
                    else Marshal.Copy(source + offset, buffer, 0, length);
                    var write = consume(buffer.AsMemory(0, length), _token);
                    if (write.IsCompleted) write.GetAwaiter().GetResult();
                    else write.AsTask().GetAwaiter().GetResult();
                }
            }
        }

        private sealed class DeviceCatalog(bool systemAudio)
        {
            public bool SystemAudio => systemAudio;
            public string? Default { get; set; }
            public bool Complete { get; set; }
            public List<AudioCaptureDevice> Devices { get; } = [];
        }
    }
}
