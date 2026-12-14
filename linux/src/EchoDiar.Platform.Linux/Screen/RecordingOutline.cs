using EchoDiar.Core.Screen;
using EchoDiar.Platform.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using Rect = EchoDiar.Core.Screen.ScreenGeometry.Rect;

// Linux twin of windows/src/EchoDiar.Platform/Screen/RecordingOutline.cs: same public API, line and placement. The
// outline is one click-through Uno overlay window on the X11 host (spikes/decisions.md 1.3, Windowing/OverlayWindow)
// with a transparent inside, instead of four Win32 layered band windows; coordinates are X pixels.
namespace EchoDiar.Platform.Screen;

/// <summary>
/// A thin, calm outline just outside the area a Portion screen video records (macOS <c>RecordingOutline</c> for an
/// area): a 2 DIP line in the system accent colour at 0.7 opacity, so the line itself is never in the picture (the
/// recorder crops the monitor's stream to the area). A display or a window has no outline: the shared controller shows
/// it for an area only, so a full-monitor capture never has it (spike 1.3 fallback: a ScreenCast stream shows every
/// overlay window). The window covers the area plus the line, transparent inside, kept above the others, click-through
/// (an empty Shape input region), never focused, left out of the taskbar and the window switcher. A display change places
/// it again around the part of the area still on the monitor (as the recorder crops it), or hides it while the monitor is
/// gone or the area is off it. Nothing animates.
/// <para>
/// LINUX-PERMANENT: Linux can't leave a window out of screen captures, so another app's screen share shows the outline.
/// </para>
/// <para>
/// Threading: the window lives on the UI thread of the caller of <see cref="Show"/> (its <see cref="DispatcherQueue"/>).
/// <see cref="Show"/> and <see cref="Dispose"/> are safe from any thread, never block on that thread and never throw.
/// </para>
/// </summary>
public sealed class RecordingOutline : IDisposable
{
    private const double LineWidth = 2; // DIPs, macOS 2 points
    private const double Opacity = 0.7; // macOS controlAccentColor at 0.7

    /// <summary>How often the outline checks that its monitor and the scale are unchanged.</summary>
    private static readonly TimeSpan DisplayCheck = TimeSpan.FromSeconds(1);

    private readonly nint _monitor;
    private readonly Rect _area;
    private readonly Action<string>? _log;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Lock _gate = new();
    /// <summary>Guarded by <see cref="_gate"/>.</summary>
    private bool _disposed;

    // UI thread only.
    private OverlayWindow? _window;
    private Border? _border;
    private DispatcherQueueTimer? _timer;
    private RectInt32? _frame;
    private double _scale;
    private bool _hidden;
    private bool _geometryLogged;
    private bool _closed;

    private RecordingOutline(nint monitor, Rect area, Action<string>? log, DispatcherQueue? dispatcher)
    {
        _monitor = monitor;
        _area = area;
        _log = log;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// Shows the outline just outside <paramref name="area"/>, in the X pixels of the monitor <paramref name="monitor"/>
    /// (a <see cref="CaptureMonitor.Handle"/>), top-left origin: the region of a <see cref="ScreenSourceKind.Area"/>
    /// source. Returns at once; the window appears on the UI thread. Never throws: when the outline cannot be shown
    /// (also when called on a thread with no dispatcher), <paramref name="log"/> says why and the returned outline shows
    /// nothing. Show it only while a Portion video runs and dispose it when the screen turns off, the video ends or the
    /// recording stops.
    /// </summary>
    public static RecordingOutline Show(nint monitor, Rect area, Action<string>? log = null)
    {
        DispatcherQueue? dispatcher = null;
        try
        {
            dispatcher = DispatcherQueue.GetForCurrentThread();
        }
        catch (Exception e)
        {
            log?.Invoke($"recording outline: {e.GetType().Name} {e.Message}");
        }
        var outline = new RecordingOutline(monitor, area, log, dispatcher);
        if (dispatcher is null) log?.Invoke("recording outline: shown off the UI thread, it shows nothing");
        outline.Post(outline.Place);
        return outline;
    }

    /// <summary>Hides the outline and closes its window on the UI thread. Any thread; idempotent; never throws.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Post(Close);
    }

    private void Post(Action action)
    {
        try
        {
            _dispatcher?.TryEnqueue(() =>
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    _log?.Invoke($"recording outline: {e.GetType().Name} {e.Message}");
                }
            });
        }
        catch (Exception e)
        {
            _log?.Invoke($"recording outline: {e.GetType().Name} {e.Message}");
        }
    }

    private void Close()
    {
        _closed = true;
        _timer?.Stop();
        _timer = null;
        _window?.Close();
        _window = null;
        _border = null;
    }

    /// <summary>
    /// Places the window just outside the recorded part of the area (<see cref="ScreenGeometry.AreaPixels"/> on the
    /// monitor's current size, as the recorder crops) and shows it; hides it while the monitor is gone or the area is off
    /// it. The line may reach past the monitor's edge (macOS too): never inside the area.
    /// </summary>
    private void Place()
    {
        lock (_gate)
        {
            if (_disposed) return;
        }
        if (_closed) return;
        var display = GraphicsCapture.Monitor(_monitor);
        var recorded = display is null
            ? null
            : ScreenGeometry.AreaPixels(_area, new ScreenGeometry.Size(display.Bounds.Width, display.Bounds.Height));
        if (display is null || recorded is not { } area)
        {
            if (!_hidden) _log?.Invoke("recording outline: the monitor is gone or the area is off it, hidden");
            _hidden = true;
            _window?.Hide();
            EnsureTimer(); // follows the monitor coming back
            return;
        }
        _hidden = false;
        var scale = X11Displays.Scale();
        var line = Math.Max(1, (int)Math.Round(LineWidth * scale));
        var bounds = display.Bounds;
        var frame = new RectInt32(bounds.X + area.X - line, bounds.Y + area.Y - line, area.Width + 2 * line, area.Height + 2 * line);
        var window = EnsureWindow();
        if (frame != _frame || scale != _scale)
        {
            // The line in DIPs that Uno draws as exactly `line` X pixels.
            _border!.BorderThickness = new Thickness(line / scale);
            window.Place(frame);
            _frame = frame;
            _scale = scale;
        }
        if (!window.IsShown)
        {
            window.Show(xid => X11Windows.SetClickThrough(xid, true));
            _geometryLogged = false;
        }
        EnsureTimer();
    }

    private OverlayWindow EnsureWindow()
    {
        if (_window is { IsClosed: false } window) return window;
        _frame = null;
        _border = new Border
        {
            BorderBrush = new SolidColorBrush(Accent()),
            Background = null, // the inside stays transparent (and the window takes no clicks anyway)
        };
        window = new OverlayWindow("recording outline", _border, _log);
        _window = window;
        return window;
    }

    private void EnsureTimer()
    {
        if (_timer is not null || _dispatcher is null) return;
        _timer = _dispatcher.CreateTimer();
        _timer.Interval = DisplayCheck;
        _timer.Tick += (_, _) => OnDisplayCheck();
        _timer.Start();
    }

    /// <summary>The timer's tick: follows a display or scale change; logs the window's geometry once per show.</summary>
    private void OnDisplayCheck()
    {
        try
        {
            if (!_geometryLogged && _window is { IsShown: true } window && _frame is { } frame)
            {
                _geometryLogged = true;
                window.LogGeometry(frame, _scale);
            }
            Place();
        }
        catch (Exception e)
        {
            _log?.Invoke($"recording outline: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>The system accent colour at <see cref="Opacity"/>; Windows' default blue when it cannot be read.</summary>
    private static Windows.UI.Color Accent()
    {
        var alpha = (byte)Math.Round(Opacity * 255);
        try
        {
            var color = new UISettings().GetColorValue(UIColorType.Accent);
            return Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B);
        }
        catch (Exception)
        {
            return Windows.UI.Color.FromArgb(alpha, 0x00, 0x78, 0xD4); // cosmetic: never hides the outline
        }
    }
}
