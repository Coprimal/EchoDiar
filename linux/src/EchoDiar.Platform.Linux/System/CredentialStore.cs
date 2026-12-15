using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using EchoDiar.Core;
using EchoDiar.Core.Settings;
using EchoDiar.Linux.Core.Secrets;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// Provider API keys in the Secret Service (GNOME Keyring, KWallet), through libsecret's non-variadic
/// <c>secret_password_*v_sync</c> calls (spikes/decisions.md 1.4), in the default collection (the login keyring). One item
/// per provider, labelled <c>dinh.thi.EchoDiar.provider.&lt;id&gt;</c> as the Windows Credential Manager target, with
/// the schema <see cref="SchemaName"/> and one attribute <see cref="TargetAttribute"/> = that name, its id in lower case:
/// as on Windows, ids differing only in case share one key. <c>secret-tool search target dinh.thi.EchoDiar.provider.&lt;id&gt;</c>
/// finds one.
/// <para>
/// Provider ids come from settings.json, so only <c>[A-Za-z0-9._-]</c> is allowed and the name is capped at the Windows
/// limit; anything else throws <see cref="ArgumentException"/>. Keys are capped at <see cref="MaxKeyBytes"/> UTF-8 bytes,
/// the Windows limit the App checks against.
/// </para>
/// <para>
/// Every call blocks, a locked keyring until the user answers its unlock prompt: call it off the UI thread. libsecret
/// itself only asks when it saves: a lookup or a delete in a locked keyring (after an automatic sign-in) finds nothing, so
/// <see cref="LockedKeyring"/> unlocks it first when the provider has a saved key. Errors are
/// <see cref="IOException"/> (libsecret missing, no Secret Service, a refused prompt) or <see cref="ArgumentException"/>;
/// none carries key text. The native copies of a key are zeroed after use; the returned string itself cannot be.
/// </para>
/// </summary>
public sealed class CredentialStore : ISecretStore
{
    public const string TargetPrefix = "dinh.thi.EchoDiar.provider.";
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE (5*512), the Windows limit the App checks keys against.</summary>
    public const int MaxKeyBytes = 5 * 512;

    /// <summary>The libsecret schema of every key (stored as the item's <c>xdg:schema</c> attribute).</summary>
    public const string SchemaName = "dinh.thi.EchoDiar.ApiKey";

    /// <summary>The one attribute that finds a key: <see cref="TargetName"/> of the lower-case id.</summary>
    public const string TargetAttribute = "target";

    /// <summary>CRED_MAX_GENERIC_TARGET_NAME_LENGTH.</summary>
    private const int MaxTargetNameLength = 32767;

    /// <summary>One for the app: the unlock is asked for at most once per run.</summary>
    private static readonly LockedKeyring Keyring = new(LibSecret.IsDefaultLocked, LibSecret.UnlockDefault,
        Path.Combine(AppPaths.DefaultRoot, "keyring.json"));

    /// <summary>The item's name; throws <see cref="ArgumentException"/> for an unsafe id.</summary>
    public static string TargetName(string providerId)
    {
        ArgumentNullException.ThrowIfNull(providerId);
        if (providerId.Length == 0 || TargetPrefix.Length + providerId.Length > MaxTargetNameLength)
            throw new ArgumentException("The provider id is empty or too long.", nameof(providerId));
        foreach (var c in providerId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                throw new ArgumentException("The provider id may only contain A-Z, a-z, 0-9, '.', '_' and '-'.", nameof(providerId));
        }
        return TargetPrefix + providerId;
    }

    public string? ApiKey(string providerId)
    {
        var target = TargetName(providerId);
        var attribute = Attribute(providerId);
        return Keyring.Read(attribute, () => LibSecret.Lookup(attribute, target));
    }

    public void SetApiKey(string providerId, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var target = TargetName(providerId);
        if (key.Length == 0)
        {
            DeleteApiKey(providerId);
            return;
        }
        var size = Encoding.UTF8.GetByteCount(key);
        if (size > MaxKeyBytes)
            throw new ArgumentException($"The API key is longer than {MaxKeyBytes} bytes.", nameof(key));
        var attribute = Attribute(providerId);
        Keyring.Write(attribute, () => LibSecret.Store(attribute, target, key, size));
    }

    public void DeleteApiKey(string providerId)
    {
        var target = TargetName(providerId);
        var attribute = Attribute(providerId);
        Keyring.Delete(attribute, () => LibSecret.Clear(attribute, target));
    }

    // Ids are ASCII (TargetName checked), so the invariant lower case is exact.
    private static string Attribute(string providerId) => TargetPrefix + providerId.ToLowerInvariant();

    /// <summary>libsecret-1 and GLib through P/Invoke, as measured in spike 1.4.</summary>
    private static class LibSecret
    {
        private const string Secret = "libsecret-1.so.0";
        private const string GLib = "libglib-2.0.so.0";
        private const string GObject = "libgobject-2.0.so.0";

        // struct SecretSchema on LP64: name (0), flags (8), attributes[32] of { name, type } (16, 16 bytes each), then
        // reserved fields up to 592 bytes. Zeroed: flags SECRET_SCHEMA_NONE, attribute type STRING, list end.
        private const int SchemaSize = 600;
        private static readonly Lazy<IntPtr> s_schema = new(CreateSchema);

        public static string? Lookup(string attribute, string target)
        {
            var value = Call(attribute, target, "read", (schema, attrs) =>
            {
                var password = secret_password_lookupv_sync(schema, attrs, IntPtr.Zero, out var error);
                return (password, error);
            });
            if (value == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUTF8(value);
            }
            finally
            {
                secret_password_free(value); // Clears the memory, then frees it.
            }
        }

        public static void Store(string attribute, string target, string key, int size)
        {
            // A NUL-terminated native copy that is zeroed before it is freed (a marshalled string would not be).
            var bytes = GC.AllocateUninitializedArray<byte>(size + 1, pinned: true);
            var native = IntPtr.Zero;
            try
            {
                Encoding.UTF8.GetBytes(key, bytes);
                bytes[size] = 0;
                native = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, native, bytes.Length);
                Call(attribute, target, "save", (schema, attrs) =>
                {
                    var ok = secret_password_storev_sync(schema, attrs, null, target, native, IntPtr.Zero, out var error);
                    return (ok ? new IntPtr(1) : IntPtr.Zero, error);
                });
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                if (native != IntPtr.Zero)
                {
                    Marshal.Copy(bytes, 0, native, bytes.Length);
                    Marshal.FreeHGlobal(native);
                }
            }
        }

        /// <summary>Nothing saved is not an error (FALSE without a GError).</summary>
        public static void Clear(string attribute, string target) =>
            Call(attribute, target, "delete", (schema, attrs) =>
            {
                var removed = secret_password_clearv_sync(schema, attrs, IntPtr.Zero, out var error);
                return (removed ? new IntPtr(1) : IntPtr.Zero, error);
            });

        /// <summary>The default collection exists and is locked; false when it can't be read.</summary>
        public static bool IsDefaultLocked() => WithDefault((_, collection) => secret_collection_get_locked(collection) != 0);

        /// <summary>Shows the keyring's unlock prompt and waits for the answer; false when it was refused or failed.</summary>
        public static bool UnlockDefault() => WithDefault((service, collection) =>
        {
            var objects = g_list_append(IntPtr.Zero, collection);
            try
            {
                var unlocked = secret_service_unlock_sync(service, objects, IntPtr.Zero, IntPtr.Zero, out var error);
                if (error != IntPtr.Zero) g_error_free(error);
                return unlocked > 0;
            }
            finally
            {
                g_list_free(objects);
            }
        });

        /// <summary>Runs <paramref name="use"/> on the Secret Service and its default collection; false without one.</summary>
        private static bool WithDefault(Func<IntPtr, IntPtr, bool> use)
        {
            // Unlike the password calls, secret_collection_for_alias_sync takes no NULL service.
            var service = secret_service_get_sync(0, IntPtr.Zero, out var error);
            if (error != IntPtr.Zero) g_error_free(error);
            if (service == IntPtr.Zero) return false;
            var collection = IntPtr.Zero;
            try
            {
                collection = secret_collection_for_alias_sync(service, "default", 0, IntPtr.Zero, out error);
                if (error != IntPtr.Zero) g_error_free(error);
                return collection != IntPtr.Zero && use(service, collection);
            }
            finally
            {
                if (collection != IntPtr.Zero) g_object_unref(collection);
                g_object_unref(service);
            }
        }

        /// <summary>Runs <paramref name="call"/> with the schema and a { target: attribute } table; a GError throws
        /// <see cref="IOException"/> with its message, after the native table and strings are freed.</summary>
        private static IntPtr Call(string attribute, string target, string verb, Func<IntPtr, IntPtr, (IntPtr Result, IntPtr Error)> call)
        {
            IntPtr result, error;
            var name = IntPtr.Zero;
            var value = IntPtr.Zero;
            var table = IntPtr.Zero;
            try
            {
                var schema = s_schema.Value;
                name = Marshal.StringToCoTaskMemUTF8(TargetAttribute);
                value = Marshal.StringToCoTaskMemUTF8(attribute);
                table = NewStringTable();
                g_hash_table_insert(table, name, value);
                (result, error) = call(schema, table);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new IOException($"Could not {verb} the API key {target}: libsecret is not installed.", e);
            }
            finally
            {
                if (table != IntPtr.Zero) g_hash_table_unref(table); // Owns neither key nor value.
                Marshal.FreeCoTaskMem(name);
                Marshal.FreeCoTaskMem(value);
            }
            if (error == IntPtr.Zero) return result;
            // GError { GQuark domain; gint code; gchar *message; }
            var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
            g_error_free(error);
            throw new IOException($"Could not {verb} the API key {target}: {message}");
        }

        private static IntPtr CreateSchema()
        {
            var schema = Marshal.AllocHGlobal(SchemaSize); // Lives as long as the process.
            Marshal.Copy(new byte[SchemaSize], 0, schema, SchemaSize);
            Marshal.WriteIntPtr(schema, 0, Marshal.StringToCoTaskMemUTF8(SchemaName));
            Marshal.WriteIntPtr(schema, 16, Marshal.StringToCoTaskMemUTF8(TargetAttribute));
            return schema;
        }

        private static IntPtr NewStringTable()
        {
            var glib = NativeLibrary.Load(GLib);
            return g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
        }

        [DllImport(Secret, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool secret_password_storev_sync(
            IntPtr schema, IntPtr attributes, [MarshalAs(UnmanagedType.LPUTF8Str)] string? collection,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string label, IntPtr password, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern void secret_password_free(IntPtr password);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern IntPtr secret_service_get_sync(int flags, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern IntPtr secret_collection_for_alias_sync(
            IntPtr service, [MarshalAs(UnmanagedType.LPUTF8Str)] string alias, int flags, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern int secret_collection_get_locked(IntPtr collection);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern int secret_service_unlock_sync(
            IntPtr service, IntPtr objects, IntPtr cancellable, IntPtr unlocked, out IntPtr error);

        [DllImport(GObject, ExactSpelling = true)]
        private static extern void g_object_unref(IntPtr instance);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern IntPtr g_list_append(IntPtr list, IntPtr data);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_list_free(IntPtr list);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern IntPtr g_hash_table_new(IntPtr hashFunc, IntPtr keyEqualFunc);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_hash_table_unref(IntPtr table);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_error_free(IntPtr error);
    }
}
