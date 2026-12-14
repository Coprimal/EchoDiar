#if DEBUG
using System.Globalization;
using EchoDiar.App.Services;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Linux.Core.Shell;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.App;

// LINUX-PERMANENT: DEBUG-only harness for the shell helper VM checks (task 7.4); not in Release builds.
/// <summary>
/// <c>ECHODIAR_SHELL_PROBE=1</c> in a Debug build: started once the main instance owns <c>dinh.thi.EchoDiar</c>
/// (AppInstance shim), it exercises <see cref="ShellHelper"/> in the running app for the whole run. It keeps handlers on
/// both events (so the client stays connected), logs state changes, one line per event, the event counts every 5 s, and
/// every 10 s the window list (count and WM classes) plus the real <see cref="BrowserWindowTitle.TitleAsync"/> path for
/// each browser window. Titles are never logged whole: only their length, first 3 characters and the meeting service
/// they match. Lines start with <c>shell probe:</c> (ShellHelper's own lines with <c>shell helper:</c>) and go to stderr
/// (journald) and to the startup trace (Logs/startup.log); per-event lines reach the trace only for the first
/// <see cref="TracedEvents"/> events, since the trace is capped.
/// </summary>
internal static class ShellHelperProbe
{
    private const int TracedEvents = 200;
    private static readonly string[] Browsers = ["firefox", "chrome", "chromium"];

    private static int s_started;
    private static int s_buttons;
    private static int s_geometry;

    public static void StartIfRequested()
    {
        if (Environment.GetEnvironmentVariable("ECHODIAR_SHELL_PROBE") != "1") return;
        if (Interlocked.Exchange(ref s_started, 1) != 0) return;
        ShellHelper.Logger = message => Write($"shell helper: {message}");
        ShellHelper.StateChanged += state => Write($"shell probe: state {state}");
        ShellHelper.ButtonPressed += pressed =>
        {
            var n = Interlocked.Increment(ref s_buttons);
            Event(n + Volatile.Read(ref s_geometry), string.Create(CultureInfo.InvariantCulture,
                $"shell probe: event ButtonPressed {pressed.Button} x {pressed.X} y {pressed.Y} window {pressed.WindowId?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));
        };
        ShellHelper.WindowGeometryChanged += changed =>
        {
            var n = Interlocked.Increment(ref s_geometry);
            var w = changed.Window;
            Event(n + Volatile.Read(ref s_buttons), string.Create(CultureInfo.InvariantCulture,
                $"shell probe: event WindowGeometryChanged window {w.Id} wmClass {w.WmClass} rect {w.Rect.X},{w.Rect.Y} {w.Rect.Width}x{w.Rect.Height}"));
        };
        Write($"shell probe: started, state {ShellHelper.State}");
        _ = Task.Run(RunAsync);
    }

    private static async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        for (var tick = 1; await timer.WaitForNextTickAsync().ConfigureAwait(false); tick++)
        {
            try
            {
                Write($"shell probe: counts ButtonPressed {Volatile.Read(ref s_buttons)} WindowGeometryChanged {Volatile.Read(ref s_geometry)} state {ShellHelper.State}");
                if (tick % 2 == 0) await ListAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Write($"shell probe: failed {e.GetType().Name}");
            }
        }
    }

    private static async Task ListAsync()
    {
        var windows = await ShellHelper.ListWindowsAsync().ConfigureAwait(false);
        if (windows is null)
        {
            Write("shell probe: ListWindows unavailable");
            return;
        }
        Write($"shell probe: ListWindows {windows.Count} windows, wmClasses [{string.Join(", ", windows.Select(w => w.WmClass))}]");
        foreach (var pid in windows.Where(IsBrowser).Select(w => w.Pid).Where(pid => pid > 0).Distinct())
        {
            var wmClass = windows.First(w => w.Pid == pid && IsBrowser(w)).WmClass;
            var group = new AudioProcessGroup(wmClass, wmClass, pid, [pid], NeedsGlobalTap: false);
            var title = await BrowserWindowTitle.TitleAsync(group).ConfigureAwait(false);
            Write(title is null
                ? $"shell probe: browser pid {pid} ({wmClass}): no title"
                : $"shell probe: browser pid {pid} ({wmClass}): title length {title.Length}, starts \"{Head(title)}…\", service {MeetingTitle.Service(title)?.ToString() ?? "none"}");
        }
    }

    private static bool IsBrowser(ShellWindow window) =>
        Browsers.Any(name => window.WmClass.Contains(name, StringComparison.OrdinalIgnoreCase));

    // The first 3 characters, without cutting a surrogate pair.
    private static string Head(string title)
    {
        var length = Math.Min(3, title.Length);
        if (length > 0 && char.IsHighSurrogate(title[length - 1])) length--;
        return title[..length];
    }

    private static void Event(int total, string line)
    {
        Console.Error.WriteLine(line);
        if (total <= TracedEvents) StartupTrace.Write(line);
    }

    private static void Write(string line)
    {
        Console.Error.WriteLine(line);
        StartupTrace.Write(line);
    }
}
#endif
