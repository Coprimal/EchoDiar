using System.Diagnostics;
using EchoDiar.Core.Screen;
using EchoDiar.Linux.Core.Media;
using EchoDiar.Platform.Windowing;
using Windows.Graphics;

// Linux twin of windows/src/EchoDiar.Platform/Screen/ScreenRecorder.cs: same public API and timing rules, with ScreenCast
// captures (ScreenCastStream) composed on the CPU instead of Windows.Graphics.Capture textures composed with Direct2D.
namespace EchoDiar.Platform.Screen;

public enum ScreenSourceKind
{
    Display,
    Window,
    Area,
}

/// <summary>
/// What a screen video captures (macOS <c>ScreenSource</c>): a monitor (its <see cref="CaptureMonitor.Handle"/>), a
/// window, or an area of a monitor (the monitor handle plus <paramref name="Region"/> in X pixels of that monitor,
/// top-left origin; the monitor is captured and cropped to it).
/// </summary>
/// <remarks>
/// On Linux the ScreenCast portal decides which monitor or window is captured: the one its restore token names, or the
/// user's choice in GNOME's dialog. <paramref name="Handle"/> is used for the area's monitor when the portal does not
/// say where its monitor is, and a window's <paramref name="Handle"/> (an X window id, 0 when unknown) only to place the
/// overlays (camera bubble, click rings) on it.
/// </remarks>
public readonly record struct ScreenSource(ScreenSourceKind Kind, nint Handle, ScreenGeometry.Rect Region)
{
    public static ScreenSource Display(nint monitor) => new(ScreenSourceKind.Display, monitor, default);

    public static ScreenSource Window(nint window) => new(ScreenSourceKind.Window, window, default);

    public static ScreenSource Area(nint monitor, ScreenGeometry.Rect area) => new(ScreenSourceKind.Area, monitor, area);
}

/// <summary>Why the video ended before <see cref="ScreenRecorder.StopAsync"/> (macOS <c>ScreenRecorder.EndEvent</c>).</summary>
public enum ScreenRecorderEnd
{
    /// <summary>The capture ended: its portal session closed (GNOME's "Stop sharing"), or its window or monitor went away.</summary>
    StreamStopped,

    /// <summary>Capturing, composing or encoding failed (<see cref="ScreenRecorderStats.LastError"/> says why).</summary>
    WriteFailed,

    /// <summary>
    /// The video could not go on after a pause. Not raised by this recorder: capture keeps running while paused, so
    /// resuming cannot fail; kept for the controller's notices (macOS <c>resume()</c> restarts its stream).
    /// </summary>
    ResumeFailed,

    /// <summary>Free space of the video folder fell under the minimum.</summary>
    LowDisk,
}

/// <summary>The free space of the video folder is under the minimum (macOS <c>ScreenRecorderError.lowDisk</c>).</summary>
public sealed class ScreenLowDiskException(long availableBytes)
    : IOException($"Only {availableBytes} bytes free for the screen video")
{
    public long AvailableBytes { get; } = availableBytes;
}

/// <summary>Arrival latency of capture frames, in milliseconds. Not measured on Linux (no capture time stamp).</summary>
public readonly record struct ScreenLatency(double Median, double Max, double Min);

/// <summary>
/// Sparse statistics of a raw captured frame (every 16th pixel of every 16th row): mean red, green and blue (0..255),
/// the smallest and largest alpha (the BGRx padding byte on Linux), the number of pixels read, and whether the frame is
/// black: at most 1 % of them have any red, green or blue (the captured pointer may cover a few).
/// </summary>
public readonly record struct ScreenFrameSample(
    double MeanR, double MeanG, double MeanB, int MinAlpha, int MaxAlpha, int Samples, bool Black);

/// <summary>
/// One capture session (a ScreenCast session of one source), for the probe: when it started (ms since the process
/// started), the frames that arrived, the first one's arrival (ms after the start) and its raw statistics.
/// <paramref name="SampleError"/> and <paramref name="Restarted"/> are Windows-only (never set on Linux).
/// </summary>
public sealed record ScreenCaptureSession(
    ScreenSourceKind Kind, double StartedMs, int Arrivals, double? FirstArrivalMs, ScreenFrameSample? FirstFrame,
    string? SampleError, bool Restarted);

/// <summary>
/// What the recorder did so far, for the probe. <paramref name="FramesWritten"/> and
/// <paramref name="PlaceholdersWritten"/> count samples given to the encoder (the stop pad included), not the steps a
/// long-held picture is written in;
/// <paramref name="LatencyMs"/> is null (not measured on Linux); <paramref name="Sessions"/> in start order.
/// </summary>
public sealed record ScreenRecorderStats(
    VideoCodec? Codec, int Width, int Height, CaptureDeviceKind? DeviceKind, string? QualityError,
    int FramesWritten, int PlaceholdersWritten, int LatencySamples, ScreenLatency? LatencyMs, string? LastError,
    IReadOnlyList<ScreenCaptureSession> Sessions);

/// <summary>
/// Records screen sources into one video-only mp4 on the audio file's time base (macOS <c>ScreenRecorder.swift</c>):
/// ScreenCast frames (<see cref="ScreenCastStream"/>), composed by <see cref="FrameCompositor"/> on the CPU into the
/// output size fixed by the first source, timed by <see cref="VideoTimeline"/> at the engine's file times and written by
/// <see cref="VideoEncoder"/>. It never touches the audio: a video that ends never stops the recording.
/// </summary>
/// <remarks>
/// <para>One file per recording. <see cref="ScreenOffAsync"/> closes the capture and holds the placeholder until
/// <see cref="ScreenOnAsync"/> starts a capture of any source into the same file and size (aspect-fitted, as are
/// window resizes). <see cref="Pause"/> and <see cref="Resume"/> leave the capture running: frames have no file time
/// while the engine is paused and are not written.</para>
/// <para>Times (spike 1.5): the capture thread only keeps the latest frame; a timer on the monotonic clock, every half
/// frame interval from the start, offers it to the timeline at the current file time (paced to one interval after the
/// held picture, <see cref="FramePacing"/>, so each frame of the video gets a picture of its own while the source keeps
/// up) and composes it only when the timeline takes it, so the newest picture is always written and a static screen
/// repeats the last one. The file starts
/// with the placeholder at 0. The first picture of each capture is written at the file time of its request (the moment
/// <see cref="StartAsync"/> or <see cref="ScreenOnAsync"/> was called); a start with its recording
/// (<c>startsWithRecording</c>) or within one frame interval of 0 is written at 0. Until the stream's first frame comes
/// (a restored ScreenCast session may send none until the pointer moves) that picture is black, at the stream's
/// size.</para>
/// <para>Long holds: raw video has no durations, so a picture held for long (a static screen or window, the
/// placeholder while the screen is off, the placeholder before a video started during the recording) is written as one
/// frame per interval. The timer writes it a little at a time, <see cref="HoldLag"/> behind the current file time and
/// at most <see cref="MaxHoldStep"/> of frames per tick, so the sample that ends the hold (a new picture, screen off or
/// on, the stop) only adds the last frames and no write holds the lock for long. While more than that is due (a long
/// lead placeholder, a first picture back-dated over a long portal dialog), new pictures wait until it is written.
/// The frames are the same as one long write: they are counted from the file start
/// (<see cref="VideoEncoder.WrittenEnd"/>). A turn-on waiting for the portal stops the placeholder at its request time,
/// so the first picture still starts there.</para>
/// <para>Overlays (drawn into the video, as macOS ScreenCaptureKit shows the bubble window and the clicks): the camera
/// bubble while <see cref="SetCamera"/> says the camera is on, at its place on screen, in a window capture only (a
/// monitor or area stream already shows the bubble window, spike 1.3), and a ring at each click while
/// <c>showsClicks</c> is on; both only on captured pictures (never on the placeholder) and clipped to the captured
/// region. While either shows, the timer composes the last captured picture again with them, so the camera moves and the
/// rings fade on a static screen. The click watcher is registered only while the screen is captured, not paused.</para>
/// <para>The pill is withdrawn while it sits on what a monitor stream records (spike 1.3: a ScreenCast stream shows
/// every overlay window): <see cref="PillVisibility.SetCapturedArea"/> with the monitor of a display capture, or the
/// area of an area capture (a pill outside the area is cropped out, so it stays).</para>
/// <para>Threading: every public method that starts or stops something runs on the thread pool and returns a task;
/// those calls run one at a time, in call order. A start or turn-on may wait for the portal's dialog;
/// <see cref="StopAsync"/> cancels that wait. The timer shares one lock with them. <see cref="Ended"/> is raised once,
/// on a background thread.</para>
/// </remarks>
public sealed class ScreenRecorder
{
    private static readonly TimeSpan DiskCheckInterval = TimeSpan.FromSeconds(10); // macOS diskCheckInterval
    private static readonly long ProcessStart = ProcessStartTicks(); // Stopwatch, for ScreenCaptureSession.StartedMs
    private static readonly long RingTicks = TimeSpan.FromSeconds(0.35).Ticks; // how long a click ring shows
    private const int MaxClicks = 32;

    /// <summary>A held picture is written up to this long before the current file time: a stop or screen-off time read
    /// a little earlier (at the click, before the audio stops) still ends it.</summary>
    private const double HoldLag = 0.5;

    /// <summary>The most a tick writes of a held picture, in seconds of frames.</summary>
    private const double MaxHoldStep = 1.0;

    // The click watcher is one per app: the recorder that registered it last owns it, so a finishing recorder never
    // unregisters a newer one's. Never taken with _gate inside it.
    private static readonly object ClicksGate = new();
    private static ScreenRecorder? _clicksOwner;

    private enum State { Idle, Running, Stopped }

    private readonly object _gate = new();
    private readonly object _statsGate = new();
    private readonly SemaphoreSlim _operations = new(1, 1);

    // Under _gate
    private State _state;
    private bool _ended;
    private FrameCompositor? _compositor;
    private VideoEncoder? _encoder;
    private VideoTimeline? _timeline;
    private Func<long, double?> _fileTime = static _ => null;
    private byte[] _placeholder = [];
    private byte[] _picture = [];
    private bool _heldIsPlaceholder;
    private bool _awaitingFirst; // the capture has not fed a picture yet
    private double? _anchor; // file time of the capture's request, for its first picture
    private double? _heldTime; // file time of the held picture of the current capture, for FramePacing
    private double? _lastFileTime; // the last file time seen, for a screen-off or end while paused
    private double? _turnOnLimit; // a turn-on waits for the portal: the placeholder is written up to its request only
    private Capture? _capture;
    private CancellationTokenSource? _opening; // a start or turn-on waiting for the portal
    private int _fps;
    private bool _showsCursor;
    private string _folder = "";
    private long _minimumFreeBytes;
    private Timer? _frameTimer;
    private Timer? _diskTimer;
    private volatile bool _paused;
    private volatile bool _capturing; // a capture is open (_capture is not null), for the click watcher
    private volatile bool _showsClicks;
    private volatile ClickWatcher? _clickWatcher;
    private bool _hasBase; // the compositor keeps a picture of the current capture, to draw overlays on again
    private bool _overlaysDrawn; // the last composed picture has an overlay (bubble or ring)
    private ScreenGeometry.Rect _crop; // the current capture's last picture: its crop, in its frame's pixels
    private ScreenGeometry.Size _frameSize; // the current capture's last picture: its frame's size
    private long _composeTime; // Stopwatch ticks of the picture being composed, for the rings' age
    private byte[]? _cameraPixels;
    private long _cameraNumber; // the camera frame the compositor has; 0: none of the current camera
    private int _cameraSeen; // the _cameraGeneration of _cameraNumber

    // Overlay inputs, set from any thread: under _overlayGate (taken inside _gate, never the other way)
    private readonly object _overlayGate = new();
    private CameraSource? _camera;
    private Func<CameraBubblePlacement?>? _placement;
    private int _cameraGeneration;
    private readonly List<(int X, int Y, long Time)> _clicks = [];

    /// <summary>Completed once <see cref="End"/> has finished the file, before <see cref="Ended"/> is raised.</summary>
    private readonly TaskCompletionSource _endFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Under _statsGate
    private VideoCodec? _codec;
    private ScreenGeometry.Size _size;
    private CaptureDeviceKind? _deviceKind;
    private string? _qualityError;
    private int _framesWritten;
    private int _placeholdersWritten;
    private string? _lastError;
    private readonly List<SessionLog> _sessions = [];

#if DEBUG
    // Frame timing, logged at the end (Debug only, for the 9.4 VM checks); under _gate
    private long _timerTicks, _firstTimerTick, _lastTimerTick, _maxTimerGap; // Stopwatch ticks
    private long _captureTicks, _freshTicks, _spacingDrops, _repeatedFrames, _longSamples, _longSampleFrames;
#endif

    /// <summary>
    /// Raised once when the video ends before <see cref="StopAsync"/>; the file is already finished (padded to the
    /// last file time and finalized, so it plays). Raised on a background thread; handlers must not throw.
    /// </summary>
    public event Action<ScreenRecorderEnd>? Ended;

    public ScreenRecorderStats Stats
    {
        get
        {
            lock (_statsGate)
            {
                return new ScreenRecorderStats(_codec, _size.Width, _size.Height, _deviceKind, _qualityError,
                    _framesWritten, _placeholdersWritten, 0, null, _lastError,
                    _sessions.Select(session => session.ToRecord()).ToArray());
            }
        }
    }

    /// <summary>
    /// Creates the mp4 at <paramref name="path"/> (replaced) and starts capturing <paramref name="source"/> (macOS
    /// <c>start(source:fps:quality:showsCursor:showsClicks:url:...)</c>). The output size is the source's, scaled
    /// down under the H.264 limit when the codec is H.264, even. Waits for the ScreenCast portal (and its dialog when no
    /// restore token names a source) before the file is created.
    /// </summary>
    /// <param name="fps">The frame rate: the encoder's, and the minimum time between written frames.</param>
    /// <param name="quality">0..1, the encoder's constant quality.</param>
    /// <param name="showsCursor">The portal draws the pointer into the frames (<c>cursor_mode</c> embedded).</param>
    /// <param name="showsClicks">A ring at each click of <paramref name="clickWatcher"/> (none without it).</param>
    /// <param name="minimumFreeBytes">Below this free space of the video folder the start fails with
    /// <see cref="ScreenLowDiskException"/>, and a running video ends with <see cref="ScreenRecorderEnd.LowDisk"/>.</param>
    /// <param name="fileTime">The engine's file time of a Stopwatch time in 100 ns units, null while paused or idle
    /// (<c>RecordingEngine.FileTime</c>); called off the UI thread.</param>
    /// <param name="placeholderText">Already localized ("Screen recording off").</param>
    /// <param name="clickWatcher">The app's one click watcher, registered by the recorder only while the screen is
    /// captured and not paused, with <paramref name="showsClicks"/>.</param>
    /// <param name="startsWithRecording">The video starts with its recording (picked before it started): the first
    /// picture is written at file time 0 whenever the call comes. False: from the file time of this call, the
    /// placeholder before it (a video started during the recording, macOS <c>leadsWithPlaceholder</c>).</param>
    /// <exception cref="InvalidOperationException">Started before.</exception>
    /// <exception cref="ScreenLowDiskException">Not enough free space; nothing was created.</exception>
    /// <remarks>On any failure the file is removed and the recorder can be started again.</remarks>
    public Task StartAsync(ScreenSource source, int fps, double quality, bool showsCursor, bool showsClicks, string path,
        long minimumFreeBytes, Func<long, double?> fileTime, string placeholderText, ClickWatcher? clickWatcher = null,
        bool startsWithRecording = false)
    {
        var requested = Now();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentNullException.ThrowIfNull(fileTime);
        return Serialized(() => Start(source, fps, quality, showsCursor, showsClicks, clickWatcher, path, minimumFreeBytes,
            fileTime, placeholderText, requested, startsWithRecording));
    }

    /// <summary>
    /// The camera bubble in the video (macOS: the bubble window is in the captured picture): with
    /// <paramref name="camera"/>, its latest frame in a circle at <paramref name="placement"/>'s square (X pixels;
    /// null: hidden, not drawn), the grey placeholder until the camera's first frame; null turns it off, gone from the
    /// next picture. Drawn on captured pictures of a window source only, clipped to the captured region: a monitor or
    /// area stream shows the bubble window itself (spike 1.3: a ScreenCast stream shows every overlay window), so it is
    /// never drawn twice. Any thread, any time (also before <see cref="StartAsync"/>); never throws. The recorder only
    /// copies frames (<see cref="CameraSource.CopyLatest"/>) and calls <paramref name="placement"/> (on its threads, so it
    /// must be quick and thread-safe, as <see cref="CameraBubbleWindow.Placement"/>); it never starts or stops the camera.
    /// </summary>
    public void SetCamera(CameraSource? camera, Func<CameraBubblePlacement?>? placement)
    {
        lock (_overlayGate)
        {
            _camera = camera;
            _placement = camera is null ? null : placement;
            _cameraGeneration++;
        }
    }

    /// <summary>
    /// Turns the screen off: closes the capture first, then holds the placeholder from <paramref name="fileTime"/>
    /// (null: the engine's file time once the capture is closed; while paused, the last one seen) until
    /// <see cref="ScreenOnAsync"/> or the end. No-op unless started with the screen on, or once ended.
    /// </summary>
    public Task ScreenOffAsync(double? fileTime = null) => Serialized(() =>
    {
        ScreenOff(fileTime);
        return Task.CompletedTask;
    });

    /// <summary>
    /// Turns the screen on again with <paramref name="source"/>: a new capture into the same file and output size
    /// (aspect-fitted). Throws <see cref="InvalidOperationException"/> unless started, the screen off and not ended;
    /// on a failure to capture the source (the portal's dialog cancelled, too) the screen stays off.
    /// </summary>
    public Task ScreenOnAsync(ScreenSource source)
    {
        var requested = Now();
        return Serialized(() => ScreenOn(source, requested));
    }

    /// <summary>Frames are not written until <see cref="Resume"/>; the capture keeps running, clicks are not watched.</summary>
    public void Pause()
    {
        _paused = true;
        SyncClicks();
    }

    public void Resume()
    {
        _paused = false;
        SyncClicks();
    }

    /// <summary>
    /// Closes the capture, pads the last picture to <paramref name="fileTime"/> and finalizes the file (macOS
    /// <c>stop(at:)</c>). Pass the engine's file time read just before the audio stops, so the video ends with the
    /// audio; null reads it here (once the engine has stopped or while paused: the last file time seen). A start or
    /// turn-on still waiting for the portal is cancelled first. No-op when not started or after <see cref="Ended"/>;
    /// when the video is ending on its own meanwhile, completes once that end has finished the file. Throws when the
    /// last write or the finalize failed (the error is also in <see cref="ScreenRecorderStats.LastError"/>).
    /// </summary>
    public Task StopAsync(double? fileTime = null)
    {
        CancellationTokenSource? opening;
        lock (_gate) opening = _opening;
        try
        {
            opening?.Cancel(); // outside the lock: the open's continuation may run here
        }
        catch (ObjectDisposedException)
        {
            // The open ended meanwhile.
        }
        return Serialized(() =>
        {
            Stop(fileTime);
            return Task.CompletedTask;
        });
    }

    // Operations

    private async Task Start(ScreenSource source, int fps, double quality, bool showsCursor, bool showsClicks,
        ClickWatcher? clickWatcher, string path, long minimumFreeBytes, Func<long, double?> fileTime,
        string placeholderText, long requested, bool startsWithRecording)
    {
        lock (_gate)
        {
            if (_state != State.Idle) throw new InvalidOperationException("The screen recorder was started before");
        }

        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full) ?? full;
        var available = FreeSpace(folder);
        if (ScreenGeometry.IsLowDisk(available, minimumFreeBytes)) throw new ScreenLowDiskException(available!.Value);

        Capture? capture = null;
        VideoEncoder? encoder = null;
        FrameCompositor? compositor = null;
        var created = false;
        try
        {
            var codec = VideoEncoder.Detect().Codec;
            capture = await OpenCaptureAsync(source, fps, showsCursor).ConfigureAwait(false);
            var size = ScreenGeometry.OutputSize(capture.SourceSize,
                codec == VideoCodec.H264 ? ScreenGeometry.H264Limit : capture.SourceSize);
            created = true;
            encoder = new VideoEncoder(full, size.Width, size.Height, fps, quality, codec);
            compositor = new FrameCompositor(size, placeholderText);
            var placeholder = new byte[size.Width * 4 * size.Height];
            compositor.ComposePlaceholder();
            compositor.ReadPixels(placeholder);
            compositor.Overlay = DrawOverlays; // after the placeholder: it never has overlays

            lock (_statsGate)
            {
                _codec = codec;
                _size = size;
                _deviceKind = CaptureDeviceKind.Warp;
                _qualityError = encoder.QualityError;
            }
            lock (_gate)
            {
                _encoder = encoder;
                _compositor = compositor;
                _timeline = new VideoTimeline(fps);
                _fps = fps;
                _fileTime = fileTime;
                _placeholder = placeholder;
                _picture = new byte[placeholder.Length];
                _heldIsPlaceholder = true;
                _showsCursor = showsCursor;
                _folder = folder;
                _minimumFreeBytes = minimumFreeBytes;
                _lastFileTime = fileTime(requested);
                // A video started with its recording, or within one frame interval of 0, starts the picture at 0.
                _anchor = startsWithRecording || _lastFileTime < _timeline.FrameInterval ? 0 : _lastFileTime;
                _state = State.Running;
                if (showsClicks && clickWatcher is not null)
                {
                    _clickWatcher = clickWatcher;
                    _showsClicks = true;
                    clickWatcher.Clicked += OnClicked;
                }
                Attach(capture);
                // Every half frame interval (in whole milliseconds: 16 ms at 30 fps), a little late each time: a 1/fps
                // timer would lose about every other picture to the timeline's spacing rule. FramePacing keeps the
                // pictures it takes one interval apart.
                var interval = TimeSpan.FromSeconds(_timeline.FrameInterval / 2);
                _frameTimer = new Timer(_ => OnTick(), null, interval, interval);
                _diskTimer = new Timer(_ => OnDiskCheck(), null, DiskCheckInterval, DiskCheckInterval);
            }
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_capture, capture)) Detach();
                StopTimers();
                ReleaseClicks();
                _encoder = null;
                _compositor = null;
                _timeline = null;
                _state = State.Idle;
            }
            Close(capture);
            compositor?.Dispose();
            encoder?.Dispose();
            if (created)
            {
                try
                {
                    File.Delete(full);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Best effort, as macOS `try? removeItem`.
                }
            }
            throw;
        }
    }

    private void ScreenOff(double? fileTime)
    {
        Capture? capture;
        lock (_gate)
        {
            if (_state != State.Running || _ended || _capture is null) return;
            capture = Detach();
        }
        Close(capture); // no frame of the old capture after this

        Exception? failure = null;
        lock (_gate)
        {
            if (_state != State.Running || _ended) return;
            try
            {
                var time = fileTime ?? FileTimeNow() ?? _lastFileTime ?? 0;
                var step = _timeline!.Placeholder(time);
                if (step.Write is { } sample) WriteHeld(sample);
                if (step.Holds) _heldIsPlaceholder = true;
            }
            catch (Exception e)
            {
                failure = e;
            }
        }
        if (failure is not null) End(ScreenRecorderEnd.WriteFailed, failure);
    }

    private async Task ScreenOn(ScreenSource source, long requested)
    {
        int fps;
        bool showsCursor;
        lock (_gate)
        {
            if (_state != State.Running || _ended) throw new InvalidOperationException("The screen video is not recording");
            if (_capture is not null) throw new InvalidOperationException("The screen is already on");
            (fps, showsCursor) = (_fps, _showsCursor);
            _turnOnLimit = _fileTime(requested) ?? _lastFileTime ?? 0;
        }
        Capture capture;
        try
        {
            capture = await OpenCaptureAsync(source, fps, showsCursor).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate) _turnOnLimit = null;
            throw;
        }
        lock (_gate)
        {
            _turnOnLimit = null;
            if (_state == State.Running && !_ended && _capture is null)
            {
                _anchor = _fileTime(requested);
                if (_anchor is { } anchor) _lastFileTime = anchor;
                Attach(capture);
                return;
            }
        }
        Close(capture);
        throw new InvalidOperationException("The screen video stopped or turned on meanwhile");
    }

    private void Stop(double? fileTime)
    {
        Capture? capture = null;
        var running = false;
        lock (_gate)
        {
            if (_state == State.Running && !_ended)
            {
                running = true;
                capture = Detach();
                StopTimers();
            }
        }
        if (!running)
        {
            WaitForEnd();
            return;
        }
        Close(capture);

        Exception? failure = null;
        var endedMeanwhile = false;
        lock (_gate)
        {
            if (_state != State.Running || _ended)
            {
                endedMeanwhile = true;
            }
            else
            {
                failure = Finish(fileTime ?? FileTimeNow() ?? _lastFileTime ?? 0);
                _state = State.Stopped;
            }
        }
        if (endedMeanwhile)
        {
            WaitForEnd();
            return;
        }
        if (failure is not null) throw failure;
    }

    /// <summary>Ends the video for good, once: closes the capture and finishes the file at the last file time.</summary>
    private void End(ScreenRecorderEnd reason, Exception? error)
    {
        if (error is not null) SetLastError(error);
        Capture? capture;
        lock (_gate)
        {
            if (_state != State.Running || _ended) return;
            _ended = true;
            capture = Detach();
            StopTimers();
        }
        try
        {
            Close(capture);
            lock (_gate)
            {
                Finish(FileTimeNow() ?? _lastFileTime ?? 0);
                _state = State.Stopped;
            }
        }
        finally
        {
            _endFinished.TrySetResult(); // a Stop that found the video ending waits for this
        }
        try
        {
            Ended?.Invoke(reason);
        }
        catch (Exception e)
        {
            SetLastError(e); // a handler's error must not end the process (and the audio)
        }
    }

    // Capture callbacks and timers: never throw (an exception on a pool thread would end the process and the audio).

    /// <summary>A frame of <paramref name="capture"/> arrived (capture thread): counted, the first one sampled.</summary>
    private void OnFrameArrived(Capture capture, ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        var arrival = Now();
        try
        {
            lock (_statsGate)
            {
                capture.Log.Arrivals++;
                if (capture.Log.FirstArrival is not null) return;
                capture.Log.FirstArrival = arrival;
                capture.Log.FirstFrame = Sample(pixels, width, height, stride);
            }
        }
        catch (Exception e)
        {
            SetLastError(e);
        }
    }

    /// <summary>
    /// The stream of <paramref name="capture"/> ended on its own (thread pool): the video ends with it. A GStreamer
    /// error counts as a stopped stream too (a closed window or a gone monitor ends the PipeWire stream, with an error or
    /// not); its text is kept as LastError.
    /// </summary>
    private void OnStreamEnded(Capture capture, string? error)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_capture, capture)) return;
        }
        End(ScreenRecorderEnd.StreamStopped, error is null ? null : new IOException($"The screen capture stopped: {error}"));
    }

    /// <summary>
    /// Every half frame interval: writes the next part of a long-held picture (<see cref="WriteHeldPart"/>), then offers
    /// the capture's picture to the timeline at the current file time when there is one to write (a new frame, the first
    /// picture of a capture, or overlays that show or have just gone), and composes it only when the timeline takes it.
    /// </summary>
    private void OnTick()
    {
        if (!Monitor.TryEnter(_gate)) return; // busy writing: the next tick does it
        Exception? failure = null;
        try
        {
            if (_state != State.Running || _ended) return;
            var now = Now();
#if DEBUG
            CountTimerTick(now);
#endif
            var time = _fileTime(now);
            if (time is not { } t) return; // paused or stopping: nothing to write
            _lastFileTime = t;
            if (_paused || WriteHeldPart(t) || _capture is not { } capture) return;
#if DEBUG
            _captureTicks++;
            if (capture.Stream.Sequence != capture.Composed) _freshTicks++;
#endif
            if (!_hasBase || capture.Stream.Sequence != capture.Composed || _overlaysDrawn || OverlaysShow(capture, now))
            {
                Feed(capture, time, now);
            }
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
        if (failure is null) return;
        try
        {
            End(ScreenRecorderEnd.WriteFailed, failure);
        }
        catch (Exception e)
        {
            SetLastError(e);
        }
    }

    private void OnDiskCheck()
    {
        try
        {
            string folder;
            long minimum;
            lock (_gate)
            {
                if (_state != State.Running || _ended) return;
                folder = _folder;
                minimum = _minimumFreeBytes;
            }
            if (ScreenGeometry.IsLowDisk(FreeSpace(folder), minimum)) End(ScreenRecorderEnd.LowDisk, null);
        }
        catch (Exception e)
        {
            SetLastError(e);
        }
    }

    // Inside _gate

    /// <summary>
    /// Offers the capture's next picture to the timeline at <paramref name="time"/> (null: paused, nothing happens), or
    /// at one interval after the held picture (<see cref="FramePacing"/>): writes the held picture when due, and when the
    /// new one is taken composes it and reads it back as the held one.
    /// </summary>
    private void Feed(Capture capture, double? time, long now)
    {
        if (time is not { } t) return;
        if (_awaitingFirst)
        {
            _awaitingFirst = false;
            if (_anchor is { } anchor) t = anchor;
        }
        else if (_heldTime is { } held)
        {
            t = FramePacing.Offer(t, held, _timeline!.FrameInterval);
        }
#if DEBUG
        var fresh = capture.Stream.Sequence != capture.Composed;
        var (heldIsReal, writtenEnd) = (!_heldIsPlaceholder, _encoder!.WrittenEnd);
#endif
        var step = _timeline!.Frame(t);
        if (step.Write is { } sample) WriteHeld(sample);
#if DEBUG
        CountFeed(fresh, step, heldIsReal, writtenEnd);
#endif
        if (!step.Holds) return;
        _heldTime = t;
        Compose(capture, now);
        _compositor!.ReadPixels(_picture);
        _heldIsPlaceholder = false;
    }

    /// <summary>
    /// Composes the capture's newest frame; without a new one, the last picture again (with the overlays as they are
    /// now), or black at the stream's size before the stream's first frame.
    /// </summary>
    private void Compose(Capture capture, long now)
    {
        _composeTime = now;
        var composed = false;
        var read = capture.Stream.Read(capture.Composed, (pixels, width, height, stride) =>
        {
            if (Crop(capture, new ScreenGeometry.Size(width, height)) is not { } crop) return; // minimized: keep the last
            _crop = crop;
            _frameSize = new ScreenGeometry.Size(width, height);
            _compositor!.Compose(pixels, width, height, stride, crop);
            composed = true;
        });
        capture.Composed = read;
        if (composed)
        {
            _hasBase = true;
        }
        else if (_hasBase)
        {
            _compositor!.Recompose();
        }
        else
        {
            _crop = capture.SourceCrop;
            _frameSize = capture.Stream.Size;
            _compositor!.Compose(default, 0, 0, 0, default); // an empty crop draws black
            _hasBase = true;
        }
    }

    /// <summary>
    /// Writes the held picture again up to <see cref="HoldLag"/> before <paramref name="now"/> (a turn-on's request
    /// time, a first picture's anchor at most), at most <see cref="MaxHoldStep"/> of frames: the frames it is due by
    /// then, so a long hold is never one long write. Not a sample: the stats do not count it. True while the next sample
    /// would still write more than <see cref="MaxHoldStep"/>: the new picture waits.
    /// </summary>
    private bool WriteHeldPart(double now)
    {
        var encoder = _encoder!;
        var limit = now - HoldLag;
        var target = now; // where the next sample of the held picture ends
        if (_capture is null)
        {
            if (_turnOnLimit is { } on) limit = Math.Min(limit, on);
        }
        else if (_awaitingFirst && _anchor is { } anchor)
        {
            limit = Math.Min(limit, anchor);
            target = anchor;
        }
        var end = encoder.WrittenEnd;
        if (limit - end >= _timeline!.FrameInterval)
        {
            var to = Math.Min(limit, end + MaxHoldStep);
            encoder.WriteFrame(_heldIsPlaceholder ? _placeholder : _picture, _compositor!.Size.Width * 4, end, to - end);
        }
        return target - encoder.WrittenEnd > MaxHoldStep;
    }

    private void WriteHeld(VideoTimeline.Sample sample)
    {
        var size = _compositor!.Size;
        _encoder!.WriteFrame(_heldIsPlaceholder ? _placeholder : _picture, size.Width * 4, sample.Time, sample.Duration);
        lock (_statsGate)
        {
            if (_heldIsPlaceholder) _placeholdersWritten++;
            else _framesWritten++;
        }
    }

    /// <summary>
    /// Pads the held picture to <paramref name="time"/>, finalizes the file and releases the compositor and encoder.
    /// Returns the first error (also kept as LastError), null when the file is complete.
    /// </summary>
    private Exception? Finish(double time)
    {
        Exception? failure = null;
        try
        {
            if (_timeline?.Stop(time) is { } sample) WriteHeld(sample);
        }
        catch (Exception e)
        {
            failure = e;
        }
#if DEBUG
        LogTiming();
#endif
        try
        {
            _encoder?.Finish();
        }
        catch (Exception e)
        {
            failure ??= e;
        }
        try
        {
            _compositor?.Dispose();
            _encoder?.Dispose();
        }
        catch (Exception e)
        {
            failure ??= e;
        }
        _compositor = null;
        _encoder = null;
        ReleaseClicks();
        if (failure is not null) SetLastError(failure);
        return failure;
    }

    /// <summary>
    /// Makes <paramref name="capture"/> the current one: its first picture waits for the request's anchor, the pill
    /// leaves what it records (<see cref="PillArea"/>), and the click watcher follows.
    /// </summary>
    private void Attach(Capture capture)
    {
        _capture = capture;
        _awaitingFirst = true;
        _heldTime = null;
        _hasBase = false;
        _overlaysDrawn = false;
        _capturing = true;
        lock (_statsGate) _sessions.Add(capture.Log);
        if (PillArea(capture) is { } recorded)
        {
            PillVisibility.SetCapturedArea(recorded);
            capture.HidesPill = true;
        }
        SyncClicks();
        // Ended between its open and now: its end callback found it not attached yet.
        if (capture.Stream.EndedOnItsOwn) _ = Task.Run(() => OnStreamEnded(capture, null));
    }

    /// <summary>
    /// The part of the screen a monitor stream records, in X pixels (root coordinates): the whole monitor of a display
    /// capture, the area of an area capture (<see cref="ScreenSource.Region"/> on its monitor, clipped to it); null for a
    /// window capture (the stream has that window alone), when the monitor is not known, or the area is off it.
    /// </summary>
    private static RectInt32? PillArea(Capture capture)
    {
        if (capture.Monitor is not { } monitor) return null;
        var bounds = monitor.Bounds;
        switch (capture.Source.Kind)
        {
            case ScreenSourceKind.Display:
                return bounds;
            case ScreenSourceKind.Area:
                return ScreenGeometry.AreaPixels(capture.Source.Region, new ScreenGeometry.Size(bounds.Width, bounds.Height))
                    is { } area ? new RectInt32(bounds.X + area.X, bounds.Y + area.Y, area.Width, area.Height) : null;
            default:
                return null;
        }
    }

    /// <summary>Takes the capture out, so its callbacks do nothing; the caller closes it outside the lock.</summary>
    private Capture? Detach()
    {
        var capture = _capture;
        _capture = null;
        _heldTime = null;
        _hasBase = false;
        _overlaysDrawn = false;
        _capturing = false;
        if (capture is { HidesPill: true }) PillVisibility.SetCapturedArea(null);
        SyncClicks();
        return capture;
    }

    /// <summary>
    /// Once the video ended on its own (<see cref="End"/>, not serialized with the operations, may still be writing),
    /// waits until its file is finished; returns at once otherwise (not started, or stopped).
    /// </summary>
    private void WaitForEnd()
    {
        bool ended;
        lock (_gate) ended = _ended;
        if (ended) _endFinished.Task.Wait();
    }

    private void StopTimers()
    {
        _frameTimer?.Dispose();
        _diskTimer?.Dispose();
        _frameTimer = null;
        _diskTimer = null;
    }

    private double? FileTimeNow() => _fileTime(Now());

#if DEBUG
    private void CountTimerTick(long now)
    {
        if (_timerTicks++ == 0) _firstTimerTick = now;
        else _maxTimerGap = Math.Max(_maxTimerGap, now - _lastTimerTick);
        _lastTimerTick = now;
    }

    /// <summary>
    /// A feed's outcome: a new source frame the spacing rule dropped, and the frames a real picture's sample repeated
    /// (written beyond its first frame): a repeat when the sample is shorter than three intervals (a picture taken late,
    /// FramePacing's catch-up included), else a longer one (a static screen or a gap in the source; a long hold's frames
    /// written by <see cref="WriteHeldPart"/> not counted).
    /// </summary>
    private void CountFeed(bool fresh, VideoTimeline.Step step, bool heldIsReal, double writtenEnd)
    {
        if (fresh && !step.Holds) _spacingDrops++;
        if (step.Write is not { } sample || !heldIsReal) return;
        var extra = (long)Math.Round((_encoder!.WrittenEnd - writtenEnd) * _fps) - 1;
        if (extra <= 0) return;
        if (sample.Duration < 3 * _timeline!.FrameInterval)
        {
            _repeatedFrames += extra;
        }
        else
        {
            _longSamples++;
            _longSampleFrames += extra;
        }
    }

    /// <summary>One line on the app's Debug log (as the source picker's probe line): how the frames were timed.</summary>
    private void LogTiming()
    {
        if (_encoder is not { } encoder) return;
        int samples, arrived;
        lock (_statsGate)
        {
            samples = _framesWritten;
            arrived = _sessions.Sum(session => session.Arrivals);
        }
        var meanGap = _timerTicks > 1 ? (_lastTimerTick - _firstTimerTick) / (double)(_timerTicks - 1) : 0;
        var perMs = (double)TimeSpan.TicksPerMillisecond;
        Debug.WriteLine(
            $"EchoDiar: screen video timing: {_timerTicks} timer ticks ({meanGap / perMs:0.000} ms apart on average, " +
            $"{_maxTimerGap / perMs:0.0} ms at most); {_captureTicks} capture ticks: {_freshTicks} with a new source " +
            $"frame, {_captureTicks - _freshTicks} without; {_spacingDrops} new frames dropped by the spacing rule; " +
            $"{samples} real samples; {Math.Round(encoder.WrittenEnd * _fps)} frames written, {_repeatedFrames} " +
            $"repeated; {_longSamples} samples of three frames or more ({_longSampleFrames} more frames); {arrived} " +
            "source frames arrived");
    }
#endif

    // Capture open and close (outside _gate)

    /// <summary>
    /// A ScreenCast capture of <paramref name="source"/>, open; its size checked (an area must lie on its monitor).
    /// Cancelled by <see cref="StopAsync"/>. Throws when it can't be opened (closed again).
    /// </summary>
    private async Task<Capture> OpenCaptureAsync(ScreenSource source, int fps, bool showsCursor)
    {
        using var opening = new CancellationTokenSource();
        lock (_gate) _opening = opening;
        var capture = new Capture(source, new SessionLog(source.Kind));
        capture.Stream = new ScreenCastStream(
            (pixels, width, height, stride) => OnFrameArrived(capture, pixels, width, height, stride),
            error => OnStreamEnded(capture, error));
        try
        {
            capture.Log.Started = Now();
            await capture.Stream.OpenAsync(source.Kind, fps, showsCursor, opening.Token).ConfigureAwait(false);
            capture.Monitor = source.Kind == ScreenSourceKind.Window ? null : CapturedMonitor(source, capture.Stream);
            var size = capture.Stream.Size;
            var crop = Crop(capture, size);
            if (crop is not { } area)
            {
                throw new ArgumentException(source.Kind == ScreenSourceKind.Area
                    ? $"The area {source.Region} is not on the monitor ({size.Width}x{size.Height})"
                    : $"The {source.Kind} source has no size ({size.Width}x{size.Height})");
            }
            capture.SourceCrop = area;
            return capture;
        }
        catch
        {
            Close(capture);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_opening, opening)) _opening = null;
            }
        }
    }

    // Teardown is best effort: a failure is kept as LastError and never stops the file from being finished.

    private void Close(Capture? capture) => capture?.Stream.Close(SetLastError);

    // Overlays (inside _gate unless said)

    /// <summary>
    /// The camera bubble is drawn (camera on, bubble placed, <see cref="DrawsBubble"/>) or a ring of a click is still
    /// fading at <paramref name="now"/>.
    /// </summary>
    private bool OverlaysShow(Capture capture, long now)
    {
        Func<CameraBubblePlacement?>? placement;
        lock (_overlayGate)
        {
            foreach (var click in _clicks)
            {
                if (now - click.Time < RingTicks) return true;
            }
            placement = _placement;
        }
        return DrawsBubble(capture) && Placement(placement) is not null;
    }

    /// <summary>
    /// The video draws the camera bubble for a window capture only: a monitor stream (a display, or an area cropped from
    /// it) already shows the bubble window where it is (spike 1.3: no window can be left out of a ScreenCast stream),
    /// while a window stream has that window alone.
    /// </summary>
    private static bool DrawsBubble(Capture capture) => capture.Source.Kind == ScreenSourceKind.Window;

    /// <summary>
    /// <see cref="FrameCompositor.Overlay"/>: the camera bubble and the click rings on the picture being composed,
    /// mapped from X pixels into the output through the region the capture shows and its aspect fit, clipped to it. Its
    /// failures are kept as LastError and never stop the picture.
    /// </summary>
    private void DrawOverlays(ScreenGeometry.Size size)
    {
        _overlaysDrawn = false;
        if (_capture is not { } capture || _compositor is not { } compositor) return;
        CameraSource? camera;
        Func<CameraBubblePlacement?>? placement;
        int cameraGeneration;
        List<(int X, int Y, long Time)>? rings = null;
        lock (_overlayGate)
        {
            (camera, placement, cameraGeneration) = (_camera, _placement, _cameraGeneration);
            foreach (var click in _clicks)
            {
                var age = _composeTime - click.Time;
                if (age >= 0 && age < RingTicks) (rings ??= []).Add(click);
            }
        }
        var bubble = DrawsBubble(capture) ? Placement(placement) : null;
        if (bubble is null && rings is null) return;
        _overlaysDrawn = true;
        if (Region(capture) is not { } region || region.Width <= 0 || region.Height <= 0) return;
        if (_crop.Width <= 0 || _crop.Height <= 0) return;

        var fit = ScreenGeometry.AspectFit(new ScreenGeometry.Size(_crop.Width, _crop.Height), size);
        double scaleX = fit.Width / (double)region.Width, scaleY = fit.Height / (double)region.Height;
        compositor.PushClip(fit);
        try
        {
            if (bubble is { } place)
            {
                try
                {
                    if (cameraGeneration != _cameraSeen)
                    {
                        _cameraSeen = cameraGeneration;
                        _cameraNumber = 0; // another camera, or on again: the placeholder until its next frame
                    }
                    if (camera?.CopyLatest(ref _cameraPixels, _cameraNumber) is { } frame)
                    {
                        compositor.SetCameraFrame(_cameraPixels, frame.Width, frame.Height, frame.Stride);
                        _cameraNumber = frame.Number;
                    }
                    var bounds = place.Bounds;
                    compositor.DrawBubble(new ScreenGeometry.Rect(
                        fit.X + (int)Math.Round((bounds.X - region.X) * scaleX),
                        fit.Y + (int)Math.Round((bounds.Y - region.Y) * scaleY),
                        (int)Math.Round(bounds.Width * scaleX), (int)Math.Round(bounds.Height * scaleY)), _cameraNumber != 0);
                }
                catch (Exception e)
                {
                    SetLastError(e); // no bubble in this picture
                }
            }
            if (rings is not null)
            {
                // Output-relative: the same size in every source and output (about 10 to 25 px at 840 px high).
                float small = size.Height * 0.012f, large = size.Height * 0.03f, stroke = Math.Max(2, size.Height * 0.004f);
                foreach (var ring in rings)
                {
                    var progress = (float)((_composeTime - ring.Time) / (double)RingTicks);
                    var grown = 1 - (1 - progress) * (1 - progress); // ease out
                    compositor.DrawRing((float)(fit.X + (ring.X - region.X) * scaleX), (float)(fit.Y + (ring.Y - region.Y) * scaleY),
                        small + (large - small) * grown, stroke, 1 - progress);
                }
            }
        }
        finally
        {
            compositor.PopClip();
        }
    }

    /// <summary>The bubble's place, null when off or hidden (or the callback failed: kept as LastError).</summary>
    private CameraBubblePlacement? Placement(Func<CameraBubblePlacement?>? placement)
    {
        if (placement is null) return null;
        try
        {
            return placement();
        }
        catch (Exception e)
        {
            SetLastError(e);
            return null;
        }
    }

    /// <summary>
    /// The X-pixel rectangle the current picture shows: the monitor, the area on it (the crop mapped back from frame
    /// pixels), or the window's frame now (an X window only). Null when it is not known.
    /// </summary>
    private ScreenGeometry.Rect? Region(Capture capture)
    {
        if (capture.Source.Kind == ScreenSourceKind.Window)
        {
            return X11Displays.WindowFrame(capture.Source.Handle) is { } frame
                ? new ScreenGeometry.Rect(frame.X, frame.Y, frame.Width, frame.Height)
                : null;
        }
        if (capture.Monitor is not { } monitor) return null;
        var bounds = monitor.Bounds;
        if (capture.Source.Kind == ScreenSourceKind.Display || _frameSize.Width <= 0 || _frameSize.Height <= 0)
        {
            return new ScreenGeometry.Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }
        double scaleX = bounds.Width / (double)_frameSize.Width, scaleY = bounds.Height / (double)_frameSize.Height;
        return new ScreenGeometry.Rect(
            bounds.X + (int)Math.Round(_crop.X * scaleX), bounds.Y + (int)Math.Round(_crop.Y * scaleY),
            (int)Math.Round(_crop.Width * scaleX), (int)Math.Round(_crop.Height * scaleY));
    }

    // Clicks (any thread)

    /// <summary><see cref="ClickWatcher.Clicked"/>, on the watcher's thread: a ring from <paramref name="time"/>.</summary>
    private void OnClicked(int x, int y, ClickButton button, long time)
    {
        _ = button; // every button has the same ring
        if (!_capturing || _paused) return;
        lock (_overlayGate)
        {
            _clicks.RemoveAll(click => time - click.Time >= RingTicks);
            if (_clicks.Count >= MaxClicks) _clicks.RemoveAt(0);
            _clicks.Add((x, y, time));
        }
    }

    /// <summary>
    /// Registers the click watcher while the screen is captured, not paused, with rings on; else unregisters it when
    /// this recorder registered it last. Its Start and Stop never block nor throw.
    /// </summary>
    private void SyncClicks()
    {
        if (_clickWatcher is not { } watcher) return;
        lock (ClicksGate)
        {
            if (_showsClicks && _capturing && !_paused)
            {
                _clicksOwner = this;
                watcher.Start();
            }
            else if (ReferenceEquals(_clicksOwner, this))
            {
                _clicksOwner = null;
                watcher.Stop();
            }
        }
    }

    /// <summary>The video is over: no more rings, the watcher unregistered (when this recorder owns it).</summary>
    private void ReleaseClicks()
    {
        _showsClicks = false;
        SyncClicks();
        if (_clickWatcher is { } watcher) watcher.Clicked -= OnClicked;
        lock (_overlayGate) _clicks.Clear();
    }

    // Helpers

    private async Task Serialized(Func<Task> operation)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(operation).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    private void SetLastError(Exception e)
    {
        lock (_statsGate) _lastError = $"{e.GetType().Name}: {e.Message}";
    }

    /// <summary>
    /// The monitor a monitor stream shows: the one at the portal's <c>position</c> (logical coordinates, X pixels =
    /// logical × <see cref="X11Displays.Scale"/>, spike 1.3), else the source's monitor handle, else the primary one.
    /// </summary>
    private static X11Display? CapturedMonitor(ScreenSource source, ScreenCastStream stream)
    {
        if (stream.Position is { } position)
        {
            var scale = X11Displays.Scale();
            int x = (int)Math.Round(position.X * scale), y = (int)Math.Round(position.Y * scale);
            var match = X11Displays.All().FirstOrDefault(display =>
                Math.Abs(display.Bounds.X - x) <= 2 && Math.Abs(display.Bounds.Y - y) <= 2);
            if (match is not null) return match;
        }
        return GraphicsCapture.Monitor(source.Handle) ?? X11Displays.Primary();
    }

    /// <summary>
    /// The part of a frame of <paramref name="frame"/> size to record: the whole frame, or the area (X pixels of the
    /// monitor) scaled to the frame's pixels; null when too small (a minimized window, an area off the monitor).
    /// </summary>
    private static ScreenGeometry.Rect? Crop(Capture capture, ScreenGeometry.Size frame)
    {
        if (capture.Source.Kind != ScreenSourceKind.Area)
        {
            return frame.Width >= 2 && frame.Height >= 2 ? new ScreenGeometry.Rect(0, 0, frame.Width, frame.Height) : null;
        }
        var area = capture.Source.Region;
        if (capture.Monitor is { Bounds: { Width: > 0, Height: > 0 } bounds })
        {
            // The frame may be in other pixels than X's (HiDPI): the same part of the monitor.
            double scaleX = frame.Width / (double)bounds.Width, scaleY = frame.Height / (double)bounds.Height;
            int left = (int)Math.Round(area.X * scaleX), top = (int)Math.Round(area.Y * scaleY);
            area = new ScreenGeometry.Rect(left, top,
                (int)Math.Round((area.X + area.Width) * scaleX) - left, (int)Math.Round((area.Y + area.Height) * scaleY) - top);
        }
        return ScreenGeometry.AreaPixels(area, frame);
    }

    /// <summary>
    /// Sparse statistics of a raw BGRx frame (<see cref="ScreenFrameSample"/>): every 16th pixel of every 16th row.
    /// </summary>
    private static ScreenFrameSample Sample(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        long red = 0, green = 0, blue = 0;
        int minAlpha = 255, maxAlpha = 0, samples = 0, colored = 0;
        for (var y = 0; y < height; y += 16)
        {
            var row = pixels.Slice(y * stride);
            for (var x = 0; x < width; x += 16)
            {
                byte b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2], a = row[x * 4 + 3];
                red += r;
                green += g;
                blue += b;
                minAlpha = Math.Min(minAlpha, a);
                maxAlpha = Math.Max(maxAlpha, a);
                if ((r | g | b) != 0) colored++;
                samples++;
            }
        }
        if (samples == 0) return new ScreenFrameSample(0, 0, 0, 0, 0, 0, true);
        return new ScreenFrameSample(red / (double)samples, green / (double)samples, blue / (double)samples,
            minAlpha, maxAlpha, samples, colored * 100 <= samples);
    }

    /// <summary>Stopwatch now in 100 ns units, the clock of the engine (<c>RecordingEngine.FileTime</c>).</summary>
    private static long Now() => Stopwatch.GetElapsedTime(0).Ticks;

    /// <summary>The Stopwatch time the process started (now, if its start time cannot be read).</summary>
    private static long ProcessStartTicks()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Now() - (DateTime.Now - process.StartTime).Ticks;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return Now();
        }
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>What a capture session did, for <see cref="ScreenCaptureSession"/>; changed under _statsGate.</summary>
    private sealed class SessionLog(ScreenSourceKind kind)
    {
        public long Started { get; set; } // Stopwatch ticks
        public int Arrivals { get; set; }
        public long? FirstArrival { get; set; } // Stopwatch ticks
        public ScreenFrameSample? FirstFrame { get; set; }

        public ScreenCaptureSession ToRecord() => new(kind,
            (Started - ProcessStart) / (double)TimeSpan.TicksPerMillisecond,
            Arrivals,
            FirstArrival is { } first ? (first - Started) / (double)TimeSpan.TicksPerMillisecond : null,
            FirstFrame, null, false);
    }

    /// <summary>One capture: its source, its ScreenCast stream, the monitor it shows and its log.</summary>
    private sealed class Capture(ScreenSource source, SessionLog log)
    {
        public ScreenSource Source { get; } = source;

        public SessionLog Log { get; } = log;

        public ScreenCastStream Stream { get; set; } = null!;

        /// <summary>The X11 monitor of a monitor or area capture; null for a window, or when none is known.</summary>
        public X11Display? Monitor { get; set; }

        /// <summary>The crop of a frame of the stream's size: the source size the output is made for.</summary>
        public ScreenGeometry.Rect SourceCrop { get; set; }

        public ScreenGeometry.Size SourceSize => new(SourceCrop.Width, SourceCrop.Height);

        /// <summary>The stream's <see cref="ScreenCastStream.Sequence"/> composed last; under the recorder's lock.</summary>
        public long Composed { get; set; }

        /// <summary>It set <see cref="PillVisibility.SetCapturedArea"/>, cleared when it is taken out.</summary>
        public bool HidesPill { get; set; }
    }
}
