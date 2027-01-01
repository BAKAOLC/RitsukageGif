using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RitsukageGif.Desktop
{
    internal static unsafe partial class RecordingCameraNative
    {
        internal const string Format = "native";
        private const string Library = "RitsukageMedia";

        internal static RecordingCameraCatalogResult? TryList()
        {
            var devices = new List<RecordingCameraDevice>();
            var context = GCHandle.Alloc(devices);
            try
            {
                var status = List(&AddDevice, GCHandle.ToIntPtr(context));
                return status < 0 ? new([], UiText.Get("RecordingCameraUnavailable")) : new(devices, null);
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                                              or BadImageFormatException)
            {
                return null;
            }
            finally
            {
                context.Free();
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void AddDevice(nint context, nint identifier, nint name)
        {
            var devices = (List<RecordingCameraDevice>)GCHandle.FromIntPtr(context).Target!;
            var id = Marshal.PtrToStringUTF8(identifier)!;
            devices.Add(new(id, Marshal.PtrToStringUTF8(name) ?? id, Format, id, devices.Count));
        }

        internal static bool Matches(RecordingCameraDevice device, string saved)
        {
            if (device.Id == saved) return true;
            if (OperatingSystem.IsWindows())
                return WindowsId(device.Id).Equals(WindowsId(saved), StringComparison.OrdinalIgnoreCase);
            return OperatingSystem.IsMacOS() && device.InputFormat == Format &&
                   int.TryParse(saved, out var index) && device.Index == index;
        }

        private static ReadOnlySpan<char> WindowsId(string id)
        {
            const string prefix = "@device_pnp_";
            return id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? id.AsSpan(prefix.Length) : id;
        }

        internal static void Capture(RecordingCameraDevice device, Action<PreviewFrame> publish,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = Open(device.Input, out var handle, out var width, out var height);
            if (result < 0) throw Unavailable(result);
            try
            {
                var length = checked(width * height * 4);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var pixels = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        var started = Stopwatch.GetTimestamp();
                        do
                        {
                            fixed (byte* bgra = pixels) result = ReadFrame(handle, bgra, 100);
                            token.ThrowIfCancellationRequested();
                            if (result < 0) throw Unavailable(result);
                            if (result != 0 && Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                                throw new IOException(UiText.Get("RecordingCameraUnavailable"));
                        } while (result != 0);
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(pixels);
                        throw;
                    }

                    publish(new(pixels, width, height, 0));
                }
            }
            finally
            {
                Close(handle);
            }
        }

        private static IOException Unavailable(int status)
        {
            return new(UiText.Get("RecordingCameraUnavailable"), Marshal.GetExceptionForHR(status));
        }

        [LibraryImport(Library, EntryPoint = "rg_camera_list")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int List(delegate* unmanaged[Cdecl]<nint, nint, nint, void> add, nint context);

        [LibraryImport(Library, EntryPoint = "rg_camera_open", StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int Open(string id, out nint camera, out int width, out int height);

        [LibraryImport(Library, EntryPoint = "rg_camera_frame")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial int ReadFrame(nint camera, byte* pixels, int timeout);

        [LibraryImport(Library, EntryPoint = "rg_camera_close")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        private static partial void Close(nint camera);
    }
}
