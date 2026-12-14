using System.Globalization;
using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards the video pane's poster (6.4 D): the frame shown at a position is the latest at or before it, so a seek into a
// stretch without frames shows the frame before it, never a later one; the times must reach ffmpeg with a dot in any
// culture (a comma splits its filter graph); the video may only be opened as a QuickTime/MP4 file (no playlist or concat
// list that reads other files); and the poster must cover libVLC only where libVLC shows nothing right.
public sealed class PosterFrameTests
{
    private const string Video = "/home/me/Conversations/a/video.mp4";
    private const string Output = "/tmp/echodiar-poster-1.bmp";

    [Fact]
    public void ItSeeksBeforeThePositionAndKeepsFramesUpToIt()
    {
        var arguments = PosterFrame.Command(Video, TimeSpan.FromSeconds(20), Output).Arguments;

        Assert.Equal(["-noaccurate_seek", "-ss", "18", "-protocol_whitelist", "file", "-format_whitelist",
            "mov,mp4,m4a,3gp,3g2,mj2", "-i", Video], arguments.Skip(Index(arguments, "-noaccurate_seek")).Take(9));
        Assert.Single(arguments, "-i");
        Assert.Equal("trim=end=2.25,showinfo=checksum=0,select=lte(t\\,2)", After(arguments, "-vf"));
        Assert.Equal("1", After(arguments, "-update"));
        Assert.Equal("bmp", After(arguments, "-c:v"));
        Assert.Equal(Output, arguments[^1]);
    }

    [Fact]
    public void ThePositionNearTheStartSeeksToZero()
    {
        var arguments = PosterFrame.Command(Video, TimeSpan.FromSeconds(0.5), Output).Arguments;

        Assert.Equal("0", After(arguments, "-ss"));
        Assert.Equal("trim=end=0.75,showinfo=checksum=0,select=lte(t\\,0.5)", After(arguments, "-vf"));
    }

    [Fact]
    public void TimesUseADotInACommaCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var arguments = PosterFrame.Command(Video, TimeSpan.FromMilliseconds(15260), Output).Arguments;

            Assert.Equal("13.26", After(arguments, "-ss"));
            Assert.Equal("trim=end=2.25,showinfo=checksum=0,select=lte(t\\,2)", After(arguments, "-vf"));
            Assert.Equal(TimeSpan.FromSeconds(1.5), PosterFrame.FrameTime(
                "[Parsed_showinfo_1 @ 0x1] [info] n:   1 pts:    900 pts_time:1.5     duration:20"));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData("[Parsed_showinfo_1 @ 0x764ec29a40] [info] n:   0 pts:  -1800 pts_time:-3      duration:   9116", -3.0)]
    [InlineData("[Parsed_showinfo_1 @ 0x75b0c41bc0] n:  12 pts:   9196 pts_time:15.326667 duration:20", 15.326667)]
    public void AFrameLineGivesItsTime(string line, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), PosterFrame.FrameTime(line));

    [Theory]
    [InlineData("[Parsed_showinfo_1 @ 0x764ec29a40] [info] config in time_base: 1/600, frame_rate: 30/1")]
    [InlineData("[Parsed_showinfo_1 @ 0x764ec29a40] [info]   side data - H.26[45] User Data Unregistered SEI message")]
    [InlineData("[info] Duration: 00:00:21.53, start: 0.000000, bitrate: 1033 kb/s")]
    [InlineData("[error] n: 0 pts: 0 pts_time:0 from another filter")]
    public void OtherLinesGiveNoTime(string line) => Assert.Null(PosterFrame.FrameTime(line));

    [Fact]
    public void AFrameAtOrJustAfterThePositionIsDrawnPromptly()
    {
        var at = TimeSpan.FromSeconds(20);

        Assert.True(PosterFrame.DrawsPromptly([TimeSpan.FromSeconds(19.967), TimeSpan.FromSeconds(20)], at));
        Assert.True(PosterFrame.DrawsPromptly([TimeSpan.FromSeconds(19.967), TimeSpan.FromSeconds(20.033)], at));
    }

    [Fact]
    public void APositionInAStretchWithoutFramesIsNotDrawnPromptly() =>
        Assert.False(PosterFrame.DrawsPromptly([TimeSpan.Zero], TimeSpan.FromSeconds(5)));

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void ThePosterIsNeededWithoutAPictureOrWhenLibVlcLags(bool hasPicture, bool drawsPromptly, bool needed) =>
        Assert.Equal(needed, PosterFrame.Needed(hasPicture, drawsPromptly));

    private static int Index(IReadOnlyList<string> arguments, string option)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == option) return i;
        }
        throw new Xunit.Sdk.XunitException($"{option} is missing");
    }

    private static string After(IReadOnlyList<string> arguments, string option) => arguments[Index(arguments, option) + 1];
}

// Guards when the poster goes: only once libVLC draws again while playing, never on one rise of its count (pictures
// drawn before the seek), never while paused, and an extraction for an older seek is dropped.
public sealed class PosterGateTests
{
    [Fact]
    public void TwoRisesWhilePlayingWithAPictureMeanDrawn()
    {
        var gate = new PosterGate();
        gate.Request();

        Assert.False(gate.Observe(playing: true, hasPicture: true, 10));
        Assert.False(gate.Observe(playing: true, hasPicture: true, 12));
        Assert.False(gate.Observe(playing: true, hasPicture: true, 12));
        Assert.True(gate.Observe(playing: true, hasPicture: true, 19));
        Assert.True(gate.Drawn);
    }

    [Fact]
    public void PausedOrWithoutAPictureItIsNeverDrawn()
    {
        var gate = new PosterGate();
        gate.Request();

        for (var count = 0; count < 10; count++) Assert.False(gate.Observe(playing: false, hasPicture: true, count));
        for (var count = 10; count < 20; count++) Assert.False(gate.Observe(playing: true, hasPicture: false, count));
        Assert.False(gate.Drawn);
    }

    [Fact]
    public void APauseStartsTheCountAgain()
    {
        var gate = new PosterGate();
        gate.Request();
        gate.Observe(playing: true, hasPicture: true, 10);
        gate.Observe(playing: true, hasPicture: true, 11);
        gate.Observe(playing: false, hasPicture: true, 11);

        Assert.False(gate.Observe(playing: true, hasPicture: true, 13));
        Assert.True(gate.Observe(playing: true, hasPicture: true, 20));
    }

    [Fact]
    public void ANewRequestDropsTheOlderTicketAndTheDrawnState()
    {
        var gate = new PosterGate();
        var first = gate.Request();
        gate.Observe(playing: true, hasPicture: true, 1);
        gate.Observe(playing: true, hasPicture: true, 2);
        gate.Observe(playing: true, hasPicture: true, 3);
        Assert.True(gate.Drawn);
        Assert.False(gate.Wants(first));

        var second = gate.Request();

        Assert.False(gate.Drawn);
        Assert.False(gate.Wants(first));
        Assert.True(gate.Wants(second));
    }
}
