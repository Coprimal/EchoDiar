using EchoDiar.Linux.Core.Audio;

namespace EchoDiar.Linux.Tests.Audio;

// Guards what a route change does to a Linux recording: the engine reopens the mic on InputChanged and InputLost,
// rebuilds system audio on OutputChanged, and closes or reopens the mic on InputMuteChanged, so a missed or wrong event
// records the wrong device, nothing, or a muted mic.
public sealed class AudioRoutesTests
{
    private static readonly AudioDevice Speakers = new("alsa_output.speakers", 40);
    private static readonly AudioDevice Headphones = new("alsa_output.usb-headphones", 41);
    private static readonly AudioSource BuiltIn = new("alsa_input.builtin", 50, "Built-in Microphone", Muted: false, IsMonitor: false);
    private static readonly AudioSource Usb = new("alsa_input.usb-mic", 51, "USB Microphone", Muted: false, IsMonitor: false);
    private static readonly AudioSource SpeakersMonitor = new("alsa_output.speakers.monitor", 52, "Monitor of Speakers", Muted: false, IsMonitor: true);

    private static AudioGraph Graph(string? sink, string? source, params AudioSource[] sources) =>
        new(sink, source, [Speakers, Headphones], [SpeakersMonitor, .. sources]);

    private static AudioRouteEvents Change(AudioGraph before, AudioGraph after, string? pinned = null, bool reconnected = false) =>
        AudioRoutes.Compare(AudioRoutes.Resolve(before, pinned), AudioRoutes.Resolve(after, pinned), after, reconnected);

    [Fact]
    public void ANewDefaultSourceIsAnInputChange() =>
        Assert.Equal(
            AudioRouteEvents.InputChanged,
            Change(Graph(Speakers.Name, BuiltIn.Name, BuiltIn, Usb), Graph(Speakers.Name, Usb.Name, BuiltIn, Usb)));

    [Fact]
    public void ANewDefaultSinkIsAnOutputChange() =>
        Assert.Equal(
            AudioRouteEvents.OutputChanged,
            Change(Graph(Speakers.Name, BuiltIn.Name, BuiltIn), Graph(Headphones.Name, BuiltIn.Name, BuiltIn)));

    [Fact]
    public void APickedMicThatIsUnpluggedIsLostAndInputFollowsTheDefault()
    {
        var before = Graph(Speakers.Name, BuiltIn.Name, BuiltIn, Usb);
        var after = Graph(Speakers.Name, BuiltIn.Name, BuiltIn);
        Assert.Equal(AudioRouteEvents.InputLost, Change(before, after, pinned: Usb.Name));
        Assert.Equal(BuiltIn.Device, AudioRoutes.Resolve(after, Usb.Name).Input);
    }

    [Fact]
    public void APickedMicThatComesBackIsAnInputChange()
    {
        var gone = AudioRoutes.Resolve(Graph(Speakers.Name, BuiltIn.Name, BuiltIn), Usb.Name);
        var back = Graph(Speakers.Name, BuiltIn.Name, BuiltIn, Usb);
        Assert.Equal(AudioRouteEvents.InputChanged, AudioRoutes.Compare(gone, AudioRoutes.Resolve(back, Usb.Name), back, reconnected: false));
    }

    [Fact]
    public void AnInputReAddedUnderANewIndexIsAnInputChangeNotALoss() =>
        Assert.Equal(
            AudioRouteEvents.InputChanged,
            Change(Graph(Speakers.Name, BuiltIn.Name, BuiltIn), Graph(Speakers.Name, BuiltIn.Name, BuiltIn with { Index = 60 })));

    [Fact]
    public void AReconnectThatRenumbersAPickedMicReopensItNotTheDefault()
    {
        var before = Graph(Speakers.Name, BuiltIn.Name, BuiltIn, Usb);
        var after = new AudioGraph(
            Speakers.Name, BuiltIn.Name, [Speakers with { Index = 70 }, Headphones],
            [SpeakersMonitor, BuiltIn with { Index = 71 }, Usb with { Index = 72 }]);
        Assert.Equal(
            AudioRouteEvents.InputChanged | AudioRouteEvents.OutputChanged,
            Change(before, after, pinned: Usb.Name, reconnected: true));
        Assert.Equal(Usb.Name, AudioRoutes.Resolve(after, Usb.Name).Input?.Name);
    }

    [Fact]
    public void MutingTheInputInUseIsOnlyAMuteChange() =>
        Assert.Equal(
            AudioRouteEvents.InputMuteChanged,
            Change(Graph(Speakers.Name, BuiltIn.Name, BuiltIn), Graph(Speakers.Name, BuiltIn.Name, BuiltIn with { Muted = true })));

    [Fact]
    public void ADefaultSourceThatIsAMonitorIsNoInput() =>
        Assert.Null(AudioRoutes.Resolve(Graph(Speakers.Name, SpeakersMonitor.Name, BuiltIn), null).Input);

    [Fact]
    public void AReconnectReportsTheInputAndOutputThatStillExist()
    {
        var graph = Graph(Speakers.Name, BuiltIn.Name, BuiltIn);
        Assert.Equal(AudioRouteEvents.InputChanged | AudioRouteEvents.OutputChanged, Change(graph, graph, reconnected: true));
        Assert.Equal(AudioRouteEvents.None, Change(graph, graph));
    }

    [Theory]
    [InlineData(false, 0u, true)]
    [InlineData(false, 65u, true)]
    [InlineData(false, 66u, false)]
    [InlineData(false, AudioRoutes.VolumeNorm, false)]
    [InlineData(true, AudioRoutes.VolumeNorm, true)]
    public void SilentIsMutedOrAVolumeOfAtMostATenthOfAPercent(bool mute, uint volume, bool silent) =>
        Assert.Equal(silent, AudioRoutes.IsSilent(mute, volume));
}
