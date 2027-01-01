using System.Runtime.InteropServices;

namespace RitsukageGif.Desktop
{
    internal static partial class LinuxDesktop
    {
        internal const string Glib = "libglib-2.0.so.0";
        private const string Gio = "libgio-2.0.so.0";
        private const string FileManager = "org.freedesktop.FileManager1";

        internal static bool TryOpen(string path)
        {
            try
            {
                return LaunchDefault(new Uri(path).AbsoluteUri, 0, 0) != 0;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        internal static unsafe bool TryReveal(string path)
        {
            try
            {
                const int sessionBus = 2;
                var connection = BusGet(sessionBus, 0, 0);
                if (connection == 0) return false;
                try
                {
                    var uri = VariantString(new Uri(path).AbsoluteUri);
                    var parameters = stackalloc nint[2];
                    parameters[0] = VariantArray(0, in uri, 1);
                    parameters[1] = VariantString("");
                    // ShowItems accepts (as,s). Each container takes its children's
                    // floating references and the call consumes the final tuple.
                    var reply = Call(connection, FileManager, "/org/freedesktop/FileManager1", FileManager,
                        "ShowItems", VariantTuple(parameters, 2), 0, 0, 3000, 0, 0);
                    if (reply == 0) return false;
                    VariantUnref(reply);
                    return true;
                }
                finally
                {
                    Unref(connection);
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        [LibraryImport(Gio, EntryPoint = "g_app_info_launch_default_for_uri",
            StringMarshalling = StringMarshalling.Utf8)]
        private static partial int LaunchDefault(string uri, nint context, nint error);

        [LibraryImport(Gio, EntryPoint = "g_bus_get_sync")]
        private static partial nint BusGet(int type, nint cancellation, nint error);

        [LibraryImport(Gio, EntryPoint = "g_dbus_connection_call_sync", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint Call(nint connection, string bus, string path, string name, string method,
            nint parameters, nint replyType, int flags, int timeout, nint cancellation, nint error);

        [LibraryImport(Glib, EntryPoint = "g_variant_new_string", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint VariantString(string value);

        [LibraryImport(Glib, EntryPoint = "g_variant_new_array")]
        private static partial nint VariantArray(nint type, in nint item, nuint count);

        [LibraryImport(Glib, EntryPoint = "g_variant_new_tuple")]
        private static unsafe partial nint VariantTuple(nint* children, nuint count);

        [LibraryImport(Glib, EntryPoint = "g_variant_unref")]
        private static partial void VariantUnref(nint variant);

        [LibraryImport(Gio, EntryPoint = "g_cancellable_new")]
        internal static partial nint NewCancellation();

        [LibraryImport(Gio, EntryPoint = "g_cancellable_cancel")]
        internal static partial void Cancel(nint cancellation);

        [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_unref")]
        internal static partial void Unref(nint value);
    }
}
