using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using EchoDiar.Platform.Interop;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

// Linux twin of windows/src/EchoDiar.Platform/Screen/CameraSource.cs: the Camera portal and an in-process GStreamer
// pipeline instead of MediaCapture, V4L2 (v4l2src) as the fallback (spikes/decisions.md 1.5). Frame handling (mirror,
// blur, the DEBUG fake camera) is the Windows file's, copied unchanged.
namespace EchoDiar.Platform.Screen;

/// <summary>How <see cref="CameraSource.StartAsync"/> ended.</summary>
public enum CameraOpenStatus
{
    /// <summary>Frames are coming (or will in a moment).</summary>
    Started,

    /// <summary>No video capture device (a Release build; a DEBUG build uses the fake camera instead).</summary>
    NoCamera,

    /// <summary>Camera access is off for EchoDiar (the Camera portal said no) and no V4L2 camera could be opened.</summary>
    AccessDenied,

    /// <summary>The camera could not be opened or started; <see cref="CameraOpenResult.Message"/> says why.</summary>
    Failed,
}

/// <param name="Message">Why it failed (<see cref="CameraOpenStatus.Failed"/>), for the log; null otherwise.</param>
/// <param name="IsFake">The DEBUG fake camera delivers the frames. Always false in a Release build.</param>
public readonly record struct CameraOpenResult(CameraOpenStatus Status, string? Message = null, bool IsFake = false);

/// <summary>What <see cref="CameraSource.CopyLatest"/> copied.</summary>
/// <param name="Stride">Bytes between rows in the copy: always <c>Width * 4</c>.</param>
/// <param name="Number">The frame's sequence number: grows with every frame, across Start/Stop, never 0.</param>
public readonly record struct CameraFrameInfo(int Width, int Height, int Stride, long Number);

/// <summary>
/// The camera of the screen recording's camera bubble. Opened through the Camera portal (<c>AccessCamera</c>, then
/// <c>OpenPipeWireRemote</c>): the first <c>Video/Source</c> node the portal's PipeWire remote lists, read by
/// <c>pipewiresrc ! decodebin ! videoconvertscale ! BGRx appsink</c>. A portal refusal is final (AccessDenied). When the
/// portal is missing, reports no camera or its pipeline fails: the first <c>/dev/video*</c> capture node that opens, read by <c>v4l2src</c>.
/// <para>Frames are stored mirrored horizontally (a mirror, as the macOS bubble's preview) and opaque (alpha 255, so
/// premultiplied too), top-down, <c>width * 4</c> bytes a row, scaled down by a whole step to at most
/// <see cref="MaxWidth"/>. Only the latest frame is kept; <see cref="FrameAvailable"/> says a new one is there and
/// <see cref="CopyLatest"/> copies it into the caller's buffer. Nothing is written to disk.</para>
/// <para>"Blur background" (<see cref="SetBlur"/>, switchable while running): each frame is then delivered with
/// everything but the person (<see cref="PersonSegmenter"/>) blurred, at most <see cref="BlurMaxRate"/> a second. A
/// sharp frame is never delivered while it is on: the latest frame is dropped when it turns on, and when the segmenter
/// cannot be made or fails no frame comes at all and <see cref="BlurFailed"/> is raised (once per turn-on and open)
/// until blur is turned off.</para>
/// <para>DEBUG builds only: the fake camera (moving test frames, about 25 fps, same delivery path) is used when the
/// marker file <c>&lt;probes folder&gt;/fake-camera</c> exists when opening, or when there is no camera.</para>
/// <para>Thread-safe. Events are raised on background threads; handler exceptions are swallowed.</para>
/// </summary>
public sealed class CameraSource : IDisposable
{
    /// <summary>Frames wider than this are scaled down (enough for the bubble and its place in the video).</summary>
    public const int MaxWidth = 640;

    private const string CameraInterface = "org.freedesktop.portal.Camera";

    // The tail of every camera pipeline: any format the source gives (raw or MJPEG) to BGRx, the latest two frames kept.
    private const string PipelineTail =
        "decodebin ! videoconvertscale ! video/x-raw,format=BGRx ! appsink name=frames max-buffers=2 drop=true sync=false";

    // AccessCamera grants host apps at once (xdg-desktop-portal camera.c); a sandboxed one may wait for a dialog.
    private static readonly TimeSpan AccessWait = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(30);

    // How long an open waits for the pipeline's caps: a source with none by then (an untargeted pipewiresrc finds no
    // node and waits forever) counts as failed, so the next source is tried.
    private static readonly TimeSpan NegotiationWait = TimeSpan.FromSeconds(5);

#if DEBUG
    // The marker file, in the probes folder, that turns the fake camera on.
    private const string FakeCameraMarker = "fake-camera";

    private const int FakeWidth = 640;
    private const int FakeHeight = 480;
    private const int FakeIntervalMs = 40;

    private readonly string _probesFolder;
#endif

    private readonly Lock _lock = new();
    private Session? _session;
    private Task<CameraOpenResult>? _opening;
    private CancellationTokenSource? _openCancel;
    private int _generation;
    private bool _disposed;

    // The latest frame, under _lock.
    private byte[] _pixels = [];
    private int _width;
    private int _height;
    private long _number;

    // Blur, under _lock: on, failed since the last turn-on or open, and bumped by both (a blurred frame of an older
    // epoch is dropped).
    private bool _blur;
    private bool _blurFailed;
    private int _blurEpoch;

    // The blur stage, under _blurGate (one frame at a time; a frame that comes while another is blurred is dropped).
    private readonly Lock _blurGate = new();
    private readonly BlurStage _stage = new();
    private PersonSegmenter? _segmenter;

    /// <param name="probesFolder">
    /// The App's probes folder (<c>AppPaths.Probes</c>), where a DEBUG build looks for the <c>fake-camera</c> marker.
    /// </param>
    public CameraSource(string probesFolder)
    {
        ArgumentNullException.ThrowIfNull(probesFolder);
#if DEBUG
        _probesFolder = probesFolder;
#endif
    }

    /// <summary>A new frame can be copied with <see cref="CopyLatest"/>. Raised on a background thread.</summary>
    public event Action? FrameAvailable;

    /// <summary>
    /// The running camera stopped by itself (unplugged, taken by another app, the PipeWire remote gone): the source has
    /// already stopped. The argument is GStreamer's message, for the log. Raised on a background thread.
    /// </summary>
    public event Action<string>? Failed;

    /// <summary>
    /// "Blur background" is on, but the person cannot be found (no model, ONNX Runtime missing, the model failed): no
    /// frame is delivered until <see cref="SetBlur"/> turns blur off. Raised once per turn-on and per open, on a
    /// background thread; the argument is why, for the log.
    /// </summary>
    public event Action<string>? BlurFailed;

    /// <summary>Blurred frames are at most this many a second (macOS BlurRenderer.maxRate).</summary>
    public const double BlurMaxRate = 15;

    /// <summary>"Blur background" is on (<see cref="SetBlur"/>).</summary>
    public bool Blur
    {
        get { lock (_lock) return _blur; }
    }

    /// <summary>
    /// Turns "Blur background" on or off, before <see cref="StartAsync"/> or while running. Turning it on drops the
    /// latest (sharp) frame at once, so <see cref="CopyLatest"/> gives nothing until the first blurred one; turning it
    /// off brings the sharp frames back from the next one. Any thread; never throws.
    /// </summary>
    public void SetBlur(bool on)
    {
        lock (_lock)
        {
            if (on == _blur) return;
            _blur = on;
            _blurEpoch++;
            if (!on) return;
            _blurFailed = false;
            _width = 0;
            _height = 0;
        }
    }

    /// <summary>Whether a camera (or the fake one) is open.</summary>
    public bool IsRunning
    {
        get { lock (_lock) return _session is not null; }
    }

    /// <summary>
    /// Opens the camera and starts its frames. Started when already running; a call while opening shares that open.
    /// Never throws (but <see cref="ObjectDisposedException"/>): failures are in the result.
    /// </summary>
    public Task<CameraOpenResult> StartAsync()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is not null) return Task.FromResult(new CameraOpenResult(CameraOpenStatus.Started, IsFake: _session.IsFake));
            if (_opening is not null) return _opening;
            var generation = ++_generation;
            var cancel = _openCancel = new CancellationTokenSource();
            // Off the caller's thread; the lock keeps OpenAsync from clearing _opening before it is set.
            return _opening = Task.Run(() => OpenAsync(generation, cancel.Token));
        }
    }

    /// <summary>
    /// Stops the frames and releases the camera and the blur's model; an open in progress is dropped (a portal request
    /// it waits for is closed). Safe in any state; may wait for a frame being blurred.
    /// </summary>
    public void Stop()
    {
        Session? session;
        CancellationTokenSource? cancel;
        lock (_lock)
        {
            _generation++;
            _opening = null;
            cancel = _openCancel;
            _openCancel = null;
            session = _session;
            _session = null;
            _width = 0;
            _height = 0;
        }
        cancel?.Cancel();
        session?.Close(); // outside the lock: the pump may be in Store, which takes it
        // The model is loaded again by the next open with blur on (a model gone meanwhile fails then). Taken after the
        // blur of a frame still under way; later callbacks are stale and leave the gate at once.
        lock (_blurGate)
        {
            _segmenter?.Dispose();
            _segmenter = null;
        }
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        Stop();
    }

    /// <summary>
    /// Copies the latest frame into <paramref name="buffer"/> (replaced by a larger array when null or too small)
    /// when it is newer than <paramref name="newerThan"/> (a <see cref="CameraFrameInfo.Number"/>, 0 for any). Null
    /// when there is no such frame (none yet, or stopped).
    /// </summary>
    public CameraFrameInfo? CopyLatest(ref byte[]? buffer, long newerThan = 0)
    {
        lock (_lock)
        {
            if (_width == 0 || _number <= newerThan) return null;
            var length = _width * 4 * _height;
            if (buffer is null || buffer.Length < length) buffer = new byte[length];
            _pixels.AsSpan(0, length).CopyTo(buffer);
            return new CameraFrameInfo(_width, _height, _width * 4, _number);
        }
    }

    private async Task<CameraOpenResult> OpenAsync(int generation, CancellationToken cancellationToken)
    {
        try
        {
#if DEBUG
            if (File.Exists(Path.Combine(_probesFolder, FakeCameraMarker))) return Commit(generation, Session.Fake(this, generation));
#endif
            if (!GStreamer.Initialize()) return NoCamera(generation, "GStreamer is not installed");

            var (portal, denied, portalError) = await PortalCameraAsync(generation, cancellationToken).ConfigureAwait(false);
            if (portal is not null) return Commit(generation, portal);
            if (portalError is not null) Debug.WriteLine($"EchoDiar: camera: portal: {portalError}");
            // A refusal is the user's choice (the dialog, or the camera turned off in Privacy): never go around it.
            if (denied) return new CameraOpenResult(CameraOpenStatus.AccessDenied);

            var (v4l2, v4l2Error) = await OpenV4l2Async(generation, cancellationToken).ConfigureAwait(false);
            if (v4l2 is not null) return Commit(generation, v4l2);
            return v4l2Error is not null
                ? new CameraOpenResult(CameraOpenStatus.Failed, portalError is null ? v4l2Error : $"{portalError}; {v4l2Error}")
                : NoCamera(generation, portalError);
        }
        catch (OperationCanceledException)
        {
            return new CameraOpenResult(CameraOpenStatus.Failed, "Stopped while opening");
        }
        catch (Exception e)
        {
            return new CameraOpenResult(CameraOpenStatus.Failed, $"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            lock (_lock)
            {
                if (generation == _generation) _opening = null;
            }
        }
    }

    /// <summary>No camera to open: the fake one in a DEBUG build, else <see cref="CameraOpenStatus.NoCamera"/>.</summary>
    private CameraOpenResult NoCamera(int generation, string? why)
    {
        if (why is not null) Debug.WriteLine($"EchoDiar: camera: none ({why})");
#if DEBUG
        return Commit(generation, Session.Fake(this, generation));
#else
        return new CameraOpenResult(CameraOpenStatus.NoCamera);
#endif
    }

    /// <summary>
    /// The camera through the Camera portal: a started session, else whether the portal refused and why it gave none
    /// (no portal, no PipeWire plugin, no camera present, a failed pipeline). Throws only
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<(Session? Session, bool Denied, string? Error)> PortalCameraAsync(int generation,
        CancellationToken cancellationToken)
    {
        if (!GStreamer.HasElement("pipewiresrc")) return (null, false, "no pipewiresrc (gstreamer1.0-pipewire)");
        SafeFileHandle? remote;
        try
        {
            await Portal.WaitForRegistrationAsync(cancellationToken).ConfigureAwait(false);
            var connection = await DBus.SessionAsync().ConfigureAwait(false);
            // Asked first, so a machine without a camera never sees a portal request.
            if (!await IsCameraPresentAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                return (null, false, "the Camera portal reports no camera");
            }
            // No answer within AccessWait counts as no consent: the request is closed (its dialog goes) and V4L2 is
            // never tried while the question is open.
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            answer.CancelAfter(AccessWait);
            uint code;
            try
            {
                (code, _) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
                {
                    writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, CameraInterface, "AccessCamera", "a{sv}",
                        MessageFlags.None);
                    writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
                }, answer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, true, "AccessCamera got no answer");
            }
            if (code != Portal.ResponseSuccess) return (null, true, $"AccessCamera answered {code}");
            remote = await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, CameraInterface, "OpenPipeWireRemote",
                        "a{sv}", MessageFlags.None);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>());
                }), (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>())
                .WaitAsync(CallWait, cancellationToken).ConfigureAwait(false);
            if (remote is null) return (null, false, "the Camera portal gave no PipeWire remote");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (IsNotAllowed(e))
        {
            // Camera access turned off in GNOME's privacy settings (lockdown), or never granted.
            return (null, true, e.GetBaseException().Message);
        }
        catch (Exception e)
        {
            return (null, false, $"{e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}");
        }

        // A close-on-exec copy (ffmpeg must not inherit it), given both to the node listing and to pipewiresrc; the
        // session closes it after the pipeline is gone, as ScreenCastStream does.
        var fd = Native.fcntl((int)remote.DangerousGetHandle(), Native.DupCloseOnExec, 0);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            remote.Dispose();
            return (null, false, $"dup of the PipeWire remote failed ({errno})");
        }
        var target = FirstPipeWireCamera(fd);
        var source = target is null ? $"pipewiresrc fd={fd}" : $"pipewiresrc fd={fd} target-object={target}";
        try
        {
            return (await Session.OpenAsync(this, generation, source, remote, fd, cancellationToken).ConfigureAwait(false),
                false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            return (null, false, $"the PipeWire camera did not start: {e.Message}");
        }
    }

    private static Task<bool> IsCameraPresentAsync(DBusConnection connection, CancellationToken cancellationToken) =>
        connection.CallMethodAsync(
                DBus.Build(connection, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, "org.freedesktop.DBus.Properties", "Get", "ss",
                        MessageFlags.None);
                    w.WriteString(CameraInterface);
                    w.WriteString("IsCameraPresent");
                }),
                (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetBool(),
                null)
            .WaitAsync(CallWait, cancellationToken);

    private static bool IsNotAllowed(Exception e) =>
        e.GetBaseException() is DBusErrorReplyException { ErrorName: "org.freedesktop.portal.Error.NotAllowed" };

    /// <summary>
    /// The <c>object.serial</c> of the first <c>Video/Source</c> node the portal's remote <paramref name="fd"/> shows
    /// (the provider lists them by session priority); null when none can be listed, and pipewiresrc then takes the
    /// session manager's default.
    /// </summary>
    private static string? FirstPipeWireCamera(int fd)
    {
        var provider = Native.gst_device_provider_factory_get_by_name("pipewiredeviceprovider");
        if (provider == 0) return null;
        var devices = (nint)0;
        try
        {
            Native.gst_util_set_object_arg(provider, "fd", fd.ToString(CultureInfo.InvariantCulture));
            devices = Native.gst_device_provider_get_devices(provider);
            string? serial = null;
            for (var item = devices; item != 0; item = Native.Next(item))
            {
                var device = Native.Data(item);
                if (serial is null && Native.TakeString(Native.gst_device_get_device_class(device)) == "Video/Source")
                {
                    serial = Native.Serial(device);
                }
                Native.gst_object_unref(device);
            }
            return serial;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
        finally
        {
            if (devices != 0) Native.g_list_free(devices);
            Native.gst_object_unref(provider);
        }
    }

    /// <summary>
    /// The first V4L2 capture node (<c>/dev/videoN</c> whose sysfs <c>index</c> is 0: a UVC camera's metadata node is
    /// 1) whose pipeline starts; else no session, with the last start error (null when there was no device). Throws
    /// only <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<(Session? Session, string? Error)> OpenV4l2Async(int generation, CancellationToken cancellationToken)
    {
        if (!GStreamer.HasElement("v4l2src")) return (null, null);
        string? error = null;
        foreach (var device in V4l2CaptureDevices())
        {
            try
            {
                return (await Session.OpenAsync(this, generation, $"v4l2src device={device}", null, -1, cancellationToken)
                    .ConfigureAwait(false), null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                error = $"{device} did not start: {e.Message}";
            }
        }
        return (null, error);
    }

    /// <summary><c>/dev/videoN</c> capture nodes, by N.</summary>
    private static IEnumerable<string> V4l2CaptureDevices()
    {
        const string Sysfs = "/sys/class/video4linux";
        if (!Directory.Exists(Sysfs)) return [];
        var found = new List<(int Number, string Path)>();
        foreach (var node in Directory.EnumerateDirectories(Sysfs, "video*"))
        {
            var name = Path.GetFileName(node);
            if (!int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
            try
            {
                if (File.ReadAllText(Path.Combine(node, "index")).Trim() != "0") continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var path = "/dev/" + name;
            if (File.Exists(path)) found.Add((number, path));
        }
        return found.OrderBy(f => f.Number).Select(f => f.Path);
    }

    /// <summary>Keeps <paramref name="session"/> as the running one, or closes it when a Stop came meanwhile.</summary>
    private CameraOpenResult Commit(int generation, Session session)
    {
        lock (_lock)
        {
            if (generation == _generation && !_disposed)
            {
                _session = session;
                // Every open tries the blur again (and says once more when it fails).
                _blurFailed = false;
                _blurEpoch++;
                session.Begin();
                return new CameraOpenResult(CameraOpenStatus.Started, IsFake: session.IsFake);
            }
        }
        session.Close();
        return new CameraOpenResult(CameraOpenStatus.Failed, "Stopped while opening");
    }

    /// <summary>
    /// Keeps a BGRA frame (rows <paramref name="stride"/> bytes apart) as the latest one, mirrored, opaque and scaled
    /// down by a whole step to at most <see cref="MaxWidth"/>, its background blurred while <see cref="Blur"/> is on;
    /// dropped when <paramref name="generation"/> is stale.
    /// </summary>
    private unsafe void Store(byte* source, int width, int height, int stride, int generation)
    {
        if (width <= 0 || height <= 0) return;
        var step = (width + MaxWidth - 1) / MaxWidth;
        var outWidth = width / step;
        var outHeight = height / step;
        if (outWidth == 0 || outHeight == 0) return;
        var length = outWidth * 4 * outHeight;
        bool blur;
        lock (_lock)
        {
            if (generation != _generation || _session is null) return;
            blur = _blur;
            if (!blur)
            {
                if (_pixels.Length < length) _pixels = new byte[length];
                fixed (byte* destination = _pixels) Mirror(source, stride, step, outWidth, outHeight, destination);
                _width = outWidth;
                _height = outHeight;
                _number++;
            }
            else if (_blurFailed)
            {
                return;
            }
        }
        // Blur on (checked again before keeping the result): outside _lock, which CopyLatest waits for.
        if (blur && !StoreBlurred(source, stride, step, outWidth, outHeight, generation)) return;
        try
        {
            FrameAvailable?.Invoke();
        }
        catch (Exception)
        {
            // A consumer's failure never reaches the camera's thread.
        }
    }

    /// <summary>The frame mirrored, opaque and scaled down by <paramref name="step"/> into <paramref name="destination"/>.</summary>
    private static unsafe void Mirror(byte* source, int stride, int step, int outWidth, int outHeight, byte* destination)
    {
        for (var y = 0; y < outHeight; y++)
        {
            var from = (uint*)(source + (long)y * step * stride);
            var to = (uint*)destination + y * outWidth;
            for (var x = 0; x < outWidth; x++) to[x] = from[(outWidth - 1 - x) * step] | 0xFF000000;
        }
    }

    /// <summary>
    /// The blur stage (camera thread): the mirrored frame with its background blurred becomes the latest one, unless
    /// blur was turned off, the open changed or the source stopped meanwhile. A frame is skipped while another is
    /// blurred or within the <see cref="BlurMaxRate"/> interval. A segmenter that cannot be made or fails turns the
    /// frames off (<see cref="Fail"/>). True when a frame was kept.
    /// </summary>
    private unsafe bool StoreBlurred(byte* source, int stride, int step, int outWidth, int outHeight, int generation)
    {
        int epoch;
        lock (_lock)
        {
            if (generation != _generation || _session is null || !_blur || _blurFailed) return false;
            epoch = _blurEpoch;
        }
        if (!_blurGate.TryEnter()) return false;
        try
        {
            // Checked again inside the gate: a Stop (which bumps the generation, then releases the segmenter under
            // this gate) since the check above must not see a segmenter made again.
            lock (_lock)
            {
                if (generation != _generation || _session is null || _disposed) return false;
            }
            if (!_stage.Due(epoch)) return false;
            var raw = _stage.Frame(outWidth, outHeight);
            fixed (byte* destination = raw) Mirror(source, stride, step, outWidth, outHeight, destination);
            if (_segmenter is null)
            {
                if (!PersonSegmenter.TryCreate(out var made, out var error))
                {
                    Fail(epoch, $"the person segmenter could not be made: {error}");
                    return false;
                }
                _segmenter = made;
            }
            try
            {
                _stage.Process(_segmenter, epoch);
            }
            catch (Exception e)
            {
                // Made again at the next try (turn-on or open).
                _segmenter.Dispose();
                _segmenter = null;
                Fail(epoch, $"the person segmenter failed: {e.GetType().Name}: {e.Message}");
                return false;
            }
            lock (_lock)
            {
                if (generation != _generation || _session is null || !_blur || epoch != _blurEpoch) return false;
                var length = outWidth * 4 * outHeight;
                if (_pixels.Length < length) _pixels = new byte[length];
                _stage.Output.AsSpan(0, length).CopyTo(_pixels);
                _width = outWidth;
                _height = outHeight;
                _number++;
            }
            return true;
        }
        catch (Exception)
        {
            return false; // never thrown into the camera's callback
        }
        finally
        {
            _blurGate.Exit();
        }
    }

    /// <summary>Blur of <paramref name="epoch"/> cannot work: no frame from now on, and <see cref="BlurFailed"/> once.</summary>
    private void Fail(int epoch, string message)
    {
        lock (_lock)
        {
            if (epoch != _blurEpoch || !_blur || _blurFailed) return;
            _blurFailed = true;
            _width = 0;
            _height = 0;
        }
        try
        {
            BlurFailed?.Invoke(message);
        }
        catch (Exception)
        {
            // A consumer's failure never reaches the camera's thread.
        }
    }

    private void OnCaptureFailed(int generation, string message)
    {
        // Released off the pump thread, which closing the session joins.
        _ = Task.Run(() =>
        {
            Session? session;
            lock (_lock)
            {
                if (generation != _generation || _session is null) return;
                _generation++;
                session = _session;
                _session = null;
                _width = 0;
                _height = 0;
            }
            session.Close();
            try
            {
                Failed?.Invoke(message);
            }
            catch (Exception)
            {
                // A consumer's failure never reaches the camera's thread.
            }
        });
    }

#if DEBUG
    /// <summary>
    /// One fake frame (DEBUG): a gradient whose red follows the time, a white disc that bounces across it and, along
    /// the bottom, the frame number as 16 bits (white squares are ones). It goes through <see cref="Store"/>, so it
    /// is mirrored as a camera frame.
    /// </summary>
    private unsafe void FakeTick(Session session, int generation)
    {
        if (Interlocked.Exchange(ref session.FakeBusy, 1) == 1) return; // the previous tick still runs
        try
        {
            var tick = ++session.FakeTicks;
            var pixels = session.FakePixels ??= new uint[FakeWidth * FakeHeight];
            var red = (uint)(tick * 4 % 256);
            var t = tick * FakeIntervalMs / 1000.0;
            var cx = FakeWidth / 2 + (FakeWidth / 2 - 80) * Math.Sin(t * 1.3);
            var cy = FakeHeight / 2 + (FakeHeight / 2 - 100) * Math.Cos(t * 0.9);
            const int radius = 60;
            const int bit = 24;
            for (var y = 0; y < FakeHeight; y++)
            {
                var green = (uint)(y * 255 / FakeHeight);
                for (var x = 0; x < FakeWidth; x++)
                {
                    var blue = (uint)(x * 255 / FakeWidth);
                    double dx = x - cx, dy = y - cy;
                    var color = dx * dx + dy * dy <= radius * radius
                        ? 0xFFFFFFFFu
                        : 0xFF000000u | red << 16 | green << 8 | blue;
                    if (y >= FakeHeight - bit - 8 && y < FakeHeight - 8 && x >= 8 && x < 8 + 16 * bit)
                    {
                        var index = (x - 8) / bit;
                        color = ((tick >> (15 - index)) & 1) == 1 ? 0xFFFFFFFFu : 0xFF000000u;
                    }
                    pixels[y * FakeWidth + x] = color;
                }
            }
            fixed (uint* data = pixels) Store((byte*)data, FakeWidth, FakeHeight, FakeWidth * 4, generation);
        }
        catch (Exception)
        {
            // Never thrown into the timer.
        }
        finally
        {
            Volatile.Write(ref session.FakeBusy, 0);
        }
    }
#endif

    /// <summary>
    /// The blur stage's buffers and steps, used under <c>_blurGate</c> only: the mirrored frame (<see cref="Frame"/>),
    /// the person mask (made every <see cref="SegmentEvery"/> frames, the last one reused between), the background
    /// (a quarter-size copy box-blurred three times each way, about macOS's Gaussian sigma of 20 px at 640 wide) and
    /// the result (<see cref="Output"/>): the sharp frame where the mask is high over the background scaled back up.
    /// Buffers grow with the frame size and are kept; nothing is allocated per frame.
    /// </summary>
    private sealed class BlurStage
    {
        /// <summary>The person is found again every this many blurred frames (mask lag against CPU).</summary>
        private const int SegmentEvery = 2;

        /// <summary>The box radius on the small copy; three passes give a sigma of about 5.5 small pixels.</summary>
        private const int Radius = 5;

        private byte[] _raw = [];
        private byte[] _mask = [];
        private byte[] _small = [];
        private byte[] _scratch = [];
        private int[] _x0 = [];
        private int[] _x1 = [];
        private float[] _fx = [];
        private int _width;
        private int _height;
        private int _maskWidth;
        private int _maskHeight;
        private int _maskEpoch = -1;
        private int _frames;
        private int _epoch = -1;
        private long _last;

        /// <summary>The last blurred frame, BGRA, <c>width * 4</c> bytes a row.</summary>
        public byte[] Output { get; private set; } = [];

        /// <summary>
        /// A frame of <paramref name="epoch"/> may be blurred now: the first of an epoch always, else once the
        /// <see cref="BlurMaxRate"/> interval (less 10 %, so a 30 fps camera keeps one in two) has passed.
        /// </summary>
        public bool Due(int epoch)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (epoch == _epoch && now - _last < System.Diagnostics.Stopwatch.Frequency * 0.9 / BlurMaxRate) return false;
            _epoch = epoch;
            _last = now;
            return true;
        }

        /// <summary>The buffer for the next mirrored frame, at least <paramref name="width"/> x <paramref name="height"/>.</summary>
        public byte[] Frame(int width, int height)
        {
            var length = width * 4 * height;
            if (_raw.Length < length) _raw = new byte[length];
            if (Output.Length < length) Output = new byte[length];
            _width = width;
            _height = height;
            return _raw;
        }

        /// <summary>Blurs the frame given by <see cref="Frame"/> into <see cref="Output"/>; throws when segmenting fails.</summary>
        public void Process(PersonSegmenter segmenter, int epoch)
        {
            int width = _width, height = _height;
            if (_mask.Length < width * height) _mask = new byte[width * height];
            // A new size or epoch (turn-on, open) never reuses an older mask.
            if (_maskEpoch != epoch || _maskWidth != width || _maskHeight != height || _frames % SegmentEvery == 0)
            {
                _maskEpoch = -1;
                segmenter.Segment(_raw.AsSpan(0, width * 4 * height), width, height, width * 4, _mask);
                _maskEpoch = epoch;
                _maskWidth = width;
                _maskHeight = height;
                _frames = 0;
            }
            _frames++;
            var factor = Math.Max(1, (width + 80) / 160);
            int smallWidth = Math.Max(1, width / factor), smallHeight = Math.Max(1, height / factor);
            Shrink(width, height, factor, smallWidth, smallHeight);
            for (var pass = 0; pass < 3; pass++)
            {
                Box(_small, _scratch, smallWidth, smallHeight, 4, smallWidth * 4); // rows
                Box(_scratch, _small, smallHeight, smallWidth, smallWidth * 4, 4); // columns
            }
            Compose(width, height, factor, smallWidth, smallHeight);
        }

        /// <summary>The frame averaged over <paramref name="factor"/>-pixel blocks into <c>_small</c> (BGR; A unused).</summary>
        private void Shrink(int width, int height, int factor, int smallWidth, int smallHeight)
        {
            var length = smallWidth * 4 * smallHeight;
            if (_small.Length < length) _small = new byte[length];
            if (_scratch.Length < length) _scratch = new byte[length];
            var count = factor * factor;
            for (var sy = 0; sy < smallHeight; sy++)
            {
                for (var sx = 0; sx < smallWidth; sx++)
                {
                    int b = 0, g = 0, r = 0;
                    for (var y = sy * factor; y < (sy + 1) * factor; y++)
                    {
                        // A frame lower than the factor repeats its last row.
                        var i = (Math.Min(y, height - 1) * width + sx * factor) * 4;
                        for (var x = 0; x < factor; x++, i += 4)
                        {
                            b += _raw[i];
                            g += _raw[i + 1];
                            r += _raw[i + 2];
                        }
                    }
                    var o = (sy * smallWidth + sx) * 4;
                    _small[o] = (byte)(b / count);
                    _small[o + 1] = (byte)(g / count);
                    _small[o + 2] = (byte)(r / count);
                }
            }
        }

        /// <summary>
        /// One box pass of radius <see cref="Radius"/> over B, G and R along <paramref name="lines"/> lines of
        /// <paramref name="length"/> pixels (<paramref name="step"/> bytes apart; lines start <paramref name="lineStep"/>
        /// bytes apart), the edge pixels repeated.
        /// </summary>
        private static void Box(byte[] from, byte[] to, int length, int lines, int step, int lineStep)
        {
            const int window = 2 * Radius + 1;
            for (var line = 0; line < lines; line++)
            {
                var start = line * lineStep;
                for (var c = 0; c < 3; c++)
                {
                    var sum = 0;
                    for (var k = -Radius; k <= Radius; k++) sum += from[start + Math.Clamp(k, 0, length - 1) * step + c];
                    for (var i = 0; i < length; i++)
                    {
                        to[start + i * step + c] = (byte)((sum + window / 2) / window);
                        sum += from[start + Math.Min(i + Radius + 1, length - 1) * step + c]
                            - from[start + Math.Max(i - Radius, 0) * step + c];
                    }
                }
            }
        }

        /// <summary>The sharp frame over the background scaled back up (bilinear), by the mask, into <see cref="Output"/>.</summary>
        private void Compose(int width, int height, int factor, int smallWidth, int smallHeight)
        {
            if (_x0.Length < width)
            {
                _x0 = new int[width];
                _x1 = new int[width];
                _fx = new float[width];
            }
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Clamp((x + 0.5f) / factor - 0.5f, 0, smallWidth - 1);
                _x0[x] = (int)sx;
                _x1[x] = Math.Min(_x0[x] + 1, smallWidth - 1);
                _fx[x] = sx - _x0[x];
            }
            var output = Output;
            for (var y = 0; y < height; y++)
            {
                var sy = Math.Clamp((y + 0.5f) / factor - 0.5f, 0, smallHeight - 1);
                var y0 = (int)sy;
                var y1 = Math.Min(y0 + 1, smallHeight - 1);
                var fy = sy - y0;
                int row0 = y0 * smallWidth * 4, row1 = y1 * smallWidth * 4;
                for (var x = 0; x < width; x++)
                {
                    var i = (y * width + x) * 4;
                    var m = _mask[y * width + x] / 255f;
                    int a = _x0[x] * 4, b = _x1[x] * 4;
                    var fx = _fx[x];
                    for (var c = 0; c < 3; c++)
                    {
                        var top = _small[row0 + a + c] + (_small[row0 + b + c] - _small[row0 + a + c]) * fx;
                        var bottom = _small[row1 + a + c] + (_small[row1 + b + c] - _small[row1 + a + c]) * fx;
                        var background = top + (bottom - top) * fy;
                        output[i + c] = (byte)(background + (_raw[i + c] - background) * m + 0.5f);
                    }
                    output[i + 3] = 0xFF;
                }
            }
        }
    }

    /// <summary>
    /// What one open holds: a camera pipeline and the thread that pulls its frames (through the portal also the
    /// PipeWire remote and the fd copy pipewiresrc was given), or (DEBUG) the fake camera's timer.
    /// </summary>
    private sealed class Session
    {
        private readonly CameraSource _owner;
        private readonly int _generation;
        private readonly SafeFileHandle? _remote;
        private int _fd;
        private nint _pipeline;
        private nint _sink;
        private nint _bus;
        private Thread? _thread;
        private volatile bool _stopping;
        private int _closed;
#if DEBUG
        private readonly Timer? _timer;
        public int FakeBusy;
        public long FakeTicks;
        public uint[]? FakePixels;
#endif

        private Session(CameraSource owner, int generation, SafeFileHandle? remote, int fd, bool isFake)
        {
            _owner = owner;
            _generation = generation;
            _remote = remote;
            _fd = fd;
            IsFake = isFake;
        }

#if DEBUG
        private Session(CameraSource owner, int generation) : this(owner, generation, null, -1, true)
        {
            // Created stopped; Begin starts it once the session is kept.
            _timer = new Timer(_ => owner.FakeTick(this, generation), null, Timeout.Infinite, Timeout.Infinite);
        }

        public static Session Fake(CameraSource owner, int generation) => new(owner, generation);
#endif

        public bool IsFake { get; }

        /// <summary>
        /// Plays <c><paramref name="source"/> ! decodebin ! … ! appsink</c> and waits up to the negotiation time for its
        /// caps (none by then throws). Owns <paramref name="remote"/> and <paramref name="fd"/> (-1: none) from the call on, also when it
        /// throws: with GStreamer's message when the pipeline fails at once, or when cancelled.
        /// </summary>
        public static async Task<Session> OpenAsync(CameraSource owner, int generation, string source,
            SafeFileHandle? remote, int fd, CancellationToken cancellationToken)
        {
            var session = new Session(owner, generation, remote, fd, false);
            try
            {
                session._pipeline = GStreamer.ParseLaunch($"{source} ! {PipelineTail}");
                session._sink = GStreamer.gst_bin_get_by_name(session._pipeline, "frames");
                session._bus = GStreamer.gst_element_get_bus(session._pipeline);
                if (session._sink == 0 || session._bus == 0) throw new InvalidOperationException("The camera pipeline has no sink or bus.");
                if (GStreamer.gst_element_set_state(session._pipeline, GStreamer.StatePlaying) == GStreamer.StateChangeFailure)
                {
                    throw new InvalidOperationException(GStreamer.PopEnd(session._bus, out _) ?? "The camera pipeline did not start.");
                }
                // A camera that is busy or has no usable format fails here, as one that negotiates nothing in time.
                var waited = Stopwatch.StartNew();
                while (GStreamer.NegotiatedSize(session._sink) is null)
                {
                    if (GStreamer.PopEnd(session._bus, out _) is { } end) throw new InvalidOperationException(end);
                    if (waited.Elapsed >= NegotiationWait) throw new TimeoutException("The camera negotiated no format.");
                    await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                }
                return session;
            }
            catch
            {
                session.Close();
                throw;
            }
        }

        /// <summary>Starts the frames: the pump thread, or the fake camera's timer.</summary>
        public void Begin()
        {
#if DEBUG
            _timer?.Change(0, FakeIntervalMs);
#endif
            if (_pipeline == 0) return;
            _thread = new Thread(Pump) { IsBackground = true, Name = "EchoDiar camera" };
            _thread.Start();
        }

        /// <summary>
        /// Releases everything, as ScreenCastStream.Close: the thread, the pipeline, then the fd copy (pipewiresrc caches
        /// connections by fd number, so it is closed only once the pipeline is gone), then the remote. Late frames are
        /// dropped by the generation check. Safe to call more than once.
        /// </summary>
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
#if DEBUG
            _timer?.Dispose();
#endif
            _stopping = true;
            var joined = true;
            try
            {
                if (_thread is { } thread && thread != Thread.CurrentThread) joined = thread.Join(TimeSpan.FromSeconds(2));
                if (_pipeline != 0) GStreamer.gst_element_set_state(_pipeline, GStreamer.StateNull);
                // A thread still pulling would use freed objects: leak them (and the fd) instead.
                if (!joined) return;
                if (_sink != 0) GStreamer.gst_object_unref(_sink);
                if (_bus != 0) GStreamer.gst_object_unref(_bus);
                if (_pipeline != 0) GStreamer.gst_object_unref(_pipeline);
                _sink = _bus = _pipeline = 0;
                if (_fd >= 0) Native.close(_fd);
                _fd = -1;
            }
            catch (Exception)
            {
                // Nothing more to release.
            }
            finally
            {
                _remote?.Dispose();
            }
        }

        /// <summary>The pump thread: pulls frames until <see cref="Close"/>, or until the stream ends or fails.</summary>
        private void Pump()
        {
            try
            {
                while (!_stopping)
                {
                    if (GStreamer.PopEnd(_bus, out _) is { } end)
                    {
                        _owner.OnCaptureFailed(_generation, end);
                        return;
                    }
                    var sample = GStreamer.gst_app_sink_try_pull_sample(_sink, 100_000_000); // 100 ms
                    if (sample == 0)
                    {
                        if (GStreamer.gst_app_sink_is_eos(_sink) == 0) continue;
                        _owner.OnCaptureFailed(_generation, "end of stream");
                        return;
                    }
                    try
                    {
                        Deliver(sample);
                    }
                    finally
                    {
                        GStreamer.gst_mini_object_unref(sample);
                    }
                }
            }
            catch (Exception e)
            {
                _owner.OnCaptureFailed(_generation, $"{e.GetType().Name}: {e.Message}");
            }
        }

        /// <summary>The sample's BGRx frame to <see cref="Store"/>.</summary>
        private unsafe void Deliver(nint sample)
        {
            if (GStreamer.Size(GStreamer.gst_sample_get_caps(sample)) is not { } size) return;
            var buffer = GStreamer.gst_sample_get_buffer(sample);
            if (buffer == 0 || GStreamer.gst_buffer_map(buffer, out var map, GStreamer.MapRead) == 0) return;
            try
            {
                var stride = (long)map.Size / size.Height; // width * 4, padded by the converter when it pads
                if (stride < size.Width * 4L || stride > int.MaxValue) return;
                _owner.Store((byte*)map.Data, size.Width, size.Height, (int)stride, _generation);
            }
            finally
            {
                GStreamer.gst_buffer_unmap(buffer, ref map);
            }
        }
    }

    /// <summary>libc and the GStreamer device-provider calls the camera needs (Interop/GStreamer.cs has the rest).</summary>
    private static unsafe class Native
    {
        /// <summary><c>F_DUPFD_CLOEXEC</c>: a copy that child processes (ffmpeg) do not inherit.</summary>
        public const int DupCloseOnExec = 1030;

        private const string Gst = "libgstreamer-1.0.so.0";
        private const string GLib = "libglib-2.0.so.0";

        // GList { gpointer data; GList *next; GList *prev; }
        public static nint Data(nint item) => *(nint*)item;

        public static nint Next(nint item) => *((nint*)item + 1);

        /// <summary>A GLib string as text, freeing it; null for none.</summary>
        public static string? TakeString(nint text)
        {
            if (text == 0) return null;
            try
            {
                return Marshal.PtrToStringUTF8(text);
            }
            finally
            {
                g_free(text);
            }
        }

        /// <summary>The device's PipeWire <c>object.serial</c>; null when missing or not a number (it goes into a pipeline description).</summary>
        public static string? Serial(nint device)
        {
            var properties = gst_device_get_properties(device);
            if (properties == 0) return null;
            try
            {
                var serial = Marshal.PtrToStringUTF8(gst_structure_get_string(properties, "object.serial"));
                return serial is { Length: > 0 and <= 20 } && serial.All(char.IsAsciiDigit) ? serial : null;
            }
            finally
            {
                gst_structure_free(properties);
            }
        }

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        public static extern int fcntl(int fd, int command, int argument);

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        public static extern int close(int fd);

        [DllImport(Gst, ExactSpelling = true)]
        public static extern nint gst_device_provider_factory_get_by_name([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(Gst, ExactSpelling = true)]
        public static extern void gst_util_set_object_arg(nint gObject, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

        [DllImport(Gst, ExactSpelling = true)]
        public static extern nint gst_device_provider_get_devices(nint provider);

        [DllImport(Gst, ExactSpelling = true)]
        public static extern nint gst_device_get_device_class(nint device);

        [DllImport(Gst, ExactSpelling = true)]
        private static extern nint gst_device_get_properties(nint device);

        [DllImport(Gst, ExactSpelling = true)]
        private static extern nint gst_structure_get_string(nint structure, [MarshalAs(UnmanagedType.LPUTF8Str)] string field);

        [DllImport(Gst, ExactSpelling = true)]
        private static extern void gst_structure_free(nint structure);

        [DllImport(Gst, ExactSpelling = true)]
        public static extern void gst_object_unref(nint gstObject);

        [DllImport(GLib, ExactSpelling = true)]
        public static extern void g_list_free(nint list);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_free(nint memory);
    }
}
