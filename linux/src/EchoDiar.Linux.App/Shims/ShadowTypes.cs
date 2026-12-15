// Shadow types (spike 1.1): source types with the same full name as Uno types whose members are not implemented
// (they throw NotImplementedException). C# binds the head's code to the source type (CS0436, suppressed in the
// csproj), so the linked App code calls these instead, with no twin of the calling file. A shadow must define every
// member the App uses, and can't replace a type that an Uno API takes or returns.

namespace Microsoft.UI
{
    /// <summary>
    /// LINUX-PERMANENT: no Win32 handles on Linux. A window's "HWND" is its X11 window id (XID), the handle the Linux
    /// platform code (PillWindowStyle, X11Displays) works with; a monitor's is its DisplayId.
    /// </summary>
    public static class Win32Interop
    {
        private const global::System.Reflection.BindingFlags Instance =
            global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.Public
            | global::System.Reflection.BindingFlags.NonPublic;

        /// <summary>Uno's internal <c>AppWindow.NativeAppWindow</c> (its X11 window wrapper).</summary>
        private static readonly global::System.Reflection.PropertyInfo? NativeAppWindow =
            typeof(global::Microsoft.UI.Windowing.AppWindow).GetProperty("NativeAppWindow", Instance);

        private static bool _traced;

        /// <summary>
        /// The window's XID: Uno's <c>AppWindow</c> → its native window wrapper → <c>X11NativeWindow.WindowId</c> (the
        /// window the window manager manages; spike 1.3). When Uno's internals differ (a version bump) or the window is
        /// closed, the window id itself stands in: never 0, so the App does not take a live window for a destroyed one
        /// (PillWindowStyle.IsAlive counts an unknown handle as alive).
        /// </summary>
        public static nint GetWindowFromWindowId(WindowId windowId)
        {
            try
            {
                var appWindow = global::Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
                var native = appWindow is null ? null : NativeAppWindow?.GetValue(appWindow);
                var window = native?.GetType().GetProperty("NativeWindow", Instance)?.GetValue(native);
                if (window is global::Uno.UI.NativeElementHosting.X11NativeWindow { WindowId: var id } && id != 0) return id;
                Trace(appWindow is null ? "no AppWindow (closed)" : "Uno's native window was not found");
            }
            catch (Exception e)
            {
                Trace(e.Message);
            }
            return (nint)windowId.Value;
        }

        public static nint GetMonitorFromDisplayId(DisplayId displayId) => (nint)displayId.Value;

        private static void Trace(string why)
        {
            if (_traced) return;
            _traced = true;
            global::EchoDiar.App.Services.StartupTrace.Write($"Win32Interop: no X11 window id ({why}): the window id stands in.");
        }
    }
}

namespace Microsoft.UI.Windowing
{
    /// <summary>
    /// LINUX-PERMANENT: the X11 host's monitors (RandR 1.5 through X11Displays), in X pixels, the AppWindow's units on
    /// X11. A display's id is its position in the monitor list plus one. With no X server, one fixed 1440×900 display.
    /// </summary>
    public sealed class DisplayArea
    {
        private static readonly global::EchoDiar.Platform.Windowing.X11Display NoServer =
            new(0, "", new(0, 0, 1440, 900), new(0, 0, 1440, 900), true);

        private DisplayArea(global::EchoDiar.Platform.Windowing.X11Display display)
        {
            WorkArea = display.WorkArea;
            OuterBounds = display.Bounds;
            DisplayId = new((ulong)display.Index + 1);
        }

        public global::Windows.Graphics.RectInt32 WorkArea { get; }

        public global::Windows.Graphics.RectInt32 OuterBounds { get; }

        public DisplayId DisplayId { get; }

        /// <summary>The display with most of the window; else the nearest or the primary one, per the fallback (never null).</summary>
        public static DisplayArea GetFromWindowId(WindowId windowId, DisplayAreaFallback displayAreaFallback)
        {
            var frame = global::EchoDiar.Platform.Windowing.X11Displays.WindowFrame(Win32Interop.GetWindowFromWindowId(windowId));
            var display = frame is { } rect
                ? global::EchoDiar.Platform.Windowing.X11Displays.For(rect, displayAreaFallback == DisplayAreaFallback.Nearest)
                : null;
            return new(display ?? global::EchoDiar.Platform.Windowing.X11Displays.Primary() ?? NoServer);
        }

        /// <summary>The display with most of the rect; else the nearest or the primary one, per the fallback; null for None.</summary>
        public static DisplayArea? GetFromRect(global::Windows.Graphics.RectInt32 rect, DisplayAreaFallback displayAreaFallback)
        {
            var display = global::EchoDiar.Platform.Windowing.X11Displays.For(rect, displayAreaFallback == DisplayAreaFallback.Nearest)
                ?? (displayAreaFallback == DisplayAreaFallback.Primary ? global::EchoDiar.Platform.Windowing.X11Displays.Primary() : null);
            return display is null ? null : new(display);
        }
    }
}

namespace Windows.System
{
    /// <summary>
    /// Opens URIs, files and folders with xdg-open (Uno's LaunchFileAsync and LaunchFolderPathAsync throw). True when
    /// xdg-open succeeded, or still runs after a few seconds (a handler that stays in front); false when it failed or
    /// is missing. A target starting with '-' is refused (false): xdg-open would read it as an option, and it rejects "--"
    /// too.
    /// </summary>
    public static class Launcher
    {
        private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchUriAsync(global::System.Uri uri) =>
            Open(uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.OriginalString);

        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchFileAsync(global::Windows.Storage.IStorageFile file) =>
            Open(file.Path);

        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchFolderPathAsync(string path) => Open(path);

        /// <summary>The folder with the first of <see cref="FolderLauncherOptions.ItemsToSelect"/> selected, as
        /// ShellFiles.Reveal shows it (true at once; its failures are only logged).</summary>
        public static global::Windows.Foundation.IAsyncOperation<bool> LaunchFolderPathAsync(string path, FolderLauncherOptions options)
        {
            if (options.ItemsToSelect.Count == 0) return Open(path);
            global::EchoDiar.Platform.SystemServices.ShellFiles.Reveal(options.ItemsToSelect[0].Path);
            return Task.FromResult(true).AsAsyncOperation();
        }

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

    /// <summary>The options of <see cref="Launcher.LaunchFolderPathAsync(string, FolderLauncherOptions)"/> (Uno's throws).</summary>
    public sealed class FolderLauncherOptions
    {
        public IList<global::Windows.Storage.IStorageItem> ItemsToSelect { get; } = [];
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
