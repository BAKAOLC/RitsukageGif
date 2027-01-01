using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RitsukageGif.Desktop
{
    internal sealed partial class NativeReviewAudio : IDisposable
    {
        private const string Library = "RitsukageMedia";
        private nint _reader;

        internal unsafe NativeReviewAudio(string path, double start, double end, double speed, int tracks,
            IReadOnlyList<RecordingAudioTrackMix> mix)
        {
            var gains = new float[tracks];
            if (mix.Count == 0) Array.Fill(gains, 1);
            foreach (var track in mix)
                gains[track.StreamIndex - 1] = track.Muted ? 0 : (float)track.Gain;
            fixed (float* data = gains)
                Marshal.ThrowExceptionForHR(OpenAudio(path, (long)(start * 1000), (long)(end * 1000), speed,
                    data, tracks, out _reader));
        }

        public void Dispose()
        {
            if (_reader == 0) return;
            CloseAudio(_reader);
            _reader = 0;
        }

        internal unsafe int Read(Span<float> samples)
        {
            fixed (float* data = samples)
            {
                Marshal.ThrowExceptionForHR(ReadAudio(_reader, data, samples.Length / 2, out var frames));
                return frames * 2;
            }
        }

        [LibraryImport(Library, EntryPoint = "rg_audio_open", StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe partial int OpenAudio(string path, long start, long end, double speed, float* gains,
            int tracks, out nint reader);

        [LibraryImport(Library, EntryPoint = "rg_audio_read")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe partial int ReadAudio(nint reader, float* samples, int capacity, out int frames);

        [LibraryImport(Library, EntryPoint = "rg_audio_close")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial void CloseAudio(nint reader);
    }
}
