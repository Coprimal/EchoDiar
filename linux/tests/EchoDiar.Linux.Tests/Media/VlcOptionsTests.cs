using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards the 6.4 finding: a libVLC stream that EchoDiar muted was saved by WirePlumber under media.role Movie and every
// later stream with that role started muted. The instances must never give a stream a role shared with other apps, and
// the video pane's instance must have no audio stream at all.
public sealed class VlcOptionsTests
{
    [Fact]
    public void TheAudioPlayerHasNoVideoItsStereoModeAndNoSharedRole()
    {
        Assert.Equal(["--no-video", "--stereo-mode=7", "--role=none"], VlcOptions.AudioPlayer(7));
    }

    [Fact]
    public void TheVideoPaneKeepsUnosArgumentsAndHasNoAudio()
    {
        var arguments = VlcOptions.VideoPane(["--start-paused"]);

        Assert.Equal(["--start-paused", "--no-audio", "--aout=adummy", "--role=none"], arguments);
    }

    [Fact]
    public void TheVideoPaneDropsAudioArgumentsFromUno()
    {
        var arguments = VlcOptions.VideoPane(["--audio", "--aout=pulse", "--role=video", "--start-paused"]);

        Assert.Equal(["--start-paused", "--no-audio", "--aout=adummy", "--role=none"], arguments);
    }
}
