using System.Globalization;
using EchoDiar.Platform.Interop;
using Windows.Graphics;

namespace EchoDiar.Platform.Windowing;

/// <summary>A monitor of the X11 host (an XWayland output), in X pixels.</summary>
/// <param name="Index">Its position in <see cref="X11Displays.All"/>.</param>
/// <param name="Name">The RandR monitor's name: the output's connector (<c>DP-1</c>), stable across reboots.</param>
/// <param name="Bounds">The whole monitor.</param>
/// <param name="WorkArea">The monitor without GNOME's top bar and docks.</param>
/// <param name="IsPrimary">The primary monitor (the one with the top bar).</param>
public sealed record X11Display(int Index, string Name, RectInt32 Bounds, RectInt32 WorkArea, bool IsPrimary);

/// <summary>
/// Linux only (LINUX-PERMANENT: the X11 side of WinAppSDK's DisplayArea and the Win32 monitor calls): the monitors
/// through RandR 1.5 <c>XRRGetMonitors</c>, their work areas from Mutter's per-monitor <c>_GTK_WORKAREAS_D&lt;n&gt;</c>
/// (else the EWMH <c>_NET_WORKAREA</c>), and the X pixels per DIP. Every call reads the server again, so a monitor or
/// scale change is seen at once. Never throws.
/// </summary>
public static class X11Displays
{
    /// <summary>
    /// X pixels per DIP: <c>Xft.dpi / 96</c>, the scale Uno's X11 host draws with (spike 1.3: under GNOME's XWayland
    /// native scaling 150 % gives Xft.dpi 192, the scale rounded up, and the compositor shrinks the result). One value for
    /// every monitor. Read from the root window's RESOURCE_MANAGER, not Xlib's copy from when the connection opened.
    /// </summary>
    public static double Scale() => X11.Run(ReadScale, 1.0);

    /// <summary>The monitors; one covering the whole root window when RandR has none. Empty without an X server.</summary>
    public static IReadOnlyList<X11Display> All() => X11.Run(ReadAll, []);

    /// <summary>The primary monitor, else the first one; null without an X server.</summary>
    public static X11Display? Primary()
    {
        var all = All();
        return all.FirstOrDefault(display => display.IsPrimary) ?? all.FirstOrDefault();
    }

    /// <summary>
    /// The monitor that contains most of <paramref name="rect"/>; when none does, the nearest one with
    /// <paramref name="nearest"/>, else null.
    /// </summary>
    public static X11Display? For(RectInt32 rect, bool nearest)
    {
        X11Display? best = null;
        long bestArea = 0;
        long bestDistance = long.MaxValue;
        X11Display? closest = null;
        foreach (var display in All())
        {
            var area = Overlap(rect, display.Bounds);
            if (area > bestArea)
            {
                bestArea = area;
                best = display;
            }
            var distance = Distance(rect, display.Bounds);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                closest = display;
            }
        }
        return best ?? (nearest ? closest : null);
    }

    /// <summary>The window's frame in root coordinates (its client area: no WM frame); null when it is gone.</summary>
    public static RectInt32? WindowFrame(nint window) => window == 0 ? null : X11.Run(display => ReadFrame(display, window), null);

    internal static RectInt32? ReadFrame(nint display, nint window)
    {
        if (X11.XGetGeometry(display, window, out var root, out _, out _, out var width, out var height, out _, out _) == 0) return null;
        if (X11.XTranslateCoordinates(display, window, root, 0, 0, out var x, out var y, out _) == 0) return null;
        return new RectInt32(x, y, (int)width, (int)height);
    }

    private static double ReadScale(nint display)
    {
        var resources = X11.GetText(display, X11.Root(display), X11.Atom(display, "RESOURCE_MANAGER"), X11.XaString);
        foreach (var line in (resources ?? "").Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0 || line[..colon].Trim() != "Xft.dpi") continue;
            return double.TryParse(line[(colon + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi) && dpi > 0
                ? dpi / 96
                : 1;
        }
        return 1;
    }

    private static unsafe List<X11Display> ReadAll(nint display)
    {
        var root = X11.Root(display);
        var monitors = new List<(string Name, RectInt32 Bounds, bool Primary)>();
        var infos = X11.XRRGetMonitors(display, root, 1, out var count);
        if (infos != null)
        {
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var info = infos[i];
                    if (info.Width <= 0 || info.Height <= 0) continue;
                    var name = X11.AtomName(display, info.Name) ?? $"monitor-{i}";
                    monitors.Add((name, new RectInt32(info.X, info.Y, info.Width, info.Height), info.Primary != 0));
                }
            }
            finally
            {
                X11.XRRFreeMonitors(infos);
            }
        }
        if (monitors.Count == 0 && ReadFrame(display, root) is { } screen) monitors.Add(("screen", screen, true));
        var areas = WorkAreas(display, root);
        return monitors
            .Select((monitor, index) => new X11Display(index, monitor.Name, monitor.Bounds, WorkArea(monitor.Bounds, areas), monitor.Primary))
            .ToList();
    }

    /// <summary>
    /// The current desktop's work areas: Mutter's one per monitor (<c>_GTK_WORKAREAS_D&lt;n&gt;</c>), else the EWMH one for
    /// the whole screen; empty when the window manager sets neither.
    /// </summary>
    private static List<RectInt32> WorkAreas(nint display, nint root)
    {
        var desktop = X11.GetLongs(display, root, X11.Atom(display, "_NET_CURRENT_DESKTOP"), X11.XaCardinal) is [var current, ..]
            ? (int)current
            : 0;
        var perMonitor = X11.GetLongs(display, root, X11.Atom(display, $"_GTK_WORKAREAS_D{desktop}"), X11.XaCardinal);
        if (perMonitor is { Length: >= 4 }) return Quads(perMonitor);
        var screen = X11.GetLongs(display, root, X11.Atom(display, "_NET_WORKAREA"), X11.XaCardinal);
        if (screen is null || screen.Length < (desktop + 1) * 4) return [];
        return Quads(screen.AsSpan(desktop * 4, 4).ToArray());
    }

    private static List<RectInt32> Quads(nint[] values)
    {
        var quads = new List<RectInt32>();
        for (var i = 0; i + 3 < values.Length; i += 4)
        {
            quads.Add(new RectInt32((int)values[i], (int)values[i + 1], (int)values[i + 2], (int)values[i + 3]));
        }
        return quads;
    }

    /// <summary>The part of <paramref name="bounds"/> inside the work area that covers most of it; the whole monitor when none does.</summary>
    private static RectInt32 WorkArea(RectInt32 bounds, List<RectInt32> areas)
    {
        RectInt32? best = null;
        long bestArea = 0;
        foreach (var area in areas)
        {
            var overlap = Overlap(bounds, area);
            if (overlap <= bestArea) continue;
            bestArea = overlap;
            var x = Math.Max(bounds.X, area.X);
            var y = Math.Max(bounds.Y, area.Y);
            best = new RectInt32(x, y,
                Math.Min(bounds.X + bounds.Width, area.X + area.Width) - x,
                Math.Min(bounds.Y + bounds.Height, area.Y + area.Height) - y);
        }
        return best ?? bounds;
    }

    private static long Overlap(RectInt32 a, RectInt32 b)
    {
        long width = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
        long height = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
        return width > 0 && height > 0 ? width * height : 0;
    }

    /// <summary>Squared distance between the two rects' nearest edges; 0 when they touch or overlap.</summary>
    private static long Distance(RectInt32 a, RectInt32 b)
    {
        long dx = Math.Max(0, Math.Max(b.X - (a.X + a.Width), a.X - (b.X + b.Width)));
        long dy = Math.Max(0, Math.Max(b.Y - (a.Y + a.Height), a.Y - (b.Y + b.Height)));
        return dx * dx + dy * dy;
    }
}
