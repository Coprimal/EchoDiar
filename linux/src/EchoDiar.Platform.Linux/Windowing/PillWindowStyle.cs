using EchoDiar.Core.Settings;
using EchoDiar.Platform.Interop;
using Windows.Graphics;

// Linux twin of windows/src/EchoDiar.Platform/Windowing/PillWindowStyle.cs: same public API. The pill is a plain Uno
// window on the X11 host under XWayland (spikes/decisions.md 1.3); a handle is its XID (the Win32Interop shadow in the
// head gives it). Rects are X pixels (the AppWindow's units on X11), scales X pixels per DIP. The placement math
// (FrameAt, OffsetOf) is the Windows code.
namespace EchoDiar.Platform.Windowing;

/// <summary>A monitor, as the pill places itself on it.</summary>
/// <param name="Device">The RandR monitor's name: the output's connector (<c>DP-1</c>).</param>
/// <param name="WorkArea">The monitor without GNOME's top bar and docks, in X pixels.</param>
/// <param name="Scale">X pixels per DIP (<c>Xft.dpi / 96</c>, the same on every monitor under XWayland).</param>
public sealed record PillMonitor(string Device, RectInt32 WorkArea, double Scale)
{
    /// <summary>
    /// The <c>pillPositions</c> key: the connector name, which survives reboots and arrangement changes like the Windows
    /// device interface name and the macOS display UUID.
    /// </summary>
    public string Key => Device;
}

/// <summary>
/// The floating pill's window: no decorations, a utility window kept above the others (fullscreen ones too), on every
/// workspace, out of the taskbar and the window switcher, clipped to a capsule. A handle is the window's XID.
/// <para>
/// The App calls <see cref="Apply"/> before the first show: the window type and the state are read by the window
/// manager when the window is mapped. Hiding withdraws the window, and the window manager then drops its
/// <c>_NET_WM_STATE</c>; <see cref="PillVisibility"/> applies the style again before each new map.
/// </para>
/// </summary>
public static class PillWindowStyle
{
    /// <summary>Gap between the pill and the work area's or the meeting window's corner, in DIPs (macOS <c>inset</c>).</summary>
    public const double Inset = 8;

    private const nint MwmHintsDecorations = 1 << 1;
    private const nint NetWmStateAdd = 1;
    private const nint SourceApplication = 1;
    private const nint SourcePager = 2;

    private static readonly Lock Gate = new();

    /// <summary>The windows <see cref="Apply"/> styled: only these are reported gone (see <see cref="IsAlive"/>).</summary>
    private static readonly HashSet<nint> Styled = [];

    /// <summary>
    /// No decorations (<c>_MOTIF_WM_HINTS</c>, keeping the functions Uno set), <c>_NET_WM_WINDOW_TYPE_UTILITY</c>, the
    /// position kept (<see cref="X11Windows.KeepPosition"/>), and <c>_NET_WM_STATE</c> ABOVE, STICKY, SKIP_TASKBAR and
    /// SKIP_PAGER: written as the window's property while it is
    /// unmapped (the window manager reads it at the map), sent to the window manager once it is mapped. No
    /// override-redirect: Uno resets the geometry of a window mapped again that way (spike 1.3). False when the window
    /// does not exist or the X server can't be reached.
    /// </summary>
    public static bool Apply(nint hwnd)
    {
        if (hwnd == 0 || !X11.Run(display => ApplyOn(display, hwnd), false)) return false;
        lock (Gate) Styled.Add(hwnd);
        return true;
    }

    /// <summary><see cref="Apply"/> on the private connection (also before <see cref="PillVisibility"/> maps it again).</summary>
    internal static bool ApplyOn(nint display, nint window)
    {
        if (!X11.Exists(display, window, out var mapped)) return false;
        var motif = X11.Atom(display, "_MOTIF_WM_HINTS");
        // flags, functions, decorations, input_mode, status
        var hints = X11.GetLongs(display, window, motif, motif) is { Length: 5 } read ? read : new nint[5];
        hints[0] |= MwmHintsDecorations;
        hints[2] = 0;
        X11.SetLongs(display, window, motif, motif, hints);
        X11.SetLongs(display, window, X11.Atom(display, "_NET_WM_WINDOW_TYPE"), X11.XaAtom,
            [X11.Atom(display, "_NET_WM_WINDOW_TYPE_UTILITY")]);
        // Mapped where the App placed it, not where the window manager would put a new window.
        X11Windows.KeepPositionOn(display, window);
        nint[] states =
        [
            X11.Atom(display, "_NET_WM_STATE_ABOVE"),
            X11.Atom(display, "_NET_WM_STATE_STICKY"),
            X11.Atom(display, "_NET_WM_STATE_SKIP_TASKBAR"),
            X11.Atom(display, "_NET_WM_STATE_SKIP_PAGER"),
        ];
        var state = X11.Atom(display, "_NET_WM_STATE");
        if (mapped)
        {
            // A client message carries two states.
            X11.SendToRoot(display, window, state, NetWmStateAdd, states[0], states[1], SourceApplication);
            X11.SendToRoot(display, window, state, NetWmStateAdd, states[2], states[3], SourceApplication);
        }
        else
        {
            var current = X11.GetLongs(display, window, state, X11.XaAtom) ?? [];
            X11.SetLongs(display, window, state, X11.XaAtom, current.Union(states).ToArray());
        }
        return true;
    }

    /// <summary>
    /// False once the window is destroyed (closed by the system or the user). Only a window <see cref="Apply"/> styled
    /// is ever reported gone, and only when the X server says so (BadWindow): an unknown handle, or no X server, counts as
    /// alive, since the App drops (without closing) a window that is not alive and makes a new one (5.4: a window leaked
    /// per update until the X server refused clients).
    /// </summary>
    public static bool IsAlive(nint hwnd)
    {
        if (hwnd == 0) return false;
        lock (Gate)
        {
            if (!Styled.Contains(hwnd)) return true;
        }
        if (!X11.TryRun(display => X11.Exists(display, hwnd, out _), out var exists, out var error) || exists) return true;
        if (error != X11.BadWindow) return true;
        lock (Gate) Styled.Remove(hwnd);
        return false;
    }

    /// <summary>
    /// The active window (<c>_NET_ACTIVE_WINDOW</c>); 0 when none, or when it is a native Wayland window, which the X
    /// server does not know.
    /// </summary>
    public static nint ForegroundWindow() =>
        X11.Run(display => X11.GetLongs(display, X11.Root(display), X11.Atom(display, "_NET_ACTIVE_WINDOW"), X11.XaWindow) is [var active, ..]
            ? active
            : 0, 0);

    /// <summary>
    /// The active window's process id, from the X-Resource extension (Uno sets no <c>_NET_WM_PID</c>); 0 when there is
    /// no active X window or the server can't tell.
    /// </summary>
    public static unsafe int ForegroundProcessId()
    {
        var window = ForegroundWindow();
        if (window == 0) return 0;
        return X11.Run(display =>
        {
            const uint pidMask = 1 << 1; // XRES_CLIENT_ID_PID_MASK
            var spec = new X11.XResClientIdSpec { Client = window, Mask = pidMask };
            X11.XResQueryClientIds(display, 1, &spec, out var count, out var ids);
            if (ids == null) return 0;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    if (ids[i].Spec.Mask != pidMask) continue;
                    var pid = X11.XResGetClientPid(&ids[i]);
                    if (pid > 0) return pid;
                }
                return 0;
            }
            finally
            {
                X11.XResClientIdsDestroy(count, ids);
            }
        }, 0);
    }

    /// <summary>
    /// <paramref name="window"/> is the pill or a window it owns (<c>WM_TRANSIENT_FOR</c>, followed up a few owners).
    /// Uno draws the pill's flyouts inside the pill's own window, so in practice the pill itself.
    /// </summary>
    public static bool IsPillOrOwned(nint window, nint pill)
    {
        if (window == 0) return false;
        if (window == pill) return true;
        return X11.Run(display =>
        {
            var current = window;
            for (var hops = 0; hops < 8; hops++)
            {
                if (X11.XGetTransientForHint(display, current, out var owner) == 0 || owner == 0) return false;
                if (owner == pill) return true;
                current = owner;
            }
            return false;
        }, false);
    }

    /// <summary>
    /// Gives the focus back to <paramref name="window"/> when it still exists, through <c>_NET_ACTIVE_WINDOW</c> sent as
    /// a pager would (the user just used that window; an application request falls under GNOME's focus-stealing
    /// prevention). False when the window is gone or the X server can't be reached.
    /// </summary>
    public static bool SetForeground(nint window) =>
        window != 0 && X11.Run(display =>
        {
            if (!X11.Exists(display, window, out _)) return false;
            X11.SendToRoot(display, window, X11.Atom(display, "_NET_ACTIVE_WINDOW"), SourcePager);
            return true;
        }, false);

    /// <summary>
    /// Clips the window to a capsule at its current size (corner radius = half the shorter side), as the Windows region:
    /// the Shape extension's bounding region, which also limits input. False when the window is gone, has no size yet, or
    /// the server has no Shape extension.
    /// </summary>
    public static unsafe bool UpdateShape(nint hwnd) =>
        hwnd != 0 && X11.Run(display =>
        {
            if (X11.XShapeQueryExtension(display, out _, out _) == 0) return false;
            if (X11.XGetGeometry(display, hwnd, out _, out _, out _, out var width, out var height, out _, out _) == 0) return false;
            if (width == 0 || height == 0 || width > short.MaxValue || height > short.MaxValue) return false;
            var rows = CapsuleRows((int)width, (int)height);
            fixed (X11.XRectangle* rectangles = rows)
            {
                X11.XShapeCombineRectangles(display, hwnd, X11.ShapeBounding, 0, 0, rectangles, rows.Length, X11.ShapeSet,
                    X11.YXBanded);
            }
            return true;
        }, false);

    /// <summary>
    /// LINUX-PERMANENT: Linux has no way to leave one window out of screen captures (spike 1.3: a ScreenCast stream
    /// shows every overlay; no <c>WDA_EXCLUDEFROMCAPTURE</c>). With <paramref name="shown"/> false the spike's fallback
    /// applies instead: the pill hides while it sits on the monitor EchoDiar is capturing (<see cref="PillVisibility"/>).
    /// Always true: the setting is honored that way, so the pill is never kept hidden for it.
    /// </summary>
    public static bool SetShownInCaptures(nint hwnd, bool shown)
    {
        PillVisibility.SetExcluded(hwnd, !shown);
        return true;
    }

    /// <summary>The monitor that contains most of <paramref name="rect"/>, else the nearest one; null when none can be read.</summary>
    public static PillMonitor? MonitorFor(RectInt32 rect) =>
        X11Displays.For(rect, nearest: true) is { } display
            ? new PillMonitor(display.Name, display.WorkArea, X11Displays.Scale())
            : null;

    /// <summary>
    /// The pill's frame whose top-right corner sits at <paramref name="offset"/> from <paramref name="anchor"/>'s
    /// top-right corner, clamped into <paramref name="workArea"/> (top and right edges win), as macOS <c>place()</c>.
    /// The anchor is the work area for <c>pillPositions</c> and the meeting window for <c>pillWindowOffset</c>.
    /// </summary>
    /// <param name="offset">
    /// In DIPs with the macOS signs: x grows to the right, y grows upward. Null = <see cref="Inset"/> inside the
    /// corner, (-8, -8).
    /// </param>
    /// <param name="width">The pill's width in X pixels.</param>
    /// <param name="height">The pill's height in X pixels.</param>
    /// <param name="scale">The anchor monitor's <see cref="PillMonitor.Scale"/>.</param>
    public static RectInt32 FrameAt(RectInt32 anchor, PillPosition? offset, int width, int height, double scale, RectInt32 workArea)
    {
        var right = anchor.X + anchor.Width + (int)Math.Round((offset?.X ?? -Inset) * scale);
        var top = anchor.Y - (int)Math.Round((offset?.Y ?? -Inset) * scale);
        var x = Math.Min(Math.Max(right - width, workArea.X), workArea.X + workArea.Width - width);
        var y = Math.Max(Math.Min(top, workArea.Y + workArea.Height - height), workArea.Y);
        return new RectInt32(x, y, width, height);
    }

    /// <summary>
    /// What to store after a drag: <paramref name="frame"/>'s top-right corner from <paramref name="anchor"/>'s, in DIPs
    /// with the macOS signs (the inverse of <see cref="FrameAt"/>; macOS <c>panelMoved()</c> and <c>savePosition()</c>).
    /// </summary>
    public static PillPosition OffsetOf(RectInt32 frame, RectInt32 anchor, double scale) => new()
    {
        X = (frame.X + frame.Width - (anchor.X + anchor.Width)) / scale,
        Y = (anchor.Y - frame.Y) / scale,
    };

    /// <summary>
    /// A capsule as Shape rectangles in YX-banded order, one band per run of rows with the same span. A row's span leaves
    /// out what lies outside the two half-discs at the ends (radius = half the shorter side), measured at the row's center.
    /// </summary>
    internal static X11.XRectangle[] CapsuleRows(int width, int height)
    {
        var radius = Math.Min(width, height) / 2.0;
        var bands = new List<X11.XRectangle>();
        for (var row = 0; row < height;)
        {
            var inset = InsetAt(row);
            var end = row + 1;
            while (end < height && InsetAt(end) == inset) end++;
            bands.Add(new X11.XRectangle
            {
                X = (short)inset, Y = (short)row, Width = (ushort)Math.Max(0, width - 2 * inset), Height = (ushort)(end - row),
            });
            row = end;
        }
        return bands.ToArray();

        int InsetAt(int row)
        {
            // From the row's center to the nearest disc center (top or left one, bottom or right one); 0 in a straight middle.
            var center = row + 0.5;
            var dy = center < radius ? radius - center : center > height - radius ? center - (height - radius) : 0;
            return (int)Math.Round(radius - Math.Sqrt(Math.Max(0, radius * radius - dy * dy)));
        }
    }
}
