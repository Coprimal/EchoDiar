using EchoDiar.Platform.Audio;

namespace EchoDiar.Platform.Tests;

// The detector's DEBUG --meeting-app stand-in. Its decisions (MeetingDetection) are tested in EchoDiar.Tests
// (Core/MeetingDetectionTests.cs).
public sealed class MeetingDetectionTests
{
    [Fact]
    public void DebugMeetingAppTakesAGetProcessName()
    {
        var app = MeetingDetector.DebugApp(["echodiar.exe", "--meeting-app", "SoundRec"]);

        Assert.Equal(("SoundRec", "soundrec.exe"), (app?.Name, app?.AppExe));
        Assert.Null(MeetingDetector.DebugApp(["echodiar.exe", "--meeting-app"]));
    }
}
