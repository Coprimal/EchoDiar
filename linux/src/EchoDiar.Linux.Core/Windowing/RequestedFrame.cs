namespace EchoDiar.Linux.Core.Windowing;

/// <summary>A window's frame in X pixels.</summary>
public readonly record struct WindowFrame(int X, int Y, int Width, int Height);

/// <summary>
/// The frame last asked for a window, which counts as its frame until the window has it: the window manager applies a move
/// and a resize a moment later, one after the other, so a placement computed in between from the window's own position and
/// size would mix an old one with a new one. A request not applied within <paramref name="settle"/> (the window manager
/// chose another frame) no longer counts. Not thread-safe.
/// </summary>
/// <param name="now">A monotonic time.</param>
public sealed class RequestedFrame(TimeSpan settle, Func<TimeSpan> now)
{
    private WindowFrame? _requested;
    private TimeSpan _expires;

    public void Request(WindowFrame frame)
    {
        _requested = frame;
        _expires = now() + settle;
    }

    /// <summary>The window's own frame counts again at once: a drag follows the window where it is.</summary>
    public void Drop() => _requested = null;

    /// <summary>The window's frame, given the one it has now.</summary>
    public WindowFrame Current(WindowFrame reported)
    {
        if (_requested is not { } requested) return reported;
        if (requested != reported && now() < _expires) return requested;
        _requested = null;
        return reported;
    }
}
