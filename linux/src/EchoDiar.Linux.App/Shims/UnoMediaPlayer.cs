using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using EchoDiar.App.Services;
using EchoDiar.Linux.Core.Media;
using EchoDiar.Platform.Interop;
using Uno.Media.Playback;
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EchoDiar.App;

/// <summary>
/// Linux only: fixes to Uno 7.0.65's libVLC MediaPlayer (Uno.UI.MediaPlayer.X11), by reflection into its internal
/// <c>SharedMediaPlayerExtension</c>, used by Shims/VideoPaneViewShim.cs. Each is guarded: when Uno's internals differ (a
/// version bump), it is skipped with a trace line and Uno's own behavior stays.
/// <list type="bullet">
/// <item><see cref="UseEchoDiarInstance"/>: Uno makes its one libVLC instance itself (static <c>_vlc</c>,
/// <c>--start-paused</c> only), with an audio stream named "VLC media player (LibVLC …)" in the default role, whose mute
/// WirePlumber saves for every app of that role (6.4). The instance is made here instead, before Uno makes one:
/// Uno's arguments, no audio at all, named EchoDiar (<see cref="VlcOptions.VideoPane"/>).</item>
/// <item><see cref="MakePauseIdempotent"/>: Uno's <c>Pause()</c> calls libVLC's <c>libvlc_media_player_pause</c>, which
/// toggles: on a paused player it plays. The playback controller pauses players that may already be paused (each seek
/// while paused, the end of the audio, a newly opened video), so the video played by itself and stopped on a later
/// frame than the play head (6.4). <c>Pause()</c> becomes <c>SetPause(true)</c>.</item>
/// <item><see cref="ReportSeeks"/>: the same wrapper reports each seek (a <c>Position</c> set by the app, not Uno's own
/// echo of libVLC's time), for the video pane's poster frame.</item>
/// <item><see cref="PaintBlack"/>: Uno makes the X11 window libVLC draws into with a white background, which shows
/// wherever libVLC has drawn nothing yet (before its first picture, after a resize while paused): it is made black, the
/// pane's own background.</item>
/// </list>
/// </summary>
internal static class UnoMediaPlayer
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>Uno's extension type: the name Uno's X11 host itself registers.</summary>
    private static readonly Type? ExtensionType =
        Type.GetType("Uno.UI.MediaPlayer.X11.SharedMediaPlayerExtension, Uno.UI.MediaPlayer.X11");

    private static bool _seeded;

    /// <summary>
    /// Gives Uno's MediaPlayer EchoDiar's libVLC instance. Call it on the UI thread before the first
    /// <see cref="Windows.Media.Playback.MediaPlayer"/> is made (a MediaPlayerElement makes one when its template is
    /// applied); Uno makes its instance in the first one's extension. Once per process; later calls do nothing.
    /// </summary>
    public static void UseEchoDiarInstance()
    {
        if (_seeded) return;
        _seeded = true;
        try
        {
            var vlc = ExtensionType?.GetField("_vlc", Static);
            var initialized = ExtensionType?.GetField("_vlcInitialized", Static);
            if (vlc?.FieldType != typeof(LibVLCSharp.Shared.LibVLC) || initialized?.FieldType != typeof(int))
            {
                Trace("Uno's libVLC instance fields were not found: Uno's own instance is used");
                return;
            }
            if ((int)initialized.GetValue(null)! != 0)
            {
                Trace("Uno already made its libVLC instance: it is used");
                return;
            }
            var unoArguments = ExtensionType!.GetField("VlcInitArgs", Static)?.GetValue(null) as string[] ?? ["--start-paused"];
            vlc.SetValue(null, LibVlc.Create(VlcOptions.VideoPane(unoArguments)));
            initialized.SetValue(null, 1);
        }
        catch (Exception e)
        {
            Trace($"could not give Uno EchoDiar's libVLC instance: {e}");
        }
    }

    /// <summary>
    /// Makes <paramref name="player"/>'s <c>Pause()</c> pause only (never resume). Returns false, and leaves the player
    /// as it is, when Uno's internals are not as expected.
    /// </summary>
    public static bool MakePauseIdempotent(Windows.Media.Playback.MediaPlayer player)
    {
        try
        {
            var field = typeof(Windows.Media.Playback.MediaPlayer).GetField("_extension", Instance);
            if (field?.GetValue(player) is not IMediaPlayerExtension extension || extension is PauseGuard ||
                extension.GetType() != ExtensionType ||
                ExtensionType!.GetProperty("VlcPlayer", Instance)?.GetValue(extension) is not VlcPlayer vlcPlayer)
            {
                Trace("Uno's MediaPlayer extension was not found: Pause() stays a toggle");
                return false;
            }
            var guard = DispatchProxy.Create<IMediaPlayerExtension, PauseGuard>();
            ((PauseGuard)(object)guard).Wrap(extension, vlcPlayer);
            field.SetValue(player, guard);
            return true;
        }
        catch (Exception e)
        {
            Trace($"could not make Pause() idempotent: {e}");
            return false;
        }
    }

    /// <summary>
    /// Calls <paramref name="seeked"/> (on the thread that seeks, the UI thread) after each <c>Position</c> the app sets
    /// on <paramref name="player"/>, once <see cref="MakePauseIdempotent"/> wrapped it. Uno sets <c>Position</c> itself
    /// with each libVLC time change, flagged by its <c>_updatingPositionFromNative</c>: those are not seeks. Returns
    /// false, and reports nothing, when the wrapper or that flag is not found.
    /// </summary>
    public static bool ReportSeeks(Windows.Media.Playback.MediaPlayer player, Action<TimeSpan> seeked)
    {
        try
        {
            var native = ExtensionType?.GetField("_updatingPositionFromNative", Instance);
            if (typeof(Windows.Media.Playback.MediaPlayer).GetField("_extension", Instance)?.GetValue(player) is not PauseGuard guard ||
                native?.FieldType != typeof(bool))
            {
                Trace("Uno's MediaPlayer extension or its native-position flag was not found: seeks are not reported");
                return false;
            }
            guard.ReportSeeks(native, seeked);
            return true;
        }
        catch (Exception e)
        {
            Trace($"could not report seeks: {e}");
            return false;
        }
    }

    /// <summary>
    /// Gives the X11 window under <paramref name="element"/> (Uno's <c>X11MediaPlayerPresenterExtension</c>, the window
    /// libVLC draws into) a black background. Call it on the UI thread once the element's template is applied (its
    /// Loaded); once per window and element. Returns false, and leaves it white, when Uno's internals are not as
    /// expected, the X server cannot be reached or the window is gone.
    /// <para>Only the window id is taken from Uno (X window ids are global to the server), never its <c>Display*</c>:
    /// Uno uses that connection on other threads too (its finalizer destroys the window through it). The paint is one
    /// short sequence on a private connection (open, set the background, clear, <c>XSync</c>, close) on this thread.
    /// The window stays alive meanwhile: Uno destroys it only in its presenter extension's finalizer, and the element
    /// holds the presenter.</para>
    /// <para>A window that no longer exists gives a BadWindow error, which Xlib's default handler answers with
    /// <c>exit()</c>. Uno installs its own logging handler at startup, but this code does not rely on it: for the
    /// sequence it installs the no-op <see cref="IgnoreErrors"/>, and restores the previous handler right after the
    /// <c>XSync</c> that delivers the sequence's errors. <c>XSetErrorHandler</c> is process-global: in that short window
    /// an error on another thread's connection is ignored too (Uno's handler would only have logged it), and a handler
    /// another thread installs is overwritten. The previous handler is not chained: Uno's 7.0.65 one only logs the error
    /// and returns 0.</para>
    /// </summary>
    public static bool PaintBlack(Microsoft.UI.Xaml.Controls.MediaPlayerElement element)
    {
        try
        {
            if (PictureWindow(element, out var reason) is not { } window)
            {
                Trace($"Uno's libVLC window was not found ({reason}): its background stays white");
                return false;
            }
            if (Painted.TryGetValue(element, out var painted) && painted.Value == window) return true;
            if (!PaintBlackPrivately(window, out var failure))
            {
                Trace($"could not paint Uno's libVLC window 0x{window:x} black ({failure}): its background stays white");
                return false;
            }
            Painted.AddOrUpdate(element, new StrongBox<nint>(window));
            Trace($"painted Uno's libVLC window 0x{window:x} black");
            return true;
        }
        catch (Exception e)
        {
            Trace($"could not paint Uno's libVLC window black: {e}");
            return false;
        }
    }

    /// <summary>
    /// The X11 window Uno made for <paramref name="element"/>'s picture (its presenter's), which it gives libVLC; null
    /// until the element's presenter exists, with what is missing in <paramref name="reason"/>.
    /// </summary>
    public static nint? PictureWindow(Microsoft.UI.Xaml.Controls.MediaPlayerElement element, out string reason)
    {
        var presenter = typeof(Microsoft.UI.Xaml.Controls.MediaPlayerElement).GetField("_mediaPlayerPresenter", Instance)
            ?.GetValue(element);
        var extension = presenter?.GetType().GetField("_extension", Instance)?.GetValue(presenter);
        var window = extension?.GetType().GetField("_x11Window", Instance)?.GetValue(extension);
        reason = presenter is null ? "no presenter" : extension is null ? "no presenter extension" : window is null ? "no window" : "";
        if (window?.GetType().GetProperty("Window")?.GetValue(window) is not nint id || id == 0)
        {
            if (reason.Length == 0) reason = "no window id";
            return null;
        }
        return id;
    }

    /// <summary>The window each element's picture was painted in (a new window, a new paint).</summary>
    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.MediaPlayerElement, StrongBox<nint>> Painted = new();

    /// <summary>Kept alive here: Xlib holds only its function pointer.</summary>
    private static readonly XErrorHandler IgnoreErrorsHandler = IgnoreErrors;

    /// <summary>The private connection of the running <see cref="PaintBlackPrivately"/> (UI thread only), else 0.</summary>
    private static nint _privateDisplay;

    /// <summary>Set by <see cref="IgnoreErrors"/> when the private connection got an error.</summary>
    private static volatile bool _privateFailed;

    /// <summary>Paints <paramref name="window"/> black on a private connection; see <see cref="PaintBlack"/>.</summary>
    private static bool PaintBlackPrivately(nint window, out string failure)
    {
        var display = XOpenDisplay(0);
        if (display == 0)
        {
            failure = "no connection to the X server";
            return false;
        }
        try
        {
            _privateDisplay = display;
            _privateFailed = false;
            var previous = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(IgnoreErrorsHandler));
            try
            {
                XSetWindowBackground(display, window, XBlackPixel(display, XDefaultScreen(display)));
                XClearWindow(display, window);
                // Waits for the server: the errors of the requests above, if any, reach the handler now.
                XSync(display, 0);
            }
            finally
            {
                XSetErrorHandler(previous);
                _privateDisplay = 0;
            }
            failure = _privateFailed ? "the window is gone" : "";
            return !_privateFailed;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }

    /// <summary>Ignores every X error, noting the private connection's in <see cref="_privateFailed"/>. Never throws.</summary>
    private static int IgnoreErrors(nint display, nint errorEvent)
    {
        if (display != 0 && display == _privateDisplay) _privateFailed = true;
        return 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(nint display, nint errorEvent);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern nint XOpenDisplay(nint displayName);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern int XCloseDisplay(nint display);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern nint XSetErrorHandler(nint handler);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern int XDefaultScreen(nint display);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern nuint XBlackPixel(nint display, int screen);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern int XSetWindowBackground(nint display, nint window, nuint pixel);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern int XClearWindow(nint display, nint window);

    [DllImport("libX11.so.6", ExactSpelling = true)]
    private static extern int XSync(nint display, int discard);

    /// <summary>libVLC's own player under <paramref name="player"/>, for what Uno does not expose; null when not found.</summary>
    public static VlcPlayer? VlcPlayerOf(Windows.Media.Playback.MediaPlayer player)
    {
        try
        {
            var extension = typeof(Windows.Media.Playback.MediaPlayer).GetField("_extension", Instance)?.GetValue(player);
            if (extension is PauseGuard guard) return guard.VlcPlayer;
            return extension is null ? null : ExtensionType?.GetProperty("VlcPlayer", Instance)?.GetValue(extension) as VlcPlayer;
        }
        catch (Exception e)
        {
            Trace($"could not reach libVLC's player: {e}");
            return null;
        }
    }

    private static void Trace(string message)
    {
        Debug.WriteLine($"EchoDiar: {message}");
        StartupTrace.Write($"uno media player: {message}");
    }

    /// <summary>
    /// Uno's extension with <c>Pause()</c> as <c>SetPause(true)</c>; every other member goes to Uno's, and a seek is
    /// reported after it (<see cref="ReportSeeks"/>).
    /// </summary>
    public class PauseGuard : DispatchProxy
    {
        private IMediaPlayerExtension? _inner;
        private FieldInfo? _native;
        private Action<TimeSpan>? _seeked;

        internal VlcPlayer? VlcPlayer { get; private set; }

        internal void Wrap(IMediaPlayerExtension inner, VlcPlayer vlcPlayer)
        {
            _inner = inner;
            VlcPlayer = vlcPlayer;
        }

        internal void ReportSeeks(FieldInfo native, Action<TimeSpan> seeked)
        {
            _native = native;
            _seeked = seeked;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMediaPlayerExtension.Pause) && args is null or { Length: 0 })
            {
                VlcPlayer!.SetPause(true);
                return null;
            }
            var seek = targetMethod.Name == "set_" + nameof(IMediaPlayerExtension.Position) && args is [TimeSpan] &&
                _seeked is not null && _native?.GetValue(_inner) is false;
            object? result;
            try
            {
                result = targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(e.InnerException);
                throw;
            }
            if (seek) _seeked!((TimeSpan)args![0]!);
            return result;
        }
    }
}
