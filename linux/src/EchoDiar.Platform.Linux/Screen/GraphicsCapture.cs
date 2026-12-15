using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using EchoDiar.Core;
using EchoDiar.Core.Screen;
using EchoDiar.Linux.Core.Media;
using EchoDiar.Platform.Interop;
using EchoDiar.Platform.Windowing;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

// Linux twin of windows/src/EchoDiar.Platform/Screen/GraphicsCapture.cs: the ScreenCast portal and an in-process
// GStreamer pipeline instead of Windows.Graphics.Capture (spikes/decisions.md 1.5). GraphicsCapture.ForMonitor/ForWindow
// and CaptureDevice.Direct3DDevice (WinRT capture types) are left out: only the Windows debug capture probe uses them.
namespace EchoDiar.Platform.Screen;

/// <summary>Which renderer a <see cref="CaptureDevice"/> is (the probe's <c>d3dDevice</c>).</summary>
public enum CaptureDeviceKind
{
    Hardware,

    /// <summary>A software renderer: on Linux always, the compositor draws on the CPU.</summary>
    Warp,
}

/// <summary>A monitor that can be captured.</summary>
/// <param name="Handle">Its position in <see cref="X11Displays.All"/> plus one: the monitor handle of a
/// <see cref="ScreenSource"/>, as the head's <c>DisplayArea</c> shim gives it (<c>DisplayId</c>).</param>
/// <param name="DeviceName">The RandR monitor's name, the output's connector (<c>DP-1</c>).</param>
/// <param name="Bounds">The monitor in X pixels.</param>
public readonly record struct CaptureMonitor(nint Handle, string DeviceName, ScreenGeometry.Rect Bounds, bool IsPrimary);

/// <summary>
/// The renderer screen videos are composed with. On Linux there is no GPU device to share with the capture: the
/// compositor draws on the CPU, so this only reports <see cref="CaptureDeviceKind.Warp"/> (the software path).
/// </summary>
public sealed class CaptureDevice : IDisposable
{
    private CaptureDevice()
    {
    }

    public CaptureDeviceKind Kind => CaptureDeviceKind.Warp;

    /// <summary>Never throws on Linux.</summary>
    public static CaptureDevice Create() => new();

    public void Dispose()
    {
    }
}

/// <summary>Screen capture helpers: support and monitors. Captures themselves are <see cref="ScreenCastStream"/>s.</summary>
public static class GraphicsCapture
{
    /// <summary>
    /// GStreamer and its PipeWire source (<c>pipewiresrc</c>, package gstreamer1.0-pipewire) are installed. The
    /// ScreenCast portal itself is only reached when a capture starts.
    /// </summary>
    public static bool IsSupported() => GStreamer.Initialize() && GStreamer.HasElement("pipewiresrc");

    /// <summary>The monitors, in RandR's order; empty without an X server.</summary>
    public static IReadOnlyList<CaptureMonitor> Monitors() =>
        X11Displays.All()
            .Select(display => new CaptureMonitor(
                display.Index + 1,
                display.Name,
                new ScreenGeometry.Rect(display.Bounds.X, display.Bounds.Y, display.Bounds.Width, display.Bounds.Height),
                display.IsPrimary))
            .ToArray();

    /// <summary>The X11 monitor of a <see cref="CaptureMonitor.Handle"/>; null when there is none (any more).</summary>
    internal static X11Display? Monitor(nint handle)
    {
        var all = X11Displays.All();
        return handle >= 1 && handle <= all.Count ? all[(int)handle - 1] : null;
    }

    /// <summary>
    /// Linux only (Win32's <c>MonitorFromWindow</c> with <c>MONITOR_DEFAULTTONEAREST</c>, for the camera bubble of a
    /// window capture): the <see cref="CaptureMonitor.Handle"/> of the monitor that holds most of the X window
    /// <paramref name="window"/>, else the nearest one. The ScreenCast portal gives no window id, so a window
    /// <see cref="ScreenSource"/> may hold 0 (or a window that is gone): then the monitor under the X pointer (XWayland
    /// only updates it over X11 windows, so it may be where the user last clicked in EchoDiar, not the picked window),
    /// else the primary one. 0 only without an X server or monitor. Never throws.
    /// </summary>
    public static nint MonitorOfWindow(nint window)
    {
        var display = X11Displays.WindowFrame(window) is { } frame ? X11Displays.For(frame, nearest: true) : null;
        display ??= X11Windows.Pointer() is { } pointer
            ? X11Displays.For(new Windows.Graphics.RectInt32(pointer.X, pointer.Y, 1, 1), nearest: false)
            : null;
        display ??= X11Displays.Primary();
        return display is null ? 0 : display.Index + 1;
    }
}

/// <summary>
/// One ScreenCast capture (spike 1.5): a portal session for a monitor or a window (<c>persist_mode</c> 2, with the
/// restore token saved by <see cref="ScreenCastTokens"/>), its PipeWire remote and an in-process
/// <c>pipewiresrc ! video/x-raw,max-framerate=… ! videoconvertscale ! video/x-raw,format=BGRx ! appsink</c> (BGRA for a
/// window, whose shadow is cut off: <see cref="WindowShadow"/>), read by a thread that keeps the latest frame. Which monitor or window is captured is the portal's choice: the restored one, or
/// the user's in GNOME's dialog when there is no valid token.
/// </summary>
/// <remarks>
/// Threading: <see cref="OpenAsync"/> once, then <see cref="Read"/> from any thread; <see cref="Close"/> from any thread
/// but the callbacks'. The arrival callback runs on the capture thread (a window's first frame: inside OpenAsync), inside
/// the frame lock; the end callback runs once, on the thread pool, and never after <see cref="Close"/> began.
/// </remarks>
internal sealed class ScreenCastStream
{
    /// <summary>Reads a BGRx frame: top-down rows, <paramref name="stride"/> bytes apart.</summary>
    public delegate void FrameReader(ReadOnlySpan<byte> pixels, int width, int height, int stride);

    private const string ScreenCastInterface = "org.freedesktop.portal.ScreenCast";
    private const uint SourceMonitor = 1;
    private const uint SourceWindow = 2;
    private const uint CursorHidden = 1;
    private const uint CursorEmbedded = 2;
    private const uint PersistUntilRevoked = 2;

    /// <summary>How long the open waits for the pipeline to negotiate the frame size before using the portal's.</summary>
    private static readonly TimeSpan NegotiationWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a window's open waits for its first frame, which gives the window's size: a still window may be drawn late.
    /// </summary>
    private static readonly TimeSpan FirstFrameWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(30);

    /// <summary>How long a share picked without "Remember this selection" waits for its recording (<see cref="ChooseAsync"/>).</summary>
    private static readonly TimeSpan ChosenWait = TimeSpan.FromMinutes(1);

    /// <summary>A started portal session: its stream's PipeWire node, <c>size</c> and <c>position</c>.</summary>
    private sealed record Share(string Session, uint Node, ScreenGeometry.Size? Size, (int X, int Y)? Position);

    private static readonly Lock ChosenGate = new();
    private static (ScreenCastTokens.Kind Kind, Share Share, Timer Expiry)? s_chosen; // under ChosenGate

    private readonly FrameReader _arrived;
    private readonly Action<string?> _ended;
    private readonly Lock _frameGate = new();

    // Under _frameGate
    private byte[] _frame = [];
    private int _width;
    private int _height;
    private int _stride;
    private long _sequence;
    private bool _cutsShadow;
    private (int Width, int Height, WindowShadow.Margins Margins)? _shadow; // of the window's current size

    private string? _session;
    private IDisposable? _closedWatch;
    private SafeFileHandle? _remote;
    private nint _pipeline;
    private nint _sink;
    private nint _bus;
    private int _pipelineFd = -1;
    private Thread? _thread;
    private volatile bool _stopping;
    private int _endRaised;
    private volatile bool _endedOnItsOwn;

    /// <param name="arrived">A frame arrived and is the latest (capture thread, inside the frame lock: be quick).</param>
    /// <param name="ended">The stream ended on its own: null when it stopped (the session closed, as GNOME's "Stop
    /// sharing", or the source went away), else GStreamer's error. Once, on the thread pool; must not throw.</param>
    public ScreenCastStream(FrameReader arrived, Action<string?> ended)
    {
        _arrived = arrived;
        _ended = ended;
    }

    /// <summary>
    /// The frame size: negotiated by the pipeline, else the portal stream's <c>size</c>; for a window, its first frame's
    /// crop when one came in time. Set by the open.
    /// </summary>
    public ScreenGeometry.Size Size { get; private set; }

    /// <summary>A monitor stream's <c>position</c> in the compositor's logical coordinates; null when not given.</summary>
    public (int X, int Y)? Position { get; private set; }

    /// <summary>The stream ended on its own (the end callback was raised or is being raised).</summary>
    public bool EndedOnItsOwn => _endedOnItsOwn;

    /// <summary>Frames arrived so far; 0 before the first.</summary>
    public long Sequence => Interlocked.Read(ref _sequence);

    /// <summary>
    /// Opens the capture of <paramref name="kind"/> (a monitor for <see cref="ScreenSourceKind.Display"/> and
    /// <see cref="ScreenSourceKind.Area"/>) for a video of <paramref name="fps"/> frames a second, with the pointer drawn
    /// in when <paramref name="showsCursor"/>. Waits for the portal's dialog when it shows one. Throws when GStreamer or
    /// the portal can't capture, the user cancels the dialog, or <paramref name="cancellationToken"/> fires (the request
    /// is closed, which closes the dialog); the caller then calls <see cref="Close"/>.
    /// </summary>
    public async Task OpenAsync(ScreenSourceKind kind, int fps, bool showsCursor, CancellationToken cancellationToken)
    {
        if (!GraphicsCapture.IsSupported())
        {
            throw new PlatformNotSupportedException(
                "Screen capture needs GStreamer with its PipeWire plugin (gstreamer1.0-pipewire).");
        }
        await Portal.WaitForRegistrationAsync(cancellationToken).ConfigureAwait(false);
        var connection = await DBus.SessionAsync().ConfigureAwait(false);
        var tokenKind = kind == ScreenSourceKind.Window ? ScreenCastTokens.Kind.Window : ScreenCastTokens.Kind.Monitor;

        var chosen = TakeChosen(tokenKind);
        var session = chosen?.Session ?? await CreateSessionAsync(connection, cancellationToken).ConfigureAwait(false);
        _session = session;
        _closedWatch = await Portal.WatchSessionClosedAsync(connection, session, () => RaiseEnded(null)).ConfigureAwait(false);
        var share = chosen
            ?? await StartShareAsync(connection, session, kind, tokenKind, showsCursor, cancellationToken).ConfigureAwait(false);
        Position = share.Position;

        _remote = await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, ScreenCastInterface, "OpenPipeWireRemote",
                    "oa{sv}", MessageFlags.None);
                writer.WriteObjectPath(session);
                writer.WriteDictionary(new Dictionary<string, VariantValue>());
            }), (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>())
            .WaitAsync(CallWait, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The ScreenCast portal gave no PipeWire remote.");

        _cutsShadow = kind == ScreenSourceKind.Window;
        OpenPipeline(share.Node, fps);
        Size = await NegotiatedSizeAsync(cancellationToken).ConfigureAwait(false) ?? share.Size
            ?? throw new InvalidOperationException("The ScreenCast stream has no size.");
        // Mutter's window stream is as large as the window's monitor, the window being its crop (Store): the video is made
        // for the window's size, read from the first frame.
        if (kind == ScreenSourceKind.Window && await FirstFrameSizeAsync(cancellationToken).ConfigureAwait(false) is { } window)
            Size = window;
        if (Volatile.Read(ref _endRaised) != 0) throw new InvalidOperationException("The screen share ended while it started.");
        _thread = new Thread(Pump) { IsBackground = true, Name = "EchoDiar screen capture" };
        _thread.Start();
    }

    /// <summary>
    /// Starts the capture of <paramref name="kind"/> in <paramref name="session"/> with the saved restore token: GNOME's
    /// dialog shows unless that still names a source.
    /// </summary>
    private static async Task<Share> StartShareAsync(DBusConnection connection, string session, ScreenSourceKind kind,
        ScreenCastTokens.Kind tokenKind, bool showsCursor, CancellationToken cancellationToken)
    {
        var restore = ScreenCastTokens.Load(tokenKind);
        var (code, _) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, ScreenCastInterface, "SelectSources", "oa{sv}",
                MessageFlags.None);
            writer.WriteObjectPath(session);
            var options = new Dictionary<string, VariantValue>
            {
                ["handle_token"] = VariantValue.String(token),
                ["types"] = VariantValue.UInt32(kind == ScreenSourceKind.Window ? SourceWindow : SourceMonitor),
                ["multiple"] = VariantValue.Bool(false),
                ["cursor_mode"] = VariantValue.UInt32(showsCursor ? CursorEmbedded : CursorHidden),
                ["persist_mode"] = VariantValue.UInt32(PersistUntilRevoked),
            };
            if (restore is not null) options["restore_token"] = VariantValue.String(restore);
            writer.WriteDictionary(options);
        }, cancellationToken).ConfigureAwait(false);
        if (code != Portal.ResponseSuccess) throw new InvalidOperationException($"The ScreenCast portal refused the sources ({code}).");

        Dictionary<string, VariantValue> results;
        (code, results) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, ScreenCastInterface, "Start", "osa{sv}",
                MessageFlags.None);
            writer.WriteObjectPath(session);
            writer.WriteString(""); // parent_window
            writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
        }, cancellationToken).ConfigureAwait(false);
        // The token given is used up: keep the one Start returns (possibly a new one), or none.
        ScreenCastTokens.Save(tokenKind,
            code == Portal.ResponseSuccess && results.TryGetValue("restore_token", out var newToken) ? Text(newToken) : null);
        if (code == Portal.ResponseCancelled) throw new InvalidOperationException("The screen share was cancelled.");
        if (code != Portal.ResponseSuccess) throw new InvalidOperationException($"The ScreenCast portal did not start ({code}).");
        var (node, size, position) = FirstStream(results);
        return new Share(session, node, size, position);
    }

    /// <summary>
    /// Runs <paramref name="reader"/> on the latest frame when it is newer than <paramref name="newerThan"/> (a
    /// <see cref="Sequence"/>), inside the frame lock (the capture waits meanwhile). Returns the sequence read, or
    /// <paramref name="newerThan"/> when there was none newer.
    /// </summary>
    public long Read(long newerThan, FrameReader reader)
    {
        lock (_frameGate)
        {
            if (_sequence <= newerThan || _width == 0) return newerThan;
            reader(_frame.AsSpan(0, _stride * _height), _width, _height, _stride);
            return _sequence;
        }
    }

    /// <summary>
    /// Stops the capture: the thread, the pipeline (its references released), the portal session and the PipeWire
    /// remote, each step even when an earlier one failed (<paramref name="failed"/> gets the errors). No end is
    /// reported after it starts. Safe to call more than once and after a failed open.
    /// </summary>
    public void Close(Action<Exception> failed)
    {
        Interlocked.Exchange(ref _endRaised, 1);
        _stopping = true;
        var joined = true;
        Step(() =>
        {
            if (_thread is { } thread && thread != Thread.CurrentThread) joined = thread.Join(TimeSpan.FromSeconds(2));
        });
        Step(() =>
        {
            if (_pipeline != 0) GStreamer.gst_element_set_state(_pipeline, GStreamer.StateNull);
            // A thread still pulling would use freed objects: leak them instead.
            if (!joined) return;
            if (_sink != 0) GStreamer.gst_object_unref(_sink);
            if (_bus != 0) GStreamer.gst_object_unref(_bus);
            if (_pipeline != 0) GStreamer.gst_object_unref(_pipeline);
            _sink = _bus = _pipeline = 0;
            // pipewiresrc connects on its own copy of the fd it is given and never closes that one. Closed only
            // after the pipeline is gone: pipewiresrc caches connections by fd number, so a reused number must not
            // meet a live one.
            if (_pipelineFd >= 0) Libc.close(_pipelineFd);
            _pipelineFd = -1;
        });
        Step(() => _closedWatch?.Dispose());
        Step(() =>
        {
            if (_session is { } session) Portal.CloseSessionAsync(session).Wait(TimeSpan.FromSeconds(5));
            _session = null;
        });
        Step(() => _remote?.Dispose());

        void Step(Action step)
        {
            try
            {
                step();
            }
            catch (Exception e)
            {
                failed(e);
            }
        }
    }

    /// <summary>
    /// The source picker's choice (spike 1.5's restore token): a portal session of <paramref name="kind"/> (a monitor for
    /// <see cref="ScreenSourceKind.Display"/> and <see cref="ScreenSourceKind.Area"/>) started without a restore token, so
    /// GNOME's dialog always shows; the token its <c>Start</c> returns is kept, so the next <see cref="OpenAsync"/> of that
    /// kind restores the same source without a second dialog, and the session is closed before it returns. Without a token
    /// (the user unticked "Remember this selection") the session itself stays open for that open, which would otherwise ask
    /// again while the recording already runs: for a minute, or until <see cref="DropChosen"/>. The pointer is in the
    /// picture when <paramref name="showsCursor"/>. No stream is opened. Returns the stream's <c>position</c> (a monitor's, in the compositor's logical coordinates) or null
    /// when not given. Throws <see cref="OperationCanceledException"/> when the user cancels the dialog or
    /// <paramref name="cancellationToken"/> fires (the dialog is closed; the token is kept), and other exceptions when the
    /// portal fails (the token of that kind is forgotten: the next open must not restore an older pick without asking).
    /// </summary>
    public static async Task<(int X, int Y)?> ChooseAsync(
        ScreenSourceKind kind, bool showsCursor, CancellationToken cancellationToken)
    {
        DropChosen();
        var tokenKind = kind == ScreenSourceKind.Window ? ScreenCastTokens.Kind.Window : ScreenCastTokens.Kind.Monitor;
        try
        {
            return await ChooseOnceAsync(kind, tokenKind, showsCursor, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ScreenCastTokens.Save(tokenKind, null);
            throw;
        }
    }

    private static async Task<(int X, int Y)?> ChooseOnceAsync(
        ScreenSourceKind kind, ScreenCastTokens.Kind tokenKind, bool showsCursor, CancellationToken cancellationToken)
    {
        await Portal.WaitForRegistrationAsync(cancellationToken).ConfigureAwait(false);
        var connection = await DBus.SessionAsync().ConfigureAwait(false);
        var session = await CreateSessionAsync(connection, cancellationToken).ConfigureAwait(false);
        var kept = false;
        try
        {
            var (code, _) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, ScreenCastInterface, "SelectSources", "oa{sv}",
                    MessageFlags.None);
                writer.WriteObjectPath(session);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["handle_token"] = VariantValue.String(token),
                    ["types"] = VariantValue.UInt32(kind == ScreenSourceKind.Window ? SourceWindow : SourceMonitor),
                    ["multiple"] = VariantValue.Bool(false),
                    ["cursor_mode"] = VariantValue.UInt32(showsCursor ? CursorEmbedded : CursorHidden),
                    ["persist_mode"] = VariantValue.UInt32(PersistUntilRevoked),
                });
            }, cancellationToken).ConfigureAwait(false);
            if (code != Portal.ResponseSuccess) throw new InvalidOperationException($"The ScreenCast portal refused the sources ({code}).");

            Dictionary<string, VariantValue> results;
            (code, results) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, ScreenCastInterface, "Start", "osa{sv}",
                    MessageFlags.None);
                writer.WriteObjectPath(session);
                writer.WriteString(""); // parent_window
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
            }, cancellationToken).ConfigureAwait(false);
            if (code == Portal.ResponseCancelled) throw new OperationCanceledException("The screen share was cancelled.");
            if (code != Portal.ResponseSuccess) throw new InvalidOperationException($"The ScreenCast portal did not start ({code}).");
            var restore = results.TryGetValue("restore_token", out var newToken) && Text(newToken) is { Length: > 0 } text ? text : null;
            ScreenCastTokens.Save(tokenKind, restore);
            var (node, size, position) = FirstStream(results);
            if (restore is null)
            {
                kept = true;
                var share = new Share(session, node, size, position);
                lock (ChosenGate) s_chosen = (tokenKind, share, new Timer(_ => DropChosen(share), null, ChosenWait, Timeout.InfiniteTimeSpan));
            }
            return position;
        }
        finally
        {
            if (!kept) await Portal.CloseSessionAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>The share kept by <see cref="ChooseAsync"/>, when it is of <paramref name="kind"/>; the caller closes its session.</summary>
    private static Share? TakeChosen(ScreenCastTokens.Kind kind)
    {
        lock (ChosenGate)
        {
            if (s_chosen is not { } chosen || chosen.Kind != kind) return null;
            chosen.Expiry.Dispose();
            s_chosen = null;
            return chosen.Share;
        }
    }

    /// <summary>
    /// Closes the share kept by <see cref="ChooseAsync"/>: the pick led to no recording. Never throws.
    /// </summary>
    public static void DropChosen() => DropChosen(null);

    /// <summary>The same, only for <paramref name="share"/> when given (its time is up).</summary>
    private static void DropChosen(Share? share)
    {
        string session;
        lock (ChosenGate)
        {
            if (s_chosen is not { } chosen || share is not null && !ReferenceEquals(chosen.Share, share)) return;
            chosen.Expiry.Dispose();
            s_chosen = null;
            session = chosen.Share.Session;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Portal.CloseSessionAsync(session).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Debug.WriteLine($"EchoDiar: screen capture: could not close the picked share: {e.Message}");
            }
        });
    }

    private static async Task<string> CreateSessionAsync(DBusConnection connection, CancellationToken cancellationToken)
    {
        var sessionToken = Portal.NewToken();
        var (code, results) = await Portal.RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Portal.Service, Portal.ObjectPath, ScreenCastInterface, "CreateSession", "a{sv}",
                MessageFlags.None);
            writer.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["handle_token"] = VariantValue.String(token),
                ["session_handle_token"] = VariantValue.String(sessionToken),
            });
        }, cancellationToken).ConfigureAwait(false);
        if (code != Portal.ResponseSuccess) throw new InvalidOperationException($"ScreenCast CreateSession answered {code}.");
        if (!results.TryGetValue("session_handle", out var handle))
            throw new InvalidOperationException("ScreenCast CreateSession returned no session handle.");
        return Text(handle);
    }

    /// <summary>
    /// Builds and plays the pipeline on a close-on-exec copy of the remote, closed by <see cref="Close"/>. The
    /// <c>max-framerate</c> is 1.5 × <paramref name="fps"/> (spike 1.5: exactly 30 gives 24 fps on a 60 Hz monitor, 45
    /// gives 30); the recorder's timer takes the latest frame.
    /// </summary>
    private void OpenPipeline(uint node, int fps)
    {
        var fd = Libc.fcntl((int)_remote!.DangerousGetHandle(), Libc.DupCloseOnExec, 0);
        if (fd < 0) throw new IOException($"dup of the PipeWire remote failed ({Marshal.GetLastPInvokeError()}).");
        try
        {
            _pipeline = GStreamer.ParseLaunch(
                $"pipewiresrc fd={fd} path={node} ! video/x-raw,max-framerate={fps * 3}/2 ! videoconvertscale "
                + $"! video/x-raw,format={(_cutsShadow ? "BGRA" : "BGRx")} ! appsink name=frames max-buffers=2 drop=true sync=false");
        }
        catch
        {
            Libc.close(fd);
            throw;
        }
        _pipelineFd = fd;
        _sink = GStreamer.gst_bin_get_by_name(_pipeline, "frames");
        _bus = GStreamer.gst_element_get_bus(_pipeline);
        if (_sink == 0 || _bus == 0) throw new InvalidOperationException("The capture pipeline has no sink or bus.");
        if (GStreamer.gst_element_set_state(_pipeline, GStreamer.StatePlaying) == GStreamer.StateChangeFailure)
        {
            throw new InvalidOperationException(
                $"The capture pipeline did not start: {GStreamer.PopEnd(_bus, out _) ?? "no error message"}");
        }
    }

    /// <summary>
    /// The frame size the pipeline negotiated, waited for a little (it may come before the first frame: a restored
    /// session may send none until the pointer moves); null when it took too long. Throws on a pipeline error.
    /// </summary>
    private async Task<ScreenGeometry.Size?> NegotiatedSizeAsync(CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (GStreamer.NegotiatedSize(_sink) is { } size) return new ScreenGeometry.Size(size.Width, size.Height);
            if (GStreamer.PopEnd(_bus, out var isError) is { } end)
            {
                throw new InvalidOperationException(isError ? $"The capture pipeline failed: {end}" : "The capture stream ended at once.");
            }
            if (waited.Elapsed >= NegotiationWait) return null;
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The size of the first frame (its crop: the window), pulled and stored before the capture thread runs; null when
    /// none came within <see cref="FirstFrameWait"/> (a restored session may send none until the pointer moves). Throws
    /// on a pipeline error or end, as <see cref="NegotiatedSizeAsync"/>.
    /// </summary>
    private async Task<ScreenGeometry.Size?> FirstFrameSizeAsync(CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < FirstFrameWait)
        {
            if (GStreamer.PopEnd(_bus, out var isError) is { } end)
            {
                throw new InvalidOperationException(isError ? $"The capture pipeline failed: {end}" : "The capture stream ended at once.");
            }
            var sample = GStreamer.gst_app_sink_try_pull_sample(_sink, 0);
            if (sample != 0)
            {
                try
                {
                    Store(sample);
                }
                finally
                {
                    GStreamer.gst_mini_object_unref(sample);
                }
                lock (_frameGate)
                {
                    if (_width > 0) return new ScreenGeometry.Size(_width, _height);
                }
            }
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>The capture thread: pulls frames until <see cref="Close"/>, or until the stream ends or fails.</summary>
    private void Pump()
    {
        try
        {
            while (!_stopping)
            {
                if (GStreamer.PopEnd(_bus, out var isError) is { } end)
                {
                    RaiseEnded(isError ? end : null);
                    return;
                }
                var sample = GStreamer.gst_app_sink_try_pull_sample(_sink, 100_000_000); // 100 ms
                if (sample == 0)
                {
                    if (GStreamer.gst_app_sink_is_eos(_sink) == 0) continue;
                    RaiseEnded(null);
                    return;
                }
                try
                {
                    Store(sample);
                }
                finally
                {
                    GStreamer.gst_mini_object_unref(sample);
                }
            }
        }
        catch (Exception e)
        {
            RaiseEnded($"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Copies the sample's frame as the latest one and reports it: only its crop when the buffer has one (a window stream,
    /// less the window's shadow), in rows of the crop's width.
    /// </summary>
    private unsafe void Store(nint sample)
    {
        if (GStreamer.Size(GStreamer.gst_sample_get_caps(sample)) is not { } size) return;
        var buffer = GStreamer.gst_sample_get_buffer(sample);
        if (buffer == 0 || GStreamer.gst_buffer_map(buffer, out var map, GStreamer.MapRead) == 0) return;
        try
        {
            var bytes = (long)map.Size;
            if (bytes < (long)size.Width * 4 * size.Height) return;
            var stride = (int)(bytes / size.Height); // BGRx rows: width * 4, padded by the converter when it pads
            var crop = GStreamer.Crop(buffer, size.Width, size.Height);
            if (_cutsShadow) crop = WithoutShadow((byte*)map.Data, stride, crop ?? (0, 0, size.Width, size.Height));
            if (crop is { X: 0, Y: 0 } whole && whole.Width == size.Width && whole.Height == size.Height) crop = null;
            var (width, height) = crop is { } c ? (c.Width, c.Height) : (size.Width, size.Height);
            var rowStride = crop is null ? stride : width * 4;
            var length = rowStride * height;
            lock (_frameGate)
            {
                if (_frame.Length < length) _frame = new byte[length];
                if (crop is { } part)
                {
                    for (var row = 0; row < height; row++)
                    {
                        new ReadOnlySpan<byte>((byte*)map.Data + (long)(part.Y + row) * stride + part.X * 4, rowStride)
                            .CopyTo(_frame.AsSpan(row * rowStride));
                    }
                }
                else
                {
                    new ReadOnlySpan<byte>((void*)map.Data, length).CopyTo(_frame);
                }
                (_width, _height, _stride) = (width, height, rowStride);
                Interlocked.Increment(ref _sequence);
                _arrived(_frame.AsSpan(0, length), _width, _height, _stride);
            }
        }
        finally
        {
            GStreamer.gst_buffer_unmap(buffer, ref map);
        }
    }

    /// <summary>
    /// The window's <paramref name="area"/> of a frame without the shadow around it, measured once per window size (a
    /// maximized window has none). On the thread that stores frames.
    /// </summary>
    private unsafe (int X, int Y, int Width, int Height) WithoutShadow(
        byte* frame, int stride, (int X, int Y, int Width, int Height) area)
    {
        if (_shadow is not { } shadow || shadow.Width != area.Width || shadow.Height != area.Height)
        {
            var pixels = new ReadOnlySpan<byte>(frame + (long)area.Y * stride + area.X * 4, (area.Height - 1) * stride + area.Width * 4);
            if (WindowShadow.Find(pixels, area.Width, area.Height, stride) is not { } margins) return area;
            shadow = (area.Width, area.Height, margins);
            _shadow = shadow;
        }
        var (left, top, right, bottom) = shadow.Margins;
        return (area.X + left, area.Y + top, area.Width - left - right, area.Height - top - bottom);
    }

    private void RaiseEnded(string? error)
    {
        if (Interlocked.Exchange(ref _endRaised, 1) != 0) return;
        _endedOnItsOwn = true;
        _ = Task.Run(() => _ended(error));
    }

    /// <summary>The first stream of a Start response: its PipeWire node, <c>size</c> and <c>position</c> (when given).</summary>
    private static (uint Node, ScreenGeometry.Size? Size, (int X, int Y)? Position) FirstStream(Dictionary<string, VariantValue> results)
    {
        try
        {
            var stream = results["streams"].GetItem(0);
            var node = stream.GetItem(0).GetUInt32();
            var properties = stream.GetItem(1).GetDictionary<string, VariantValue>();
            ScreenGeometry.Size? size = properties.TryGetValue("size", out var s) && s.GetItem(0).GetInt32() > 0 && s.GetItem(1).GetInt32() > 0
                ? new ScreenGeometry.Size(s.GetItem(0).GetInt32(), s.GetItem(1).GetInt32())
                : null;
            (int, int)? position = properties.TryGetValue("position", out var p) ? (p.GetItem(0).GetInt32(), p.GetItem(1).GetInt32()) : null;
            return (node, size, position);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An unexpected shape (untrusted reply).
            throw new InvalidOperationException($"The ScreenCast portal returned no readable stream: {e.Message}");
        }
    }

    /// <summary>A string or object path variant as text (the portals measured send strings; the spec says object paths).</summary>
    private static string Text(VariantValue value) =>
        value.Type == VariantValueType.ObjectPath ? value.GetObjectPathAsString() : value.GetString();

    private static class Libc
    {
        /// <summary><c>F_DUPFD_CLOEXEC</c>: a copy that child processes (ffmpeg) do not inherit.</summary>
        public const int DupCloseOnExec = 1030;

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        public static extern int fcntl(int fd, int command, int argument);

        [DllImport("libc", ExactSpelling = true, SetLastError = true)]
        public static extern int close(int fd);
    }
}

/// <summary>
/// The ScreenCast restore tokens (spike 1.5: <c>persist_mode</c> 2 skips the portal's dialog next time), one per source
/// type, kept in <c>screencast.json</c> in the app's data folder, next to <c>settings.json</c> (the shared AppSettings
/// has no Linux fields). A token is used up by the session it is given to, so each Start's token replaces it. The file
/// is the user's only (0600). Thread-safe; never throws (a token that can't be read or written means a dialog).
/// </summary>
internal static class ScreenCastTokens
{
    public enum Kind
    {
        Monitor,
        Window,
    }

    private static readonly Lock Gate = new();

    private static string FilePath => Path.Combine(AppPaths.DefaultRoot, "screencast.json");

    public static string? Load(Kind kind)
    {
        lock (Gate)
        {
            try
            {
                return Read()?[Key(kind)]?.GetValue<string>() is { Length: > 0 } token ? token : null;
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException)
            {
                return null; // not a string
            }
        }
    }

    /// <summary>Keeps <paramref name="token"/> for <paramref name="kind"/>; null forgets it.</summary>
    public static void Save(Kind kind, string? token)
    {
        lock (Gate)
        {
            try
            {
                var tokens = Read() ?? [];
                if (token is null) tokens.Remove(Key(kind));
                else tokens[Key(kind)] = token;
                Directory.CreateDirectory(AppPaths.DefaultRoot);
                var temporary = FilePath + ".tmp";
                var options = new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using (var stream = new FileStream(temporary, options))
                {
                    JsonSerializer.Serialize(stream, tokens);
                }
                File.Move(temporary, FilePath, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.WriteLine($"EchoDiar: screen capture: could not keep the restore token: {e.Message}");
            }
        }
    }

    private static string Key(Kind kind) => kind == Kind.Window ? "window" : "monitor";

    private static JsonObject? Read()
    {
        try
        {
            return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                                      or FormatException)
        {
            return null;
        }
    }
}
