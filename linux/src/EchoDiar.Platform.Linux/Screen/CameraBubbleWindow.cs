using System.Runtime.InteropServices.WindowsRuntime;
using EchoDiar.Core.Screen;
using EchoDiar.Platform.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.Graphics;
using Rect = EchoDiar.Core.Screen.ScreenGeometry.Rect;

// Linux twin of windows/src/EchoDiar.Platform/Screen/CameraBubbleWindow.cs: same public API, sizes, placement and drag.
// The bubble is an Uno overlay window on the X11 host (spikes/decisions.md 1.3, Windowing/OverlayWindow) instead of a
// Win32 layered window on its own thread; coordinates are X pixels, the scale X pixels per DIP (Xft.dpi / 96).
namespace EchoDiar.Platform.Screen;

/// <summary>
/// Where the camera bubble is on screen: its monitor (<see cref="CaptureMonitor.Handle"/>) and its square in X pixels.
/// </summary>
public readonly record struct CameraBubblePlacement(nint Monitor, Rect Bounds);

/// <summary>
/// The camera bubble of a screen recording (macOS <c>CameraBubbleController</c>): a round window kept above the others,
/// 180 DIPs wide, 24 DIPs from the bottom-right corner of its target (the monitor's work area, or the recorded area),
/// showing the camera frames pushed to it (cropped to a centred square, already mirrored, and blurred when on, by the
/// camera) or a neutral grey placeholder (macOS white 0.23) until the first frame. It is dragged with the left mouse
/// button inside its target, never focused, left out of the taskbar and the window switcher, and takes clicks only
/// inside its circle. No border, no shadow (macOS neither).
/// <para>
/// LINUX-PERMANENT: Linux can't leave a window out of screen captures (spike 1.3: a ScreenCast stream shows every
/// overlay), so the bubble is in every screen share, and in EchoDiar's own monitor and area captures, which show this
/// window as macOS ScreenCaptureKit does; the recorder draws it into the video at <see cref="Placement"/> only for a
/// window capture, whose stream has only that window (<see cref="ScreenRecorder.SetCamera"/>).
/// </para>
/// <para>
/// Threading: the window lives on the UI thread of the constructor's caller (its <see cref="DispatcherQueue"/>). All
/// members are safe from any thread, never block on that thread and never throw; failures go to the log. Made on a
/// thread with no dispatcher, the bubble shows nothing.
/// </para>
/// </summary>
public sealed unsafe class CameraBubbleWindow : IDisposable
{
    private const double Diameter = 180; // DIPs, macOS 180 points
    private const double Margin = 24; // DIPs, macOS 24 points

    private static readonly SKColor PlaceholderGray = new(0x3B, 0x3B, 0x3B); // macOS white 0.23
    private static readonly SKSamplingOptions Linear = new(SKFilterMode.Linear, SKMipmapMode.None);

    /// <summary>How often a shown bubble checks that its target (monitor, work area, scale) is unchanged.</summary>
    private static readonly TimeSpan DisplayCheck = TimeSpan.FromSeconds(1);

    private readonly Action<string>? _log;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Lock _gate = new();

    // Guarded by _gate: what the callers asked for.
    private bool _disposed;
    private bool _visible;
    private nint _monitor;
    private Rect? _area;
    private byte[]? _frame;
    private int _frameWidth, _frameHeight;
    private bool _hasFrame, _frameFresh, _framePosted;
    private CameraBubblePlacement? _placement;

    // UI thread only.
    private OverlayWindow? _window;
    private Image? _image;
    private WriteableBitmap? _bitmap;
    private byte[] _pixels = [];
    private DispatcherQueueTimer? _timer;
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private bool _shown;
    private bool _hiddenLogged;
    private bool _geometryLogged;
    private bool _positioned;
    private nint _placedMonitor;
    private Rect? _placedArea;
    private Rect _target;
    private RectInt32? _windowFrame;
    private int _x, _y, _size;
    private double _scale;
    private byte[]? _rendering;
    private int _renderingWidth, _renderingHeight;
    private bool _renderingHas;
    private bool _dragging;
    private int _dragPointerX, _dragPointerY, _dragX, _dragY;

    /// <summary>Binds the bubble to the calling thread's dispatcher; nothing shows until <see cref="Show"/>. Never throws.</summary>
    public CameraBubbleWindow(Action<string>? log = null)
    {
        _log = log;
        try
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();
        }
        catch (Exception e)
        {
            log?.Invoke($"camera bubble: {e.GetType().Name} {e.Message}");
        }
        if (_dispatcher is null) log?.Invoke("camera bubble: made off the UI thread, it shows nothing");
    }

    /// <summary>
    /// Raised on the UI thread whenever <see cref="Placement"/> changes (shown, dragged, kept inside its target after a
    /// display change, hidden: null). An exception thrown by a handler is logged, never rethrown.
    /// </summary>
    public event Action<CameraBubblePlacement?>? PlacementChanged;

    /// <summary>Where the bubble is on screen now, or null while it is hidden. Any thread.</summary>
    public CameraBubblePlacement? Placement
    {
        get
        {
            lock (_gate) return _placement;
        }
    }

    /// <summary>
    /// Shows the bubble inside the monitor <paramref name="monitor"/> (a <see cref="CaptureMonitor.Handle"/>): in its
    /// work area, or in <paramref name="area"/> when given (that monitor's X pixels, top-left origin: the region of a
    /// <see cref="ScreenSourceKind.Area"/> source). At the bottom-right corner when first shown or when the monitor or the
    /// area changed; where it was dragged to otherwise. The placeholder shows until the next <see cref="SetFrame"/>.
    /// Hidden while the monitor is gone or the area is off it. Returns at once; never throws.
    /// </summary>
    public void Show(nint monitor, Rect? area = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _visible = true;
            _monitor = monitor;
            _area = area;
        }
        Post(Apply);
    }

    /// <summary>Hides the bubble and drops its frame (the next show starts with the placeholder). Never throws.</summary>
    public void Hide()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _visible = false;
            _hasFrame = _frameFresh = false;
        }
        Post(Apply);
    }

    /// <summary>
    /// Shows <paramref name="bgra"/> in the bubble: BGRA rows, top-down, <paramref name="stride"/> bytes apart (as
    /// <see cref="CameraSource.CopyLatest"/> gives them), mirrored already. Copies the pixels and returns; frames that
    /// arrive faster than the bubble draws replace each other. Ignored while hidden or when the sizes do not fit. Any
    /// thread (the camera's); never throws.
    /// </summary>
    public void SetFrame(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < width * 4 || bgra.Length < (long)stride * (height - 1) + width * 4) return;
        lock (_gate)
        {
            if (_disposed || !_visible) return;
            var row = width * 4;
            if (_frame is null || _frame.Length != row * height) _frame = new byte[row * height];
            for (var y = 0; y < height; y++) bgra.Slice(y * stride, row).CopyTo(_frame.AsSpan(y * row, row));
            _frameWidth = width;
            _frameHeight = height;
            _hasFrame = _frameFresh = true;
            if (!_framePosted) _framePosted = Post(OnFrame);
        }
    }

    /// <summary>Shows the placeholder again until the next <see cref="SetFrame"/>. Never throws.</summary>
    public void ClearFrame()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _hasFrame = _frameFresh = false;
            if (!_framePosted) _framePosted = Post(OnFrame);
        }
    }

    /// <summary>Hides the bubble and closes its window on the UI thread. Any thread; idempotent; never throws.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _visible = false;
        }
        Post(Close);
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread, its failures logged. False when it could not be queued.</summary>
    private bool Post(Action action)
    {
        try
        {
            return _dispatcher?.TryEnqueue(() =>
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    _log?.Invoke($"camera bubble: {e.GetType().Name} {e.Message}");
                }
            }) ?? false;
        }
        catch (Exception e)
        {
            _log?.Invoke($"camera bubble: {e.GetType().Name} {e.Message}");
            return false;
        }
    }

    private void OnFrame()
    {
        TakeFrame();
        if (_shown) Render();
    }

    private void Close()
    {
        HideWindow(); // PlacementChanged(null) before the window goes
        _timer?.Stop();
        _timer = null;
        _window?.Close();
        _window = null;
        _image = null;
        _bitmap = null;
        _paint.Dispose();
        lock (_gate) _placement = null;
    }

    // MARK: - Placement

    /// <summary>Shows, places or hides the bubble to match the last <see cref="Show"/> or <see cref="Hide"/>.</summary>
    private void Apply()
    {
        bool visible;
        nint monitor;
        Rect? area;
        lock (_gate)
        {
            visible = _visible && !_disposed;
            monitor = _monitor;
            area = _area;
        }
        if (!visible)
        {
            HideWindow();
            return;
        }
        if (Target(monitor, area) is not { } target)
        {
            if (!_hiddenLogged) _log?.Invoke("camera bubble: the monitor is gone or the area is off it, hidden");
            _hiddenLogged = true;
            HideWindow();
            StartTimer(); // follows the monitor coming back
            return;
        }
        _hiddenLogged = false;
        var window = EnsureWindow();
        var scale = X11Displays.Scale();
        var size = Math.Max(1, Math.Min((int)Math.Round(Diameter * scale), Math.Min(target.Width, target.Height)));
        var toCorner = !_positioned || monitor != _placedMonitor || area != _placedArea || size != _size;
        var redraw = !_shown || size != _size || scale != _scale;
        if (size != _size || scale != _scale) CreateSurface(size, scale);
        _target = target;
        if (toCorner)
        {
            var inset = Math.Min((int)Math.Round(Margin * scale), Math.Min(target.Width - size, target.Height - size) / 2);
            _x = target.X + target.Width - size - inset;
            _y = target.Y + target.Height - size - inset;
        }
        (_x, _y) = Clamped(_x, _y);
        _positioned = true;
        _placedMonitor = monitor;
        _placedArea = area;
        var frame = new RectInt32(_x, _y, size, size);
        if (_windowFrame != frame)
        {
            window.Place(frame);
            if (_shown && _windowFrame is { } old && old.Width != size) X11Windows.SetRoundInput(window.Xid, size);
            _windowFrame = frame;
        }
        if (redraw)
        {
            TakeFrame();
            Render();
        }
        if (!_shown)
        {
            window.Show(xid => X11Windows.SetRoundInput(xid, _size));
            _shown = true;
            _geometryLogged = false;
            StartTimer();
        }
        Publish();
    }

    /// <summary>The window, made on first use (again if the system closed it).</summary>
    private OverlayWindow EnsureWindow()
    {
        if (_window is { IsClosed: false } window) return window;
        _shown = false;
        _windowFrame = null;
        _image = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _image.PointerPressed += OnPointerPressed;
        _image.PointerMoved += OnPointerMoved;
        _image.PointerReleased += OnPointerReleased;
        _image.PointerCanceled += OnPointerReleased;
        _image.PointerCaptureLost += OnPointerCaptureLost;
        _bitmap = null;
        _size = 0; // a new surface for the new image
        window = new OverlayWindow("camera bubble", _image, _log);
        _window = window;
        return window;
    }

    /// <summary>Starts the display check (made on first use); it runs while the bubble is wanted, shown or not.</summary>
    private void StartTimer()
    {
        if (_timer is null && _dispatcher is not null)
        {
            _timer = _dispatcher.CreateTimer();
            _timer.Interval = DisplayCheck;
            _timer.Tick += (_, _) => OnDisplayCheck();
        }
        _timer?.Start();
    }

    /// <summary>
    /// The timer's tick while wanted: follows a display or scale change (also a monitor coming back); logs the window's
    /// geometry once per show.
    /// </summary>
    private void OnDisplayCheck()
    {
        try
        {
            if (!_geometryLogged && _shown && _window is { } window)
            {
                _geometryLogged = true;
                window.LogGeometry(new RectInt32(_x, _y, _size, _size), _scale);
            }
            Apply();
        }
        catch (Exception e)
        {
            _log?.Invoke($"camera bubble: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>The rectangle the bubble stays in, in X pixels; null when the monitor is gone or the area is off it.</summary>
    private static Rect? Target(nint monitor, Rect? area)
    {
        if (GraphicsCapture.Monitor(monitor) is not { } display) return null;
        if (area is null)
        {
            var work = display.WorkArea;
            return new Rect(work.X, work.Y, work.Width, work.Height);
        }
        var bounds = display.Bounds;
        return ScreenGeometry.AreaPixels(area.Value, new ScreenGeometry.Size(bounds.Width, bounds.Height))
            is { } pixels ? pixels with { X = bounds.X + pixels.X, Y = bounds.Y + pixels.Y } : null;
    }

    private (int X, int Y) Clamped(int x, int y) =>
        (Math.Clamp(x, _target.X, Math.Max(_target.X, _target.X + _target.Width - _size)),
         Math.Clamp(y, _target.Y, Math.Max(_target.Y, _target.Y + _target.Height - _size)));

    private void HideWindow()
    {
        _dragging = false;
        _timer?.Stop();
        if (_shown) _window?.Hide();
        _shown = false;
        Publish();
    }

    /// <summary>Stores the bubble's placement and raises <see cref="PlacementChanged"/> when it changed.</summary>
    private void Publish()
    {
        CameraBubblePlacement? placement = _shown ? new(_placedMonitor, new Rect(_x, _y, _size, _size)) : null;
        lock (_gate)
        {
            if (_placement == placement) return;
            _placement = placement;
        }
        try
        {
            PlacementChanged?.Invoke(placement);
        }
        catch (Exception e)
        {
            _log?.Invoke($"camera bubble: a PlacementChanged handler threw, {e.GetType().Name} {e.Message}");
        }
    }

    // MARK: - Drag

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_image is not { } image || !e.GetCurrentPoint(image).Properties.IsLeftButtonPressed) return;
        if (X11Windows.Pointer() is not { } pointer) return;
        _dragging = true;
        (_dragPointerX, _dragPointerY, _dragX, _dragY) = (pointer.X, pointer.Y, _x, _y);
        image.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    /// <summary>Follows the pointer (root deltas: the window moves under it) while the left button is down.</summary>
    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || _image is not { } image || _window is not { } window) return;
        if (!e.GetCurrentPoint(image).Properties.IsLeftButtonPressed)
        {
            // The release was missed.
            EndDrag();
            return;
        }
        if (X11Windows.Pointer() is not { } pointer) return;
        var (x, y) = Clamped(_dragX + pointer.X - _dragPointerX, _dragY + pointer.Y - _dragPointerY);
        if (x == _x && y == _y) return;
        (_x, _y) = (x, y);
        window.Move(x, y);
        _windowFrame = new RectInt32(x, y, _size, _size);
        Publish();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e) => EndDrag();

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        _image?.ReleasePointerCaptures();
    }

    // MARK: - Drawing

    /// <summary>Swaps in the latest pushed frame, if any (the callers' buffer becomes the next one they fill).</summary>
    private void TakeFrame()
    {
        lock (_gate)
        {
            _framePosted = false;
            if (_frameFresh)
            {
                (_rendering, _frame) = (_frame, _rendering);
                _renderingWidth = _frameWidth;
                _renderingHeight = _frameHeight;
                _frameFresh = false;
            }
            _renderingHas = _hasFrame && _rendering is not null;
        }
    }

    /// <summary>
    /// A <paramref name="size"/> × <paramref name="size"/> bitmap (X pixels) shown at <paramref name="scale"/>, so Uno
    /// draws it pixel for pixel.
    /// </summary>
    private void CreateSurface(int size, double scale)
    {
        _size = size;
        _scale = scale;
        _pixels = new byte[size * size * 4];
        _bitmap = new WriteableBitmap(size, size);
        if (_image is null) return;
        _image.Width = _image.Height = size / scale;
        _image.Source = _bitmap;
    }

    /// <summary>
    /// Draws the frame (its centred square, scaled to the bubble's size) or the placeholder in an antialiased circle on
    /// transparent corners, premultiplied, and hands it to the image.
    /// </summary>
    private void Render()
    {
        if (_bitmap is not { } bitmap || _size <= 0) return;
        var size = _size;
        fixed (byte* pixels = _pixels)
        {
            using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul),
                (nint)pixels, size * 4) ?? throw new InvalidOperationException($"Could not create a {size}x{size} Skia surface");
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            var oval = SKRect.Create(0, 0, size, size);
            if (_renderingHas && _rendering is { } frame)
            {
                int width = _renderingWidth, height = _renderingHeight;
                fixed (byte* source = frame)
                {
                    using var image = SKImage.FromPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque),
                        (nint)source, width * 4);
                    // The shader maps the frame's centred square onto the bubble (as FrameCompositor.DrawBubble).
                    float side = Math.Min(width, height), scale = size / side;
                    var matrix = SKMatrix.CreateScaleTranslation(scale, scale,
                        -(width - side) / 2 * scale, -(height - side) / 2 * scale);
                    using var shader = SKShader.CreateImage(image, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Linear, matrix);
                    _paint.Color = SKColors.White; // the shader's colours at full opacity
                    _paint.Shader = shader;
                    try
                    {
                        canvas.DrawOval(oval, _paint);
                    }
                    finally
                    {
                        _paint.Shader = null;
                    }
                }
            }
            else
            {
                _paint.Color = PlaceholderGray;
                canvas.DrawOval(oval, _paint);
            }
            canvas.Flush();
        }
        _pixels.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
    }
}
