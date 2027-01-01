using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RitsukageGif.Core
{
    public sealed partial class NativeVideoReader : IDisposable
    {
        private const string Library = "RitsukageMedia";
        private readonly Lock _gate = new();
        private nint _reader;

        private NativeVideoReader(nint reader, int width, int height, long duration, bool hdr, int tracks)
        {
            _reader = reader;
            Width = width;
            Height = height;
            Duration = duration / 1000d;
            FrameRate = GetFrameRate(reader);
            IsHdr = hdr;
            AudioTracks = tracks;
        }

        public int Width { get; }
        public int Height { get; }
        public double Duration { get; }
        public double FrameRate { get; }
        public bool IsHdr { get; }
        public int AudioTracks { get; }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_reader == 0) return;
                CloseReader(_reader);
                _reader = 0;
            }
        }

        public static NativeVideoReader? TryOpen(string path)
        {
            try
            {
                var result = OpenReader(path, out var reader, out var width, out var height, out var duration,
                    out var hdr, out var tracks);
                return result < 0 ? null : new(reader, width, height, duration, hdr != 0, tracks);
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                                              or BadImageFormatException)
            {
                return null;
            }
        }

        public static (int Width, int Height)? TryGetDimensions(string path)
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return null;
            try
            {
                return GetDimensions(path, out var width, out var height) >= 0 && width > 0 && height > 0
                    ? (width, height)
                    : null;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                                              or BadImageFormatException)
            {
                return null;
            }
        }

        public unsafe void ReadFrame(double position, int width, int height, Span<byte> pixels, Span<byte> linear,
            CancellationToken token)
        {
            if (width <= 0 || height <= 0 || pixels.Length < checked(width * height * 4) ||
                (!linear.IsEmpty && linear.Length < checked(width * height * 8)))
                throw new ArgumentException(UiText.Get("InvalidFrameBuffer"));
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_reader == 0, this);
                fixed (byte* bgra = pixels)
                fixed (byte* hdr = linear)
                {
                    var result = GetFrame(_reader, (long)Math.Round(position * 1000), width, height, bgra, hdr);
                    if (result < 0)
                        throw new IOException(UiText.Get("InvalidFrameBuffer"),
                            Marshal.GetExceptionForHR(result));
                }

                token.ThrowIfCancellationRequested();
            }
        }

        [LibraryImport(Library, EntryPoint = "rg_reader_dimensions", StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int GetDimensions(string path, out int width, out int height);

        [LibraryImport(Library, EntryPoint = "rg_reader_open", StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int OpenReader(string path, out nint reader, out int width, out int height,
            out long duration, out int hdr, out int tracks);

        [LibraryImport(Library, EntryPoint = "rg_reader_frame")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe partial int GetFrame(nint reader, long position, int width, int height,
            byte* pixels, byte* hdr);

        [LibraryImport(Library, EntryPoint = "rg_reader_fps")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial double GetFrameRate(nint reader);

        [LibraryImport(Library, EntryPoint = "rg_reader_close")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial void CloseReader(nint reader);
    }
}
