using System.Diagnostics;
using EchoDiar.Platform.Interop;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Whether the recorded app's process tree (the group's root and its descendants now) has a source output that is not
/// corked (<see cref="IsRunningInput"/>: it records a microphone) or a sink input that is not corked
/// (<see cref="IsRunningOutput"/>: it plays), the Linux twin of the Windows ProcessActivityWatch
/// (<see cref="PulseSessionWatch"/>: stream events and a 2 s poll, refreshes debounced by 500 ms). Feeds the end
/// monitor: <c>SourceActive(IsRunning)</c>. Without an audio server both flags are false.
/// <para>
/// <see cref="Changed"/> is raised once after the first read, then whenever either flag changes, on a thread-pool
/// thread, one at a time, outside the watch's lock. A handler must not block (dispatch to the UI thread); it may call
/// <see cref="Stop"/>. None is raised once <see cref="Stop"/> has begun (one already running may still finish).
/// </para>
/// </summary>
public sealed class ProcessActivityWatch : IDisposable
{
    private readonly PulseSessionWatch _watch;
    private (bool Input, bool Output)? _last; // the last read, inside the watch's lock
    private volatile bool _input;
    private volatile bool _output;

    /// <param name="rootPid">The recording's group root (<c>AudioProcessGroup.RootPid</c>).</param>
    public ProcessActivityWatch(int rootPid)
    {
        RootPid = rootPid;
        _watch = new PulseSessionWatch(Refresh, () => _last = null, log => Log?.Invoke(log));
    }

    public int RootPid { get; }

    /// <summary>A process of the tree records a microphone. False before the first read.</summary>
    public bool IsRunningInput => _input;

    /// <summary>A process of the tree plays audio. False before the first read.</summary>
    public bool IsRunningOutput => _output;

    /// <summary>Input or output runs: Swift's single flag, <c>SourceActive</c>.</summary>
    public bool IsRunning => _input || _output;

    /// <summary>The first read, then a change of <see cref="IsRunningInput"/> or <see cref="IsRunningOutput"/>.</summary>
    public event Action<ProcessActivityWatch>? Changed;

    /// <summary>Diagnostics (null: none): quick, never throws; called on thread-pool threads inside the lock.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Starts watching; the first read runs on the thread pool at once. Does not block. Safe to call repeatedly.</summary>
    public void Start() => _watch.Start();

    /// <summary>Stops watching; the flags keep their last value.</summary>
    public void Stop() => _watch.Stop();

    public void Dispose() => _watch.Dispose();

    /// <summary>The watch's refresh (inside its lock).</summary>
    private IReadOnlyList<Action> Refresh(IReadOnlyList<AppSession> sessions)
    {
        var active = sessions.Where(s => s.Active && RootPid > 0 && PulseGraph.InTree(s.Pid, RootPid)).ToList();
        var now = (Input: active.Any(s => s.Capture), Output: active.Any(s => !s.Capture));
        if (_last == now) return [];
        _last = now;
        _input = now.Input;
        _output = now.Output;
        Log?.Invoke($"activity watch: root {RootPid} input {now.Input} output {now.Output}");
        return [() => Changed?.Invoke(this)];
    }
}

/// <summary>An app's stream: its process, direction (a source output on a microphone, else a sink input) and whether it runs (not corked).</summary>
internal readonly record struct AppSession(int Pid, bool Capture, bool Active);

/// <summary>
/// The app streams of the Pulse graph (the Linux twin of the Windows AudioSessionWatch): sink inputs, and source
/// outputs on sources that are not a sink's monitor (a capture of what plays is no microphone). A stream event
/// (<see cref="PulseGraph"/>) schedules one refresh 500 ms later (later ones meanwhile are absorbed); a 2 s poll schedules
/// one too, as the safety net, and is what reconnects after the server is lost; <see cref="RefreshAfter"/> is the
/// owner's own deadline. A refresh reads the streams and hands them to the owner's refresh; without a server that list
/// is empty.
/// <para>
/// Threading: the owner's refresh runs inside the watch's lock on a thread-pool thread; the actions it returns run
/// afterwards outside that lock on the same thread, in order (one refresh's actions never interleave with another's),
/// and are skipped once a <see cref="Stop"/> has begun (one already running may still finish after Stop returns). Graph
/// events only arm the debounce timer: no query, no lock, no throw.
/// </para>
/// </summary>
internal sealed class PulseSessionWatch : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly Func<IReadOnlyList<AppSession>, IReadOnlyList<Action>> _refresh;
    private readonly Action _stopped;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new(); // _running, the listener and the owner's state
    private readonly Lock _raise = new(); // keeps each refresh's actions in order, outside _lock
    private readonly Timer _debounce;
    private readonly Timer _poll;
    private readonly Timer _deadline;
    private IDisposable? _listening;
    private int _pending;
    private volatile bool _running;
    private long _generation;
    private bool _disposed;

    /// <param name="refresh">The owner's refresh, inside the watch's lock: the streams now, and the events it raises
    /// (run after the lock is released).</param>
    /// <param name="stopped">The owner forgets its state, inside the watch's lock, when a run stops.</param>
    /// <param name="log">Diagnostics: quick, never throws (called inside the lock).</param>
    public PulseSessionWatch(
        Func<IReadOnlyList<AppSession>, IReadOnlyList<Action>> refresh, Action stopped, Action<string>? log)
    {
        _refresh = refresh;
        _stopped = stopped;
        _log = log;
        _debounce = new Timer(_ => Refresh(debounced: true));
        _poll = new Timer(_ => Schedule());
        _deadline = new Timer(_ => Refresh(debounced: false));
    }

    /// <summary>Starts the poll and the first refresh (at once, on the thread pool). Does not block. Safe to call repeatedly.</summary>
    public void Start()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running) return;
            _running = true;
            Interlocked.Increment(ref _generation);
            _listening = PulseGraph.Listen(OnGraphEvent);
            _poll.Change(PollInterval, PollInterval);
            Volatile.Write(ref _pending, 1);
            _debounce.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Stops listening and polling, and calls the owner's stopped action; no owner refresh or action starts afterwards
    /// (one already running may finish). Safe to call repeatedly, and from an owner's action.
    /// </summary>
    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    /// <summary>Stops, and disposes the timers.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
        _debounce.Dispose();
        _poll.Dispose();
        _deadline.Dispose();
    }

    /// <summary>A refresh (not debounced) after <paramref name="delay"/>, replacing an earlier request: the owner's own deadline.</summary>
    public void RefreshAfter(TimeSpan delay)
    {
        lock (_lock)
        {
            if (_running) _deadline.Change(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A stream event (mainloop or timer thread): no query, no lock, no throw.</summary>
    private void OnGraphEvent(int facility)
    {
        if (facility is Pa.FacilitySinkInput or Pa.FacilitySourceOutput or Pa.FacilitySource or PulseGraph.ConnectionEvent)
            Schedule();
    }

    /// <summary>An event or a poll tick: the first one arms the debounce timer, the others until it fires are absorbed.</summary>
    private void Schedule()
    {
        try
        {
            if (_running && Interlocked.Exchange(ref _pending, 1) == 0) _debounce.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile: nothing to refresh.
        }
    }

    /// <summary>A timer's callback (thread pool).</summary>
    private void Refresh(bool debounced)
    {
        // Taken before _lock: a later refresh waits here until this one's actions ran, so events stay in order.
        lock (_raise)
        {
            IReadOnlyList<Action> actions;
            long generation;
            try
            {
                lock (_lock)
                {
                    if (debounced) Volatile.Write(ref _pending, 0); // an event from now on schedules another refresh
                    if (!_running) return;
                    generation = Interlocked.Read(ref _generation);
                    actions = _refresh(Sessions());
                }
            }
            catch (Exception e)
            {
                // An exception out of a timer callback ends the process; the next poll refreshes again.
                _log?.Invoke($"session watch: refresh failed, {e.GetType().Name} {e.Message}");
                return;
            }
            Raise(actions, generation);
        }
    }

    private void Raise(IReadOnlyList<Action> actions, long generation)
    {
        foreach (var action in actions)
        {
            if (!_running || Interlocked.Read(ref _generation) != generation) return; // stopped meanwhile
            try
            {
                action();
            }
            catch (Exception e)
            {
                // A handler that throws must not end the process (timer thread) or skip the next event.
                _log?.Invoke($"session watch: a handler threw, {e.GetType().Name} {e.Message}");
            }
        }
    }

    private void StopLocked()
    {
        if (!_running) return;
        _running = false;
        Interlocked.Increment(ref _generation);
        _listening?.Dispose();
        _listening = null;
        _poll.Change(Timeout.Infinite, Timeout.Infinite);
        _debounce.Change(Timeout.Infinite, Timeout.Infinite);
        _deadline.Change(Timeout.Infinite, Timeout.Infinite);
        Volatile.Write(ref _pending, 0);
        _stopped();
    }

    /// <summary>The app streams now, with a PID; empty without an audio server.</summary>
    private List<AppSession> Sessions()
    {
        try
        {
            return PulseGraph.Query(context =>
            {
                var clients = context.Clients();
                var monitors = context.Sources().Where(s => s.IsMonitor).Select(s => s.Index).ToHashSet();
                var sessions = new List<AppSession>();
                foreach (var input in context.SinkInputs())
                {
                    if (PulseGraph.Attributed(input.Index, input.Props, input.Client, clients).Pid is { } pid)
                        sessions.Add(new AppSession(pid, Capture: false, Active: !input.Corked));
                }
                foreach (var output in context.SourceOutputs())
                {
                    if (monitors.Contains(output.Source)) continue;
                    if (PulseGraph.Attributed(output.Index, output.Props, output.Client, clients).Pid is { } pid)
                        sessions.Add(new AppSession(pid, Capture: true, Active: !output.Corked));
                }
                return sessions;
            });
        }
        catch (IOException e)
        {
            _log?.Invoke($"session watch: no audio server, {e.Message}");
            return [];
        }
    }

    /// <summary>Milliseconds-precise monotonic time, for the owners' deadlines.</summary>
    public static TimeSpan Now => Stopwatch.GetElapsedTime(0);
}
