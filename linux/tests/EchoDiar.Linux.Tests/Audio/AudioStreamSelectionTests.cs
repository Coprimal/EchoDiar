using EchoDiar.Linux.Core.Audio;

namespace EchoDiar.Linux.Tests.Audio;

// Guards per-app capture on Linux: the PID a stream is attributed to and the process tree decide which sink inputs
// "one app" (include tree) and "all system audio except EchoDiar" (exclude tree) record, so a wrong PID records the
// wrong app. Property values are the ones measured in spike 2 (spikes/2-audio.md).
public sealed class AudioStreamSelectionTests
{
    // 1 ── 100 (bash, the tree root) ─┬─ 101 (pw-play) ── 103 (its child)
    //    │                            └─ 102 (pw-play, no stream)
    //    └─ 200 (another app)
    // 300 ⇄ 301: a parent cycle (pid reuse). 999 has exited (no parent known).
    private static readonly Dictionary<int, int> Parents = new()
    {
        [1] = 0, [100] = 1, [101] = 100, [102] = 100, [103] = 101, [200] = 1, [300] = 301, [301] = 300,
    };

    private static readonly AudioStream[] Streams =
    [
        new(Index: 1, Pid: 101),
        new(Index: 2, Pid: 103),
        new(Index: 3, Pid: 200),
        new(Index: 4, Pid: null),
        new(Index: 5, Pid: 300),
        new(Index: 6, Pid: 100),
        new(Index: 7, Pid: 999),
    ];

    private static int? ParentOf(int pid) => Parents.TryGetValue(pid, out var parent) ? parent : null;

    private static uint[] Selected(ProcessLoopbackMode mode) =>
        AudioStreamSelection.Select(Streams, rootPid: 100, mode, ParentOf).Select(s => s.Index).ToArray();

    [Fact]
    public void IncludeTreeTakesTheRootAndItsDescendantsButNeverAStreamWithoutPid() =>
        Assert.Equal([1u, 2u, 6u], Selected(ProcessLoopbackMode.IncludeTargetProcessTree));

    [Fact]
    public void ExcludeTreeTakesEveryOtherStreamIncludingThoseWithoutPid() =>
        Assert.Equal([3u, 4u, 5u, 7u], Selected(ProcessLoopbackMode.ExcludeTargetProcessTree));

    [Theory]
    // Native client (pw-play): both keys are the real PID.
    [InlineData("", "application.process.id=5270;pipewire.sec.pid=5270", 5270)]
    // Pulse-protocol snap client (Firefox snap): sec.pid is pipewire-pulse (1581), application.process.id the host PID.
    [InlineData("", "application.process.id=5374;pipewire.sec.pid=1581;pipewire.snap.id=firefox;pipewire.access=unrestricted", 5374)]
    // Portal-sandboxed native client (Flatpak): application.process.id is a sandbox PID, sec.pid the host PID.
    [InlineData("", "application.process.id=2;pipewire.sec.pid=4321;pipewire.access.portal.app_id=org.example.App", 4321)]
    [InlineData("", "application.process.id=2;pipewire.sec.pid=4321;pipewire.access=portal", 4321)]
    // The client's keys win over the stream's: the server sets them on the client object.
    [InlineData("application.process.id=7", "application.process.id=5270", 5270)]
    [InlineData("application.process.id=5270", null, 5270)]
    // Not attributable: no PID, or one that is not a positive number.
    [InlineData("", "pipewire.sec.pid=1581", null)]
    [InlineData("", "application.process.id=0", null)]
    [InlineData("", "application.process.id=abc", null)]
    // Only plain digits: the value is client-controlled.
    [InlineData("", "application.process.id= 12", null)]
    [InlineData("", "application.process.id=+12", null)]
    [InlineData("", "application.process.id=1,2", null)]
    public void ResolvesThePidOfTheClientPerThePipeWireRule(string stream, string? client, int? expected) =>
        Assert.Equal(expected, AudioStreamSelection.ResolvePid(Props(stream), client is null ? null : Props(client)));

    private static Dictionary<string, string> Props(string pairs) =>
        pairs.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => kv[0], kv => kv[1]);
}
