#if DEBUG
// Linux stand-ins for the Windows-only DEBUG harnesses that App.xaml.cs calls (windows/src/EchoDiar.App/Debug/
// CaptureProbe.cs and CalendarProbe.cs, which also holds CalendarSeed): they drive WASAPI, Windows.Graphics.Capture,
// user32 and the Windows appointment store. Not twins: the head excludes those files and these never run a harness.
namespace EchoDiar.App;

// LINUX-PERMANENT: Windows-only debug harness (--capture-probe, --native-probe, --screen-probe).
internal static class CaptureProbe
{
    public static bool TryRun(string[] commandLine, Action exit) => false;
}

// LINUX-PERMANENT: Windows-only debug harness (--calendar-probe).
internal static class CalendarProbe
{
    public static bool TryRun(string[] commandLine, Action exit) => false;
}

// LINUX-PERMANENT: Windows-only debug harness (--seed-event).
internal static class CalendarSeed
{
    public static bool TryRun(string[] commandLine, Action exit) => false;
}
#endif
