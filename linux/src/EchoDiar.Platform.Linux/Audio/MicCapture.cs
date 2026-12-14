using System.Diagnostics;
using EchoDiar.Core.Audio;
using EchoDiar.Linux.Core.Audio;
using EchoDiar.Platform.Interop;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Captures a microphone (the Pulse source named <c>endpointId</c>, else the default source) through pipewire-pulse at
/// 48 kHz, downmixed to mono Float32. The endpoint ids are Pulse source names (<c>AudioRouteMonitor.ListInputDevices</c>).
/// </summary>
public sealed class MicCapture : ICaptureSource
{
    private readonly DeviceCapture _capture;

    public MicCapture(string? endpointId = null) =>
        _capture = new DeviceCapture("EchoDiar microphone", "Microphone", context => ResolveSource(context, endpointId));

    /// <inheritdoc cref="DeviceCapture.Failed"/>
    public event Action<Exception>? Failed
    {
        add => _capture.Failed += value;
        remove => _capture.Failed -= value;
    }

    /// <summary>The source's description, known once <see cref="Start"/> returns; "Microphone" before.</summary>
    public string Name => _capture.Name;

    /// <summary>The stream rate in Hz, known once <see cref="Start"/> returns.</summary>
    public int SampleRate => _capture.SampleRate;

    /// <inheritdoc cref="DeviceCapture.Format"/>
    public string? Format => _capture.Format;

    /// <inheritdoc cref="DeviceCapture.Start"/>
    public void Start(Action<ReadOnlySpan<float>, long, int> onSamples) => _capture.Start(onSamples);

    public void Stop() => _capture.Stop();

    public void Dispose() => _capture.Dispose();

    /// <summary>The source to record and its description. A default source that is a sink's monitor is no microphone
    /// (classic PulseAudio picks one when no input exists).</summary>
    private static (string Device, string Name) ResolveSource(PulseContext context, string? endpointId)
    {
        var source = endpointId ?? context.Defaults().Source;
        if (string.IsNullOrEmpty(source) || (endpointId is null && source.EndsWith(".monitor", StringComparison.Ordinal)))
            throw new IOException("No microphone is available.");
        var name = context.SourceDescription(source)
            ?? throw new IOException(endpointId is null ? "No microphone is available." : $"The microphone \"{endpointId}\" is not available.");
        return (source, name);
    }
}

/// <summary>
/// One Pulse record stream from a device (a source, or a sink's monitor), shared by <see cref="MicCapture"/> and
/// <see cref="LoopbackCapture.Endpoint"/>: the twin of the Windows CaptureLoop. The device is resolved at
/// <see cref="Start"/> and never followed: a route change makes the engine open a new capture, as on Windows. Blocks
/// come on the Pulse mainloop thread (the capture thread).
/// </summary>
internal sealed class DeviceCapture : ICaptureSource
{
    private readonly string _streamName;
    private readonly Func<PulseContext, (string Device, string Name)> _resolve;
    private PulseContext? _context;
    private PulseRecordStream? _stream;
    private int _ended;
    private bool _disposed;

    /// <param name="name">The <see cref="Name"/> until a start resolves the device's.</param>
    /// <param name="resolve">The device to record and its display name; throws when there is none.</param>
    public DeviceCapture(string streamName, string name, Func<PulseContext, (string Device, string Name)> resolve)
    {
        _streamName = streamName;
        _resolve = resolve;
        Name = name;
    }

    /// <summary>
    /// Raised on the capture thread when capture ends on an error after <see cref="Start"/> returned (device removed,
    /// server gone, callback threw). Without a handler the error is rethrown on a thread-pool thread, which ends the
    /// process: an error is never dropped (as on Windows).
    /// </summary>
    public event Action<Exception>? Failed;

    public string Name { get; private set; }

    public int SampleRate { get; private set; }

    /// <summary>The stream format, known once <see cref="Start"/> returns: rate, channels and sample type.</summary>
    public string? Format { get; private set; }

    /// <summary>
    /// Opens the device and starts capturing; opening errors (no server, no such device) are thrown here as an
    /// <see cref="IOException"/>. <c>onSamples</c> runs on the capture thread, possibly before this returns, with mono
    /// samples (valid only during the call), the block's capture time in 100 ns units of the engine's clock
    /// (<c>Stopwatch.GetElapsedTime(0).Ticks</c>) and the sample rate.
    /// </summary>
    public void Start(Action<ReadOnlySpan<float>, long, int> onSamples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_context is not null) throw new InvalidOperationException("Capture is already running.");

        _ended = 0;
        var context = new PulseContext();
        try
        {
            var (device, name) = _resolve(context);
            context.Failed += () => End(new IOException("The audio server connection was lost."));
            var clock = new CaptureClock(PulseRecordStream.SampleRate, Stopwatch.GetElapsedTime(0).Ticks);
            _stream = new PulseRecordStream(
                context, _streamName, device, monitorSinkInput: null, clock,
                (mono, frame) => onSamples(mono, clock.TimeOf(frame), PulseRecordStream.SampleRate), End);
            Name = name;
            SampleRate = PulseRecordStream.SampleRate;
            Format = $"primary {PulseRecordStream.SampleRate} Hz {PulseRecordStream.Channels} ch float32";
            _context = context;
        }
        catch
        {
            _stream?.Dispose();
            _stream = null;
            context.Dispose();
            throw;
        }
    }

    /// <summary>Stops capturing: the stream is disconnected and the mainloop thread joined. Do not call it from the callback.</summary>
    public void Stop()
    {
        var stream = _stream;
        var context = _context;
        _stream = null;
        _context = null;
        stream?.Dispose();
        context?.Dispose();
    }

    public void Dispose()
    {
        Stop();
        _disposed = true;
    }

    /// <summary>On the mainloop thread: the first error of this run ends it.</summary>
    private void End(Exception error)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        if (Failed is { } failed) failed(error);
        else Pa.Crash(error);
    }
}
