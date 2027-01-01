using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RitsukageGif.Desktop
{
    internal static partial class CredentialVault
    {
        private const string Libsecret = "libsecret-1.so.0";
        private static readonly Lazy<nint> LinuxGlib = new(() => NativeLibrary.Load(LinuxDesktop.Glib));

        private static string? AccessSecretService(string operation, string key, string? secret,
            CancellationToken token)
        {
            var library = LinuxGlib.Value;
            var free = NativeLibrary.GetExport(library, "g_free");
            var attributes = NewAttributes(NativeLibrary.GetExport(library, "g_str_hash"),
                NativeLibrary.GetExport(library, "g_str_equal"), free, free);
            try
            {
                // Use the same schema-less attributes as secret-tool so existing credentials stay readable.
                _ = AddAttribute(attributes, Duplicate("application"), Duplicate(Service));
                _ = AddAttribute(attributes, Duplicate("profile"), Duplicate(Profile));
                _ = AddAttribute(attributes, Duplicate("key"), Duplicate(KeyHash(key)));
                var cancel = LinuxDesktop.NewCancellation();
                nint error = 0, password = 0;
                try
                {
                    using var registration = token.Register(() => LinuxDesktop.Cancel(cancel));
                    switch (operation)
                    {
                        case "lookup":
                            password = LookupSecret(0, attributes, cancel, ref error);
                            break;
                        case "store":
                            if (!StoreSecret(attributes, secret!, cancel, ref error) && error == 0)
                                throw VaultUnavailable();
                            break;
                        case "clear":
                            _ = ClearSecret(0, attributes, cancel, ref error);
                            break;
                    }

                    if (error != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        throw VaultUnavailable();
                    }

                    return Marshal.PtrToStringUTF8(password);
                }
                finally
                {
                    if (password != 0) FreePassword(password);
                    if (error != 0) FreeError(error);
                    LinuxDesktop.Unref(cancel);
                }
            }
            finally
            {
                FreeAttributes(attributes);
            }
        }

        private static unsafe bool StoreSecret(nint attributes, string secret, nint cancel, ref nint error)
        {
            var bytes = new byte[SecretEncoding.GetByteCount(secret) + 1];
            try
            {
                SecretEncoding.GetBytes(secret.AsSpan(), bytes);
                fixed (byte* password = bytes)
                    return StorePassword(0, attributes, 0, "RitsukageGif credential", password, cancel, ref error) != 0;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        [LibraryImport(LinuxDesktop.Glib, EntryPoint = "g_hash_table_new_full")]
        private static partial nint NewAttributes(nint hash, nint equal, nint freeKey, nint freeValue);

        [LibraryImport(LinuxDesktop.Glib, EntryPoint = "g_hash_table_insert")]
        private static partial int AddAttribute(nint table, nint key, nint value);

        [LibraryImport(LinuxDesktop.Glib, EntryPoint = "g_hash_table_unref")]
        private static partial void FreeAttributes(nint attributes);

        [LibraryImport(LinuxDesktop.Glib, EntryPoint = "g_strdup", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint Duplicate(string text);

        [LibraryImport(LinuxDesktop.Glib, EntryPoint = "g_error_free")]
        private static partial void FreeError(nint error);

        [LibraryImport(Libsecret, EntryPoint = "secret_password_lookupv_sync")]
        private static partial nint LookupSecret(nint schema, nint attributes, nint cancel, ref nint error);

        [LibraryImport(Libsecret, EntryPoint = "secret_password_storev_sync",
            StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int StorePassword(nint schema, nint attributes, nint collection, string label,
            byte* password, nint cancel, ref nint error);

        [LibraryImport(Libsecret, EntryPoint = "secret_password_clearv_sync")]
        private static partial int ClearSecret(nint schema, nint attributes, nint cancel, ref nint error);

        [LibraryImport(Libsecret, EntryPoint = "secret_password_free")]
        private static partial void FreePassword(nint password);
    }
}
