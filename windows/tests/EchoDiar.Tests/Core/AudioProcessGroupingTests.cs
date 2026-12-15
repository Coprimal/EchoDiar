using EchoDiar.Core;
using EchoDiar.Core.Audio;

namespace EchoDiar.Tests.Core;

// Guards the "one app" root rules: the root pid is what process loopback captures, so a wrong root records the wrong app.
public sealed class AudioProcessGroupingTests
{
    [Fact]
    public void HelpersFoldIntoTheirHostAppAndSystemProcessesAreNeverRoots()
    {
        const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        const string WebView = @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe";
        ProcessRow[] rows =
        [
            new(Pid: 4, ParentPid: 0, Exe: "system", Path: "", HasRenderSession: false),
            new(Pid: 50, ParentPid: 4, Exe: "services.exe", Path: @"C:\Windows\System32\services.exe", HasRenderSession: false),
            new(Pid: 10, ParentPid: 8, Exe: "explorer.exe", Path: @"C:\Windows\explorer.exe", HasRenderSession: true),
            // Chrome: the browser process has no session, its audio utility child does.
            new(Pid: 100, ParentPid: 10, Exe: "chrome.exe", Path: Chrome, HasRenderSession: false),
            new(Pid: 101, ParentPid: 100, Exe: "chrome.exe", Path: Chrome, HasRenderSession: true),
            new(Pid: 102, ParentPid: 100, Exe: "chrome.exe", Path: Chrome, HasRenderSession: false),
            // New Teams plays through its WebView2 children.
            new(Pid: 200, ParentPid: 10, Exe: "ms-teams.exe", Path: @"C:\Program Files\WindowsApps\MSTeams\ms-teams.exe", HasRenderSession: false),
            new(Pid: 201, ParentPid: 200, Exe: "msedgewebview2.exe", Path: WebView, HasRenderSession: false),
            new(Pid: 202, ParentPid: 201, Exe: "msedgewebview2.exe", Path: WebView, HasRenderSession: true),
            // svchost with sessions is dropped; an app it launched becomes its own group.
            new(Pid: 300, ParentPid: 50, Exe: "svchost.exe", Path: @"C:\Windows\System32\svchost.exe", HasRenderSession: true),
            new(Pid: 301, ParentPid: 300, Exe: "svchost.exe", Path: @"C:\Windows\System32\svchost.exe", HasRenderSession: true),
            new(Pid: 302, ParentPid: 300, Exe: "foo.exe", Path: @"C:\Tools\foo.exe", HasRenderSession: true),
            // Running but silent: not offered.
            new(Pid: 400, ParentPid: 10, Exe: "zoom.exe", Path: @"C:\Users\me\AppData\Roaming\Zoom\bin\zoom.exe", HasRenderSession: false),
        ];

        var groups = AudioProcessGrouping.Group(rows, HostOs.Windows);

        Assert.Equal(
            [
                ("Google Chrome", "chrome.exe", 100, "100,101,102", false),
                ("Microsoft Teams", "ms-teams.exe", 200, "200,201,202", false),
                ("foo", "foo.exe", 302, "302", false),
            ],
            groups.Select(g => (g.Name, g.Exe, g.RootPid, string.Join(",", g.Pids), g.NeedsGlobalTap)));
    }

    [Fact]
    public void LinuxHelpersFoldIntoTheirAppByLinuxProcessNames()
    {
        // Exe is what the Linux AudioSessions reads: the lowercase file name of /proc/<pid>/exe, else the 15-character
        // comm (a sandboxed child whose exe link cannot be read).
        ProcessRow[] rows =
        [
            new(Pid: 1, ParentPid: 0, Exe: "systemd", Path: "/usr/lib/systemd/systemd", HasRenderSession: false),
            new(Pid: 1500, ParentPid: 1, Exe: "systemd", Path: "/usr/lib/systemd/systemd", HasRenderSession: false),
            // The shell plays event sounds: dropped, like explorer.exe.
            new(Pid: 1600, ParentPid: 1500, Exe: "gnome-shell", Path: "/usr/bin/gnome-shell", HasRenderSession: true),
            // Zoom plays through its webview host's child.
            new(Pid: 2000, ParentPid: 1600, Exe: "zoom", Path: "/opt/zoom/zoom", HasRenderSession: false),
            new(Pid: 2001, ParentPid: 2000, Exe: "zoomwebviewhost", Path: "/opt/zoom/ZoomWebviewHost", HasRenderSession: false),
            new(Pid: 2002, ParentPid: 2001, Exe: "zoomwebviewhost", Path: "/opt/zoom/ZoomWebviewHost", HasRenderSession: true),
            // Firefox: the main process owns the stream; content processes known only by their comm.
            new(Pid: 3000, ParentPid: 1600, Exe: "firefox", Path: "/usr/lib/firefox/firefox", HasRenderSession: true),
            new(Pid: 3001, ParentPid: 3000, Exe: "firefox", Path: "/usr/lib/firefox/firefox", HasRenderSession: false),
            new(Pid: 3002, ParentPid: 3001, Exe: "isolated web co", Path: "", HasRenderSession: false),
            new(Pid: 3003, ParentPid: 3001, Exe: "web content", Path: "", HasRenderSession: false),
            // Chrome: the audio utility is a child with the browser's exe.
            new(Pid: 4000, ParentPid: 1500, Exe: "chrome", Path: "/opt/google/chrome/chrome", HasRenderSession: false),
            new(Pid: 4001, ParentPid: 4000, Exe: "chrome", Path: "/opt/google/chrome/chrome", HasRenderSession: false),
            new(Pid: 4002, ParentPid: 4001, Exe: "chrome", Path: "/opt/google/chrome/chrome", HasRenderSession: true),
            // An unknown app keeps its whole file name: Linux names have no extension to drop.
            new(Pid: 5000, ParentPid: 1500, Exe: "python3.12", Path: "/usr/bin/python3.12", HasRenderSession: true),
        ];

        var groups = AudioProcessGrouping.Group(rows, HostOs.Linux);

        Assert.Equal(
            [
                ("Firefox", "firefox", 3000, "3000,3001,3002,3003", false),
                ("Google Chrome", "chrome", 4000, "4000,4001,4002", false),
                ("Zoom", "zoom", 2000, "2000,2001,2002", false),
                ("python3.12", "python3.12", 5000, "5000", false),
            ],
            groups.Select(g => (g.Name, g.Exe, g.RootPid, string.Join(",", g.Pids), g.NeedsGlobalTap)));
    }
}
