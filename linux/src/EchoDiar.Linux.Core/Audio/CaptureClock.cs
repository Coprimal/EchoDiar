namespace EchoDiar.Linux.Core.Audio;

/// <summary>
/// Places a Pulse record stream's blocks on the engine's clock (<c>Stopwatch.GetElapsedTime(0).Ticks</c>, 100 ns units),
/// as a frame index on a timeline whose frame 0 is at <c>originTicks</c>. WASAPI stamps each packet with its capture
/// time; Pulse only says when a block is read. A block read at <c>now</c> ends no later than <c>now</c>, so
/// <c>now - frames</c> is a bound of its first frame, off by the read's latency, which jitters by a PipeWire quantum
/// or more. Blocks follow each other by sample count, and every move of the position is a hole or a cut in the audio,
/// so it moves only for lost frames or a sustained drift: on at once after a hole (a block more than 100 ms behind its
/// bound), else at the end of each 2 s window, when every block of it was more than 25 ms behind its bound (on by the
/// smallest lag: the device is slower) or more than 25 ms ahead (back by the smallest lead: the device is faster).
/// Reads early or late in between move nothing; a drift of tens of ppm takes minutes to need a correction. A pull back
/// makes blocks start before the end of the ones already placed: <see cref="Overlap"/> says how many of a block's
/// first frames to drop, so a stream never covers a frame twice (a mixer would sum them). Not thread-safe: one
/// stream's read callback uses it.
/// </summary>
public sealed class CaptureClock
{
    public const long TicksPerSecond = 10_000_000;

    private readonly long _originTicks;
    private readonly long _holeFrames;
    private readonly long _bandFrames;
    private readonly long _windowFrames;
    private bool _anchored;
    private long _next;
    private long _end;
    private long _windowStart;
    private long _minLag;
    private long _maxLag;

    public CaptureClock(int sampleRate, long originTicks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        SampleRate = sampleRate;
        _originTicks = originTicks;
        _holeFrames = sampleRate / 10; // 100 ms
        _bandFrames = sampleRate / 40; // 25 ms: above one PipeWire quantum (1024 frames at 48 kHz) and the writer's 20 ms
        _windowFrames = sampleRate * 2L; // 2 s
    }

    public int SampleRate { get; }

    /// <summary>How many first frames of the block <see cref="Place"/> placed last repeat frames already placed.</summary>
    public int Overlap { get; private set; }

    /// <summary>The timeline frame at <paramref name="ticks"/> (rounded down).</summary>
    public long FrameAt(long ticks) => (long)((Int128)(ticks - _originTicks) * SampleRate / TicksPerSecond);

    /// <summary>The time of timeline frame <paramref name="frame"/>, in 100 ns units.</summary>
    public long TimeOf(long frame) => _originTicks + (long)((Int128)frame * TicksPerSecond / SampleRate);

    /// <summary>
    /// The timeline frame of the first of <paramref name="frames"/> frames read at <paramref name="nowTicks"/>; the next
    /// block follows them.
    /// </summary>
    public long Place(int frames, long nowTicks)
    {
        var bound = FrameAt(nowTicks) - frames;
        var lag = bound - _next;
        if (!_anchored || lag > _holeFrames)
        {
            if (!_anchored) _end = bound;
            _anchored = true;
            _next = bound;
            StartWindow(bound);
        }
        else
        {
            _minLag = Math.Min(_minLag, lag);
            _maxLag = Math.Max(_maxLag, lag);
            if (bound - _windowStart >= _windowFrames)
            {
                if (_minLag > _bandFrames) _next += _minLag;
                else if (_maxLag < -_bandFrames) _next += _maxLag;
                StartWindow(bound);
            }
        }
        var first = _next;
        _next += frames;
        Overlap = (int)Math.Clamp(_end - first, 0, frames);
        _end = Math.Max(_end, _next);
        return first;
    }

    private void StartWindow(long frame)
    {
        _windowStart = frame;
        _minLag = long.MaxValue;
        _maxLag = long.MinValue;
    }
}
