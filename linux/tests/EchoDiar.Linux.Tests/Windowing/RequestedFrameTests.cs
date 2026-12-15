using EchoDiar.Linux.Core.Windowing;

namespace EchoDiar.Linux.Tests.Windowing;

// Guards the pill's right edge when its content changes twice in a row: the window manager applies a move and a resize a
// moment later, so the second placement must not start from the old position with the new size.
public sealed class RequestedFrameTests
{
    private TimeSpan _now;

    private RequestedFrame New() => new(TimeSpan.FromSeconds(1), () => _now);

    [Fact]
    public void ARequestCountsWhileTheWindowOnlyHasItsNewSize()
    {
        var frame = New();
        frame.Request(new(926, 10, 74, 35));

        Assert.Equal(new WindowFrame(926, 10, 74, 35), frame.Current(new(852, 10, 74, 35)));
    }

    [Fact]
    public void OnceReachedTheWindowsOwnFrameCounts()
    {
        var frame = New();
        frame.Request(new(926, 10, 74, 35));
        Assert.Equal(new WindowFrame(926, 10, 74, 35), frame.Current(new(926, 10, 74, 35)));

        Assert.Equal(new WindowFrame(500, 10, 74, 35), frame.Current(new(500, 10, 74, 35)));
    }

    [Fact]
    public void ARequestTheWindowManagerNeverAppliesExpires()
    {
        var frame = New();
        frame.Request(new(926, 10, 74, 35));
        _now = TimeSpan.FromSeconds(2);

        Assert.Equal(new WindowFrame(852, 10, 148, 35), frame.Current(new(852, 10, 148, 35)));
    }

    [Fact]
    public void ADragReadsTheWindowsOwnFrame()
    {
        var frame = New();
        frame.Request(new(926, 10, 74, 35));
        frame.Drop();

        Assert.Equal(new WindowFrame(852, 10, 148, 35), frame.Current(new(852, 10, 148, 35)));
    }
}
