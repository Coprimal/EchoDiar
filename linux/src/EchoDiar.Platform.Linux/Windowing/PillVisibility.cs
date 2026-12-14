using EchoDiar.Platform.Interop;
using Windows.Graphics;

namespace EchoDiar.Platform.Windowing;

/// <summary>
/// Linux only (LINUX-PERMANENT): whether the pill's X window is mapped. Uno 7's <c>AppWindow.Hide</c> does nothing on
/// X11 and its <c>Show</c> maps a window only the first time (spike 1.1, guard #16), so the head's pill AppWindow shim
/// reports here what the App asks, and this class withdraws the window or maps it again (applying
/// <see cref="PillWindowStyle"/> again first: the window manager drops <c>_NET_WM_STATE</c> from a withdrawn window).
/// <para>
/// The spike 1.3 capture fallback lives here too: a pill left out of screen captures
/// (<see cref="PillWindowStyle.SetShownInCaptures"/>) is withdrawn while it overlaps what EchoDiar's monitor stream
/// records (<see cref="SetCapturedArea"/>: the monitor, or the area of an area capture), and mapped again when that
/// capture ends or the pill leaves it.
/// </para>
/// Thread-safe; never throws.
/// </summary>
public static class PillVisibility
{
    private sealed class State
    {
        public bool Wanted;
        public bool Excluded;
        public bool Mapped;
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<nint, State> Windows = [];

    /// <summary>What a monitor or area capture records, in X pixels; null while none runs.</summary>
    private static RectInt32? _captured;

    /// <summary>Uno mapped <paramref name="window"/> for its first show.</summary>
    public static void FirstShown(nint window) => Change(window, state =>
    {
        state.Wanted = true;
        state.Mapped = true;
    });

    /// <summary>The App shows (<c>true</c>) or hides the window after its first show.</summary>
    public static void SetWanted(nint window, bool wanted) => Change(window, state => state.Wanted = wanted);

    /// <summary>The window moved: it may have left or reached the captured monitor.</summary>
    public static void Moved(nint window) => Change(window, _ => { });

    /// <summary>From <see cref="PillWindowStyle.SetShownInCaptures"/>: the window is to be left out of captures.</summary>
    internal static void SetExcluded(nint window, bool excluded) => Change(window, state => state.Excluded = excluded);

    /// <summary>
    /// For EchoDiar's screen recorder (owner 9.x, which must call it): what a monitor stream records, in X pixels (root
    /// coordinates), while it runs: the monitor's bounds for a display capture, the area for an area capture (a pill
    /// outside it is cropped out, so it stays); null when it ends, and for a window capture (the pill is then left as
    /// it is).
    /// </summary>
    internal static void SetCapturedArea(RectInt32? area)
    {
        lock (Gate)
        {
            _captured = area;
            foreach (var (window, state) in Windows) Update(window, state);
        }
    }

    private static void Change(nint window, Action<State> change)
    {
        if (window == 0) return;
        lock (Gate)
        {
            if (!Windows.TryGetValue(window, out var state)) Windows[window] = state = new State();
            change(state);
            Update(window, state);
            if (!state.Wanted && !state.Mapped && !state.Excluded) Windows.Remove(window);
        }
    }

    /// <summary>Maps or withdraws the window as its state asks. Under <see cref="Gate"/>.</summary>
    private static void Update(nint window, State state)
    {
        var captured = _captured;
        var map = state.Wanted && !(state.Excluded && captured is { } area && Covers(window, area));
        if (map == state.Mapped) return;
        var done = X11.Run(display =>
        {
            if (!X11.Exists(display, window, out _)) return false;
            if (map)
            {
                PillWindowStyle.ApplyOn(display, window);
                X11.XMapWindow(display, window);
            }
            else
            {
                X11.XWithdrawWindow(display, window, X11.XDefaultScreen(display));
            }
            return true;
        }, false);
        if (done) state.Mapped = map;
    }

    /// <summary>The window lies (partly) on <paramref name="area"/>; false when it is gone.</summary>
    private static bool Covers(nint window, RectInt32 area) =>
        X11Displays.WindowFrame(window) is { } frame
        && frame.X < area.X + area.Width && area.X < frame.X + frame.Width
        && frame.Y < area.Y + area.Height && area.Y < frame.Y + frame.Height;
}
