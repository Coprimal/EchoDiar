using System.Diagnostics.CodeAnalysis;
using EchoDiar.Core.Screen;
using Rect = EchoDiar.Core.Screen.ScreenGeometry.Rect;

// Linux twins of windows/src/EchoDiar.Platform/Screen not written yet (GraphicsCapture, ScreenRecorder,
// FrameCompositor, VideoEncoder and VideoExporter have their own files). Same public API; until each owner task lands,
// there is no camera or click source: queries report "unavailable" (false, empty, null) and the picker cancels.
namespace EchoDiar.Platform.Screen;

public enum CameraOpenStatus
{
    Started,
    NoCamera,
    AccessDenied,
    Failed,
}

public readonly record struct CameraOpenResult(CameraOpenStatus Status, string? Message = null, bool IsFake = false);

public readonly record struct CameraFrameInfo(int Width, int Height, int Stride, long Number);

// LINUX-STUB: 10.1
/// <summary>No camera: <see cref="StartAsync"/> reports <see cref="CameraOpenStatus.NoCamera"/>.</summary>
public sealed class CameraSource : IDisposable
{
    public const int MaxWidth = 640;

    public const double BlurMaxRate = 15;

    public CameraSource(string probesFolder)
    {
    }

    public event Action? FrameAvailable { add { } remove { } }

    public event Action<string>? Failed { add { } remove { } }

    public event Action<string>? BlurFailed { add { } remove { } }

    public bool Blur => false;

    public void SetBlur(bool on)
    {
    }

    public bool IsRunning => false;

    public Task<CameraOpenResult> StartAsync() =>
        Task.FromResult(new CameraOpenResult(CameraOpenStatus.NoCamera, "Cameras are not available on Linux yet."));

    public void Stop()
    {
    }

    public void Dispose()
    {
    }

    public CameraFrameInfo? CopyLatest(ref byte[]? buffer, long newerThan = 0) => null;
}

// LINUX-STUB: 10.1
public sealed class PersonSegmenter : IDisposable
{
    public const string ModelFileName = "human_segmentation_pphumanseg_2023mar.onnx";

    public const int ModelSize = 192;

    private PersonSegmenter()
    {
    }

    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "Models", ModelFileName);

    /// <summary>False: no background blur yet.</summary>
    public static bool TryCreate([NotNullWhen(true)] out PersonSegmenter? segmenter, [NotNullWhen(false)] out string? error,
        string? modelPath = null)
    {
        segmenter = null;
        error = "Background blur is not available on Linux yet.";
        return false;
    }

    public void Segment(ReadOnlySpan<byte> bgra, int width, int height, int stride, Span<byte> mask)
    {
    }

    public void Dispose()
    {
    }
}

public readonly record struct CameraBubblePlacement(nint Monitor, Rect Bounds);

// LINUX-STUB: 10.2
/// <summary>Shows nothing: <see cref="Placement"/> stays null.</summary>
public sealed class CameraBubbleWindow : IDisposable
{
    public CameraBubbleWindow(Action<string>? log = null)
    {
    }

    public event Action<CameraBubblePlacement?>? PlacementChanged { add { } remove { } }

    public CameraBubblePlacement? Placement => null;

    public void Show(nint monitor, Rect? area = null)
    {
    }

    public void Hide()
    {
    }

    public void SetFrame(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
    }

    public void ClearFrame()
    {
    }

    public void Dispose()
    {
    }
}

// LINUX-STUB: 10.2
/// <summary>Draws no outline.</summary>
public sealed class RecordingOutline : IDisposable
{
    private RecordingOutline()
    {
    }

    public static RecordingOutline Show(nint monitor, Rect area, Action<string>? log = null) => new();

    public void Dispose()
    {
    }
}

public enum SourcePickerMode
{
    Display,
    Window,
    Portion,
}

public sealed record SourcePickerTexts(
    string EntireScreen, string Window, string Portion, string Caption, string PressEscToCancel, string ClickToRecordDisplay);

// LINUX-STUB: 10.3
public static class SourcePicker
{
    /// <summary>
    /// Completes with null, as when the overlays could not be shown (<paramref name="log"/> says why). Never throws.
    /// Debug builds only, for the 9.4 VM checks: <c>ECHODIAR_SCREEN_PROBE=display</c> picks the primary monitor and
    /// <c>ECHODIAR_SCREEN_PROBE=window</c> a window (handle 0: no overlay placement); the ScreenCast portal's dialog
    /// (or its restore token) still decides which monitor or window is captured.
    /// </summary>
    public static Task<ScreenSource?> PickAsync(
        SourcePickerMode mode, SourcePickerTexts texts, CancellationToken cancellationToken = default, Action<string>? log = null)
    {
#if DEBUG
        if (ProbeSource(log) is { } probe) return Task.FromResult<ScreenSource?>(probe);
#endif
        log?.Invoke("source picker: not available on Linux yet");
        return Task.FromResult<ScreenSource?>(null);
    }

#if DEBUG
    // DEBUG-only switch for the screen recording VM checks (task 9.4), not in Release builds; goes with this stub (10.3).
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

public enum ClickButton
{
    Left,
    Right,
    Middle,
}

// LINUX-STUB: 10.4
/// <summary>Reports no clicks.</summary>
public sealed class ClickWatcher : IDisposable
{
    public ClickWatcher(Action<string>? log = null)
    {
    }

    public event Action<int, int, ClickButton, long>? Clicked { add { } remove { } }

    public void Start()
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}
