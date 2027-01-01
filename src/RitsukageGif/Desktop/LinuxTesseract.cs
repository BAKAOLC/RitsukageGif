using System.Runtime.InteropServices;
using System.Text;

namespace RitsukageGif.Desktop
{
    internal static unsafe partial class LinuxTesseract
    {
        private const string Library = "libtesseract.so.5";
        private const int AutomaticSegmentation = 3;

        internal static string? Languages()
        {
            try
            {
                var api = Create();
                try
                {
                    // Like --list-langs, query the data directory even when the
                    // default language itself is not installed.
                    Initialize(api, 0, null);
                    var languages = AvailableLanguages(api);
                    if (languages == null) return null;
                    try
                    {
                        var list = new StringBuilder();
                        for (var i = 0; languages[i] != 0; ++i)
                            list.AppendLine(Marshal.PtrToStringUTF8(languages[i]));
                        return list.ToString();
                    }
                    finally
                    {
                        DeleteTextArray(languages);
                    }
                }
                finally
                {
                    Delete(api);
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        internal static OcrRecognitionResult Recognize(byte[] pixels, int width, int height,
            OcrLanguageChoice language, CancellationToken token)
        {
            var api = Create();
            try
            {
                if (Initialize(api, 0, language.EngineId) != 0)
                    throw new IOException("Could not initialize the selected OCR language.");
                token.ThrowIfCancellationRequested();
                SetSegmentation(api, AutomaticSegmentation);
                // TessBaseAPISetImage copies RGBA. Borrow the isolated OCR input buffer
                // instead of allocating a second full-sized frame or a PPM file.
                SwapRedBlue(pixels);
                try
                {
                    fixed (byte* data = pixels) SetImage(api, data, width, height, 4, width * 4);
                }
                finally
                {
                    SwapRedBlue(pixels);
                }

                var monitor = CreateMonitor();
                var cancellation = GCHandle.Alloc(token);
                try
                {
                    SetCancelData(monitor, GCHandle.ToIntPtr(cancellation));
                    SetCancelCallback(monitor, &Cancelled);
                    var result = Run(api, monitor);
                    token.ThrowIfCancellationRequested();
                    if (result != 0) throw new IOException("Tesseract OCR failed.");
                }
                finally
                {
                    DeleteMonitor(monitor);
                    cancellation.Free();
                }

                return TesseractOcrTsv.Parse(ReadText(GetTsv(api, 0)), ReadText(GetText(api)), language.Language.Tag,
                    width, height, false);
            }
            finally
            {
                Delete(api);
            }
        }

        private static void SwapRedBlue(byte[] pixels)
        {
            for (var i = 0; i < pixels.Length; i += 4)
                (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }

        private static string ReadText(nint text)
        {
            if (text == 0) throw new IOException("Missing OCR result.");
            try
            {
                return Marshal.PtrToStringUTF8(text)!;
            }
            finally
            {
                DeleteText(text);
            }
        }

        [UnmanagedCallersOnly]
        private static byte Cancelled(nint data, int words)
        {
            var token = (CancellationToken)GCHandle.FromIntPtr(data).Target!;
            return token.IsCancellationRequested ? (byte)1 : (byte)0;
        }

        [LibraryImport(Library, EntryPoint = "TessBaseAPICreate")]
        private static partial nint Create();

        [LibraryImport(Library, EntryPoint = "TessBaseAPIDelete")]
        private static partial void Delete(nint api);

        [LibraryImport(Library, EntryPoint = "TessBaseAPIInit3", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Initialize(nint api, nint dataPath, string? language);

        [LibraryImport(Library, EntryPoint = "TessBaseAPIGetAvailableLanguagesAsVector")]
        private static partial nint* AvailableLanguages(nint api);

        [LibraryImport(Library, EntryPoint = "TessDeleteTextArray")]
        private static partial void DeleteTextArray(nint* values);

        [LibraryImport(Library, EntryPoint = "TessBaseAPISetPageSegMode")]
        private static partial void SetSegmentation(nint api, int mode);

        [LibraryImport(Library, EntryPoint = "TessBaseAPISetImage")]
        private static partial void SetImage(nint api, byte* pixels, int width, int height, int pixelSize, int stride);

        [LibraryImport(Library, EntryPoint = "TessMonitorCreate")]
        private static partial nint CreateMonitor();

        [LibraryImport(Library, EntryPoint = "TessMonitorDelete")]
        private static partial void DeleteMonitor(nint monitor);

        [LibraryImport(Library, EntryPoint = "TessMonitorSetCancelThis")]
        private static partial void SetCancelData(nint monitor, nint data);

        [LibraryImport(Library, EntryPoint = "TessMonitorSetCancelFunc")]
        private static partial void SetCancelCallback(nint monitor, delegate* unmanaged<nint, int, byte> cancel);

        [LibraryImport(Library, EntryPoint = "TessBaseAPIRecognize")]
        private static partial int Run(nint api, nint monitor);

        [LibraryImport(Library, EntryPoint = "TessBaseAPIGetUTF8Text")]
        private static partial nint GetText(nint api);

        [LibraryImport(Library, EntryPoint = "TessBaseAPIGetTsvText")]
        private static partial nint GetTsv(nint api, int page);

        [LibraryImport(Library, EntryPoint = "TessDeleteText")]
        private static partial void DeleteText(nint text);
    }
}
