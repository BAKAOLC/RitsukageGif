using System.Runtime.InteropServices;

namespace RitsukageGif.Desktop
{
    // ReSharper disable once ClassCannotBeInstantiated
    internal sealed unsafe partial class PulseAudio
    {
        private const string Library = "libpulse.so.0";
        private const int ContextReady = 4;
        private const int StreamReady = 2;
        private const int Float32Le = 5;
        private const int AdjustLatency = 0x2000;

        [LibraryImport(Library, EntryPoint = "pa_get_library_version")]
        private static partial nint LibraryVersion();

        [LibraryImport(Library, EntryPoint = "pa_mainloop_new")]
        private static partial nint MainloopNew();

        [LibraryImport(Library, EntryPoint = "pa_mainloop_get_api")]
        private static partial nint MainloopApi(nint loop);

        [LibraryImport(Library, EntryPoint = "pa_mainloop_prepare")]
        private static partial int MainloopPrepare(nint loop, int timeout);

        [LibraryImport(Library, EntryPoint = "pa_mainloop_poll")]
        private static partial int MainloopPoll(nint loop);

        [LibraryImport(Library, EntryPoint = "pa_mainloop_dispatch")]
        private static partial int MainloopDispatch(nint loop);

        [LibraryImport(Library, EntryPoint = "pa_mainloop_wakeup")]
        private static partial void MainloopWakeup(nint loop);

        [LibraryImport(Library, EntryPoint = "pa_mainloop_free")]
        private static partial void MainloopFree(nint loop);

        [LibraryImport(Library, EntryPoint = "pa_context_new", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint ContextNew(nint api, string name);

        [LibraryImport(Library, EntryPoint = "pa_context_connect")]
        private static partial int ContextConnect(nint context, nint server, int flags, nint spawnApi);

        [LibraryImport(Library, EntryPoint = "pa_context_get_state")]
        private static partial int ContextState(nint context);

        [LibraryImport(Library, EntryPoint = "pa_context_disconnect")]
        private static partial void ContextDisconnect(nint context);

        [LibraryImport(Library, EntryPoint = "pa_context_unref")]
        private static partial void ContextUnref(nint context);

        [LibraryImport(Library, EntryPoint = "pa_context_get_server_info")]
        private static partial nint ServerQuery(nint context,
            delegate* unmanaged<nint, ServerInfo*, nint, void> callback,
            nint data);

        [LibraryImport(Library, EntryPoint = "pa_context_get_source_info_list")]
        private static partial nint SourcesQuery(nint context,
            delegate* unmanaged<nint, SourceInfo*, int, nint, void> callback, nint data);

        [LibraryImport(Library, EntryPoint = "pa_operation_get_state")]
        private static partial int OperationState(nint operation);

        [LibraryImport(Library, EntryPoint = "pa_operation_cancel")]
        private static partial void OperationCancel(nint operation);

        [LibraryImport(Library, EntryPoint = "pa_operation_unref")]
        private static partial void OperationUnref(nint operation);

        [LibraryImport(Library, EntryPoint = "pa_stream_new", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint StreamNew(nint context, string name, in SampleSpec sample, nint map);

        [LibraryImport(Library, EntryPoint = "pa_stream_connect_record", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int StreamConnectRecord(nint stream, string device, in BufferAttributes attributes,
            int flags);

        [LibraryImport(Library, EntryPoint = "pa_stream_get_state")]
        private static partial int StreamState(nint stream);

        [LibraryImport(Library, EntryPoint = "pa_stream_peek")]
        private static partial int StreamPeek(nint stream, out nint data, out nuint bytes);

        [LibraryImport(Library, EntryPoint = "pa_stream_drop")]
        private static partial int StreamDrop(nint stream);

        [LibraryImport(Library, EntryPoint = "pa_stream_disconnect")]
        private static partial int StreamDisconnect(nint stream);

        [LibraryImport(Library, EntryPoint = "pa_stream_unref")]
        private static partial void StreamUnref(nint stream);

        [StructLayout(LayoutKind.Sequential)]
        private struct SampleSpec
        {
            public int Format;
            public uint SampleRate;
            public byte Channels;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BufferAttributes
        {
            public uint MaximumLength, TargetLength, PreBuffer, MinimumRequest, FragmentSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct ServerInfo
        {
            public readonly nint User, Host, Version, Server;
            public readonly SampleSpec Sample;
            public readonly nint DefaultSink, DefaultSource;
        }

        // pa_channel_map and pa_cvolume each contain a channel count followed by
        // a naturally aligned array of PA_CHANNELS_MAX (32) 32-bit values.
        [StructLayout(LayoutKind.Sequential, Size = 132)]
        private readonly struct ChannelValues;

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct SourceInfo
        {
            public readonly nint Name;
            public readonly uint Index;
            public readonly nint Description;
            public readonly SampleSpec Sample;
            public readonly ChannelValues ChannelMap;
            public readonly uint Owner;
            public readonly ChannelValues Volume;
            public readonly int Muted;
            public readonly uint MonitorOfSink;
            public readonly nint MonitorOfSinkName;
        }
    }
}
