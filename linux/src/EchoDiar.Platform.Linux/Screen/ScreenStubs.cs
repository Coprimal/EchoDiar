using System.Diagnostics.CodeAnalysis;
using EchoDiar.Core.Screen;
using Rect = EchoDiar.Core.Screen.ScreenGeometry.Rect;

// Linux twins of windows/src/EchoDiar.Platform/Screen (FrameCompositor is internal there and has no twin). Same public
// API; until each owner task lands, there is no screen, camera or click source: queries report "unavailable" (false,
// empty, null), the picker cancels, and starts or exports fail with a "not available on Linux yet" message.
// GraphicsCapture.ForMonitor/ForWindow and CaptureDevice.Direct3DDevice (WinRT capture types) are left out: only the
// Windows debug capture probe uses them.
namespace EchoDiar.Platform.Screen;

public enum CaptureDeviceKind
{
    Hardware,
    Warp,
}

public readonly record struct CaptureMonitor(nint Handle, string DeviceName, ScreenGeometry.Rect Bounds, bool IsPrimary);

// LINUX-STUB: 9.1
public sealed class CaptureDevice : IDisposable
{
    private CaptureDevice()
    {
    }

    public CaptureDeviceKind Kind { get; }

    public static CaptureDevice Create() => throw new PlatformNotSupportedException("Screen capture is not available on Linux yet.");

    public void Dispose()
    {
    }
}

// LINUX-STUB: 9.1
public static class GraphicsCapture
{
    public static bool IsSupported() => false;

    public static IReadOnlyList<CaptureMonitor> Monitors() => [];
}

public enum ScreenSourceKind
{
    Display,
    Window,
    Area,
}

public readonly record struct ScreenSource(ScreenSourceKind Kind, nint Handle, ScreenGeometry.Rect Region)
{
    public static ScreenSource Display(nint monitor) => new(ScreenSourceKind.Display, monitor, default);

    public static ScreenSource Window(nint window) => new(ScreenSourceKind.Window, window, default);

    public static ScreenSource Area(nint monitor, ScreenGeometry.Rect area) => new(ScreenSourceKind.Area, monitor, area);
}

public enum ScreenRecorderEnd
{
    StreamStopped,
    WriteFailed,
    ResumeFailed,
    LowDisk,
}

public sealed class ScreenLowDiskException(long availableBytes)
    : IOException($"Only {availableBytes} bytes free for the screen video")
{
    public long AvailableBytes { get; } = availableBytes;
}

public readonly record struct ScreenLatency(double Median, double Max, double Min);

public readonly record struct ScreenFrameSample(
    double MeanR, double MeanG, double MeanB, int MinAlpha, int MaxAlpha, int Samples, bool Black);

public sealed record ScreenCaptureSession(
    ScreenSourceKind Kind, double StartedMs, int Arrivals, double? FirstArrivalMs, ScreenFrameSample? FirstFrame,
    string? SampleError, bool Restarted);

public sealed record ScreenRecorderStats(
    VideoCodec? Codec, int Width, int Height, CaptureDeviceKind? DeviceKind, string? QualityError,
    int FramesWritten, int PlaceholdersWritten, int LatencySamples, ScreenLatency? LatencyMs, string? LastError,
    IReadOnlyList<ScreenCaptureSession> Sessions);

// LINUX-STUB: 9.1
/// <summary>Records nothing: <see cref="StartAsync"/> fails (nothing is created), everything else is a no-op.</summary>
public sealed class ScreenRecorder
{
    public event Action<ScreenRecorderEnd>? Ended { add { } remove { } }

    public ScreenRecorderStats Stats => new(null, 0, 0, null, null, 0, 0, 0, null, null, []);

    public Task StartAsync(ScreenSource source, int fps, double quality, bool showsCursor, bool showsClicks, string path,
        long minimumFreeBytes, Func<long, double?> fileTime, string placeholderText, ClickWatcher? clickWatcher = null,
        bool startsWithRecording = false) =>
        Task.FromException(new PlatformNotSupportedException("Screen recording is not available on Linux yet."));

    public void SetCamera(CameraSource? camera, Func<CameraBubblePlacement?>? placement)
    {
    }

    public Task ScreenOffAsync(double? fileTime = null) => Task.CompletedTask;

    public Task ScreenOnAsync(ScreenSource source) => Task.CompletedTask;

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    public Task StopAsync(double? fileTime = null) => Task.CompletedTask;
}

public enum VideoCodec
{
    H264,
    Hevc,
}

public sealed record VideoCodecSupport(IReadOnlyList<string> EncodersFound, bool HevcEncoderFound, bool HevcDecoderFound)
{
    public VideoCodec Codec => HevcEncoderFound && HevcDecoderFound ? VideoCodec.Hevc : VideoCodec.H264;
}

// LINUX-STUB: 9.3
public sealed class VideoEncoder : IDisposable
{
    public VideoEncoder(string path, int width, int height, int fps, double quality, VideoCodec codec) =>
        throw new PlatformNotSupportedException("Video encoding is not available on Linux yet.");

    public VideoCodec Codec { get; }

    public string? QualityError { get; }

    /// <summary>No encoder and no decoder found.</summary>
    public static VideoCodecSupport Detect() => new([], false, false);

    public void WriteFrame(ReadOnlySpan<byte> bgra, int stride, double time, double duration)
    {
    }

    public void Finish()
    {
    }

    public void Dispose()
    {
    }
}

public enum VideoExportChannels
{
    Both,
    Mic,
    System,
    None,
}

public sealed record VideoExportSource(string Path, int Channel);

// LINUX-STUB: 9.3
public sealed record VideoExportAudio(VideoExportSource? Mic, VideoExportSource? System)
{
    public IReadOnlyList<VideoExportSource>? Sources(VideoExportChannels choice) => choice switch
    {
        VideoExportChannels.Both => Mic is not null && System is not null ? [Mic, System] : null,
        VideoExportChannels.Mic => Mic is not null ? [Mic] : null,
        VideoExportChannels.System => System is not null ? [System] : null,
        _ => [],
    };

    /// <summary>Null: no audio found to add to a video export.</summary>
    public static VideoExportAudio? Find(string folder) => null;
}

// LINUX-STUB: 9.3
public static class VideoExporter
{
    public static Task ExportAsync(
        string video, VideoExportAudio? audio, VideoExportChannels channels, string destination,
        Action<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.FromException(new PlatformNotSupportedException("Video export is not available on Linux yet."));
}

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
    /// <summary>Completes with null, as when the overlays could not be shown (<paramref name="log"/> says why). Never throws.</summary>
    public static Task<ScreenSource?> PickAsync(
        SourcePickerMode mode, SourcePickerTexts texts, CancellationToken cancellationToken = default, Action<string>? log = null)
    {
        log?.Invoke("source picker: not available on Linux yet");
        return Task.FromResult<ScreenSource?>(null);
    }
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
