using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace RitsukageGif.Core
{
    internal sealed class HdrVideoFrameSource(
        IFrameSource owner,
        IColorFrameSource source,
        VideoRecordingOptions options) : IReusableFrameSource, IRecordingCaptureMetadataSource
    {
        private static readonly ushort[] PqValues = CreatePqValues();
        private byte[]? _sdrBuffer;

        internal long CaptureTimestamp { get; private set; }
        internal CaptureAlphaMode HdrAlphaMode { get; private set; }
        internal CaptureAlphaMode SdrAlphaMode { get; private set; }

        public object? CaptureMetadata => (source as IRecordingCaptureMetadataSource)?.CaptureMetadata;

        public byte[] Capture()
        {
            return Capture(CancellationToken.None);
        }

        public byte[] Capture(CancellationToken token)
        {
            return Capture(null, token);
        }

        public void Dispose()
        {
            owner.Dispose();
        }

        public byte[] Capture(byte[]? destination, CancellationToken token)
        {
            var (hdr, originalSdr) = CaptureFrames(token);
            var both = options.ColorMode == OutputColorMode.Both;
            if (options.Profile == VideoRecordingProfile.ReviewIntermediate)
            {
                var stride64 = checked(hdr.Width * 8 * (both ? 2 : 1));
                var length64 = checked(stride64 * hdr.Height);
                var lossless = destination is not null && destination.Length == length64
                    ? destination
                    : new byte[length64];
                for (var y = 0; y < hdr.Height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    hdr.Pixels.Span.Slice(y * hdr.Stride, hdr.Width * 8)
                        .CopyTo(lossless.AsSpan(y * stride64));
                    if (!both) continue;
                    var low = originalSdr.Pixels.Span.Slice(y * originalSdr.Stride, hdr.Width * 4);
                    var row = lossless.AsSpan(y * stride64 + hdr.Width * 8, hdr.Width * 8);
                    for (var x = 0; x < hdr.Width; x++)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(row[(x * 8)..], (ushort)(low[x * 4 + 2] << 8));
                        BinaryPrimitives.WriteUInt16LittleEndian(row[(x * 8 + 2)..], (ushort)(low[x * 4 + 1] << 8));
                        BinaryPrimitives.WriteUInt16LittleEndian(row[(x * 8 + 4)..], (ushort)(low[x * 4] << 8));
                        BinaryPrimitives.WriteUInt16LittleEndian(row[(x * 8 + 6)..], (ushort)(low[x * 4 + 3] << 8));
                    }
                }

                return lossless;
            }

            if (both) _sdrBuffer ??= new byte[checked(hdr.Width * hdr.Height * 4)];
            var sdr = both ? HdrToneMapping.Map(hdr, options.ToneMap, _sdrBuffer, token) : null;
            var stride = checked(hdr.Width * 6 * (both ? 2 : 1));
            var length = checked(stride * hdr.Height);
            var output = destination is not null && destination.Length == length ? destination : new byte[length];
            Parallel.For(0, hdr.Height, new() { CancellationToken = token }, y =>
            {
                var input = MemoryMarshal.Cast<byte, Half>(hdr.Pixels.Span.Slice(y * hdr.Stride, hdr.Width * 8));
                var row = output.AsSpan(y * stride, stride);
                for (var x = 0; x < hdr.Width; x++)
                {
                    var alpha = hdr.AlphaMode == CaptureAlphaMode.Opaque
                        ? 1f
                        : Math.Clamp(Finite((float)input[x * 4 + 3]), 0, 1);
                    var multiplier = hdr.AlphaMode == CaptureAlphaMode.Straight ? alpha : 1;
                    var red = Finite((float)input[x * 4]) * multiplier;
                    var green = Finite((float)input[x * 4 + 1]) * multiplier;
                    var blue = Finite((float)input[x * 4 + 2]) * multiplier;
                    // Linear Rec.709 D65 to linear Rec.2020 D65. scRGB 1.0 is 80 nits.
                    Write(row, x * 6, Pq(.627404f * red + .329283f * green + .043313f * blue));
                    Write(row, x * 6 + 2, Pq(.069097f * red + .919540f * green + .011362f * blue));
                    Write(row, x * 6 + 4, Pq(.016391f * red + .088013f * green + .895595f * blue));
                    if (sdr is null) continue;
                    var pixel = sdr.Pixels.Span.Slice(y * sdr.Stride + x * 4, 4);
                    var opacity = sdr.AlphaMode == CaptureAlphaMode.Opaque ? 255 : pixel[3];
                    var offset = (hdr.Width + x) * 6;
                    Write(row, offset, (ushort)(pixel[2] * opacity * 257 / 255));
                    Write(row, offset + 2, (ushort)(pixel[1] * opacity * 257 / 255));
                    Write(row, offset + 4, (ushort)(pixel[0] * opacity * 257 / 255));
                }
            });
            return output;
        }

        private (CapturedFrame Hdr, CapturedFrame Sdr) CaptureFrames(CancellationToken token)
        {
            var (sdr, hdr, timestamp) = source.CaptureFrames(token);
            CaptureTimestamp = timestamp;
            if (hdr is null) throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable"));
            if (hdr.PixelFormat != CapturePixelFormat.Rgba16FloatScRgb ||
                hdr.Width != options.Capture.Width || hdr.Height != options.Capture.Height ||
                hdr.Stride < checked(hdr.Width * 8) ||
                hdr.Pixels.Length < (long)hdr.Stride * hdr.Height)
                throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
            if (options.Profile == VideoRecordingProfile.Standard && !hdr.ColorInfo.IsHdrSource &&
                !hdr.ColorRegions.Any(region => region.ColorInfo.IsHdrSource))
                throw new NotSupportedException(UiText.Get("HdrRecordingUnavailable"));
            if (options is { ColorMode: OutputColorMode.Both, Profile: VideoRecordingProfile.ReviewIntermediate } &&
                (sdr.PixelFormat != CapturePixelFormat.Bgra8Srgb || sdr.Width != hdr.Width ||
                 sdr.Height != hdr.Height ||
                 sdr.Stride < hdr.Width * 4 || sdr.Pixels.Length < (long)sdr.Stride * hdr.Height))
                throw new InvalidDataException(UiText.Get("InvalidFrameBuffer"));
            HdrAlphaMode = hdr.AlphaMode;
            SdrAlphaMode = sdr.AlphaMode;
            return (hdr, sdr);
        }

        internal NativeVideoWriter.Frame CaptureNative(NativeVideoWriter.Frame spare, CancellationToken token)
        {
            var (hdr, sdr) = CaptureFrames(token);
            byte[]? low = null;
            if (options.ColorMode == OutputColorMode.Both)
            {
                low = spare.Sdr ?? new byte[checked(hdr.Width * hdr.Height * 4)];
                if (options.Profile == VideoRecordingProfile.ReviewIntermediate)
                {
                    var rowBytes = hdr.Width * 4;
                    for (var y = 0; y < hdr.Height; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        sdr.Pixels.Span.Slice(y * sdr.Stride, rowBytes).CopyTo(low.AsSpan(y * rowBytes));
                    }
                }
                else
                {
                    sdr = HdrToneMapping.Map(hdr, options.ToneMap, low, token);
                }

                if (sdr.AlphaMode == CaptureAlphaMode.Straight)
                    for (var x = 0; x < low.Length; x += 4)
                    {
                        var alpha = low[x + 3];
                        if (alpha == 255) continue;
                        low[x] = (byte)((low[x] * alpha + 127) / 255);
                        low[x + 1] = (byte)((low[x + 1] * alpha + 127) / 255);
                        low[x + 2] = (byte)((low[x + 2] * alpha + 127) / 255);
                    }
            }

            var stride = hdr.Width * 8;
            var length = checked(stride * hdr.Height);
            // CapturedFrame keeps its pixels valid across captures. Hand compact FP16 frames directly to the encoder.
            if (hdr.Stride == stride && hdr.AlphaMode != CaptureAlphaMode.Straight)
                return new(low, hdr.Pixels[..length], spare.PackedHdr);

            var output = spare.PackedHdr ?? new byte[length];
            for (var y = 0; y < hdr.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var row = output.AsSpan(y * stride, stride);
                hdr.Pixels.Span.Slice(y * hdr.Stride, stride).CopyTo(row);
                if (hdr.AlphaMode != CaptureAlphaMode.Straight) continue;
                var values = MemoryMarshal.Cast<byte, Half>(row);
                for (var x = 0; x < values.Length; x += 4)
                {
                    var alpha = Math.Clamp(Finite((float)values[x + 3]), 0, 1);
                    if (alpha >= 1) continue;
                    values[x] = (Half)((float)values[x] * alpha);
                    values[x + 1] = (Half)((float)values[x + 1] * alpha);
                    values[x + 2] = (Half)((float)values[x + 2] * alpha);
                }
            }

            return new(low, output, output);
        }

        private static float Finite(float value)
        {
            return float.IsFinite(value) ? value : 0;
        }

        private static ushort Pq(float linear)
        {
            return PqValues[BitConverter.HalfToUInt16Bits((Half)linear)];
        }

        private static ushort[] CreatePqValues()
        {
            var values = new ushort[ushort.MaxValue + 1];
            for (var index = 0; index < values.Length; index++)
                values[index] = EncodePq(Finite((float)BitConverter.UInt16BitsToHalf((ushort)index)));
            return values;
        }

        private static ushort EncodePq(float linear)
        {
            var luminance = Math.Clamp(linear * FrameColorInfo.ScRgbReferenceWhiteNits / 10000f, 0, 1);
            var power = MathF.Pow(luminance, 2610f / 16384);
            var encoded = MathF.Pow((3424f / 4096 + 2413f / 128 * power) / (1 + 2392f / 128 * power), 2523f / 32);
            return (ushort)Math.Clamp((int)MathF.Round(encoded * ushort.MaxValue), 0, ushort.MaxValue);
        }

        private static void Write(Span<byte> destination, int offset, ushort value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], value);
        }
    }
}
