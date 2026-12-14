using EchoDiar.Core.Audio;
using EchoDiar.Linux.Core.Audio;
using EchoDiar.Platform.Interop;

namespace EchoDiar.Platform.Audio;

/// <summary>An input (a Pulse source that is not a sink's monitor): its source name (for <see cref="MicCapture"/>) and description.</summary>
public readonly record struct AudioInputDevice(string Id, string Name);

/// <summary>
/// Route changes during a recording (the Linux twin of the Windows AudioRouteMonitor), from the Pulse graph's events
/// (<see cref="PulseGraph"/>: sinks, sources and the server's defaults): default device changes, added and removed
/// devices, and the mute and volume of the input in use. Events within 300 ms are coalesced and the routes are compared
/// as a whole (<see cref="AudioRoutes"/>).
/// <para>
/// The input in use is the picked source while it exists, else the default source unless that is a sink's monitor (as
/// <see cref="MicCapture"/>); the output is the default sink (as <see cref="LoopbackCapture.Endpoint"/>). A device's
/// sample rate is not followed: Pulse streams resample, so a format change does not break a capture. When the server
/// connection is replaced (pipewire-pulse restarted), every capture on the old one has ended, so the input and output
/// that still exist are reported as changed.
/// </para>
/// <para>
/// Events are raised on a thread-pool thread, outside any lock; a handler must not throw and should hop to its
/// owner's own serialization. One can still arrive shortly after <see cref="Stop"/> returns, so a handler checks its
/// own session generation.
/// </para>
/// </summary>
public sealed class AudioRouteMonitor : IAudioRouteSource, IDisposable
{
    private static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(300);

    private readonly Lock _gate = new(); // serializes Start, Stop and Dispose
    private readonly Lock _lock = new(); // the state shared with the coalescing timer
    private readonly Timer _timer;
    private IDisposable? _listening;
    private int _pending;
    private volatile bool _running;
    private string? _pinnedId;
    private AudioRouteState _routes;
    private long _connection;
    private volatile bool _inputMuted; // written under _lock, read without it
    private bool _disposed;

    /// <summary>Connects nothing: the graph is read from <see cref="Start"/> on.</summary>
    public AudioRouteMonitor() => _timer = new Timer(_ => Evaluate());

    /// <summary>The default output (sink) changed.</summary>
    public event Action? OutputChanged;

    /// <summary>The input in use was replaced (a new default, or the picked source is back).</summary>
    public event Action? InputChanged;

    /// <summary>The input in use was removed or unplugged; input now follows the default.</summary>
    public event Action? InputLost;

    /// <summary><see cref="InputMuted"/> flipped.</summary>
    public event Action? InputMuteChanged;

    /// <summary>
    /// The input in use is muted or at volume 0; false when stopped. The value cached by the last start or evaluation:
    /// no query, no lock.
    /// </summary>
    public bool InputMuted => _inputMuted;

    /// <summary>
    /// Diagnostics (null: none): each start and evaluation as a line. Called on thread-pool threads, inside the
    /// monitor's lock: it must be quick and never throw.
    /// </summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// Starts listening, after stopping any previous run. <paramref name="inputEndpointId"/>: the picked mic's source
    /// name (null = the default input). Reads the routes before it returns, so <see cref="InputMuted"/> is current.
    /// Returns false, staying stopped, when there is no audio server.
    /// </summary>
    public bool Start(string? inputEndpointId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopLocked();
            // Before the first read, so no change in between is missed (one before _running is absorbed, as on Windows).
            _listening = PulseGraph.Listen(OnGraphEvent);
            try
            {
                var (graph, connection) = ReadGraph();
                var routes = AudioRoutes.Resolve(graph, inputEndpointId);
                lock (_lock)
                {
                    _pinnedId = inputEndpointId;
                    _routes = routes;
                    _connection = connection;
                    _inputMuted = routes.InputMuted;
                    _running = true;
                }
                Log?.Invoke($"route monitor: start, picked {inputEndpointId ?? "none (default)"}, {routes}");
                return true;
            }
            catch (IOException e)
            {
                _listening.Dispose();
                _listening = null;
                Log?.Invoke($"route monitor: start failed, {e.Message}");
                return false;
            }
        }
    }

    /// <summary>Stops the events and the coalescing timer. Safe to call repeatedly.</summary>
    public void Stop()
    {
        lock (_gate) StopLocked();
        Log?.Invoke("route monitor: stop");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
            _timer.Dispose();
        }
    }

    /// <summary>
    /// The inputs: every source that is not a sink's monitor, with its description. No audio server gives an empty
    /// list. Blocking: call off the UI thread.
    /// </summary>
    public static IReadOnlyList<AudioInputDevice> ListInputDevices()
    {
        try
        {
            return PulseGraph.Query(context => context.Sources())
                .Where(source => !source.IsMonitor)
                .Select(source => new AudioInputDevice(source.Name, source.Description))
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

    private void StopLocked()
    {
        lock (_lock)
        {
            _running = false;
            _inputMuted = false;
        }
        _listening?.Dispose();
        _listening = null;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        Volatile.Write(ref _pending, 0);
    }

    /// <summary>The graph and the connection it was read on. Throws an <see cref="IOException"/> without a server.</summary>
    private static (AudioGraph Graph, long Connection) ReadGraph() => PulseGraph.Query(context =>
    {
        var (sink, source) = context.Defaults();
        var sinks = context.SinkNames().Select(s => new AudioDevice(s.Value, s.Key)).ToList();
        return (new AudioGraph(sink, source, sinks, context.Sources()), PulseGraph.Connection);
    });

    /// <summary>
    /// A graph event (mainloop or timer thread): while the monitor runs, the first event of a burst arms the timer;
    /// the others until it fires are absorbed. No query, no lock, no throw.
    /// </summary>
    private void OnGraphEvent(int facility)
    {
        if (facility is not (Pa.FacilitySink or Pa.FacilitySource or Pa.FacilityServer or PulseGraph.ConnectionEvent)) return;
        try
        {
            if (_running && Interlocked.Exchange(ref _pending, 1) == 0) _timer.Change(Coalesce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile: nothing to evaluate.
        }
    }

    /// <summary>The coalescing timer's callback (thread pool): compares the routes with the last ones.</summary>
    private void Evaluate()
    {
        var events = AudioRouteEvents.None;
        try
        {
            lock (_lock)
            {
                Volatile.Write(ref _pending, 0); // an event from now on schedules another evaluation
                if (!_running) return;
                var (graph, connection) = ReadGraph();
                var routes = AudioRoutes.Resolve(graph, _pinnedId);
                events = AudioRoutes.Compare(_routes, routes, graph, reconnected: connection != _connection);
                Log?.Invoke($"route monitor: evaluate, {_routes} -> {routes}, connection {_connection} -> {connection}, raises [{events}]");
                _routes = routes;
                _connection = connection;
                _inputMuted = routes.InputMuted;
            }
        }
        catch (Exception e)
        {
            // No server meanwhile: the reconnect (a connection event) evaluates again. An exception out of a timer
            // callback ends the process.
            Log?.Invoke($"route monitor: evaluate failed, {e.GetType().Name} {e.Message}");
            return;
        }
        if (events.HasFlag(AudioRouteEvents.InputLost)) InputLost?.Invoke();
        else if (events.HasFlag(AudioRouteEvents.InputChanged)) InputChanged?.Invoke();
        if (events.HasFlag(AudioRouteEvents.OutputChanged)) OutputChanged?.Invoke();
        if (events.HasFlag(AudioRouteEvents.InputMuteChanged)) InputMuteChanged?.Invoke();
    }
}
