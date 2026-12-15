namespace EchoDiar.Core;

/// <summary>An app whose microphone use suggests a call. Browsers are weaker evidence (any web page can use the mic).</summary>
/// <param name="Exes">Lowercase exe names, matched against <c>AudioProcessGroup.Exe</c> (helpers are already grouped
/// under their app).</param>
public sealed record MeetingApp(string Name, IReadOnlyList<string> Exes, bool IsBrowser = false)
{
    /// <summary>The app the user sees (<c>Exes[0]</c>): the <c>perAppBehavior</c> key of its "Always"/"Ignore" choice.</summary>
    public string AppExe => Exes[0];
}

/// <summary>
/// The meeting apps detected, per OS (port of Swift <c>MeetingApps</c>, with process names for bundle IDs). Only
/// <see cref="Known"/> and the default of <see cref="ForExe"/> read the host OS.
/// </summary>
public static class MeetingApps
{
    /// <summary>The host OS's table (<see cref="For"/>).</summary>
    public static IReadOnlyList<MeetingApp> Known => For(HostOsInfo.Current);

    /// <summary>The meeting apps detected on <paramref name="os"/>, matched against its process names.</summary>
    public static IReadOnlyList<MeetingApp> For(HostOs os) => os == HostOs.Linux ? LinuxApps : WindowsApps;

    /// <summary>Meeting apps, then browsers (Meet, Teams web, Zoom web).</summary>
    private static readonly IReadOnlyList<MeetingApp> WindowsApps =
    [
        new("Zoom", ["zoom.exe"]),
        new("Microsoft Teams", ["ms-teams.exe", "teams.exe"]),
        new("Slack", ["slack.exe"]),
        new("Webex", ["ciscocollabhost.exe", "webexmta.exe"]),
        new("Discord", ["discord.exe"]),
        new("Skype", ["skype.exe"]),
        // Mainland China. A child process with another exe is its own group (AudioProcessGrouping), so each app's
        // meeting exe is listed with it: a meeting in that process counts for the app.
        new("Tencent Meeting", ["wemeetapp.exe"]),
        new("VooV Meeting", ["voovmeeting.exe"]),
        new("WeCom", ["wxwork.exe", "wxworkweb.exe"]),
        new("Feishu / Lark", ["feishu.exe", "feishumeeting.exe", "lark.exe", "larkmeeting.exe"]),
        new("DingTalk", ["dingtalk.exe", "dingtalkmain.exe", "dingtalkmeeting.exe"]),

        new("Google Chrome", ["chrome.exe"], IsBrowser: true),
        new("Arc", ["arc.exe"], IsBrowser: true),
        new("Microsoft Edge", ["msedge.exe"], IsBrowser: true),
        new("Brave", ["brave.exe"], IsBrowser: true),
        new("Firefox", ["firefox.exe"], IsBrowser: true),
        new("Opera", ["opera.exe"], IsBrowser: true),
        new("Vivaldi", ["vivaldi.exe"], IsBrowser: true),
    ];

    /// <summary>
    /// The same apps by their Linux process names (the file name of <c>/proc/&lt;pid&gt;/exe</c>, lowercase), where a
    /// Linux client exists: no VooV Meeting, WeCom or Arc. Teams has no official client: <c>teams-for-linux</c> is the
    /// community one, <c>teams</c> the retired official one. Chromium's snap runs a binary named <c>chrome</c>.
    /// </summary>
    private static readonly IReadOnlyList<MeetingApp> LinuxApps =
    [
        new("Zoom", ["zoom"]),
        new("Microsoft Teams", ["teams-for-linux", "teams"]),
        new("Slack", ["slack"]),
        new("Webex", ["ciscocollabhost"]),
        new("Discord", ["discord"]),
        new("Skype", ["skypeforlinux"]),
        new("Tencent Meeting", ["wemeetapp"]),
        new("Feishu / Lark", ["feishu", "lark"]),
        new("DingTalk", ["com.alibabainc.dingtalk"]),

        new("Google Chrome", ["chrome"], IsBrowser: true),
        new("Microsoft Edge", ["msedge"], IsBrowser: true),
        new("Brave", ["brave"], IsBrowser: true),
        new("Firefox", ["firefox", "firefox-bin"], IsBrowser: true),
        new("Opera", ["opera"], IsBrowser: true),
        new("Vivaldi", ["vivaldi-bin"], IsBrowser: true),
    ];

    /// <summary>The app of <paramref name="os"/>'s table (default: the host's) with <paramref name="exe"/>
    /// (case-insensitive), or null.</summary>
    public static MeetingApp? ForExe(string exe, HostOs? os = null) =>
        For(os ?? HostOsInfo.Current).FirstOrDefault(app => app.Exes.Contains(exe, StringComparer.OrdinalIgnoreCase));
}
