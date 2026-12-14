using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards the Linux play head (spike 1.9): libVLC's Time moves in 250–500 ms steps, and the playback controller corrects
// the video whenever it is 150 ms from the audio, so a raw or runaway play head seeks the video for nothing.
public sealed class PlayheadClockTests
{
    private const double Cap = 0.6;
    private const double Tolerance = 1e-9;

    [Fact]
    public void WhilePlayingThePositionRunsOnFromTheLastStep()
    {
        var clock = new PlayheadClock(Cap);
        clock.Play(now: 10.0);
        clock.Step(0.25, now: 10.3);

        Assert.Equal(0.35, clock.Position(now: 10.4), Tolerance);
    }

    [Fact]
    public void TheRunOnIsCappedWhenNoStepComes()
    {
        var clock = new PlayheadClock(Cap);
        clock.Play(now: 0);
        clock.Step(1.0, now: 1.0);

        Assert.Equal(1.0 + Cap, clock.Position(now: 3.0), Tolerance);
    }

    [Fact]
    public void ASeekMovesThePositionAtOnceAndALateStepFromBeforeItIsIgnored()
    {
        var clock = new PlayheadClock(Cap);
        clock.Play(now: 0);
        clock.Step(5.0, now: 5.0);

        clock.Reset(20.0, now: 5.1);
        clock.Step(5.0, now: 5.15);

        Assert.Equal(20.1, clock.Position(now: 5.2), Tolerance);
    }

    [Fact]
    public void APauseFreezesThePositionUntilPlayResumesFromIt()
    {
        var clock = new PlayheadClock(Cap);
        clock.Play(now: 0);
        clock.Step(2.0, now: 2.0);

        clock.Pause(now: 2.2);
        clock.Step(1.9, now: 2.3);
        Assert.Equal(2.2, clock.Position(now: 9.0), Tolerance);

        clock.Play(now: 9.0);
        Assert.Equal(2.3, clock.Position(now: 9.1), Tolerance);
    }
}
