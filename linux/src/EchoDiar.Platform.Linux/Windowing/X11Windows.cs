using EchoDiar.Platform.Interop;
using Windows.Graphics;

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

    /// <summary><c>_NET_WM_STATE</c> client message action: add the state.</summary>
    private const nint NetWmStateAdd = 1;

    /// <summary>ICCCM <c>WM_HINTS</c> flag: the <c>input</c> field is set.</summary>
    private const nint InputHint = 1;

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
    /// Where a mapped window is, as a move and a resize before its next map (with <see cref="KeepPosition"/>) put it back:
    /// the top-left of the window manager's visible frame (its title bar included, its shadow not:
    /// <c>_NET_FRAME_EXTENTS</c>), which north-west gravity takes as the position, and the size of the client area. Uno's
    /// <c>AppWindow.Position</c> and <c>Size</c> are those of the window manager's frame window, shadow included. Null when
    /// the window is not mapped or is gone, or the X server can't be reached.
    /// </summary>
    public static RectInt32? PlacedFrame(nint window) =>
        window == 0 ? null : X11.Run<RectInt32?>(display =>
        {
            if (!X11.Exists(display, window, out var mapped) || !mapped) return null;
            if (X11Displays.ReadFrame(display, window) is not { } client) return null;
            // left, right, top, bottom; unset without decorations
            var extents = X11.GetLongs(display, window, X11.Atom(display, "_NET_FRAME_EXTENTS"), X11.XaCardinal);
            var (left, top) = extents is [var l, _, var t, _] ? ((int)l, (int)t) : (0, 0);
            return new RectInt32(client.X - left, client.Y - top, client.Width, client.Height);
        }, null);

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
    /// Never gives the window the keyboard focus, as Win32's <c>WS_EX_NOACTIVATE</c>: ICCCM's "No Input" model
    /// (<c>WM_HINTS</c> input False, <c>WM_TAKE_FOCUS</c> left out of <c>WM_PROTOCOLS</c>), so the window manager
    /// neither focuses it when it is mapped nor when it is clicked. Pointer events still reach it. Call it before each
    /// map (a withdrawn window may be mapped with new hints). False when the window is gone or the X server can't be
    /// reached.
    /// </summary>
    public static bool RefuseFocus(nint window) => window != 0 && X11.Run(display => RefuseFocusOn(display, window), false);

    internal static bool RefuseFocusOn(nint display, nint window)
    {
        if (!X11.Exists(display, window, out _)) return false;
        var property = X11.Atom(display, "WM_HINTS");
        // flags, input, initial_state, icon_pixmap, icon_window, icon_x, icon_y, icon_mask, window_group (ICCCM 4.1.2.4)
        var hints = X11.GetLongs(display, window, property, X11.XaWmHints) is { Length: >= 9 } current ? current : new nint[9];
        hints[0] |= InputHint;
        hints[1] = 0;
        X11.SetLongs(display, window, property, X11.XaWmHints, hints);
        var protocols = X11.Atom(display, "WM_PROTOCOLS");
        var takeFocus = X11.Atom(display, "WM_TAKE_FOCUS");
        if (X11.GetLongs(display, window, protocols, X11.XaAtom) is { } list && list.Contains(takeFocus))
        {
            X11.SetLongs(display, window, protocols, X11.XaAtom, list.Where(atom => atom != takeFocus).ToArray());
        }
        return true;
    }

    /// <summary>
    /// Makes the window cover its whole monitor, the top bar and docks included (the source picker's overlays), where
    /// Mutter otherwise keeps a window inside the work area: <c>_NET_WM_STATE_FULLSCREEN</c>, written into
    /// <c>_NET_WM_STATE</c> while the window is unmapped (Mutter 50 takes it from there at the map, whatever the window's
    /// type). Once it is mapped, the state goes as a client message, which Mutter honours only for a normal window
    /// (<c>meta_window_recalc_features</c>), so the type is set back to <c>_NET_WM_WINDOW_TYPE_NORMAL</c> first; only
    /// then, since GNOME Shell animates the map and the close of normal windows, not of utility ones. Call it after
    /// <see cref="PillWindowStyle.Apply"/>. False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool CoverMonitor(nint window) =>
        window != 0 && X11.Run(display =>
        {
            if (!X11.Exists(display, window, out var mapped)) return false;
            var state = X11.Atom(display, "_NET_WM_STATE");
            var fullscreen = X11.Atom(display, "_NET_WM_STATE_FULLSCREEN");
            if (mapped)
            {
                X11.SetLongs(display, window, X11.Atom(display, "_NET_WM_WINDOW_TYPE"), X11.XaAtom,
                    [X11.Atom(display, "_NET_WM_WINDOW_TYPE_NORMAL")]);
                X11.SendToRoot(display, window, state, NetWmStateAdd, fullscreen, 0, SourceApplication);
            }
            else
            {
                var current = X11.GetLongs(display, window, state, X11.XaAtom) ?? [];
                X11.SetLongs(display, window, state, X11.XaAtom, current.Union([fullscreen]).ToArray());
            }
            return true;
        }, false);

    /// <summary>The window's visual depth in bits (32 = ARGB, so its transparent pixels show what is below); 0 when unknown.</summary>
    public static int Depth(nint window) =>
        window == 0 ? 0 : X11.Run(display =>
            X11.XGetGeometry(display, window, out _, out _, out _, out _, out _, out _, out var depth) != 0 ? (int)depth : 0, 0);

    /// <summary>The pointer's position in root coordinates (X pixels); null when the X server can't be reached.</summary>
    public static PointInt32? Pointer() =>
        X11.Run<PointInt32?>(display =>
            X11.XQueryPointer(display, X11.Root(display), out _, out _, out var x, out var y, out _, out _, out _) != 0
                ? new PointInt32(x, y)
                : null, null);

    /// <summary>
    /// Takes clicks only inside the circle that fills a <paramref name="diameter"/> square window (the camera bubble):
    /// a round Shape input region, so clicks on its transparent corners reach the window below, as a Win32 layered
    /// window's transparent pixels do. The drawing is not clipped. False when the window is gone or the server has no
    /// Shape extension.
    /// </summary>
    public static unsafe bool SetRoundInput(nint window, int diameter) =>
        window != 0 && diameter > 0 && diameter <= short.MaxValue && X11.Run(display =>
        {
            if (X11.XShapeQueryExtension(display, out _, out _) == 0 || !X11.Exists(display, window, out _)) return false;
            var rows = PillWindowStyle.CapsuleRows(diameter, diameter);
            fixed (X11.XRectangle* rectangles = rows)
            {
                X11.XShapeCombineRectangles(display, window, X11.ShapeInput, 0, 0, rectangles, rows.Length, X11.ShapeSet,
                    X11.YXBanded);
            }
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

/// <summary>
/// An overlay window of the screen video (the camera bubble, the recording outline) on the X11 host (spike 1.3): a plain
/// Uno window with a transparent background (an ARGB visual; see <see cref="ClearRootBackground"/>), no border or title
/// bar, styled as the pill
/// (<see cref="PillWindowStyle.Apply"/>: a utility window kept above the others, on every workspace, out of the taskbar
/// and the window switcher) and never focused (<see cref="X11Windows.RefuseFocus"/>) unless made focusable (the source
/// picker, for Esc), all set before it is mapped.
/// Placed through its AppWindow (X pixels on X11); hidden by withdrawing its X window and shown again by mapping it,
/// since Uno 7's <c>AppWindow.Hide</c> does nothing on X11 and its <c>Show</c> maps a window only once (guard #16).
/// No override-redirect: Uno resets the geometry of a window mapped again that way (spike 1.3).
/// UI thread only; never throws past the caller's own guard (the owners log).
/// </summary>
internal sealed class OverlayWindow
{
    private readonly Microsoft.UI.Xaml.Window _window;
    private readonly string _name;
    private readonly Action<string>? _log;
    private readonly bool _focusable;
    private readonly bool _coverMonitor;
    private nint _xid;
    private bool _shownOnce;
    private bool _noXidLogged;
    /// <summary>The panels above the content whose background <see cref="ClearRootBackground"/> keeps transparent.</summary>
    private readonly HashSet<Microsoft.UI.Xaml.Controls.Panel> _cleared = [];
#if DEBUG
    /// <summary>The ancestors <see cref="ClearRootBackground"/> logged last.</summary>
    private string? _rootLogged;
#endif

    /// <param name="name">For the log and the window title ("camera bubble").</param>
    /// <param name="focusable">Takes the keyboard focus when clicked or <see cref="Activate"/>d (the source picker's Esc),
    /// instead of never being focused.</param>
    /// <param name="coverMonitor">Covers its whole monitor, the top bar and docks included
    /// (<see cref="X11Windows.CoverMonitor"/>, the source picker), instead of keeping the frame it is placed at.</param>
    public OverlayWindow(string name, Microsoft.UI.Xaml.UIElement content, Action<string>? log, bool focusable = false,
        bool coverMonitor = false)
    {
        _name = name;
        _log = log;
        _focusable = focusable;
        _coverMonitor = coverMonitor;
        _window = new Microsoft.UI.Xaml.Window { Title = $"EchoDiar {name}", Content = content };
        // The frame's clear colour, under the root panel (see ClearRootBackground).
        Uno.UI.Xaml.WindowHelper.SetBackground(_window,
            new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent));
        if (content is Microsoft.UI.Xaml.FrameworkElement element) element.Loaded += (_, _) => ClearRootBackground();
        if (_window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
        }
        _window.Closed += (_, _) =>
        {
            IsClosed = true;
            IsShown = false;
        };
    }

    /// <summary>Mapped by <see cref="Show"/>, not hidden or closed since.</summary>
    public bool IsShown { get; private set; }

    /// <summary>Closed (by <see cref="Close"/> or the system): it can't be shown again.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>The window's XID (Uno's <c>X11NativeWindow.WindowId</c>); 0 while Uno has none.</summary>
    public nint Xid
    {
        get
        {
            if (_xid != 0) return _xid;
            try
            {
                if (Uno.UI.Xaml.WindowHelper.GetNativeWindow(_window) is Uno.UI.NativeElementHosting.X11NativeWindow native)
                {
                    _xid = (nint)native.WindowId;
                }
            }
            catch (Exception e)
            {
                if (!_noXidLogged) _log?.Invoke($"{_name}: no X11 window id, {e.GetType().Name} {e.Message}");
                _noXidLogged = true;
            }
            return _xid;
        }
    }

    /// <summary>Moves and sizes the window to <paramref name="frame"/> (X pixels), shown or not.</summary>
    public void Place(RectInt32 frame)
    {
        if (IsClosed) return;
        _window.AppWindow.Move(new PointInt32(frame.X, frame.Y));
        _window.AppWindow.Resize(new SizeInt32(frame.Width, frame.Height));
    }

    /// <summary>Moves the window to (<paramref name="x"/>, <paramref name="y"/>), X pixels.</summary>
    public void Move(int x, int y)
    {
        if (!IsClosed) _window.AppWindow.Move(new PointInt32(x, y));
    }

    /// <summary>
    /// Maps the window, styled first (the window manager reads the type and the state at the map): the first time
    /// through Uno's Show (never activated), later by mapping its X window again. <paramref name="shape"/> sets its
    /// Shape regions once the XID is known. No-op while shown or once closed.
    /// </summary>
    public void Show(Func<nint, bool>? shape = null)
    {
        if (IsShown || IsClosed) return;
        ClearRootBackground();
        var xid = Xid;
        if (xid != 0) Style(xid, shape);
        if (!_shownOnce)
        {
            _shownOnce = true;
            _window.AppWindow.Show(false);
            if (xid == 0 && Xid is var late and not 0)
            {
                // Uno made its X window only at the show: styled now, mapped already (the state goes as client messages).
                _log?.Invoke($"{_name}: styled after the map");
                Style(late, shape);
            }
        }
        else if (xid != 0 && !X11Windows.MapAgain(xid))
        {
            _log?.Invoke($"{_name}: the X window could not be mapped again");
        }
        if (Xid == 0 && !_noXidLogged)
        {
            _noXidLogged = true;
            _log?.Invoke($"{_name}: no X11 window id: shown with Uno's defaults (decorated, not kept above, can't be hidden)");
        }
        IsShown = true;
#if DEBUG
        // Evidence for the VM checks: 32 = an ARGB visual (Uno asks for one; 24 would make every overlay opaque).
        _log?.Invoke($"{_name}: X visual depth {X11Windows.Depth(Xid)}");
#endif
    }

    /// <summary>
    /// Asks the window manager to raise and focus the window, as a pager would (<see cref="PillWindowStyle.SetForeground"/>):
    /// the user just clicked the App to open it, but Mutter turns an application's request down (focus-stealing
    /// prevention marks the window as demanding attention and the keys stay with the main window: Esc never reached the
    /// source picker, VM check 10.5). No-op unless shown.
    /// </summary>
    public void Activate()
    {
        if (IsShown && !PillWindowStyle.SetForeground(Xid)) _log?.Invoke($"{_name}: the X window could not be activated");
    }

    /// <summary>Withdraws the window (it leaves the screen). No-op unless shown.</summary>
    public void Hide()
    {
        if (!IsShown) return;
        IsShown = false;
        if (!X11Windows.Withdraw(Xid)) _log?.Invoke($"{_name}: the X window could not be withdrawn");
    }

    /// <summary>Hides and closes the window for good. Idempotent.</summary>
    public void Close()
    {
        Hide();
        if (IsClosed) return;
        IsClosed = true;
        _window.Close();
    }

    /// <summary>
    /// Logs where the window was asked to be (<paramref name="wanted"/>, X pixels at <paramref name="scale"/>) and where
    /// the X server has it: evidence for the VM checks, as no test runs this code.
    /// </summary>
    public void LogGeometry(RectInt32 wanted, double scale)
    {
        var actual = X11Displays.WindowFrame(Xid) is { } frame ? Text(frame) : "no frame";
        _log?.Invoke($"{_name}: placed at {Text(wanted)} (X pixels, scale {scale:0.##}); the X server has {actual}");

        static string Text(RectInt32 rect) => $"{rect.X},{rect.Y} {rect.Width}x{rect.Height}";
    }

    private void Style(nint xid, Func<nint, bool>? shape)
    {
        // CoverMonitor after Apply: on a mapped window it replaces the utility type Apply sets.
        var styled = PillWindowStyle.Apply(xid) & (!_coverMonitor || X11Windows.CoverMonitor(xid))
            & (_focusable || X11Windows.RefuseFocus(xid)) & (shape?.Invoke(xid) ?? true);
        if (!styled) _log?.Invoke($"{_name}: the overlay style was not fully applied");
    }

    /// <summary>
    /// Makes the window's root panels transparent, and keeps them so. LINUX-PERMANENT (Uno 7 on X11): the window's root,
    /// Uno's internal <c>XamlIslandRoot</c>, paints the theme's root background (white in the light theme) over the
    /// frame that <c>WindowHelper.SetBackground</c> clears; only a system backdrop, which the X11 host can't render,
    /// turns it off (<c>BorderHelper.UpdateBackground</c>). So every panel above the content that paints (only Uno's
    /// hosting panels are there) gets a transparent background, set again whenever Uno resets it (a theme change seeds
    /// every root again). The panels exist once the content is in its window's tree: called at the show and at Loaded.
    /// </summary>
    private void ClearRootBackground()
    {
        if (IsClosed) return;
        try
        {
            var path = new List<string>();
            var cleared = new List<string>();
            for (var node = _window.Content is { } content ? Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(content) : null;
                 node is not null;
                 node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
            {
                path.Add(Describe(node));
                if (node is not Microsoft.UI.Xaml.Controls.Panel panel || !Paints(panel.Background) || !_cleared.Add(panel)) continue;
                cleared.Add(Describe(panel));
                MakeTransparent(panel);
                panel.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Panel.BackgroundProperty, (_, _) =>
                {
                    if (Paints(panel.Background)) _window.DispatcherQueue.TryEnqueue(() => MakeTransparent(panel));
                });
            }
#if DEBUG
            // Each new tree once (the show's call may come before the content is in it, Loaded's after).
            var ancestors = path.Count > 0 ? string.Join(" > ", path) : "none yet";
            if (cleared.Count > 0 || ancestors != _rootLogged)
            {
                _rootLogged = ancestors;
                _log?.Invoke($"{_name}: made transparent: {(cleared.Count > 0 ? string.Join(", ", cleared) : "none")}"
                    + $" (ancestors: {ancestors})");
            }
#endif
        }
        catch (Exception e)
        {
            _log?.Invoke($"{_name}: the root background could not be cleared, {e.GetType().Name} {e.Message}");
        }

        static void MakeTransparent(Microsoft.UI.Xaml.Controls.Panel panel)
        {
            if (Paints(panel.Background)) panel.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        // Anything but no brush or a fully transparent colour.
        static bool Paints(Microsoft.UI.Xaml.Media.Brush? brush) =>
            brush is not null and not Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: 0 };

        static string Describe(Microsoft.UI.Xaml.DependencyObject node) =>
            node is Microsoft.UI.Xaml.Controls.Panel { Background: Microsoft.UI.Xaml.Media.SolidColorBrush brush }
                ? $"{node.GetType().Name}(#{brush.Color.A:X2}{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2})"
                : node.GetType().Name;
    }
}
