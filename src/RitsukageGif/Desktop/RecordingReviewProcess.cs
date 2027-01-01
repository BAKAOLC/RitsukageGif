using System.Diagnostics;

namespace RitsukageGif.Desktop
{
    internal static class RecordingReviewProcess
    {
        internal static async Task RunAsync(string executable, IReadOnlyList<string> arguments,
            Func<Stream, Task> writeInput, CancellationToken token)
        {
            using var process = new Process();
            process.StartInfo = new()
            {
                FileName = executable, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardError = true,
            };
            foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
            token.ThrowIfCancellationRequested();
            if (!process.Start()) throw new IOException(UiText.Get("VideoEncoderUnavailable"));
            await using var registration = token.Register(
                static state => RecordingAudioPreview.Kill((Process)state!), process);
            var error = RecordingAudioPreview.ReadErrorsAsync(process.StandardError, CancellationToken.None);
            try
            {
                await using (var stream = process.StandardInput.BaseStream)
                    await writeInput(stream).ConfigureAwait(false);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0) throw new IOException(await error.ConfigureAwait(false));
            }
            catch (IOException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            finally
            {
                RecordingAudioPreview.Kill(process);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await error.ConfigureAwait(false);
            }
        }
    }
}
