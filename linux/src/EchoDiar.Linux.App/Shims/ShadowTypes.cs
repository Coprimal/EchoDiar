// Shadow types (spike 1.1): source types with the same full name as Uno types whose members are not implemented
// (they throw NotImplementedException). C# binds the head's code to the source type (CS0436, suppressed in the
// csproj), so the linked App code calls these instead, with no twin of the calling file. A shadow must define every
// member the App uses, and can't replace a type that an Uno API takes or returns.

namespace Microsoft.UI
{
    // LINUX-STUB: 8.1 (window placement). No Win32 handles on Linux: the ids stand in for them.
    public static class Win32Interop
    {
        public static nint GetWindowFromWindowId(WindowId windowId) => (nint)windowId.Value;

        public static nint GetMonitorFromDisplayId(DisplayId displayId) => (nint)displayId.Value;
    }
}

namespace Microsoft.UI.Windowing
{
    // LINUX-STUB: 8.1 (the real displays and work areas). Until then one fixed 1440×900 display.
    public sealed class DisplayArea
    {
        private static readonly DisplayArea Primary = new();

        private DisplayArea()
        {
        }

        public global::Windows.Graphics.RectInt32 WorkArea { get; } = new(0, 0, 1440, 900);

        public global::Windows.Graphics.RectInt32 OuterBounds { get; } = new(0, 0, 1440, 900);

        public DisplayId DisplayId { get; } = new(1);

        public static DisplayArea GetFromWindowId(WindowId windowId, DisplayAreaFallback displayAreaFallback) => Primary;

        public static DisplayArea? GetFromRect(global::Windows.Graphics.RectInt32 rect, DisplayAreaFallback displayAreaFallback) =>
            Primary;
    }
}

namespace Windows.System
{
    /// <summary>
    /// Opens URIs, files and folders with xdg-open (Uno's LaunchFileAsync and LaunchFolderPathAsync throw). True when
    /// xdg-open succeeded, or still runs after a few seconds (a handler that stays in front); false when it failed or
    /// is missing. An ms-settings: URI (Windows Settings pages) has no handler on Linux: false, as on a Windows without
    /// a handler for the scheme. A target starting with '-' is refused (false): xdg-open would read it as an option, and
    /// it rejects "--" too.
    /// </summary>
    public static class Launcher
    {
        private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

        // LINUX-PERMANENT: Windows Settings pages (ms-settings:) do not exist on Linux.
        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchUriAsync(global::System.Uri uri) =>
            uri.IsAbsoluteUri && uri.Scheme.Equals("ms-settings", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(false).AsAsyncOperation()
                : Open(uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.OriginalString);

        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchFileAsync(global::Windows.Storage.IStorageFile file) =>
            Open(file.Path);

        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchFolderPathAsync(string path) => Open(path);

        private static global::Windows.Foundation.IAsyncOperation<bool> Open(string target) => Task.Run(() =>
        {
            if (target.Length == 0 || target.StartsWith('-')) return false;
            try
            {
                using var process = global::System.Diagnostics.Process.Start("xdg-open", [target]);
                return process is not null && (!process.WaitForExit(ExitWait) || process.ExitCode == 0);
            }
            catch (Exception)
            {
                return false; // No xdg-open (a build VM without a desktop).
            }
        }).AsAsyncOperation();
    }
}

namespace Windows.Security.Authorization.AppCapabilityAccess
{
    // LINUX-PERMANENT: no app capability consent on Linux (the portals ask for screen and camera; PipeWire gives the
    // microphone), so every capability reads as allowed.
    public sealed class AppCapability
    {
        private AppCapability()
        {
        }

        public static AppCapability Create(string capabilityName) => new();

        public AppCapabilityAccessStatus CheckAccess() => AppCapabilityAccessStatus.Allowed;

        public global::Windows.Foundation.IAsyncOperation<AppCapabilityAccessStatus> RequestAccessAsync() =>
            Task.FromResult(AppCapabilityAccessStatus.Allowed).AsAsyncOperation();
    }
}

namespace Windows.ApplicationModel.DataTransfer
{
    /// <summary>Uno's Clipboard (reached by reflection: this type hides it), plus SetContentWithOptions, which Uno lacks.</summary>
    public static class Clipboard
    {
        private static readonly Type UnoClipboard =
            Type.GetType("Windows.ApplicationModel.DataTransfer.Clipboard, Uno.WinRT", throwOnError: true)!;

        private static readonly Func<DataPackageView> UnoGetContent =
            UnoClipboard.GetMethod(nameof(GetContent), Type.EmptyTypes)!.CreateDelegate<Func<DataPackageView>>();

        private static readonly Action<DataPackage> UnoSetContent =
            UnoClipboard.GetMethod(nameof(SetContent), [typeof(DataPackage)])!.CreateDelegate<Action<DataPackage>>();

        public static DataPackageView GetContent() => UnoGetContent();

        public static void SetContent(DataPackage content) => UnoSetContent(content);

        // LINUX-PERMANENT: no clipboard history or cloud clipboard on Linux; the options are dropped.
        public static bool SetContentWithOptions(DataPackage content, ClipboardContentOptions options)
        {
            SetContent(content);
            return true;
        }
    }
}
