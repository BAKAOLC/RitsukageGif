using System.ComponentModel;
using System.Diagnostics;

namespace RitsukageGif.Core
{
    public sealed record VideoRecordingCapabilities(
        string? Executable,
        bool Mp4,
        bool WebM,
        IReadOnlySet<string> AudioInputFormats,
        bool Mp4Audio = false,
        bool WebMAudio = false,
        bool Mp4Hdr = false,
        bool WebMHdr = false)
    {
        public static Task<VideoRecordingCapabilities> ProbeAsync(CancellationToken token = default)
        {
            return Task.Run(() => ProbeCoreAsync(false, token), token);
        }

        public static Task<VideoRecordingCapabilities> ProbeRecorderAsync(OutputColorMode mode, CancellationToken token)
        {
            return Task.Run(() => ProbeCoreAsync(mode == OutputColorMode.Sdr, token), token);
        }

        private static async Task<VideoRecordingCapabilities> ProbeCoreAsync(bool sdrOnly, CancellationToken token)
        {
            var native = new VideoRecordingCapabilities(null, NativeVideoWriter.IsAvailable,
                NativeVideoWriter.WebMAvailable, new HashSet<string>(), NativeVideoWriter.AudioAvailable,
                NativeVideoWriter.WebMAudioAvailable, NativeVideoWriter.HdrAvailable);
            token.ThrowIfCancellationRequested();
            if (sdrOnly && !OperatingSystem.IsLinux() &&
                native is { Mp4: true, WebM: true, Mp4Audio: true, WebMAudio: true })
                return native;
            var executable = FfmpegEncoder.FindExecutable();
            if (executable is null) return native;
            try
            {
                return await native.WithExternalCodecsAsync(executable, token);
            }
            catch (Exception error) when (error is Win32Exception or TimeoutException or IOException
                                              or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                return native;
            }
        }

        public static Task<VideoRecordingCapabilities> ProbeExternalAsync(string executable, CancellationToken token)
        {
            var external = new VideoRecordingCapabilities(executable, false, false, new HashSet<string>());
            return external.WithExternalCodecsAsync(executable, token);
        }

        private async Task<VideoRecordingCapabilities> WithExternalCodecsAsync(string executable,
            CancellationToken token)
        {
            var encoders = await QueryAsync(executable, "-encoders", token);
            var devices = await QueryAsync(executable, "-devices", token);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in devices.Split('\n'))
            {
                var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length > 1 && columns[0] is "D" or "DE") names.Add(columns[1]);
            }

            var encoderNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in encoders.Split('\n'))
            {
                var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length > 1) encoderNames.Add(columns[1]);
            }

            var hevc = !Mp4Hdr && encoderNames.Contains("libx265") &&
                       (await QueryAsync(executable, "-h", token, "encoder=libx265")).Contains("yuv420p10le",
                           StringComparison.Ordinal);
            var vp9 = encoderNames.Contains("libvpx-vp9") &&
                      (await QueryAsync(executable, "-h", token, "encoder=libvpx-vp9")).Contains("yuv420p10le",
                          StringComparison.Ordinal);
            return new(executable, Mp4 || encoderNames.Contains("libx264"),
                WebM || encoderNames.Contains("libvpx-vp9"), names, Mp4Audio || encoderNames.Contains("aac"),
                WebMAudio || encoderNames.Contains("libopus"), Mp4Hdr || hevc, vp9);
        }

        private static async Task<string> QueryAsync(string executable, string argument, CancellationToken token,
            string? value = null)
        {
            using var process = new Process();
            process.StartInfo = new(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            process.StartInfo.ArgumentList.Add("-hide_banner");
            process.StartInfo.ArgumentList.Add(argument);
            if (value is not null) process.StartInfo.ArgumentList.Add(value);
            token.ThrowIfCancellationRequested();
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token);
                var result = await output;
                var error = await errors;
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(UiText.Format("FfmpegFailed", process.ExitCode, error));
                return result;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }

                await output;
                await errors;
            }
        }
    }
}
