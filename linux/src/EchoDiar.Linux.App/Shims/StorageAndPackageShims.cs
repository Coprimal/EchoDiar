// WinAppSDK storage pickers and the package identity for the Linux head, under their Windows names so the linked App
// code compiles unchanged.
// - Microsoft.Windows.Storage.Pickers does not exist in Uno. Its FileSavePicker is the xdg-desktop-portal FileChooser
//   here. Uno's own X11 runtime implements only the open and folder pickers (LinuxFilePickerExtension, the same
//   portal), not the save picker, so the App's Windows.Storage.Pickers.FileOpenPicker (Import Audio) is Uno's, unshimmed.
// - Package and PackageId shadow Uno's types (CS0436, suppressed in the csproj): Uno's SignatureKind,
//   GetAppInstallerInfo and CheckUpdateAvailabilityAsync throw NotImplementedException.
// - Not shimmed: ApplicationData.LocalSettings. Uno's desktop runtime persists it, write-through under a lock file, in
//   Settings/Local.dat of its app data folder: $XDG_DATA_HOME (else ~/.local/share) / EchoDiar (the entry assembly's
//   name; the head embeds no package manifest, so no publisher folder), i.e. inside AppPaths' data root, next to
//   Conversations/ and settings.json. StoreContext and PackageManager aren't shimmed either: Uno declares every member
//   the Updater calls, and the Updater only reaches them for a Store-signed or .appinstaller package, which
//   SignatureKind None and GetAppInstallerInfo null rule out.

using System.Diagnostics;
using System.Text;
using EchoDiar.App.Services;
using EchoDiar.Platform.Interop;
using Tmds.DBus.Protocol;

namespace Microsoft.Windows.Storage.Pickers
{
    public enum PickerLocationId
    {
        DocumentsLibrary,
        ComputerFolder,
        Desktop,
        Downloads,
        MusicLibrary,
        PicturesLibrary,
        VideosLibrary,
        Objects3D,
        Unspecified,
    }

    public sealed class PickFileResult
    {
        internal PickFileResult(string path) => Path = path;

        public string Path { get; }
    }

    /// <summary>
    /// The save dialog of the xdg-desktop-portal FileChooser (<see cref="FileChooserPortal"/>): the suggested name with the
    /// first choice's first extension, one filter per choice (the first selected), the start location's folder. The
    /// chosen file, with that extension added when the name has none (as the Windows dialog adds it); null when
    /// cancelled, or when the portal is missing or fails.
    /// </summary>
    public sealed class FileSavePicker
    {
        public FileSavePicker(global::Microsoft.UI.WindowId windowId)
        {
            // No parent window yet: the portal centres the dialog on its own (Phase 8 can pass x11:<xid>).
        }

        public string SuggestedFileName { get; set; } = "";

        public PickerLocationId SuggestedStartLocation { get; set; }

        public IDictionary<string, IList<string>> FileTypeChoices { get; } = new Dictionary<string, IList<string>>();

        public global::Windows.Foundation.IAsyncOperation<PickFileResult?> PickSaveFileAsync()
        {
            var filters = FileTypeChoices
                .Select(choice => new FileChooserPortal.Filter(
                    choice.Key, [.. choice.Value.Where(e => e.StartsWith('.') && e.Length > 1).Select(e => "*" + e)]))
                .Where(filter => filter.Patterns.Length > 0)
                .ToArray();
            var extension = filters.Length > 0 ? filters[0].Patterns[0][1..] : "";
            var name = SuggestedFileName.Length > 0 && !SuggestedFileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? SuggestedFileName + extension
                : SuggestedFileName;
            return Pick(name, filters, Folder(SuggestedStartLocation), extension).AsAsyncOperation();
        }

        private static async Task<PickFileResult?> Pick(string name, FileChooserPortal.Filter[] filters, string? folder,
            string extension)
        {
            var path = await FileChooserPortal.SaveFileAsync(global::EchoDiar.App.Loc.T("Save"), name, filters, folder)
                .ConfigureAwait(false);
            if (path is null) return null;
            if (extension.Length > 0 && global::System.IO.Path.GetExtension(path).Length == 0) path += extension;
            return new PickFileResult(path);
        }

        /// <summary>The XDG user folder of a start location (user-dirs.dirs, as .NET reads it); null for the others.</summary>
        private static string? Folder(PickerLocationId location)
        {
            var folder = location switch
            {
                PickerLocationId.DocumentsLibrary => Environment.SpecialFolder.MyDocuments,
                PickerLocationId.Desktop => Environment.SpecialFolder.DesktopDirectory,
                PickerLocationId.MusicLibrary => Environment.SpecialFolder.MyMusic,
                PickerLocationId.PicturesLibrary => Environment.SpecialFolder.MyPictures,
                PickerLocationId.VideosLibrary => Environment.SpecialFolder.MyVideos,
                _ => (Environment.SpecialFolder?)null,
            };
            if (folder is not { } special) return null;
            var path = Environment.GetFolderPath(special);
            return path.Length > 0 && Directory.Exists(path) ? path : null;
        }
    }

    /// <summary>
    /// <c>org.freedesktop.portal.FileChooser</c> over the shared session connection, with the portal's Request pattern: the
    /// <c>Response</c> signal of the request object is watched (at the path its <c>handle_token</c> predicts) before the
    /// call, so it can't be missed.
    /// </summary>
    internal static class FileChooserPortal
    {
        internal sealed record Filter(string Label, string[] Patterns);

        private readonly record struct Response(uint Code, string[] Uris);

        private const string Portal = "org.freedesktop.portal.Desktop";
        private const string PortalPath = "/org/freedesktop/portal/desktop";
        private const string RequestInterface = "org.freedesktop.portal.Request";

        // The portal answers the call at once (the dialog's result comes with Response); a first start of
        // xdg-desktop-portal by D-Bus activation can take a few seconds.
        private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(30);

        /// <summary>
        /// <c>SaveFile</c>: the chosen file's local path; null when cancelled, when the result is not a local file, or
        /// when there is no portal (logged). Never throws.
        /// </summary>
        public static async Task<string?> SaveFileAsync(string title, string currentName, Filter[] filters, string? folder)
        {
            try
            {
                var connection = await DBus.SessionAsync().ConfigureAwait(false);
                var sender = connection.UniqueName ?? throw new InvalidOperationException("no unique name on the bus");
                var token = "echodiar_" + Guid.NewGuid().ToString("N");
                var expected = $"{PortalPath}/request/{sender.TrimStart(':').Replace('.', '_')}/{token}";
                var response = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
                var folderBytes = folder is null ? null : Encoding.UTF8.GetBytes(folder + "\0"); // NUL-terminated
                using var watch = await WatchResponseAsync(connection, expected, response).ConfigureAwait(false);
                var message = DBus.Build(connection, (ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader(Portal, PortalPath, "org.freedesktop.portal.FileChooser", "SaveFile",
                        "ssa{sv}", MessageFlags.None);
                    writer.WriteString(""); // parent_window
                    writer.WriteString(title);
                    var options = writer.WriteDictionaryStart();
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("handle_token");
                    writer.WriteVariantString(token);
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("modal");
                    writer.WriteVariantBool(true);
                    if (currentName.Length > 0)
                    {
                        writer.WriteDictionaryEntryStart();
                        writer.WriteString("current_name");
                        writer.WriteVariantString(currentName);
                    }
                    if (folderBytes is not null)
                    {
                        writer.WriteDictionaryEntryStart();
                        writer.WriteString("current_folder");
                        writer.WriteSignature("ay");
                        writer.WriteArray(folderBytes);
                    }
                    if (filters.Length > 0)
                    {
                        writer.WriteDictionaryEntryStart();
                        writer.WriteString("filters");
                        writer.WriteSignature("a(sa(us))");
                        var all = writer.WriteArrayStart(DBusType.Struct);
                        foreach (var filter in filters) WriteFilter(ref writer, filter);
                        writer.WriteArrayEnd(all);
                        writer.WriteDictionaryEntryStart();
                        writer.WriteString("current_filter");
                        writer.WriteSignature("(sa(us))");
                        WriteFilter(ref writer, filters[0]);
                    }
                    writer.WriteDictionaryEnd(options);
                });
                var handle = await connection.CallMethodAsync(message,
                    (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString()).WaitAsync(CallWait).ConfigureAwait(false);
                // A portal older than handle_token (before 0.9) picks its own request path.
                using var moved = handle == expected
                    ? null
                    : await WatchResponseAsync(connection, handle, response).ConfigureAwait(false);
                var (code, uris) = await response.Task.ConfigureAwait(false);
                switch (code)
                {
                    case 0:
                        if (uris.Length > 0 && Uri.TryCreate(uris[0], UriKind.Absolute, out var uri) && uri.IsFile)
                            return uri.LocalPath;
                        Log($"save dialog: no local file in the result ({uris.Length} URIs)");
                        return null;
                    case 1:
                        return null; // Cancelled.
                    default:
                        Log($"save dialog ended with response {code}");
                        return null;
                }
            }
            catch (Exception e)
            {
                Log($"no save dialog: {e.GetBaseException().Message}");
                return null;
            }
        }

        /// <summary><c>(sa(us))</c>: a filter's label and its glob patterns (type 0).</summary>
        private static void WriteFilter(ref MessageWriter writer, Filter filter)
        {
            writer.WriteStructureStart();
            writer.WriteString(filter.Label);
            var patterns = writer.WriteArrayStart(DBusType.Struct);
            foreach (var pattern in filter.Patterns)
            {
                writer.WriteStructureStart();
                writer.WriteUInt32(0);
                writer.WriteString(pattern);
            }
            writer.WriteArrayEnd(patterns);
        }

        /// <summary>
        /// Watches <c>Response(u response, a{sv} results)</c> at <paramref name="path"/> into <paramref name="response"/>.
        /// The reader and the handler never throw (a throwing one would close the shared connection); a closed
        /// connection ends the wait as a failure.
        /// </summary>
        private static async Task<IDisposable> WatchResponseAsync(DBusConnection connection, string path,
            TaskCompletionSource<Response> response) =>
            await connection.WatchSignalAsync<Response>(null, path, RequestInterface, "Response",
                (Message m, object? _) =>
                {
                    try
                    {
                        var reader = m.GetBodyReader();
                        var code = reader.ReadUInt32();
                        var results = reader.ReadDictionaryOfStringToVariantValue();
                        return new Response(code, results.TryGetValue("uris", out var uris) ? uris.GetArray<string>() : []);
                    }
                    catch (Exception)
                    {
                        return new Response(2, []);
                    }
                },
                (Notification<Response> notification) =>
                {
                    if (notification.HasValue) response.TrySetResult(notification.Value);
                    else if (notification.IsCompletion)
                        response.TrySetException(new IOException("The session bus connection closed."));
                },
                ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);

        private static void Log(string message)
        {
            Debug.WriteLine($"EchoDiar: file chooser: {message}");
            StartupTrace.Write($"file chooser: {message}");
        }
    }
}

namespace Windows.ApplicationModel
{
    /// <summary>
    /// Id.Version is the app assembly's version: the shared app version X.Y.Z.0 (EchoDiarVersion in
    /// linux/Directory.Build.props, from the Windows package manifest).
    /// </summary>
    public sealed class Package
    {
        private Package()
        {
        }

        public static Package Current { get; } = new();

        public PackageId Id { get; } = new();

        // LINUX-STUB: 15.4 (Linux updates). No signature: the Updater's source stays None.
        public PackageSignatureKind SignatureKind => PackageSignatureKind.None;

        // LINUX-STUB: 15.4 (Linux updates). No .appinstaller feed: the Updater's source stays None.
        public AppInstallerInfo? GetAppInstallerInfo() => null;

        // LINUX-STUB: 15.4 (Linux updates). Unreachable while GetAppInstallerInfo is null; fails if called.
        public global::Windows.Foundation.IAsyncOperation<PackageUpdateAvailabilityResult> CheckUpdateAvailabilityAsync() =>
            Task.FromException<PackageUpdateAvailabilityResult>(
                new PlatformNotSupportedException("No package updates on Linux yet.")).AsAsyncOperation();
    }

    public sealed class PackageId
    {
        internal PackageId()
        {
            var version = typeof(PackageId).Assembly.GetName().Version;
            Version = new PackageVersion(
                Part(version?.Major), Part(version?.Minor), Part(version?.Build), Part(version?.Revision));
        }

        public PackageVersion Version { get; }

        // An unset part of an assembly version is -1.
        private static ushort Part(int? value) => (ushort)Math.Clamp(value ?? 0, 0, ushort.MaxValue);
    }
}
