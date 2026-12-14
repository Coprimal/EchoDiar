using System.Diagnostics;
using EchoDiar.Core.Audio;
using EchoDiar.Linux.Core.Audio;
using EchoDiar.Platform.Interop;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Captures what apps play, downmixed to mono Float32 at 48 kHz: one process tree, everything except one process tree
/// (both through one monitor stream per playing stream, mixed), or the whole default sink (its monitor).
/// </summary>
public sealed class LoopbackCapture : ICaptureSource
{
    private readonly ICaptureSource _capture;

    private LoopbackCapture(ICaptureSource capture) => _capture = capture;

    /// <summary>Audio played by <paramref name="pid"/> and its child processes.</summary>
    /// <param name="name">The app's display name (the group's name) for <see cref="Name"/>; null gives "Process &lt;pid&gt;".</param>
    public static LoopbackCapture ForProcessTree(int pid, string? name = null) =>
        new(new ProcessTreeCapture(pid, ProcessLoopbackMode.IncludeTargetProcessTree, name ?? $"Process {pid}"));

    /// <summary>All system audio except what <paramref name="ownPid"/> and its child processes play.</summary>
    public static LoopbackCapture AllExcept(int ownPid) =>
        new(new ProcessTreeCapture(ownPid, ProcessLoopbackMode.ExcludeTargetProcessTree, "All system audio"));

    /// <summary>
    /// The default sink's monitor: the fallback when process loopback fails. It also captures EchoDiar's own playback.
    /// <see cref="Name"/> is the sink's description.
    /// </summary>
    public static LoopbackCapture Endpoint() =>
        new(new DeviceCapture("EchoDiar system audio", "System audio", ResolveDefaultMonitor));

    /// <summary>What is captured: "All system audio", the app's name, or the sink's description (known once
    /// <see cref="Start"/> returns).</summary>
    public string Name => _capture.Name;

    /// <summary>
    /// Raised on the capture thread when capture ends on an error after <see cref="Start"/> returned (the audio server
    /// is gone, the callback threw). Without a handler the error ends the process, as on Windows.
    /// </summary>
    public event Action<Exception>? Failed
    {
        add => _capture.Failed += value;
        remove => _capture.Failed -= value;
    }

    /// <summary>The stream rate in Hz, known once <see cref="Start"/> returns.</summary>
    public int SampleRate => _capture.SampleRate;

    /// <inheritdoc cref="DeviceCapture.Start"/>
    public void Start(Action<ReadOnlySpan<float>, long, int> onSamples) => _capture.Start(onSamples);

    public void Stop() => _capture.Stop();

    public void Dispose() => _capture.Dispose();

    private static (string Device, string Name) ResolveDefaultMonitor(PulseContext context)
    {
        var sink = context.Defaults().Sink;
        if (string.IsNullOrEmpty(sink)) throw new IOException("No audio output is available.");
        var name = context.SinkDescription(sink) ?? throw new IOException("No audio output is available.");
        return (sink + ".monitor", name);
    }
}

/// <summary>
/// Process loopback on Pulse: a monitor stream (<c>pa_stream_set_monitor_stream</c>) per sink input of the selected
/// processes (<see cref="AudioStreamSelection"/>), connected and disconnected as streams come, go or move
/// (<c>pa_context_subscribe</c>), and mixed on one timeline. The capture thread wakes on stream events and every 20 ms:
/// it updates the monitors and hands out the mix 200 ms behind the clock, so every monitor has delivered by then.
/// While no stream is selected nothing is handed out, and the engine's writer pads the channel with silence. A monitor
/// that fails while its stream still plays is retried twice, a second apart. At most <see cref="MaxMonitors"/> streams
/// are recorded. <see cref="Stop"/> hands out the mix up to the stop, once the monitors delivered it (at most
/// <see cref="StopDrainTicks"/> later).
/// </summary>
internal sealed class ProcessTreeCapture : ICaptureSource
{
    private const int Rate = PulseRecordStream.SampleRate;
    private const int HoldbackFrames = Rate / 5; // 200 ms: past the clock's 100 ms hole threshold and 25 ms band
    private const int MixCapacityFrames = Rate * 2;
    private const int PumpIntervalMs = 20;
    private const int MaxAttempts = 3;
    private const int MaxMonitors = 64;
    private static readonly long StopDrainTicks = TimeSpan.FromMilliseconds(250).Ticks;
    private static readonly long RetryDelayTicks = TimeSpan.TicksPerSecond;

    private readonly int _rootPid;
    private readonly ProcessLoopbackMode _mode;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _mixGate = new();
    private readonly Dictionary<uint, SinkInputMonitor> _monitors = new();
    private PulseContext? _context;
    private long _origin;
    private CaptureClock? _timeline;
    private StreamMixer? _mixer;
    private Action<ReadOnlySpan<float>, long, int>? _onSamples;
    private Thread? _thread;
    private volatile bool _stopRequested;
    private long _stopTicks;
    private volatile bool _rescan;
    private volatile bool _contextLost;
    private int _liveMonitors;
    private long _nextRetry = long.MaxValue;
    private bool _disposed;

    public ProcessTreeCapture(int rootPid, ProcessLoopbackMode mode, string name)
    {
        _rootPid = rootPid;
        _mode = mode;
        Name = name;
    }

    /// <inheritdoc cref="DeviceCapture.Failed"/>
    public event Action<Exception>? Failed;

    public string Name { get; }

    public int SampleRate { get; private set; }

    /// <inheritdoc cref="DeviceCapture.Start"/>
    public void Start(Action<ReadOnlySpan<float>, long, int> onSamples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_context is not null) throw new InvalidOperationException("Capture is already running.");

        var context = new PulseContext();
        try
        {
            _context = context;
            _origin = Stopwatch.GetElapsedTime(0).Ticks;
            _timeline = new CaptureClock(Rate, _origin);
            _mixer = new StreamMixer(start: 0, MixCapacityFrames);
            _onSamples = onSamples;
            _stopRequested = false;
            _contextLost = false;
            _rescan = false;
            _nextRetry = long.MaxValue;
            context.Failed += () =>
            {
                _contextLost = true;
                _wake.Set();
            };
            // Before the first listing, so no stream that starts in between is missed.
            context.Subscribe(Pa.SubscriptionMaskSinkInput, (_, _) =>
            {
                _rescan = true;
                _wake.Set();
            });
            Sync();
        }
        catch
        {
            CloseMonitors();
            _context = null;
            context.Dispose();
            throw;
        }
        SampleRate = Rate;
        _thread = new Thread(Pump) { IsBackground = true, Name = "EchoDiar process loopback" };
        _thread.Start();
    }

    /// <summary>
    /// Stops capturing: the capture thread hands out the mix up to now (waiting up to 250 ms for the monitors to deliver
    /// it) and is joined, so no block comes after this returns; then every monitor and the context are disconnected. Do
    /// not call it from the callback.
    /// </summary>
    public void Stop()
    {
        if (_context is null) return;
        if (Thread.CurrentThread == _thread)
            throw new InvalidOperationException("An audio capture cannot be stopped from its own callback.");
        Volatile.Write(ref _stopTicks, Now());
        _stopRequested = true;
        _wake.Set();
        _thread?.Join();
        _thread = null;
        CloseMonitors();
        _context.Dispose();
        _context = null;
    }

    public void Dispose()
    {
        Stop();
        if (!_disposed) _wake.Dispose();
        _disposed = true;
    }

    private void Pump()
    {
        var scratch = new float[Rate / 10];
        try
        {
            while (!_stopRequested)
            {
                _wake.WaitOne(PumpIntervalMs);
                if (_stopRequested) break;
                if (_contextLost) throw new IOException("The audio server connection was lost.");
                if (_rescan || Now() >= _nextRetry)
                {
                    _rescan = false;
                    Sync();
                }
                Deliver(scratch);
            }
            DeliverToStop(scratch);
        }
        catch (Exception error)
        {
            if (Failed is { } failed) failed(error);
            else Pa.Crash(error);
        }
    }

    private static long Now() => Stopwatch.GetElapsedTime(0).Ticks;

    /// <summary>Hands out the mix up to 200 ms ago: everything while monitors run, else only what they left.</summary>
    private void Deliver(float[] scratch)
    {
        var end = _timeline!.FrameAt(Now()) - HoldbackFrames;
        while (true)
        {
            int count;
            long first;
            lock (_mixGate)
            {
                var deliverEnd = Volatile.Read(ref _liveMonitors) > 0 ? end : Math.Min(end, _mixer!.DataEnd);
                first = _mixer!.Next;
                count = _mixer.Take(deliverEnd, scratch);
                if (count == 0) _mixer.Skip(end);
            }
            if (count == 0) return;
            _onSamples!(scratch.AsSpan(0, count), _timeline.TimeOf(first), Rate);
        }
    }

    /// <summary>
    /// At a stop: waits until every live monitor has placed its blocks up to the stop (at most <see cref="StopDrainTicks"/>,
    /// as a silent or corked stream may deliver nothing), then hands out the mix up to there.
    /// </summary>
    private void DeliverToStop(float[] scratch)
    {
        var stopTicks = Volatile.Read(ref _stopTicks);
        var stopFrame = _timeline!.FrameAt(stopTicks);
        while (!_contextLost && Now() < stopTicks + StopDrainTicks)
        {
            lock (_mixGate)
            {
                if (_monitors.Values.All(m => m.Stream is null || m.Ended || m.DataEnd >= stopFrame)) break;
            }
            _wake.WaitOne(PumpIntervalMs / 4);
        }
        while (true)
        {
            int count;
            long first;
            lock (_mixGate)
            {
                first = _mixer!.Next;
                count = _mixer.Take(Math.Min(stopFrame, _mixer.DataEnd), scratch);
            }
            if (count == 0) return;
            _onSamples!(scratch.AsSpan(0, count), _timeline.TimeOf(first), Rate);
        }
    }

    /// <summary>
    /// Lists the sink inputs, selects the tree's (or all but the tree's), and connects a monitor to each new one;
    /// closes the monitors of streams that are gone, no longer selected, or moved to another sink (reconnected there). A
    /// monitor that ended or could not connect while its stream is still listed is retried, at most
    /// <see cref="MaxAttempts"/> connects per stream and sink. On the capture thread, or in <see cref="Start"/> before
    /// it runs.
    /// </summary>
    private void Sync()
    {
        var context = _context!;
        var now = Now();
        var inputs = context.SinkInputs().ToDictionary(input => input.Index);
        // Listed after the sink inputs, so every one of their clients is in it; read again at every sync, so a client's
        // properties are never stale.
        var clients = context.Clients();
        var streams = inputs.Values.Select(input => new AudioStream(
            input.Index, AudioStreamSelection.ResolvePid(input.Props, clients.GetValueOrDefault(input.Client))));
        var selected = AudioStreamSelection.Select(streams, _rootPid, _mode, ProcStat.ParentOf).Select(s => s.Index).ToHashSet();

        foreach (var (index, monitor) in _monitors.ToList())
        {
            if (!selected.Contains(index) || !inputs.TryGetValue(index, out var input) || input.Sink != monitor.Sink)
            {
                monitor.Close();
                _monitors.Remove(index);
            }
            else if (monitor.Ended && monitor.Stream is not null)
            {
                Debug.WriteLine($"EchoDiar: the monitor of sink input {index} ended while it plays (connect {monitor.Attempts} of {MaxAttempts})");
                monitor.Close();
            }
        }

        Dictionary<uint, string>? sinks = null;
        var ignored = 0;
        foreach (var index in selected)
        {
            var input = inputs[index];
            if (!_monitors.TryGetValue(index, out var monitor))
            {
                if (_monitors.Count >= MaxMonitors)
                {
                    ignored++;
                    continue;
                }
                _monitors[index] = monitor = new SinkInputMonitor(input.Sink);
            }
            if (monitor.Stream is not null || monitor.Attempts >= MaxAttempts || now < monitor.RetryAt) continue;
            monitor.Attempts++;
            monitor.RetryAt = now + RetryDelayTicks;
            sinks ??= context.SinkNames();
            if (!sinks.TryGetValue(input.Sink, out var sink)) continue; // not linked to a known sink yet
            monitor.Ended = false;
            try
            {
                monitor.Stream = new PulseRecordStream(
                    context, "EchoDiar app audio", sink + ".monitor", index, new CaptureClock(Rate, _origin),
                    (mono, frame) => MixIn(monitor, mono, frame), _ =>
                    {
                        monitor.Ended = true;
                        _rescan = true;
                        _wake.Set();
                    });
            }
            catch (IOException e)
            {
                // The stream ended meanwhile, or cannot be monitored (yet).
                Debug.WriteLine($"EchoDiar: could not monitor sink input {index} (connect {monitor.Attempts} of {MaxAttempts}): {e.Message}");
            }
        }
        if (ignored > 0) Debug.WriteLine($"EchoDiar: {ignored} more streams are not recorded (at most {MaxMonitors})");

        Volatile.Write(ref _liveMonitors, _monitors.Values.Count(m => m.Stream is not null && !m.Ended));
        _nextRetry = _monitors.Values
            .Where(m => m.Stream is null && m.Attempts < MaxAttempts)
            .Select(m => m.RetryAt)
            .DefaultIfEmpty(long.MaxValue)
            .Min();
    }

    /// <summary>On the mainloop thread.</summary>
    private void MixIn(SinkInputMonitor monitor, ReadOnlySpan<float> mono, long frame)
    {
        lock (_mixGate)
        {
            _mixer!.Add(frame, mono);
            monitor.DataEnd = Math.Max(monitor.DataEnd, frame + mono.Length);
        }
    }

    private void CloseMonitors()
    {
        foreach (var monitor in _monitors.Values) monitor.Close();
        _monitors.Clear();
        Volatile.Write(ref _liveMonitors, 0);
    }

    /// <summary>The monitor of one sink input, on the sink it plays to.</summary>
    private sealed class SinkInputMonitor(uint sink)
    {
        public uint Sink { get; } = sink;

        public PulseRecordStream? Stream { get; set; }

        /// <summary>Connects tried on this sink.</summary>
        public int Attempts { get; set; }

        /// <summary>The earliest time of the next connect (engine clock ticks).</summary>
        public long RetryAt { get; set; }

        public volatile bool Ended;

        /// <summary>The end of the blocks this monitor placed on the timeline; under the mix lock.</summary>
        public long DataEnd { get; set; }

        public void Close()
        {
            Stream?.Dispose();
            Stream = null;
        }
    }
}
