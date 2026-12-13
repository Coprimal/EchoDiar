// WinAppSDK storage pickers and the package identity for the Linux head, under their Windows names so the linked App
// code compiles unchanged.
// - Microsoft.Windows.Storage.Pickers does not exist in Uno (the App's Windows.Storage.Pickers.FileOpenPicker is Uno's).
// - Package and PackageId shadow Uno's types (CS0436, suppressed in the csproj): Uno's SignatureKind,
//   GetAppInstallerInfo and CheckUpdateAvailabilityAsync throw NotImplementedException.
// - Not shimmed: ApplicationData.LocalSettings (Uno's works on desktop: spike 1.1 read and wrote it at startup), and
//   StoreContext and PackageManager (Uno declares every member the Updater calls; the Updater only reaches them for a
//   Store-signed or .appinstaller package, which SignatureKind None and GetAppInstallerInfo null rule out).

// LINUX-STUB: 4.4 (save dialog through the FileChooser portal). Until then every save dialog is cancelled.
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

    public sealed class FileSavePicker
    {
        public FileSavePicker(global::Microsoft.UI.WindowId windowId)
        {
        }

        public string SuggestedFileName { get; set; } = "";

        public PickerLocationId SuggestedStartLocation { get; set; }

        public IDictionary<string, IList<string>> FileTypeChoices { get; } = new Dictionary<string, IList<string>>();

        public global::Windows.Foundation.IAsyncOperation<PickFileResult?> PickSaveFileAsync() =>
            Task.FromResult<PickFileResult?>(null).AsAsyncOperation();
    }
}

namespace Windows.ApplicationModel
{
    // LINUX-STUB: 4.4 (the package version: Id.Version is the app assembly's version until 4.4 checks it against the
    // release version).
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
