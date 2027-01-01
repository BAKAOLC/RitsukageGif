using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RitsukageGif.Desktop
{
    internal static partial class CredentialVault
    {
        private static readonly string[] SecretToolLocations = ["/usr/bin/secret-tool", "/usr/local/bin/secret-tool"];

        private static Task<string?> ReadLinuxAsync(string key, CancellationToken cancellationToken)
        {
            return AccessLinuxAsync("lookup", key, null, cancellationToken);
        }

        private static Task<string?> WriteLinuxAsync(string key, string secret, CancellationToken cancellationToken)
        {
            if (secret.Contains('\0')) throw new ArgumentException("Invalid credential text.", nameof(secret));
            return AccessLinuxAsync("store", key, secret, cancellationToken);
        }

        private static Task<string?> DeleteLinuxAsync(string key, CancellationToken cancellationToken)
        {
            return AccessLinuxAsync("clear", key, null, cancellationToken);
        }

        private static async Task<string?> AccessLinuxAsync(string operation, string key, string? secret,
            CancellationToken token)
        {
            try
            {
                return await Task.Run(() => AccessSecretService(operation, key, secret, token), token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                // Only the command-line client has a fixed-size input buffer.
                if (secret is not null && SecretEncoding.GetByteCount(secret) >= 8192)
                    throw new ArgumentException("secret-tool accepts fewer than 8192 UTF-8 bytes per credential.",
                        nameof(secret));
                var result = await RunSecretToolAsync(operation, key, secret, token).ConfigureAwait(false);
                if (operation != "store" && result is { ExitCode: 1, HasError: false }) return null;
                if (result.ExitCode != 0 || result.HasError) throw VaultUnavailable();
                return result.Output;
            }
        }

        private static IOException VaultUnavailable()
        {
            return new("The Linux credential vault is unavailable or locked. An unlocked Secret Service is required.");
        }

        private static async Task<(int ExitCode, string Output, bool HasError)> RunSecretToolAsync(
            string operation, string key, string? secret, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var executable = SecretToolLocations.FirstOrDefault(File.Exists)
                             ?? throw new PlatformNotSupportedException(
                                 "Linux credential storage requires libsecret and a Secret Service provider.");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = SecretEncoding,
                StandardErrorEncoding = Encoding.UTF8,
            };
            start.ArgumentList.Add(operation);
            if (operation == "store") start.ArgumentList.Add("--label=RitsukageGif credential");
            start.ArgumentList.Add("application");
            start.ArgumentList.Add(Service);
            start.ArgumentList.Add("profile");
            start.ArgumentList.Add(Profile);
            start.ArgumentList.Add("key");
            start.ArgumentList.Add(KeyHash(key));
            using var process = new Process();
            process.StartInfo = start;
            try
            {
                if (!process.Start()) throw new IOException("The Linux credential provider could not start.");
            }
            catch (Win32Exception)
            {
                throw new IOException("The Linux credential provider could not start.");
            }

            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                if (secret is not null)
                    await process.StandardInput.WriteAsync(secret.AsMemory(), cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false),
                    !string.IsNullOrEmpty(await error.ConfigureAwait(false)));
            }
            catch
            {
                try
                {
                    if (!process.HasExited) process.Kill(true);
                }
                catch (InvalidOperationException)
                {
                }

                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.WhenAll(output, error).ConfigureAwait(false);
                throw;
            }
        }
    }
}
