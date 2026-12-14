namespace EchoDiar.Linux.Core.Audio;

/// <summary>
/// Sums the mono blocks of several streams placed on one frame timeline (<see cref="CaptureClock"/>), and hands the mix
/// out in order: the one stream a process-tree capture delivers, as Windows process loopback does. Frames before
/// <see cref="Next"/> (too late) or more than the capacity past it are dropped. Not thread-safe: callers lock.
/// </summary>
public sealed class StreamMixer
{
    private readonly float[] _sum;

    /// <param name="start">The first frame handed out; not negative.</param>
    /// <param name="capacityFrames">How far past <see cref="Next"/> blocks are kept.</param>
    public StreamMixer(long start, int capacityFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityFrames);
        _sum = new float[capacityFrames];
        Next = start;
        DataEnd = start;
    }

    /// <summary>The first frame not handed out yet.</summary>
    public long Next { get; private set; }

    /// <summary>The end of the latest block added (at least the start).</summary>
    public long DataEnd { get; private set; }

    /// <summary>Adds <paramref name="samples"/>, whose first frame is <paramref name="frame"/>, into the mix.</summary>
    public void Add(long frame, ReadOnlySpan<float> samples)
    {
        var from = Math.Max(frame, Next);
        var to = Math.Min(frame + samples.Length, Next + _sum.Length);
        for (var f = from; f < to; f++) _sum[Slot(f)] += samples[(int)(f - frame)];
        DataEnd = Math.Max(DataEnd, to);
    }

    /// <summary>
    /// Hands out the mix from <see cref="Next"/> up to <paramref name="end"/> (exclusive), at most the destination's
    /// length; frames no stream added are silence. Returns the frame count.
    /// </summary>
    public int Take(long end, Span<float> destination)
    {
        var count = (int)Math.Clamp(end - Next, 0, destination.Length);
        for (var i = 0; i < count; i++)
        {
            var slot = Slot(Next + i);
            destination[i] = _sum[slot];
            _sum[slot] = 0;
        }
        Next += count;
        return count;
    }

    /// <summary>Drops the frames before <paramref name="end"/> without handing them out.</summary>
    public void Skip(long end)
    {
        if (end <= Next) return;
        var count = Math.Min(end - Next, _sum.Length);
        for (var i = 0L; i < count; i++) _sum[Slot(Next + i)] = 0;
        Next = end;
        DataEnd = Math.Max(DataEnd, end);
    }

    private int Slot(long frame) => (int)(frame % _sum.Length);
}
