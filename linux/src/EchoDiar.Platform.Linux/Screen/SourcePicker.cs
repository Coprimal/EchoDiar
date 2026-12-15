using EchoDiar.Core.Screen;
using EchoDiar.Linux.Core.Shell;
using EchoDiar.Platform.SystemServices;
using EchoDiar.Platform.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using Rect = EchoDiar.Core.Screen.ScreenGeometry.Rect;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using VirtualKey = Windows.System.VirtualKey;

// Linux twin of windows/src/EchoDiar.Platform/Screen/SourcePicker.cs: same public API, look and keys. Which monitor or
// window is recorded is the ScreenCast portal's choice (GNOME's dialog), not a click on the overlay: a Wayland client
// can't see other windows, and the portal's grant is what the recorder can capture. The overlays are Uno windows on the
// X11 host (Windowing/OverlayWindow, spike 1.3), coordinates X pixels.
namespace EchoDiar.Platform.Screen;

/// <summary>What <see cref="SourcePicker"/> picks: the order of its mode bar (macOS chooser rows).</summary>
public enum SourcePickerMode
{
    /// <summary>"Entire screen": hover highlights the monitor under the pointer, a click goes on to GNOME's dialog.</summary>
    Display,

    /// <summary>"Window": with the GNOME helper, hover highlights the window under the pointer; a click goes on to GNOME's dialog.</summary>
    Window,

    /// <summary>"Portion of the screen": GNOME's dialog picks the monitor, then a drag on it picks that rectangle.</summary>
    Portion,
}

/// <summary>The picker's texts, already localized by the caller (Platform has no Loc).</summary>
/// <param name="EntireScreen">Mode bar: "Entire screen".</param>
/// <param name="Window">Mode bar: "Window".</param>
/// <param name="Portion">Mode bar: "Portion of the screen".</param>
/// <param name="Caption">
/// Under the mode bar: "The recording starts as soon as you pick." (a new recording) or "Records it in this recording
/// from now on." (during a recording).
/// </param>
/// <param name="PressEscToCancel">Under the caption: "Press Esc to cancel".</param>
/// <param name="ClickToRecordDisplay">On the highlighted monitor: "Click to record this display".</param>
public sealed record SourcePickerTexts(
    string EntireScreen, string Window, string Portion, string Caption, string PressEscToCancel, string ClickToRecordDisplay);

/// <summary>
/// Picks a screen source (macOS <c>ScreenPickerOverlay</c> and <c>AreaSelectionOverlay</c>) in up to three steps, with
/// one GNOME "Share Screen" dialog at most:
/// <list type="number">
/// <item>The chooser: one overlay window per monitor, kept above the others, with the mode bar at the top of the monitor
/// under the pointer (the caption and the Esc hint below it), as on Windows. Display: the monitor under the pointer is
/// highlighted. Window: with the GNOME helper (<see cref="ShellHelper.GetPointerAsync"/>) the window under the pointer is
/// highlighted with its title (untrusted text, only shown); EchoDiar's own windows and windows under 40 × 40 DIPs are not.
/// Without the helper, nothing is. A left click outside the bar goes on. Choosing Portion goes on at once.</item>
/// <item>GNOME's dialog (<see cref="ScreenCastStream.ChooseAsync"/>) picks the monitor or the window; its choice is kept
/// as the restore token (or, without "Remember this selection", as the open session), so the recorder opens the same
/// source without a second dialog.</item>
/// <item>Portion only: one overlay on the monitor GNOME's dialog picked; a drag draws a rectangle with its size in
/// pixels; releasing it, or Enter during the drag, picks it (under 64 × 64 DIPs the selection goes on).</item>
/// </list>
/// Esc, a right click, a display change, the dialog's Cancel or the token cancel (null). Nothing animates.
/// <para>
/// A <see cref="ScreenSourceKind.Window"/> source's handle is 0: the portal never says which window it shares, so the
/// recorder places no camera bubble or click ring in a window video (<see cref="ScreenSource"/> remarks).
/// </para>
/// <para>
/// Threading: call it on the UI thread (the overlays are Uno windows on its <see cref="DispatcherQueue"/>); elsewhere it
/// completes with null at once. One picker at a time. Every overlay is closed before the dialog shows and before the task
/// completes.
/// </para>
/// </summary>
public static class SourcePicker
{
    /// <summary>1 while a picker runs.</summary>
    private static int s_running;

    /// <summary>
    /// Shows the picker starting in <paramref name="mode"/> and completes with the picked source, or null when cancelled
    /// (Esc, right click, a display change, GNOME's dialog cancelled, <paramref name="cancellationToken"/>) or when the
    /// overlays could not be shown (<paramref name="log"/> says why). Never throws. When the portal fails otherwise (no
    /// xdg-desktop-portal), the overlay's choice is returned as it is, so the recorder's start reports the failure. A
    /// <see cref="ScreenSourceKind.Display"/> or <see cref="ScreenSourceKind.Area"/> handle is the monitor GNOME's dialog
    /// picked (a <see cref="CaptureMonitor.Handle"/>); an Area region is in that monitor's X pixels, clipped to it with
    /// even sides (<see cref="ScreenGeometry.AreaPixels"/>). <paramref name="showsCursor"/>: the recording's setting, which a
    /// session kept for it needs from the start.
    /// <para>
    /// Debug builds only, for the VM checks: <c>ECHODIAR_SCREEN_PROBE=display</c> picks the primary monitor and
    /// <c>ECHODIAR_SCREEN_PROBE=window</c> a window (handle 0), with no overlay and no dialog here; the recorder's portal
    /// session (its restore token, or GNOME's dialog) then decides what is captured.
    /// </para>
    /// </summary>
    public static Task<ScreenSource?> PickAsync(
        SourcePickerMode mode, SourcePickerTexts texts, CancellationToken cancellationToken = default, Action<string>? log = null,
        bool showsCursor = true)
    {
        ArgumentNullException.ThrowIfNull(texts);
#if DEBUG
        if (ProbeSource(log) is { } probe) return Task.FromResult<ScreenSource?>(probe);
#endif
        return RunAsync(mode, texts, cancellationToken, log, showsCursor);
    }

    private static async Task<ScreenSource?> RunAsync(
        SourcePickerMode mode, SourcePickerTexts texts, CancellationToken token, Action<string>? log, bool showsCursor)
    {
        if (token.IsCancellationRequested) return null;
        DispatcherQueue? dispatcher = null;
        try
        {
            dispatcher = DispatcherQueue.GetForCurrentThread();
        }
        catch (Exception e)
        {
            log?.Invoke($"source picker: {e.GetType().Name} {e.Message}");
        }
        if (dispatcher is null)
        {
            log?.Invoke("source picker: called off the UI thread, nothing shown");
            return null;
        }
        if (Interlocked.Exchange(ref s_running, 1) != 0)
        {
            log?.Invoke("source picker: another picker is open");
            return null;
        }
        var picked = false;
        try
        {
            var choice = mode == SourcePickerMode.Portion
                ? new Choice(SourcePickerMode.Portion, Overlays.PointerMonitor())
                : await OnUi(dispatcher, () => Overlays.ChooseAsync(mode, texts, token, log)).ConfigureAwait(false);
            if (choice is not { } chosen || token.IsCancellationRequested) return null;

            var kind = chosen.Mode switch
            {
                SourcePickerMode.Window => ScreenSourceKind.Window,
                SourcePickerMode.Portion => ScreenSourceKind.Area,
                _ => ScreenSourceKind.Display,
            };
            var monitor = chosen.Monitor;
            try
            {
                var position = await ScreenCastStream.ChooseAsync(kind, showsCursor, token).ConfigureAwait(false);
                if (kind != ScreenSourceKind.Window) monitor = MonitorAt(position) ?? monitor;
                log?.Invoke($"source picker: GNOME's dialog picked a {kind} source"
                    + (kind == ScreenSourceKind.Window ? "" : $" on monitor {monitor} (position {Text(position)})"));
            }
            catch (OperationCanceledException)
            {
                log?.Invoke("source picker: GNOME's dialog was cancelled");
                return null;
            }
            catch (Exception e)
            {
                // The recorder's start then fails on the same portal and says so to the user (the token of that kind was
                // forgotten, so it can't restore an older pick instead).
                log?.Invoke($"source picker: the ScreenCast portal failed, the overlay's choice goes on: {e.GetType().Name} {e.Message}");
            }
            if (token.IsCancellationRequested) return null;

            switch (kind)
            {
                case ScreenSourceKind.Window:
                    picked = true;
                    return ScreenSource.Window(0);
                case ScreenSourceKind.Display:
                    picked = monitor != 0;
                    return picked ? ScreenSource.Display(monitor) : null;
                default:
                    var area = await OnUi(dispatcher, () => Overlays.DragAsync(monitor, texts, token, log)).ConfigureAwait(false);
                    if (area is not { } region) return null;
                    log?.Invoke($"source picker: area {region.X},{region.Y} {region.Width}x{region.Height} on monitor {monitor}");
                    picked = true;
                    return ScreenSource.Area(monitor, region);
            }
        }
        catch (Exception e)
        {
            log?.Invoke($"source picker: {e.GetType().Name} {e.Message}");
            return null;
        }
        finally
        {
            if (!picked) ScreenCastStream.DropChosen();
            Volatile.Write(ref s_running, 0);
        }
    }

    /// <summary>Runs <paramref name="start"/> on the UI thread and completes with its result.</summary>
    private static Task<T> OnUi<T>(DispatcherQueue dispatcher, Func<Task<T>> start)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = dispatcher.TryEnqueue(async () =>
        {
            try
            {
                completion.TrySetResult(await start());
            }
            catch (Exception e)
            {
                completion.TrySetException(e);
            }
        });
        if (!queued) completion.TrySetException(new InvalidOperationException("the UI thread's queue is closed"));
        return completion.Task;
    }

    /// <summary>
    /// The monitor at a monitor stream's <c>position</c> (logical coordinates, X pixels = logical ×
    /// <see cref="X11Displays.Scale"/>, spike 1.3, as the recorder finds it); with one monitor, that one; else null.
    /// </summary>
    private static nint? MonitorAt((int X, int Y)? position)
    {
        var all = X11Displays.All();
        if (position is { } p)
        {
            var scale = X11Displays.Scale();
            int x = (int)Math.Round(p.X * scale), y = (int)Math.Round(p.Y * scale);
            var match = all.FirstOrDefault(display => Math.Abs(display.Bounds.X - x) <= 2 && Math.Abs(display.Bounds.Y - y) <= 2);
            if (match is not null) return match.Index + 1;
        }
        return all.Count == 1 ? 1 : null;
    }

    private static string Text((int X, int Y)? position) => position is { } p ? $"{p.X},{p.Y}" : "none";

    /// <summary>The chooser's answer: its mode and the monitor it was made on (a <see cref="CaptureMonitor.Handle"/>).</summary>
    private readonly record struct Choice(SourcePickerMode Mode, nint Monitor);

    /// <summary>One monitor's overlay: its window, its drawing layer and, on the bar's monitor, the bar.</summary>
    private sealed class Overlay(CaptureMonitor monitor)
    {
        public nint Monitor { get; } = monitor.Handle;

        /// <summary>The monitor in X pixels: the window's frame, so local = monitor pixels.</summary>
        public Rect Bounds { get; } = monitor.Bounds;

        public OverlayWindow? Window;
        /// <summary>The window's content: takes the keyboard (Esc, Enter).</summary>
        public ContentControl Root = null!;
        /// <summary>Takes the pointer: a transparent background over the whole window.</summary>
        public Grid Surface = null!;
        public Canvas Layer = null!;

        public int Width => Bounds.Width;

        public int Height => Bounds.Height;
    }

    /// <summary>What the pointer is over: its frame in X pixels and its label.</summary>
    private sealed record Target(Rect Frame, string Title);

    /// <summary>One step of the picker (the chooser or the Portion drag), on the UI thread.</summary>
    private sealed class Overlays
    {
        private const double MinimumWindowSize = 40; // DIPs, macOS 40 points
        private const double MinimumAreaSize = 64; // DIPs, macOS 64 points
        private const double TitleFont = 13;
        private const double SmallFont = 11;

        /// <summary>How often the picker checks that the monitors are unchanged (a change cancels, as on Windows).</summary>
        private static readonly TimeSpan DisplayCheck = TimeSpan.FromSeconds(1);

        /// <summary>How often, and how many times, the bar's overlay asks for the keyboard until Mutter gives it.</summary>
        private static readonly TimeSpan FocusRetry = TimeSpan.FromMilliseconds(100);
        private const int FocusTries = 20;

        private static readonly Windows.UI.Color Dark = Windows.UI.Color.FromArgb(0xFF, 0x20, 0x20, 0x20);
        private static readonly Windows.UI.Color LightGray = Windows.UI.Color.FromArgb(0xFF, 0xCC, 0xCC, 0xCC); // macOS white at 0.8

        private readonly SourcePickerTexts _texts;
        private readonly Action<string>? _log;
        private readonly bool _dragOnly;
        private readonly TaskCompletionSource<object?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Overlay> _overlays = [];
        private readonly Windows.UI.Color _accent = AccentColor();
        private readonly double _scale = X11Displays.Scale();
        private readonly bool _helper;
        private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
        private IReadOnlyList<CaptureMonitor> _monitors = [];
        private DispatcherQueueTimer? _timer;
        private DispatcherQueueTimer? _focusTimer;
        private SourcePickerMode _mode;
        private bool _finished;
        private Target? _target;
        private Overlay? _bar;
        private Border[] _segments = [];
        /// <summary>A left press outside the bar in Display or Window mode: its release goes on.</summary>
        private bool _pressed;
        /// <summary>The overlay a Portion drag runs on, its start and its rectangle, in that overlay's pixels.</summary>
        private Overlay? _drag;
        private int _originX, _originY;
        /// <summary>
        /// The drag's window from its monitor, in X pixels: 0, 0 once it covers the monitor; the window manager's offset
        /// when it kept the window in the work area instead.
        /// </summary>
        private int _windowX, _windowY;
        private Rect _selection;
        /// <summary>A helper request is out; <see cref="_pointerAgain"/>: the pointer moved meanwhile.</summary>
        private bool _pointerAsked;
        private bool _pointerAgain;
        private bool _geometryLogged;

        private Overlays(SourcePickerMode mode, SourcePickerTexts texts, Action<string>? log, bool dragOnly)
        {
            _mode = mode;
            _texts = texts;
            _log = log;
            _dragOnly = dragOnly;
            _helper = !dragOnly && ShellHelper.State is ShellHelperState.Available or ShellHelperState.Checking;
        }

        /// <summary>The monitor under the X pointer, else the primary one, else the first; 0 without any.</summary>
        public static nint PointerMonitor()
        {
            var monitors = GraphicsCapture.Monitors();
            var pointer = X11Windows.Pointer();
            var under = pointer is { } p ? monitors.FirstOrDefault(m => Contains(m.Bounds, p.X, p.Y)) : default;
            if (under.Handle != 0) return under.Handle;
            return monitors.Where(m => m.IsPrimary).Concat(monitors).FirstOrDefault().Handle;
        }

        /// <summary>The chooser (step 1): its mode and monitor, or null when cancelled or when it could not be shown.</summary>
        public static async Task<Choice?> ChooseAsync(
            SourcePickerMode mode, SourcePickerTexts texts, CancellationToken token, Action<string>? log)
        {
            var picker = new Overlays(mode, texts, log, dragOnly: false);
            return await picker.RunAsync(GraphicsCapture.Monitors(), token) as Choice?;
        }

        /// <summary>The Portion drag (step 3) on <paramref name="monitor"/>: the area, or null when cancelled.</summary>
        public static async Task<Rect?> DragAsync(nint monitor, SourcePickerTexts texts, CancellationToken token, Action<string>? log)
        {
            var monitors = GraphicsCapture.Monitors();
            var on = monitors.Where(m => m.Handle == monitor).ToArray();
            if (on.Length == 0)
            {
                log?.Invoke($"source picker: monitor {monitor} is gone");
                return null;
            }
            var picker = new Overlays(SourcePickerMode.Portion, texts, log, dragOnly: true) { _monitors = monitors };
            return await picker.RunAsync(on, token) as Rect?;
        }

        private async Task<object?> RunAsync(IReadOnlyList<CaptureMonitor> shown, CancellationToken token)
        {
            if (_monitors.Count == 0) _monitors = shown;
            if (shown.Count == 0)
            {
                _log?.Invoke("source picker: no monitor");
                return null;
            }
            try
            {
                Open(shown);
            }
            catch (Exception e)
            {
                _log?.Invoke($"source picker: {e.GetType().Name} {e.Message}");
                Finish(null);
            }
            using (token.Register(() => Post(() => Finish(null))))
            {
                return await _done.Task;
            }
        }

        private void Open(IReadOnlyList<CaptureMonitor> shown)
        {
            foreach (var monitor in shown) _overlays.Add(new Overlay(monitor));
            var pointer = X11Windows.Pointer();
            _bar = (pointer is { } p ? _overlays.FirstOrDefault(o => Contains(o.Bounds, p.X, p.Y)) : null)
                ?? _overlays.FirstOrDefault(o => shown.Any(m => m.IsPrimary && m.Handle == o.Monitor))
                ?? _overlays[0];
            foreach (var overlay in _overlays) Create(overlay);
            _target = NextTarget();
            foreach (var overlay in _overlays) Render(overlay);
            foreach (var overlay in _overlays)
            {
                overlay.Window!.Place(new RectInt32(overlay.Bounds.X, overlay.Bounds.Y, overlay.Width, overlay.Height));
                overlay.Window.Show();
            }
            // For Esc and Enter: the bar's overlay takes the keyboard (the others never do, so a click on them keeps it).
            // Mutter drops an activation that comes before it manages the new window (the keys then stay with the main
            // window, VM check 10.5): asked again until the window is the active one.
            _bar.Window!.Activate();
            _bar.Root.Focus(FocusState.Programmatic);
            var tries = 0;
            _focusTimer = _dispatcher.CreateTimer();
            _focusTimer.Interval = FocusRetry;
            _focusTimer.Tick += (_, _) => Guard(() =>
            {
                if (_bar.Window is not { } window || PillWindowStyle.ForegroundWindow() == window.Xid || ++tries > FocusTries)
                {
                    _focusTimer?.Stop();
                    return;
                }
                window.Activate();
            });
            _focusTimer.Start();
            if (_mode == SourcePickerMode.Window) AskPointer();
            _timer = _dispatcher.CreateTimer();
            _timer.Interval = DisplayCheck;
            _timer.Tick += (_, _) => Guard(CheckDisplays);
            _timer.Start();
        }

        private void Create(Overlay overlay)
        {
            overlay.Layer = new Canvas();
            var grid = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            overlay.Surface = grid;
            grid.Children.Add(overlay.Layer);
            if (overlay == _bar) grid.Children.Add(Bar());
            grid.PointerPressed += (_, e) => Guard(() => OnPressed(overlay, e));
            grid.PointerMoved += (_, e) => Guard(() => OnMoved(overlay, e));
            grid.PointerReleased += (_, e) => Guard(() => OnReleased(overlay, e));
            grid.PointerCaptureLost += (_, _) => Guard(() => OnCaptureLost(overlay));
            overlay.Root = new ContentControl
            {
                Content = grid,
                IsTabStop = true,
                UseSystemFocusVisuals = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            overlay.Root.KeyDown += (_, e) => Guard(() => OnKey(e));
            var focusable = overlay == _bar;
            // The whole monitor, the top bar and docks included: else Mutter keeps the window in the work area.
            overlay.Window = new OverlayWindow("source picker", overlay.Root, _log, focusable, coverMonitor: true);
            if (focusable) overlay.Root.Loaded += (_, _) => overlay.Root.Focus(FocusState.Programmatic);
        }

        /// <summary>
        /// The mode bar centred at the top (the current mode in the accent colour; not in the drag step), and below it the
        /// caption and the Esc hint. Presses on it never reach the overlay below.
        /// </summary>
        private StackPanel Bar()
        {
            var panel = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 16, 0, 0),
                Spacing = 6,
            };
            if (!_dragOnly)
            {
                var segments = new StackPanel { Orientation = Orientation.Horizontal };
                string[] labels = [_texts.EntireScreen, _texts.Window, _texts.Portion];
                _segments = new Border[labels.Length];
                for (var i = 0; i < labels.Length; i++)
                {
                    var mode = (SourcePickerMode)i;
                    var segment = new Border
                    {
                        Padding = new Thickness(14, 7, 14, 7),
                        Child = Label(labels[i], TitleFont, FontWeights.SemiBold, Microsoft.UI.Colors.White),
                    };
                    segment.PointerPressed += (_, e) => Guard(() =>
                    {
                        e.Handled = true;
                        if (e.GetCurrentPoint(segment).Properties.IsLeftButtonPressed) SwitchMode(mode);
                    });
                    _segments[i] = segment;
                    segments.Children.Add(segment);
                }
                panel.Children.Add(new Border { Background = Brush(Dark), Padding = new Thickness(4), Child = segments });
                PaintSegments();
            }
            var hint = new StackPanel { Padding = new Thickness(14, 7, 14, 7) };
            hint.Children.Add(Label(_texts.Caption, SmallFont, FontWeights.Normal, Microsoft.UI.Colors.White));
            hint.Children.Add(Label(_texts.PressEscToCancel, SmallFont, FontWeights.Normal, LightGray));
            var hintBox = new Border { Background = Brush(Dark), HorizontalAlignment = HorizontalAlignment.Center, Child = hint };
            hintBox.PointerPressed += (_, e) => e.Handled = true;
            panel.Children.Add(hintBox);
            return panel;
        }

        private void PaintSegments()
        {
            for (var i = 0; i < _segments.Length; i++)
            {
                _segments[i].Background = i == (int)_mode ? Brush(_accent) : null;
            }
        }

        private void Finish(object? result)
        {
            if (_finished) return;
            _finished = true;
            _timer?.Stop();
            _timer = null;
            _focusTimer?.Stop();
            _focusTimer = null;
            foreach (var overlay in _overlays)
            {
                try
                {
                    overlay.Window?.Close();
                }
                catch (Exception e)
                {
                    _log?.Invoke($"source picker: close failed, {e.GetType().Name} {e.Message}");
                }
            }
            _overlays.Clear();
            _done.TrySetResult(result);
        }

        /// <summary>Runs an event handler; an exception cancels the pick instead of reaching the UI.</summary>
        private void Guard(Action action)
        {
            if (_finished) return;
            try
            {
                action();
            }
            catch (Exception e)
            {
                _log?.Invoke($"source picker: {e.GetType().Name} {e.Message}");
                Finish(null);
            }
        }

        private void Post(Action action)
        {
            try
            {
                _dispatcher.TryEnqueue(() => Guard(action));
            }
            catch (Exception e)
            {
                _log?.Invoke($"source picker: {e.GetType().Name} {e.Message}");
            }
        }

        // MARK: - Input

        private void OnKey(KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                Finish(null);
            }
            else if (e.Key == VirtualKey.Enter && _drag is { } overlay)
            {
                e.Handled = true;
                PickSelection(overlay);
            }
        }

        private void OnPressed(Overlay overlay, PointerRoutedEventArgs e)
        {
            var properties = e.GetCurrentPoint(overlay.Root).Properties;
            if (properties.IsRightButtonPressed)
            {
                Finish(null);
                return;
            }
            if (!properties.IsLeftButtonPressed) return;
            _pressed = false;
            if (_mode != SourcePickerMode.Portion)
            {
                _pressed = true;
                return;
            }
            // The drag reads each event's own position, never the pointer's position now: the UI thread may handle a quick
            // press-move-release only after the pointer reached its end, and the drag would then start there (0 × 0).
            var frame = overlay.Window is { } window ? X11Displays.WindowFrame(window.Xid) : null;
            _windowX = frame is { } f ? f.X - overlay.Bounds.X : 0;
            _windowY = frame is { } g ? g.Y - overlay.Bounds.Y : 0;
            _drag = overlay;
            (_originX, _originY) = DragPoint(overlay, e);
            _selection = default;
            var captured = overlay.Surface.CapturePointer(e.Pointer);
#if DEBUG
            _log?.Invoke($"source picker: drag pressed at {_originX},{_originY} (window offset {_windowX},{_windowY},"
                + $" captured {captured})");
#else
            _ = captured;
#endif
        }

        private void OnMoved(Overlay overlay, PointerRoutedEventArgs e)
        {
            if (_drag == overlay)
            {
                Select(overlay, e);
                Render(overlay);
                return;
            }
            if (_mode == SourcePickerMode.Display) UpdateTarget(NextTarget());
            else if (_mode == SourcePickerMode.Window) AskPointer();
        }

        private void OnReleased(Overlay on, PointerRoutedEventArgs e)
        {
            if (_drag is { } overlay)
            {
                // The release's own position ends the rectangle, moves or not.
                if (overlay == on) Select(overlay, e);
#if DEBUG
                _log?.Invoke($"source picker: drag released, {_selection.X},{_selection.Y} {_selection.Width}x{_selection.Height}");
#endif
                PickSelection(overlay);
                return;
            }
            if (!_pressed) return;
            _pressed = false;
            // Goes on to GNOME's dialog, which picks; the highlight only shows what is under the pointer.
            if (PointerMonitor() is var monitor and not 0) Finish(new Choice(_mode, monitor));
        }

        /// <summary>The rectangle from the drag's start to <paramref name="e"/>'s position.</summary>
        private void Select(Overlay overlay, PointerRoutedEventArgs e)
        {
            var (x, y) = DragPoint(overlay, e);
            _selection = new Rect(Math.Min(_originX, x), Math.Min(_originY, y), Math.Abs(x - _originX), Math.Abs(y - _originY));
        }

        /// <summary><paramref name="e"/>'s position in <paramref name="overlay"/>'s monitor pixels, clamped to it.</summary>
        private (int X, int Y) DragPoint(Overlay overlay, PointerRoutedEventArgs e)
        {
            var position = e.GetCurrentPoint(overlay.Surface).Position;
            var x = (int)Math.Round(position.X * _scale) + _windowX;
            var y = (int)Math.Round(position.Y * _scale) + _windowY;
            return (Math.Clamp(x, 0, overlay.Width), Math.Clamp(y, 0, overlay.Height));
        }

        private void OnCaptureLost(Overlay overlay)
        {
            if (_drag != overlay) return;
#if DEBUG
            _log?.Invoke("source picker: drag capture lost, the selection goes on");
#endif
            _drag = null;
            _selection = default;
            Render(overlay);
        }

        /// <summary>Picks the drag's rectangle when it is big enough; else the selection goes on (a new drag).</summary>
        private void PickSelection(Overlay overlay)
        {
            var selection = _selection;
            _drag = null; // before the release: its capture-lost must not find a drag
            _selection = default;
            overlay.Surface.ReleasePointerCaptures();
            var minimum = (int)Math.Round(MinimumAreaSize * _scale);
            if (selection.Width >= minimum && selection.Height >= minimum
                && ScreenGeometry.AreaPixels(selection, new ScreenGeometry.Size(overlay.Width, overlay.Height)) is { } area)
            {
                Finish(area);
            }
            else
            {
                Render(overlay);
            }
        }

        private void SwitchMode(SourcePickerMode mode)
        {
            if (mode == _mode || _dragOnly) return;
            if (mode == SourcePickerMode.Portion)
            {
                // GNOME's dialog picks the monitor first, then the drag runs on it.
                Finish(new Choice(mode, _bar?.Monitor ?? PointerMonitor()));
                return;
            }
            _mode = mode;
            PaintSegments();
            _target = null;
            if (mode == SourcePickerMode.Window) AskPointer();
            else _target = NextTarget();
            foreach (var overlay in _overlays) Render(overlay);
        }

        private void CheckDisplays()
        {
            if (!_geometryLogged)
            {
                // Evidence for the VM checks: the drawing assumes each window sits exactly on its monitor.
                _geometryLogged = true;
                foreach (var overlay in _overlays)
                {
                    overlay.Window?.LogGeometry(
                        new RectInt32(overlay.Bounds.X, overlay.Bounds.Y, overlay.Width, overlay.Height), _scale);
                }
            }
            var now = GraphicsCapture.Monitors();
            if (now.SequenceEqual(_monitors)) return;
            _log?.Invoke("source picker: the monitors changed, cancelled");
            Finish(null);
        }

        // MARK: - Targets

        /// <summary>Highlights <paramref name="next"/>; only the overlays whose highlight changes are drawn again.</summary>
        private void UpdateTarget(Target? next)
        {
            if (Equals(next, _target)) return;
            var old = _target;
            _target = next;
            foreach (var overlay in _overlays)
            {
                if (Touches(old, overlay) || Touches(next, overlay)) Render(overlay);
            }
        }

        private static bool Touches(Target? target, Overlay overlay) =>
            target is not null && !IsEmpty(Intersect(target.Frame, overlay.Bounds));

        /// <summary>Display mode: the monitor under the pointer (between monitors the last one stays).</summary>
        private Target? NextTarget()
        {
            if (_mode != SourcePickerMode.Display) return null;
            if (X11Windows.Pointer() is not { } pointer) return _target;
            var under = _overlays.FirstOrDefault(o => Contains(o.Bounds, pointer.X, pointer.Y));
            return under is null ? _target : new Target(under.Bounds, _texts.ClickToRecordDisplay);
        }

        /// <summary>
        /// Window mode with the GNOME helper: asks for the window under the pointer, one request at a time (a move while
        /// one is out asks again once it is answered). Without the helper, nothing is highlighted.
        /// </summary>
        private void AskPointer()
        {
            if (!_helper || _mode != SourcePickerMode.Window) return;
            if (_pointerAsked)
            {
                _pointerAgain = true;
                return;
            }
            _pointerAsked = true;
            _pointerAgain = false;
            _ = ShellHelper.GetPointerAsync().ContinueWith(task =>
            {
                var pointer = task.IsCompletedSuccessfully ? task.Result : null;
                _dispatcher.TryEnqueue(() => Guard(() =>
                {
                    _pointerAsked = false;
                    if (_mode != SourcePickerMode.Window) return;
                    UpdateTarget(WindowTarget(pointer));
                    if (_pointerAgain) AskPointer();
                }));
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// The helper's window under the pointer as a target: its frame in X pixels (logical × scale) and its title (else
        /// its WM class). None over the desktop, over EchoDiar's own windows (they hide what lies behind them, macOS), or
        /// for a window under 40 × 40 DIPs.
        /// </summary>
        private Target? WindowTarget(ShellPointer? pointer)
        {
            if (pointer?.Window is not { Minimized: false } window || window.Pid == Environment.ProcessId) return null;
            var frame = new Rect(
                (int)Math.Round(window.Rect.X * _scale), (int)Math.Round(window.Rect.Y * _scale),
                (int)Math.Round(window.Rect.Width * _scale), (int)Math.Round(window.Rect.Height * _scale));
            var minimum = (int)Math.Round(MinimumWindowSize * _scale);
            if (frame.Width < minimum || frame.Height < minimum) return null;
            var title = window.Title.Length > 0 ? window.Title : window.WmClass;
            return new Target(frame, title);
        }

        // MARK: - Drawing

        /// <summary>
        /// Draws <paramref name="overlay"/>'s layer: a light dim, the part of the highlight on this monitor (a light accent
        /// fill, a 2 DIP accent border and its label), the Portion rectangle (clear, a white line) with its size. The
        /// window takes every click (its input region is the whole window), so none reaches the window being picked.
        /// </summary>
        private void Render(Overlay overlay)
        {
            var layer = overlay.Layer;
            layer.Children.Clear();
            var whole = new Rect(0, 0, overlay.Width, overlay.Height);
            var highlight = _target is null
                ? default
                : Intersect(Offset(_target.Frame, -overlay.Bounds.X, -overlay.Bounds.Y), whole);
            var strong = _mode == SourcePickerMode.Portion || (_mode == SourcePickerMode.Display && IsEmpty(highlight));
            var dim = Brush(Windows.UI.Color.FromArgb((byte)Math.Round((strong ? 0.2 : 0.06) * 255), 0, 0, 0));
            var selection = _drag == overlay ? _selection : default;
            if (IsEmpty(selection))
            {
                Fill(layer, whole, dim);
            }
            else
            {
                // The dim around the rectangle, the inside clear.
                Fill(layer, whole with { Height = selection.Y }, dim);
                Fill(layer, whole with { Y = selection.Y + selection.Height, Height = overlay.Height - selection.Y - selection.Height }, dim);
                Fill(layer, selection with { X = 0, Width = selection.X }, dim);
                Fill(layer, selection with { X = selection.X + selection.Width, Width = overlay.Width - selection.X - selection.Width }, dim);
                Stroke(layer, selection, 1 / _scale, Microsoft.UI.Colors.White);
                SizeLabel(overlay, selection);
            }
            if (!IsEmpty(highlight))
            {
                Fill(layer, highlight, Brush(Windows.UI.Color.FromArgb((byte)Math.Round(0.15 * 255), _accent.R, _accent.G, _accent.B)));
                Stroke(layer, highlight, 2, _accent);
                if (_target!.Title.Length > 0) TitleLabel(layer, highlight, _target.Title);
            }
        }

        /// <summary>The title on a dark box, centred in <paramref name="area"/>, cut with an ellipsis when too long.</summary>
        private void TitleLabel(Canvas layer, Rect area, string title)
        {
            var text = Label(title, TitleFont, FontWeights.SemiBold, Microsoft.UI.Colors.White);
            text.MaxWidth = Math.Clamp(area.Width / _scale - 2 * 10 - 16, 40, 420);
            var box = new Border { Background = Brush(Dark), Padding = new Thickness(10, 6, 10, 6), Child = text };
            var holder = new Grid { Width = area.Width / _scale, Height = area.Height / _scale };
            box.HorizontalAlignment = HorizontalAlignment.Center;
            box.VerticalAlignment = VerticalAlignment.Center;
            holder.Children.Add(box);
            Canvas.SetLeft(holder, area.X / _scale);
            Canvas.SetTop(holder, area.Y / _scale);
            layer.Children.Add(holder);
        }

        /// <summary>"800 × 600" below the rectangle, or inside its bottom edge when there is no room below (macOS).</summary>
        private void SizeLabel(Overlay overlay, Rect selection)
        {
            var box = new Border
            {
                Background = Brush(Dark),
                Padding = new Thickness(6, 3, 6, 3),
                Child = Label($"{selection.Width} × {selection.Height}", SmallFont, FontWeights.Normal, Microsoft.UI.Colors.White),
            };
            box.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = box.DesiredSize.Width, height = box.DesiredSize.Height, gap = 4;
            double bottom = (selection.Y + selection.Height) / _scale, limit = overlay.Height / _scale;
            var y = bottom + gap + height > limit ? bottom - height - gap : bottom + gap;
            var x = Math.Clamp(selection.X / _scale, 0, Math.Max(overlay.Width / _scale - width, 0));
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            overlay.Layer.Children.Add(box);
        }

        private void Fill(Canvas layer, Rect area, Brush brush)
        {
            if (IsEmpty(area)) return;
            var rectangle = new Rectangle { Width = area.Width / _scale, Height = area.Height / _scale, Fill = brush };
            Canvas.SetLeft(rectangle, area.X / _scale);
            Canvas.SetTop(rectangle, area.Y / _scale);
            layer.Children.Add(rectangle);
        }

        /// <summary>A line of <paramref name="thickness"/> DIPs just inside <paramref name="area"/>.</summary>
        private void Stroke(Canvas layer, Rect area, double thickness, Windows.UI.Color color)
        {
            if (IsEmpty(area)) return;
            var border = new Border
            {
                Width = area.Width / _scale,
                Height = area.Height / _scale,
                BorderThickness = new Thickness(thickness),
                BorderBrush = Brush(color),
            };
            Canvas.SetLeft(border, area.X / _scale);
            Canvas.SetTop(border, area.Y / _scale);
            layer.Children.Add(border);
        }

        private static TextBlock Label(string text, double size, Windows.UI.Text.FontWeight weight, Windows.UI.Color color) => new()
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            Foreground = Brush(color),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        private static SolidColorBrush Brush(Windows.UI.Color color) => new(color);

        /// <summary>The system accent colour; Windows' default blue when it cannot be read.</summary>
        private static Windows.UI.Color AccentColor()
        {
            try
            {
                var color = new UISettings().GetColorValue(UIColorType.Accent);
                return Windows.UI.Color.FromArgb(0xFF, color.R, color.G, color.B);
            }
            catch (Exception)
            {
                return Windows.UI.Color.FromArgb(0xFF, 0x00, 0x78, 0xD4); // cosmetic: never fails the pick
            }
        }
    }

    private static Rect Offset(Rect rect, int dx, int dy) => rect with { X = rect.X + dx, Y = rect.Y + dy };

    private static bool Contains(Rect rect, int x, int y) =>
        x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height;

    private static bool IsEmpty(Rect rect) => rect.Width <= 0 || rect.Height <= 0;

    private static Rect Intersect(Rect a, Rect b)
    {
        int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
        int right = Math.Min(a.X + a.Width, b.X + b.Width), bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return right <= left || bottom <= top ? default : new Rect(left, top, right - left, bottom - top);
    }

#if DEBUG
    // DEBUG-only switch for the screen recording VM checks (task 9.4), not in Release builds.
    private static ScreenSource? ProbeSource(Action<string>? log)
    {
        var kind = Environment.GetEnvironmentVariable("ECHODIAR_SCREEN_PROBE");
        if (string.IsNullOrEmpty(kind)) return null;
        ScreenSource? source = null;
        try
        {
            if (kind == "display")
            {
                var monitors = GraphicsCapture.Monitors();
                if (monitors.Count > 0) source = ScreenSource.Display(monitors.Where(m => m.IsPrimary).Concat(monitors).First().Handle);
            }
            else if (kind == "window")
            {
                source = ScreenSource.Window(0);
            }
        }
        catch (Exception e)
        {
            log?.Invoke($"source picker: ECHODIAR_SCREEN_PROBE={kind} failed: {e.GetType().Name}: {e.Message}");
            return null;
        }
        log?.Invoke(source is { } picked
            ? $"source picker: ECHODIAR_SCREEN_PROBE={kind} picked {picked.Kind} {picked.Handle}"
            : $"source picker: ECHODIAR_SCREEN_PROBE={kind} picked nothing (expected display or window, or no monitor)");
        return source;
    }
#endif
}
