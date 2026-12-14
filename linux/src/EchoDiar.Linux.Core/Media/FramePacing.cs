namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The file time the screen recorder offers a new picture at (<c>VideoTimeline.Frame</c>), so that while the source
/// delivers at least one new frame per interval, the pictures taken are exactly one frame interval apart and each
/// constant-frame-rate frame (<see cref="ConstantFrameRate"/>) gets a picture of its own.
/// </summary>
/// <remarks>
/// The recorder's timer ticks about every half interval, in whole milliseconds and a little late, and the timeline
/// drops a picture less than one interval after the one it holds. Offered at the tick's own time, the pictures taken
/// are one interval apart or more, more on average, so fewer pictures than frames are written and frames repeat
/// (9.4: 2.9 % at 30 fps). Instead, a picture seen between one and two intervals after the held one is offered at
/// exactly one interval after it: never later than the tick, so the timeline's times never run ahead of the file time
/// (the stop pad, a screen-off and the long holds stay as they were). Earlier, the tick's time (the timeline drops it and
/// the next tick offers it again); later (the source or the timer fell behind), the tick's time, so the pictures never
/// lead the tick by a whole interval.
/// </remarks>
public static class FramePacing
{
    /// <summary>
    /// The time to offer a new picture seen at <paramref name="time"/> while the timeline holds a real picture at
    /// <paramref name="held"/>. <paramref name="frameInterval"/> must be the timeline's own <c>FrameInterval</c>: the
    /// paced time is the same sum the timeline compares with, so it is taken.
    /// </summary>
    public static double Offer(double time, double held, double frameInterval)
    {
        var since = time - held;
        return since >= frameInterval && since < frameInterval * 2 ? held + frameInterval : time;
    }
}
