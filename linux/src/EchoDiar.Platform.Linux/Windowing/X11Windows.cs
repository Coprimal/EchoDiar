using EchoDiar.Platform.Interop;

namespace EchoDiar.Platform.Windowing;

/// <summary>
/// Linux only (LINUX-PERMANENT: the window calls Uno 7 lacks on X11, spike 1.1 guard #16). Handles are XIDs (the head's
/// Win32Interop shadow). Never throws.
/// </summary>
public static class X11Windows
{
    private const nint XaWmSizeHints = 41;
    private const nint UsPosition = 1 << 0;
    private const nint PPosition = 1 << 2;

    /// <summary>EWMH source indication: a normal application.</summary>
    private const nint SourceApplication = 1;

    /// <summary>
    /// Withdraws the window (ICCCM: it leaves the screen, the taskbar and Alt+Tab), as WinAppSDK's <c>AppWindow.Hide</c>
    /// does; Uno 7's Hide does nothing on X11. False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool Withdraw(nint window) =>
        window != 0 && X11.Run(display =>
        {
            if (!X11.Exists(display, window, out _)) return false;
            X11.XWithdrawWindow(display, window, X11.XDefaultScreen(display));
            return true;
        }, false);

    /// <summary>
    /// Maps a window <see cref="Withdraw"/> took off the screen again, where it was (<see cref="KeepPosition"/>): Uno 7's
    /// Show maps a window only the first time. False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool MapAgain(nint window) =>
        window != 0 && X11.Run(display =>
        {
            if (!X11.Exists(display, window, out _)) return false;
            KeepPositionOn(display, window);
            X11.XMapWindow(display, window);
            return true;
        }, false);

    /// <summary>
    /// Asks the window manager to activate the window (<c>_NET_ACTIVE_WINDOW</c>: a minimized window is restored, then
    /// raised and focused), as an application, with the X server's time now: Uno's Activate only raises it on X11, which
    /// leaves a minimized or background window where it is (spike 5.4). For the main window shown from a background path
    /// (the tray icon, a notification, a second launch). False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool Activate(nint window) =>
        window != 0 && X11.Run(display =>
        {
            if (!X11.Exists(display, window, out _)) return false;
            X11.SendToRoot(display, window, X11.Atom(display, "_NET_ACTIVE_WINDOW"), SourceApplication, X11.ServerTime(display));
            return true;
        }, false);

    /// <summary>
    /// Marks the window's position as asked for (<c>WM_NORMAL_HINTS</c> USPosition and PPosition, keeping the hints Uno
    /// set), so the window manager maps it where the App moved it instead of placing it itself. Call it before the
    /// window is mapped. False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool KeepPosition(nint window) => window != 0 && X11.Run(display => KeepPositionOn(display, window), false);

    internal static bool KeepPositionOn(nint display, nint window)
    {
        var property = X11.Atom(display, "WM_NORMAL_HINTS");
        // flags, then 17 fields (XSizeHints as the wire format, ICCCM 4.1.2.3)
        var hints = X11.GetLongs(display, window, property, XaWmSizeHints) is { Length: >= 18 } current ? current : new nint[18];
        hints[0] |= UsPosition | PPosition;
        X11.SetLongs(display, window, property, XaWmSizeHints, hints);
        return true;
    }

    /// <summary>
    /// Sizes the window's client area (no title bar), as WinAppSDK's <c>AppWindow.ResizeClient</c>: Uno's
    /// <c>AppWindow.Resize</c> sizes the window manager's frame. The window manager applies it a moment later (the
    /// AppWindow's Size and Changed follow). False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool ResizeClient(nint window, int width, int height) =>
        window != 0 && width > 0 && height > 0 && X11.Run(display =>
        {
            if (!X11.Exists(display, window, out _)) return false;
            X11.XResizeWindow(display, window, (uint)width, (uint)height);
            return true;
        }, false);

    /// <summary>
    /// Lets clicks through the window to the one below (<paramref name="through"/>: an empty Shape input region, spike
    /// 1.3's outline), or takes them again (the input region follows the bounding one). For the overlays of 10.x. False
    /// when the window is gone or the server has no Shape extension.
    /// </summary>
    public static unsafe bool SetClickThrough(nint window, bool through) =>
        window != 0 && X11.Run(display =>
        {
            if (X11.XShapeQueryExtension(display, out _, out _) == 0 || !X11.Exists(display, window, out _)) return false;
            if (through)
            {
                X11.XShapeCombineRectangles(display, window, X11.ShapeInput, 0, 0, null, 0, X11.ShapeSet, X11.YXBanded);
            }
            else
            {
                X11.XShapeCombineMask(display, window, X11.ShapeInput, 0, 0, 0, X11.ShapeSet);
            }
            return true;
        }, false);
}
