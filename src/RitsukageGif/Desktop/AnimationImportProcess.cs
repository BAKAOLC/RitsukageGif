using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RitsukageGif.Desktop
{
    internal static class AnimationImportProcess
    {
        private static readonly ILogger Logger = LogHub.GetLogger("Desktop.AnimationImport");

        internal static async Task<AnimationEditDocument> OpenAsync(string path,
            Func<ProcessStartInfo>? startInfoFactory = null, Action<int, int>? progress = null,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var directory = Path.Combine(Path.GetTempPath(), "RitsukageGif-edit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var adopted = false;
            try
            {
                var start = (startInfoFactory ?? Program.CreateSelfStartInfo)();
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.WindowStyle = ProcessWindowStyle.Hidden;
                start.RedirectStandardOutput = true;
                start.RedirectStandardError = true;
                start.ArgumentList.Add("--animation-import-worker");
                start.ArgumentList.Add(Path.GetFullPath(path));
                start.ArgumentList.Add(directory);
                if (progress is not null) start.ArgumentList.Add("--progress");
                using var process = Process.Start(start) ?? throw new InvalidOperationException();
                var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                var errorTask = progress is null
                    ? process.StandardError.ReadToEndAsync(CancellationToken.None)
                    : ReadMessagesAsync(process.StandardError, progress);
                Logger.ZLogDebug($"Isolated animation import started. WorkerProcessId={process.Id}");
                try
                {
                    await process.WaitForExitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    try
                    {
                        process.Kill(true);
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
                    throw;
                }

                var output = await outputTask.ConfigureAwait(false);
                var error = await errorTask.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                {
                    Logger.ZLogWarning($"Isolated animation import failed. ExitCode={process.ExitCode} Detail={error}");
                    throw new InvalidOperationException(UiText.Format("AnimationImportWorkerFailed", process.ExitCode,
                        DiagnosticsActions.LogDirectory));
                }

                AnimationEditTransfer transfer;
                try
                {
                    transfer = JsonSerializer.Deserialize(output,
                                   AnimationImportJsonContext.Default.AnimationEditTransfer)
                               ?? throw new InvalidDataException();
                }
                catch (Exception failure) when (failure is JsonException or InvalidDataException)
                {
                    throw new InvalidOperationException(UiText.Format("AnimationImportWorkerFailed", process.ExitCode,
                        DiagnosticsActions.LogDirectory), failure);
                }

                var document = AnimationEditDocument.AdoptTransfer(directory, transfer, token);
                adopted = true;
                Logger.ZLogInformation($"Isolated animation import completed. Frames={document.Frames.Count}");
                return document;
            }
            finally
            {
                if (!adopted)
                    try
                    {
                        Directory.Delete(directory, true);
                    }
                    catch (DirectoryNotFoundException)
                    {
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Logger.ZLogWarning(error, $"Animation import temporary storage cleanup deferred.");
                    }
            }
        }

        private static async Task<string> ReadMessagesAsync(StreamReader reader, Action<int, int> progress)
        {
            var errors = new StringBuilder();
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (line.Split(' ') is ["@frames", var done, var count] &&
                    int.TryParse(done, out var decoded) && int.TryParse(count, out var total))
                    progress(decoded, total);
                else
                    errors.AppendLine(line);

            return errors.ToString();
        }

        internal static int RunWorker(string input, string ownedDirectory, bool reportProgress)
        {
            try
            {
                DiagnosticLog.Initialize("animation-import");
                Logger.ZLogInformation($"Animation import worker decoding started.");
                var transfer = reportProgress
                    ? AnimationEditDocument.PrepareImport(input, ownedDirectory, WorkerProgress(),
                        CancellationToken.None)
                    : AnimationEditDocument.PrepareImport(input, ownedDirectory);
                using var output = Console.OpenStandardOutput();
                JsonSerializer.Serialize(output, transfer,
                    AnimationImportJsonContext.Default.AnimationEditTransfer);
                Logger.ZLogInformation($"Animation import worker decoding completed. Frames={transfer.Frames.Length}");
                return 0;
            }
            catch (Exception error)
            {
                Logger.ZLogError(error, $"Animation import worker decoding failed.");
                Console.Error.WriteLine(error.Message);
                return 1;
            }
            finally
            {
                DiagnosticLog.Shutdown();
            }
        }

        private static Action<int, int> WorkerProgress()
        {
            var nextUpdate = 0L;
            return (done, total) =>
            {
                var now = Environment.TickCount64;
                if (now < nextUpdate && done < total) return;
                nextUpdate = now + 80;
                Console.Error.WriteLine($"@frames {done} {total}");
            };
        }
    }
}
