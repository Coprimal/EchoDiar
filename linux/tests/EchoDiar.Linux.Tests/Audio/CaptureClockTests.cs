using EchoDiar.Linux.Core.Audio;

namespace EchoDiar.Linux.Tests.Audio;

// Guards the timestamps Linux capture hands the engine and the positions the process-tree mixer places blocks at: every
// move is a hole or a cut in the audio, so blocks read early or late must still follow each other by sample count, and
// only lost frames or a sustained drift may move the position.
public sealed class CaptureClockTests
{
    private const int Rate = 48_000;
    private const int Block = 960; // 20 ms
    private const long Origin = 5_000_000_000;

    private static long Ticks(long frame) => Origin + frame * CaptureClock.TicksPerSecond / Rate;

    [Fact]
    public void BlocksReadWithJitterFollowEachOtherBySampleCount()
    {
        var clock = new CaptureClock(Rate, Origin);
        var delays = new[] { 0, 90, 30, 200, 10, 0, 150 }; // frames late, all under 5 ms
        var expected = clock.Place(Block, Ticks(Block));
        for (var i = 1; i < 200; i++)
        {
            var end = (long)(i + 1) * Block;
            var first = clock.Place(Block, Ticks(end + delays[i % delays.Length]));
            expected += Block;
            Assert.Equal(expected, first);
        }
    }

    [Fact]
    public void AHoleMovesTheNextBlockToItsTime()
    {
        var clock = new CaptureClock(Rate, Origin);
        clock.Place(Block, Ticks(Block));
        clock.Place(Block, Ticks(2 * Block));
        // 300 ms of frames never arrived.
        var first = clock.Place(Block, Ticks(3 * Block + 14_400));
        Assert.Equal(2 * Block + 14_400, first);
    }

    [Fact]
    public void ReadsEarlyOrLateWithoutDriftNeverMoveTheStream()
    {
        // VM measurement: single reads 6-20 ms off, and runs of them, made the old 5 ms rule cut and fill the system
        // channel in pairs 2 s apart. Frames late (+) or early (-) of each read; bursts read several blocks at once.
        var clock = new CaptureClock(Rate, Origin);
        var delays = new[] { 0, 288, 0, -288, 0, 960, 0, 0, -960, -500, 0, 700, 700, 700, 700, 0, -900, -900, -900, 0 };
        var bursts = new[] { 1, 1, 1, 1, 1, 1, 1, 2, 1, 1, 1, 1, 1, 4, 1, 1, 1, 1, 3, 1, 1 };
        long end = Block;
        var expected = clock.Place(Block, Ticks(end));
        var size = Block;
        for (var i = 1; i < 5_000; i++)
        {
            var frames = Block * bursts[i % bursts.Length];
            end += frames;
            var first = clock.Place(frames, Ticks(end + delays[i % delays.Length]));
            expected += size;
            size = frames;
            Assert.Equal(expected, first);
            Assert.Equal(0, clock.Overlap);
        }
    }

    [Fact]
    public void AFirstReadLateWithinTheBandRepeatsNothing()
    {
        var clock = new CaptureClock(Rate, Origin);
        var expected = clock.Place(Block, Ticks(Block + 960)); // 20 ms late: every later block looks early
        for (var i = 1; i < 1_000; i++)
        {
            expected += Block;
            Assert.Equal(expected, clock.Place(Block, Ticks((long)(i + 1) * Block)));
            Assert.Equal(0, clock.Overlap);
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(-100)]
    [InlineData(50)]
    [InlineData(-50)]
    public void ARealDriftIsCorrectedWithBoundedErrorAndNoRepeatedFrames(int ppm)
    {
        // An hour of 20 ms blocks from a device ppm fast (+) or slow (-), each read 0-15 ms after its last frame.
        var clock = new CaptureClock(Rate, Origin);
        var random = new Random(ppm + 1_000);
        var scale = 1 + ppm / 1e6;
        long placedEnd = long.MinValue;
        long previousNext = long.MinValue;
        var moves = 0;
        for (var i = 0; i < 180_000; i++)
        {
            var trueFirst = i * Block / scale; // timeline frame where the device captured the block's first frame
            var readAt = trueFirst + Block + random.Next(0, 721);
            var first = clock.Place(Block, Origin + (long)(readAt * CaptureClock.TicksPerSecond / Rate));
            Assert.InRange(first - trueFirst, -(Rate / 40 + Block), Rate / 40 + Block); // within band + one block
            Assert.Equal(first < placedEnd ? (int)Math.Min(placedEnd - first, Block) : 0, clock.Overlap);
            if (i > 0 && first != previousNext) moves++;
            placedEnd = Math.Max(placedEnd, first + Block);
            previousNext = first + Block;
        }
        // 50-100 ppm drift 180-360 ms in an hour: a few corrections of at least the band, not one every few seconds.
        Assert.InRange(moves, 1, Math.Abs(ppm) * 3_600 / 1_000 / 20 + 2);
    }

    [Fact]
    public void APullBackLongerThanABlockDropsFramesOverSeveralBlocks()
    {
        var clock = new CaptureClock(Rate, Origin);
        // Anchored 40 ms late, then on time: after one window every block is 40 ms ahead, so the stream moves back by
        // 40 ms, more than one 20 ms block.
        clock.Place(Block, Ticks(Block + 1_920));
        long end = 2 * Block + 1_920 - Block;
        var dropped = 0;
        for (var i = 1; i < 300; i++)
        {
            var first = clock.Place(Block, Ticks((long)(i + 1) * Block));
            Assert.Equal((int)Math.Clamp(end - first, 0, Block), clock.Overlap);
            dropped += clock.Overlap;
            end = Math.Max(end, first + Block);
        }
        Assert.Equal(1_920, dropped);
    }

    [Fact]
    public void TheFirstBlockRepeatsNothing()
    {
        var clock = new CaptureClock(Rate, Origin);
        Assert.Equal(10 * Block, clock.Place(Block, Ticks(11 * Block)));
        Assert.Equal(0, clock.Overlap);
    }

    [Fact]
    public void TimeOfInvertsFrameAt()
    {
        var clock = new CaptureClock(Rate, Origin);
        Assert.Equal(Origin, clock.TimeOf(0));
        Assert.Equal(Rate * 3_600L, clock.FrameAt(clock.TimeOf(Rate * 3_600L)));
    }
}
