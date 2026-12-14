using EchoDiar.Core.Screen;
using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards the screen video's frame timing (9.4: a 1080p30 capture of a 60 fps page repeated 2.9 % of its frames). The
// recorder's timer ticks every half frame interval in whole milliseconds (16 ms at 30 fps, 33 ms at 15 fps), a little
// late each time; each tick with a new source frame offers it to the shared VideoTimeline, whose samples become
// constant-frame-rate frames (ConstantFrameRate). These run that chain with the real timeline and count the frames that
// repeat the picture before them.
public sealed class FramePacingTests
{
    private const double Seconds = 60;

    [Theory]
    [InlineData(30, 16.0, 1000 / 60.0)]
    [InlineData(30, 16.0, 1000 / 30.0)]
    [InlineData(30, 17.2, 1000 / 30.0)]
    [InlineData(15, 33.0, 1000 / 30.0)]
    [InlineData(15, 34.0, 50.0)]
    public void WhileTheSourceKeepsUpEveryFrameHasANewPicture(int fps, double tickMs, double sourceMs)
    {
        var (frames, repeats) = Record(fps, tickMs, sourceMs, anchor: 0, FramePacing.Offer);

        Assert.Equal((long)Math.Round(Seconds * fps), frames);
        Assert.True(repeats * 100 <= frames, $"{repeats} repeats in {frames} frames");
    }

    [Theory]
    [InlineData(30, 16.0, 1000 / 30.0)]
    [InlineData(30, 17.2, 1000 / 30.0)]
    [InlineData(15, 34.0, 50.0)]
    public void OfferedAtTheTicksOwnTimeFramesRepeat(int fps, double tickMs, double sourceMs)
    {
        var (frames, repeats) = Record(fps, tickMs, sourceMs, anchor: 0, (time, _, _) => time);

        Assert.True(repeats * 100 > frames, $"{repeats} repeats in {frames} frames");
    }

    [Fact]
    public void AFirstPictureOnAHalfSlotRepeatsAtMostOnePercent()
    {
        const int fps = 30;
        var (frames, repeats) = Record(fps, 16.0, 1000 / 30.0, anchor: 100.5 / fps, FramePacing.Offer);

        Assert.True(repeats * 100 <= frames, $"{repeats} repeats in {frames} frames");
    }

    /// <summary>
    /// The recorder's feed (ScreenRecorder.OnTick and Feed): ticks <paramref name="tickMs"/> apart on the timer's grid,
    /// each 0 to 2 ms late; a source frame every <paramref name="sourceMs"/>; the first picture at
    /// <paramref name="anchor"/>, which the ticks start from; then each new source frame offered at
    /// <paramref name="offer"/>(tick time, held picture's time, frame interval), kept for the next tick when the timeline
    /// drops it. Returns the frames written and how many repeat the real picture before them.
    /// </summary>
    private static (long Frames, long Repeats) Record(
        int fps, double tickMs, double sourceMs, double anchor, Func<double, double, double, double> offer)
    {
        var timeline = new VideoTimeline(fps);
        var encoder = new ConstantFrameRate(fps);
        var random = new Random(7);
        long held = -1, last = -1, repeats = 0; // picture numbers; -1: the placeholder
        long composed = -1;
        double? heldTime = null;

        void Write(VideoTimeline.Sample sample)
        {
            for (var i = encoder.Advance(sample.Time + sample.Duration); i > 0; i--)
            {
                if (held >= 0 && held == last) repeats++;
                last = held;
            }
        }

        for (var tick = 1; ; tick++)
        {
            var now = anchor + (tick * tickMs + random.NextDouble() * 2) / 1000;
            if (now > anchor + Seconds) break;
            var source = (long)Math.Floor((now - anchor) * 1000 / sourceMs);
            if (source == composed) continue; // no new frame: nothing offered
            var time = heldTime is { } h ? offer(now, h, timeline.FrameInterval) : anchor;
            var step = timeline.Frame(time);
            if (step.Write is { } sample) Write(sample);
            if (!step.Holds) continue;
            held = composed = source;
            heldTime = time;
        }
        if (timeline.Stop(anchor + Seconds) is { } end) Write(end);
        return (encoder.Written - (long)Math.Round(anchor * fps), repeats);
    }
}
