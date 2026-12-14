using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Settings;

// Linux twins of windows/src/EchoDiar.Platform/Audio (AudioCompressor.cs is linked; BrowserWindowTitle is real, in its
// own file). Same public API; until each owner task lands, queries report "unavailable" (false, empty, null) and starts
// or encodes fail the way their contract documents, with a "not available on Linux yet" message. Nothing here throws on
// the startup path.
namespace EchoDiar.Platform.Audio;

public sealed record DetectedMeeting(MeetingApp App, AudioProcessGroup Group, int Pid)
{
    public string Name => App.Name;

    public string Exe => Group.Exe;

    public int RootPid => Group.RootPid;
}

// LINUX-STUB: 12.4
/// <summary>Detects nothing: no meeting is ever reported.</summary>
public sealed class MeetingDetector : IDisposable
{
    public MeetingDetector(IReadOnlyList<MeetingApp>? apps = null) => Apps = apps ?? MeetingApps.Known;

    public event Action<DetectedMeeting>? Detected { add { } remove { } }

    public event Action<DetectedMeeting>? Ended { add { } remove { } }

    public Action<string>? Log { get; set; }

    public IReadOnlyList<MeetingApp> Apps { get; }

    public void Start()
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}
