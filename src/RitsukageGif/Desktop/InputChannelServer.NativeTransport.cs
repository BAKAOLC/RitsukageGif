using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace RitsukageGif.Desktop
{
    internal sealed partial class InputChannelServer
    {
        private void DecodeTransport(InputChannelOptions options, Stream stream, FrameTimeline timeline,
            CancellationToken token)
        {
            var length = checked(options.Width * options.Height * 4);
            // The system decoder owns its BGRA output. Charge the same receiver
            // budget as the pipe path without allocating a second decoded frame.
            var reservation = ReservePayload(length);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var reads = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var decoder = new NativeTransport(stream, timeline, length,
                    TimeSpan.FromSeconds(options.IdleTimeoutSeconds), deadline, reads);
                decoder.Run(options.Width, options.Height, token);
            }
            finally
            {
                Interlocked.Add(ref _incomingBytes, -reservation);
            }
        }

        private sealed unsafe partial class NativeTransport(
            Stream stream,
            FrameTimeline timeline,
            int length,
            TimeSpan timeout,
            CancellationTokenSource deadline,
            CancellationTokenSource reads)
        {
            private const string Library = "RitsukageMedia";
            private readonly byte[] _input = new byte[65536];
            private ExceptionDispatchInfo? _failure;

            internal static bool Available
            {
                get
                {
                    try
                    {
                        return Probe() == 1;
                    }
                    catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                                                      or BadImageFormatException)
                    {
                        return false;
                    }
                }
            }

            internal void Run(int width, int height, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var handle = GCHandle.Alloc(this);
                try
                {
                    deadline.CancelAfter(timeout);
                    var result = Decode(width, height, GCHandle.ToIntPtr(handle), &Read, &Publish);
                    token.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException(UiText.Get("InvalidFrameBuffer"));
                    _failure?.Throw();
                    if (result < 0) throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
                }
                finally
                {
                    // decode() returns only after both native callbacks have stopped.
                    handle.Free();
                }
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
            private static int Read(nint context, byte* data, int capacity)
            {
                var session = (NativeTransport)GCHandle.FromIntPtr(context).Target!;
                try
                {
                    return session.ReadBytes(data, capacity);
                }
                catch (Exception error)
                {
                    return session.Failed(error);
                }
            }

            private int ReadBytes(byte* data, int capacity)
            {
                if (data == null)
                {
                    // A decoder shutting down can interrupt an outstanding network read.
                    reads.Cancel();
                    return 0;
                }

                var buffer = _input.AsMemory(0, Math.Min(capacity, _input.Length));
                var pending = stream.ReadAsync(buffer, reads.Token);
                var count = pending.IsCompleted
                    ? pending.GetAwaiter().GetResult()
                    : pending.AsTask().GetAwaiter().GetResult();
                buffer.Span[..count].CopyTo(new(data, count));
                return count;
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
            private static int Publish(nint context, byte* bgra, double pts)
            {
                var session = (NativeTransport)GCHandle.FromIntPtr(context).Target!;
                try
                {
                    session.PublishFrame(bgra, pts);
                    return 0;
                }
                catch (Exception error)
                {
                    return session.Failed(error);
                }
            }

            private void PublishFrame(byte* bgra, double pts)
            {
                var token = deadline.Token;
                token.ThrowIfCancellationRequested();
                var (timestamp, delay) = timeline.Next(pts);
                if (delay > TimeSpan.Zero && token.WaitHandle.WaitOne(delay)) token.ThrowIfCancellationRequested();
                timeline.Publish(new(bgra, length), timestamp);
                deadline.CancelAfter(timeout);
            }

            private int Failed(Exception error)
            {
                if (!reads.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(error), null);
                    reads.Cancel();
                }

                return -1;
            }

            [LibraryImport(Library, EntryPoint = "rg_ts_available")]
            [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
            private static partial int Probe();

            [LibraryImport(Library, EntryPoint = "rg_ts_decode")]
            [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
            private static partial int Decode(int width, int height, nint context,
                delegate* unmanaged[Cdecl]<nint, byte*, int, int> read,
                delegate* unmanaged[Cdecl]<nint, byte*, double, int> publish);
        }
    }
}
