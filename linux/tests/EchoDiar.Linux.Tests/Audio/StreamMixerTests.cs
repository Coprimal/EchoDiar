using EchoDiar.Linux.Core.Audio;

namespace EchoDiar.Linux.Tests.Audio;

// Guards per-app and "all but EchoDiar" capture on Linux: every app stream is captured on its own and mixed into the
// one system channel, so the mix must sum overlapping streams at their timeline positions, hand frames out once, and
// drop what arrives too late instead of shifting the rest.
public sealed class StreamMixerTests
{
    [Fact]
    public void OverlappingStreamsAreSummedAtTheirPositions()
    {
        var mixer = new StreamMixer(start: 100, capacityFrames: 64);
        mixer.Add(100, [0.25f, 0.25f, 0.25f]);
        mixer.Add(102, [0.5f, 0.5f]);
        var output = new float[8];
        Assert.Equal(5, mixer.Take(105, output));
        Assert.Equal([0.25f, 0.25f, 0.75f, 0.5f, 0f], output[..5]);
        Assert.Equal(105, mixer.Next);
    }

    [Fact]
    public void LateFramesAreDroppedAndTheSlotsAreReused()
    {
        var mixer = new StreamMixer(start: 0, capacityFrames: 4);
        var output = new float[4];
        mixer.Add(0, [1f, 1f]);
        Assert.Equal(2, mixer.Take(2, output));
        mixer.Add(1, [2f, 2f, 2f]); // frame 1 was handed out already
        Assert.Equal(4, mixer.Take(6, output));
        Assert.Equal([2f, 2f, 0f, 0f], output);
    }

    [Fact]
    public void SkipDropsFramesWithoutHandingThemOut()
    {
        var mixer = new StreamMixer(start: 0, capacityFrames: 8);
        mixer.Add(0, [1f, 1f, 1f, 1f]);
        mixer.Skip(3);
        var output = new float[4];
        Assert.Equal(2, mixer.Take(5, output));
        Assert.Equal([1f, 0f], output[..2]);
    }
}
