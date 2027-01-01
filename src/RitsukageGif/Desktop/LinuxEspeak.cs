using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace RitsukageGif.Desktop
{
    internal static unsafe partial class LinuxEspeak
    {
        private const string Library = "libespeak-ng.so.1";
        private const int Synchronous = 2;
        private const int DoNotExit = 0x8000;
        private const uint Utf8WithEndPause = 0x1001;
        private static readonly int Rate = StartEngine();

        // eSpeak owns one global voice and callback. SpeechProcess serializes
        // segments in an isolated worker and requests synchronous synthesis.
        private static WaveOutput? _output;

        private static int StartEngine()
        {
            if (!OperatingSystem.IsLinux()) return 0;
            try
            {
                var rate = Initialize(Synchronous, 0, 0, DoNotExit);
                if (rate > 0) SetCallback(&Receive);
                return rate;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                return 0;
            }
        }

        internal static List<SpeechVoice>? Voices()
        {
            if (Rate <= 0) return null;
            var entries = ListVoices(0);
            if (entries == null) return null;
            var voices = new List<SpeechVoice>();
            for (var i = 0; entries[i] != null; ++i)
            {
                var entry = entries[i];
                var tags = new List<string>();
                // Each entry starts with the language priority followed by its
                // zero-terminated tag. A zero priority terminates the list.
                for (var p = entry->Languages; *p != 0;)
                {
                    var tag = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(++p);
                    tags.Add(Encoding.UTF8.GetString(tag));
                    p += tag.Length + 1;
                }

                if (tags.Count == 0) continue;
                var id = Marshal.PtrToStringUTF8(entry->Identifier)!;
                voices.Add(new(id, Marshal.PtrToStringUTF8(entry->Name) ?? id, tags[0], [.. tags.Skip(1)]));
            }

            return voices;
        }

        internal static bool TrySynthesize(string text, string voice, string path, CancellationToken token)
        {
            if (Rate <= 0 || SetVoice(voice) != 0) return false;
            token.ThrowIfCancellationRequested();
            using var file = File.Create(path);
            file.Position = 44;
            var output = new WaveOutput(file, token);
            _output = output;
            try
            {
                var length = (nuint)Encoding.UTF8.GetByteCount(text) + 1;
                var result = Synth(text, length, 0, 1, 0, Utf8WithEndPause, 0, 0);
                output.Failure?.Throw();
                token.ThrowIfCancellationRequested();
                if (result != 0 || file.Position == 44) return false;
                var size = checked((int)file.Position - 44);
                file.Position = 0;
                using var writer = new BinaryWriter(file, Encoding.UTF8, true);
                writer.Write("RIFF"u8);
                writer.Write(36 + size);
                writer.Write("WAVEfmt "u8);
                writer.Write(16);
                writer.Write((ushort)1);
                writer.Write((ushort)1);
                writer.Write(Rate);
                writer.Write(Rate * sizeof(short));
                writer.Write((ushort)sizeof(short));
                writer.Write((ushort)16);
                writer.Write("data"u8);
                writer.Write(size);
                return true;
            }
            finally
            {
                _output = null;
            }
        }

        [UnmanagedCallersOnly]
        private static int Receive(short* samples, int count, nint events)
        {
            var output = _output;
            if (output is null || output.Token.IsCancellationRequested) return 1;
            if (samples == null || count == 0) return 0;
            try
            {
                output.Stream.Write(new(samples, count * sizeof(short)));
                return 0;
            }
            catch (Exception error)
            {
                output.Failure = ExceptionDispatchInfo.Capture(error);
                return 1;
            }
        }

        [LibraryImport(Library, EntryPoint = "espeak_Initialize")]
        private static partial int Initialize(int output, int bufferLength, nint path, int options);

        [LibraryImport(Library, EntryPoint = "espeak_SetSynthCallback")]
        private static partial void SetCallback(delegate* unmanaged<short*, int, nint, int> callback);

        [LibraryImport(Library, EntryPoint = "espeak_ListVoices")]
        private static partial Voice** ListVoices(nint filter);

        [LibraryImport(Library, EntryPoint = "espeak_SetVoiceByName", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int SetVoice(string voice);

        [LibraryImport(Library, EntryPoint = "espeak_Synth", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Synth(string text, nuint size, uint position, int positionType, uint endPosition,
            uint flags, nint identifier, nint data);

        private sealed record WaveOutput(Stream Stream, CancellationToken Token)
        {
            internal ExceptionDispatchInfo? Failure { get; set; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct Voice
        {
            public readonly nint Name;
            public readonly byte* Languages;
            public readonly nint Identifier;
        }
    }
}
