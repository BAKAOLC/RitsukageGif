using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RitsukageGif.Core
{
    /// <summary>Small first-party video writer backed by the platform media stack.</summary>
    public sealed partial class NativeVideoWriter : IDisposable
    {
        private const string Library = "RitsukageMedia";
        private const int H264 = 1;
        private const int Aac = 2;
        private const int Hevc10 = 4;
        private const int Vp9 = 8;
        private const int Opus = 16;

        private static readonly Lazy<int> CapabilityBits =
            new(QueryCapabilities, LazyThreadSafetyMode.ExecutionAndPublication);

        private bool _finished;
        private nint _handle;

        private NativeVideoWriter(nint handle)
        {
            _handle = handle;
        }

        public static bool IsAvailable => (Capabilities & H264) != 0;
        public static bool AudioAvailable => (Capabilities & Aac) != 0;
        public static bool HdrAvailable => (Capabilities & Hevc10) != 0;
        public static bool WebMAvailable => (Capabilities & Vp9) != 0;
        public static bool WebMAudioAvailable => (Capabilities & Opus) != 0;
        private static int Capabilities => CapabilityBits.Value;

        public void Dispose()
        {
            var handle = _handle;
            _handle = 0;
            if (handle != 0)
                try
                {
                    CloseWriter(handle);
                }
                catch (DllNotFoundException)
                {
                }
                catch (EntryPointNotFoundException)
                {
                }
        }

        private static int QueryCapabilities()
        {
            try
            {
                return GetCapabilities();
            }
            catch (DllNotFoundException)
            {
                return 0;
            }
            catch (EntryPointNotFoundException)
            {
                return 0;
            }
            catch (BadImageFormatException)
            {
                return 0;
            }
        }

        public static bool CanRecord(OutputColorMode mode, bool audio)
        {
            return CanRecord(VideoContainer.Mp4, mode, audio);
        }

        public static bool CanRecord(VideoContainer container, OutputColorMode mode, bool audio)
        {
            var video = (container, mode) switch
            {
                (VideoContainer.Mp4, OutputColorMode.Sdr) => H264,
                (VideoContainer.Mp4, OutputColorMode.Hdr) => Hevc10,
                (VideoContainer.Mp4, OutputColorMode.Both) => H264 | Hevc10,
                (VideoContainer.WebM, OutputColorMode.Sdr) => Vp9,
                _ => 0,
            };
            if (video == 0) return false;
            if (audio) video |= container == VideoContainer.Mp4 ? Aac : Opus;
            return (Capabilities & video) == video;
        }

        public static NativeVideoWriter? TryCreate(string path, int width, int height, int fps, int quality,
            bool hdr, int tracks)
        {
            return TryCreate(path, width, height, fps, quality, VideoContainer.Mp4, hdr, tracks);
        }

        public static NativeVideoWriter? TryCreate(string path, int width, int height, int fps, int quality,
            VideoContainer container, bool hdr, int tracks)
        {
            if (!CanRecord(container, hdr ? OutputColorMode.Hdr : OutputColorMode.Sdr, tracks != 0)) return null;
            try
            {
                var status = OpenWriter(path, width, height, fps, Math.Clamp(quality, 0, 100),
                    hdr ? 1 : 0, tracks, out var handle);
                if (status < 0 || handle == 0) return null;
                return new(handle);
            }
            catch (DllNotFoundException)
            {
                return null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
            catch (BadImageFormatException)
            {
                return null;
            }
        }

        private static float Sample(ReadOnlySpan<byte> bytes, AudioCaptureFormat format)
        {
            if (format.IsFloat)
                return format.BitsPerSample switch
                {
                    32 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes)),
                    64 => (float)BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes)),
                    _ => 0,
                };
            return format.BitsPerSample switch
            {
                8 => (bytes[0] - 128) / 128f,
                16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
                24 => (bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) |
                       ((bytes[2] & 0x80) == 0 ? 0 : unchecked((int)0xff000000))) / 8388608f,
                32 => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f,
                _ => 0,
            };
        }

        public unsafe void WriteVideo(ReadOnlySpan<byte> pixels, long frameIndex)
        {
            ObjectDisposedException.ThrowIf(_handle == 0, this);
            fixed (byte* pointer = pixels)
            {
                var status = WriteVideoFrame(_handle, pointer, pixels.Length, frameIndex);
                ThrowIfFailed(status, "video frame");
            }
        }

        public unsafe void WriteAudio(int track, ReadOnlySpan<float> stereo, int frameCount)
        {
            ObjectDisposedException.ThrowIf(_handle == 0, this);
            if (frameCount <= 0) return;
            if (stereo.Length < checked(frameCount * 2))
                throw new ArgumentException("Audio buffer is too short.", nameof(stereo));
            fixed (float* pointer = stereo)
            {
                var status = WriteAudioSamples(_handle, track, pointer, checked(frameCount * 2));
                ThrowIfFailed(status, "audio samples");
            }
        }

        public void Finish()
        {
            if (_handle == 0 || _finished) return;
            var status = FinishWriter(_handle);
            _finished = true;
            ThrowIfFailed(status, "video writer");
        }

        private static void ThrowIfFailed(int status, string operation)
        {
            if (status >= 0) return;
            throw new IOException($"Native media writer failed during {operation} (0x{status:X8}).");
        }

        [LibraryImport(Library, EntryPoint = "rg_capabilities")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int GetCapabilities();

        [LibraryImport(Library, EntryPoint = "rg_writer_open", StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int OpenWriter(string path, int width, int height, int fps, int quality,
            int hdr, int tracks, out nint handle);

        [LibraryImport(Library, EntryPoint = "rg_writer_video")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe partial int WriteVideoFrame(nint handle, byte* pixels, int bytes, long frameIndex);

        [LibraryImport(Library, EntryPoint = "rg_writer_audio")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe partial int WriteAudioSamples(nint handle, int track, float* stereo, int sampleCount);

        [LibraryImport(Library, EntryPoint = "rg_writer_finish")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int FinishWriter(nint handle);

        [LibraryImport(Library, EntryPoint = "rg_writer_close")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial void CloseWriter(nint handle);

        internal readonly record struct Frame(byte[]? Sdr, ReadOnlyMemory<byte> Hdr, byte[]? PackedHdr = null);

        internal sealed class AudioConverter(AudioCaptureFormat format)
        {
            internal const int Rate = 48000;
            private byte[] _packet = [];
            private int _pending;
            private long _phase;
            private float[] _stereo = [];

            internal ReadOnlySpan<float> Convert(ReadOnlySpan<byte> bytes)
            {
                var sampleBytes = format.BitsPerSample / 8;
                var frameBytes = sampleBytes * format.Channels;
                // A pipe read can stop in the middle of a PCM frame.
                if (_pending > 0)
                {
                    _packet.AsSpan(_packet.Length - _pending).CopyTo(_packet);
                    var size = checked(_pending + bytes.Length);
                    if (_packet.Length < size) Array.Resize(ref _packet, size);
                    bytes.CopyTo(_packet.AsSpan(_pending));
                    bytes = _packet.AsSpan(0, size);
                }

                _pending = bytes.Length % frameBytes;
                if (_pending > 0)
                {
                    // Preserve the tail separately from the current packet while its samples are being read.
                    if (_packet.Length < frameBytes) Array.Resize(ref _packet, frameBytes);
                    bytes[^_pending..].CopyTo(_packet.AsSpan(_packet.Length - _pending));
                    bytes = bytes[..^_pending];
                }

                if (format is { SampleRate: Rate, Channels: 2, IsFloat: true, BitsPerSample: 32 })
                    return MemoryMarshal.Cast<byte, float>(bytes);

                // Carry the fractional source position into the next packet instead of rounding each block.
                var end = (long)(bytes.Length / frameBytes) * Rate;
                var count = checked((int)((end - _phase + format.SampleRate - 1) / format.SampleRate) * 2);
                if (_stereo.Length < count) _stereo = new float[count];
                for (var index = 0; index < count; index += 2)
                {
                    var offset = (int)(_phase / Rate) * frameBytes;
                    _stereo[index] = Sample(bytes.Slice(offset, sampleBytes), format);
                    _stereo[index + 1] = format.Channels == 1
                        ? _stereo[index]
                        : Sample(bytes.Slice(offset + sampleBytes, sampleBytes), format);
                    _phase += format.SampleRate;
                }

                _phase -= end;
                return _stereo.AsSpan(0, count);
            }
        }
    }
}
