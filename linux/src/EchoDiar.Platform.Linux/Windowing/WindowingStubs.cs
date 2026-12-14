using EchoDiar.Core.Settings;
using Windows.Graphics;

// Linux twins of windows/src/EchoDiar.Platform/Windowing. Same public API; until each owner task lands, window calls
// report failure (false, 0, null) and do nothing. The placement math (FrameAt, OffsetOf) is the Windows code.
namespace EchoDiar.Platform.Windowing;

// LINUX-STUB: 8.1
/// <param name="Device">The monitor's name.</param>
/// <param name="WorkArea">The monitor without panels, in physical pixels.</param>
/// <param name="Scale">The monitor's scale factor.</param>
public sealed record PillMonitor(string Device, RectInt32 WorkArea, double Scale)
{
    /// <summary>The <c>pillPositions</c> key: <see cref="Device"/> until 8.1 reads a stable monitor id.</summary>
    public string Key => Device;
}

// LINUX-STUB: 8.1
public static class PillWindowStyle
{
    public const double Inset = 8;

    public static bool Apply(nint hwnd) => false;

    // Not "report failure": FloatingPillController drops (without closing) a window that is not alive and makes a new
    // one at every update, which leaked an X11 window per tick until the X server refused clients (5.4). The handle is
    // the AppWindow id stand-in, never reused, so a non-zero one is alive until the controller drops it.
    public static bool IsAlive(nint hwnd) => hwnd != 0;

    public static nint ForegroundWindow() => 0;

    public static int ForegroundProcessId() => 0;

    public static bool IsPillOrOwned(nint window, nint pill) => window != 0 && window == pill;

    public static bool SetForeground(nint window) => false;

    public static bool UpdateShape(nint hwnd) => false;

    public static bool SetShownInCaptures(nint hwnd, bool shown) => false;

    public static PillMonitor? MonitorFor(RectInt32 rect) => null;

    /// <summary>
    /// The pill's frame whose top-right corner sits at <paramref name="offset"/> from <paramref name="anchor"/>'s
    /// top-right corner, clamped into <paramref name="workArea"/> (top and right edges win), as macOS <c>place()</c>.
    /// </summary>
    public static RectInt32 FrameAt(RectInt32 anchor, PillPosition? offset, int width, int height, double scale, RectInt32 workArea)
    {
        var right = anchor.X + anchor.Width + (int)Math.Round((offset?.X ?? -Inset) * scale);
        var top = anchor.Y - (int)Math.Round((offset?.Y ?? -Inset) * scale);
        var x = Math.Min(Math.Max(right - width, workArea.X), workArea.X + workArea.Width - width);
        var y = Math.Max(Math.Min(top, workArea.Y + workArea.Height - height), workArea.Y);
        return new RectInt32 { X = x, Y = y, Width = width, Height = height };
    }

    /// <summary>What to store after a drag: the inverse of <see cref="FrameAt"/>.</summary>
    public static PillPosition OffsetOf(RectInt32 frame, RectInt32 anchor, double scale) => new()
    {
        X = (frame.X + frame.Width - (anchor.X + anchor.Width)) / scale,
        Y = (anchor.Y - frame.Y) / scale,
    };
}

// LINUX-STUB: 8.2
/// <summary>Never finds the meeting window: <c>onChange</c> gets null once, at construction, as for a tree with no
/// visible window.</summary>
public sealed class WindowFollower : IDisposable
{
    public WindowFollower(int rootPid, Action<RectInt32?> onChange)
    {
        RootPid = rootPid;
        onChange(null);
    }

    public int RootPid { get; }

    public void Stop()
    {
    }

    public void Dispose() => Stop();
}
