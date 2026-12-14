using System.Diagnostics;
using EchoDiar.Linux.Core.Shell;
using EchoDiar.Platform.SystemServices;
using EchoDiar.Platform.Windowing;

// Linux twin of windows/src/EchoDiar.Platform/Screen/ClickWatcher.cs: same public API and threading contract. A Wayland
// client cannot see other apps' clicks, so the presses come from the GNOME helper extension's ButtonPressed events
// (System/ShellHelper) instead of Raw Input; positions are converted from the shell's logical pixels to X pixels.
namespace EchoDiar.Platform.Screen;

/// <summary>The mouse button of a click <see cref="ClickWatcher"/> reports.</summary>
public enum ClickButton
{
    Left,
    Right,
    Middle,
}

/// <summary>
/// Reports mouse button presses anywhere on the desktop, for the click rings of a screen video: the GNOME helper's
/// <see cref="ShellHelper.ButtonPressed"/> (left, right, middle), its logical position × <see cref="X11Displays.Scale"/>
/// in X pixels (root coordinates, as the recorder's regions). Without the helper (not installed, disabled, needing a log
/// in, or not connected) nothing is reported and nothing fails; <see cref="ShellHelper"/> reconnects by itself while
/// subscribed, so presses start or stop with the connection.
/// <para>
/// Threading: <see cref="Start"/> subscribes to the helper and <see cref="Stop"/> unsubscribes (the helper keeps its
/// socket open, and the extension polls the pointer, only while subscribed), in call order. All members are safe from any
/// thread, never block and never throw.
/// </para>
/// </summary>
public sealed class ClickWatcher : IDisposable
{
    private readonly Action<string>? _log;
    private readonly Lock _gate = new();
    /// <summary>Guarded by <see cref="_gate"/>.</summary>
    private bool _subscribed;
    private bool _disposed;
    /// <summary>Read without the gate: a press copied before <see cref="Stop"/> may still arrive.</summary>
    private volatile bool _on;

    public ClickWatcher(Action<string>? log = null)
    {
        _log = log;
    }

    /// <summary>
    /// A press: x and y in X pixels (root coordinates), the button, and the time it arrived as
    /// <c>Stopwatch.GetElapsedTime(0).Ticks</c> (100 ns, the recorder's clock). Raised on the helper's reader thread; an
    /// exception thrown by a handler is logged, never rethrown.
    /// </summary>
    public event Action<int, int, ClickButton, long>? Clicked;

    /// <summary>Starts reporting presses. Idempotent; never throws.</summary>
    public void Start() => Set(true);

    /// <summary>Stops reporting presses; <see cref="Start"/> may start them again. Never throws.</summary>
    public void Stop() => Set(false);

    /// <summary>Stops reporting presses for good. Any thread; idempotent; never throws.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Apply(false);
            _disposed = true;
        }
    }

    private void Set(bool wanted)
    {
        lock (_gate)
        {
            if (!_disposed) Apply(wanted);
        }
    }

    /// <summary>Subscribes or unsubscribes to match <paramref name="wanted"/>. Under <see cref="_gate"/>.</summary>
    private void Apply(bool wanted)
    {
        _on = wanted;
        if (wanted == _subscribed) return;
        try
        {
            if (wanted) ShellHelper.ButtonPressed += OnButtonPressed;
            else ShellHelper.ButtonPressed -= OnButtonPressed;
            _subscribed = wanted;
        }
        catch (Exception e)
        {
            _log?.Invoke($"click watcher: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>One helper press, on its reader thread: converted to X pixels and raised.</summary>
    private void OnButtonPressed(ShellButtonPressed pressed)
    {
        var time = Stopwatch.GetElapsedTime(0).Ticks;
        if (!_on) return;
        var button = pressed.Button switch
        {
            ShellButton.Left => ClickButton.Left,
            ShellButton.Right => ClickButton.Right,
            ShellButton.Middle => ClickButton.Middle,
            _ => (ClickButton?)null,
        };
        if (button is null) return;
        var scale = X11Displays.Scale();
        Raise((int)Math.Round(pressed.X * scale), (int)Math.Round(pressed.Y * scale), button.Value, time);
    }

    private void Raise(int x, int y, ClickButton button, long time)
    {
        try
        {
            Clicked?.Invoke(x, y, button, time);
        }
        catch (Exception e)
        {
            _log?.Invoke($"click watcher: a Clicked handler threw, {e.GetType().Name} {e.Message}");
        }
    }
}
