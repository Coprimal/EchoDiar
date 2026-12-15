namespace EchoDiar.Core.Audio;

/// <summary>One process from a process snapshot, with whether it has an active render (playback) session.</summary>
/// <param name="Exe">Lowercase executable file name (<c>chrome.exe</c>; on Linux the file name of <c>/proc/&lt;pid&gt;/exe</c>,
/// else its <c>comm</c>); source identifiers are these names.</param>
/// <param name="Path">Full image path. <see cref="AudioProcessGrouping.Group"/> does not use it; it is for callers (icons).</param>
public sealed record ProcessRow(int Pid, int ParentPid, string Exe, string Path, bool HasRenderSession);

/// <summary>The processes of one app, as offered for "one app" capture.</summary>
/// <param name="Exe">The root's lowercase exe name, the source identifier.</param>
/// <param name="RootPid">The process that process loopback (INCLUDE_TARGET_PROCESS_TREE) targets.</param>
/// <param name="Pids">Every row that folds into this group, with or without a session, ascending; contains <paramref name="RootPid"/>.</param>
/// <param name="NeedsGlobalTap">Always false for now: process loopback captures a whole process tree (verified in 2.6).
/// It becomes true only if capture has to fall back to endpoint loopback for this app.</param>
public sealed record AudioProcessGroup(string Name, string Exe, int RootPid, IReadOnlyList<int> Pids, bool NeedsGlobalTap);

/// <summary>
/// Groups audio processes by the app they belong to (the Windows and Linux counterpart of macOS
/// AudioProcessList.groups). The names and rules are per OS (<see cref="HostOs"/>).
/// </summary>
public static class AudioProcessGrouping
{
    /// <summary>One OS's names.</summary>
    /// <param name="Os">The OS whose <see cref="MeetingApps.For"/> table names the groups.</param>
    /// <param name="Helpers">Helper processes that fold into their nearest non-helper ancestor app.</param>
    /// <param name="NeverRoots">Shell and system hosts: never an app of their own; their children with another exe are.</param>
    /// <param name="OtherDisplayNames">Display names of common apps that are not in <see cref="MeetingApps.For"/>,
    /// which names the others.</param>
    /// <param name="StripExtension">Whether an unnamed app's name drops its exe's extension (<c>foo.exe</c> → <c>foo</c>).</param>
    private sealed record Rules(
        HostOs Os,
        HashSet<string> Helpers,
        HashSet<string> NeverRoots,
        Dictionary<string, string> OtherDisplayNames,
        bool StripExtension);

    private static readonly Rules WindowsRules = new(
        HostOs.Windows,
        Helpers: new(StringComparer.OrdinalIgnoreCase) { "msedgewebview2.exe" },
        NeverRoots: new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "svchost.exe", "audiodg.exe", "system", "services.exe", "csrss.exe",
        },
        OtherDisplayNames: new(StringComparer.OrdinalIgnoreCase)
        {
            ["webex.exe"] = "Webex",
            ["whatsapp.exe"] = "WhatsApp",
        },
        StripExtension: true);

    /// <summary>
    /// Linux names are what the Linux AudioSessions reads: the file name of <c>/proc/&lt;pid&gt;/exe</c>, else the
    /// 15-character <c>comm</c> (a sandboxed child whose exe link cannot be read). Helpers: Zoom's webview host, and
    /// Firefox's child processes by their comm (Chrome and Electron children keep their app's exe, so the same-exe rule
    /// folds them). Never roots: the service managers, the shell and the audio servers. Names have no extension.
    /// </summary>
    private static readonly Rules LinuxRules = new(
        HostOs.Linux,
        Helpers: new(StringComparer.OrdinalIgnoreCase)
        {
            "zoomwebviewhost",
            "isolated web co", "web content", "file:// content", "privileged cont", "webextensions", "rdd process",
            "socket process", "utility process",
        },
        NeverRoots: new(StringComparer.OrdinalIgnoreCase)
        {
            "systemd", "init", "gnome-shell", "pipewire", "pipewire-pulse", "wireplumber", "pulseaudio",
        },
        OtherDisplayNames: new(StringComparer.OrdinalIgnoreCase),
        StripExtension: false);

    /// <summary>
    /// Rules: the root is the top ancestor with the same exe, so browser audio utility children (same exe as the
    /// browser; rows carry no command line) fold into their browser. A helper (Windows: <c>msedgewebview2.exe</c>)
    /// folds into its nearest non-helper ancestor app. Never-root processes are dropped. Only groups with at least one
    /// render session are returned, ordered by name (ordinal), then root pid. The caller filters out its own process.
    /// <paramref name="os"/> picks the names (default: the host's).
    /// </summary>
    public static List<AudioProcessGroup> Group(IReadOnlyList<ProcessRow> rows, HostOs? os = null)
    {
        var rules = (os ?? HostOsInfo.Current) == HostOs.Linux ? LinuxRules : WindowsRules;
        var byPid = new Dictionary<int, ProcessRow>();
        foreach (var row in rows) byPid.TryAdd(row.Pid, row);

        var members = new Dictionary<int, List<ProcessRow>>();
        foreach (var row in byPid.Values)
        {
            if (Root(row, byPid, rules) is not { } root) continue;
            if (!members.TryGetValue(root.Pid, out var list)) members[root.Pid] = list = [];
            list.Add(row);
        }

        return members
            .Where(m => m.Value.Any(r => r.HasRenderSession))
            .Select(m => ToGroup(byPid[m.Key], m.Value, rules))
            .OrderBy(g => g.Name, StringComparer.Ordinal)
            .ThenBy(g => g.RootPid)
            .ToList();
    }

    private static ProcessRow? Root(ProcessRow row, Dictionary<int, ProcessRow> byPid, Rules rules)
    {
        var app = row;
        if (rules.Helpers.Contains(row.Exe)
            && Ancestors(row, byPid).FirstOrDefault(a => !rules.Helpers.Contains(a.Exe)) is { } host
            && !rules.NeverRoots.Contains(host.Exe))
        {
            app = host;
        }
        if (rules.NeverRoots.Contains(app.Exe)) return null;
        return Ancestors(app, byPid).TakeWhile(a => Is(a, app.Exe)).LastOrDefault() ?? app;
    }

    /// <summary>Parent, grandparent, ...; stops at a missing parent or a cycle (pid 0 is its own parent, pids get reused).</summary>
    private static IEnumerable<ProcessRow> Ancestors(ProcessRow row, Dictionary<int, ProcessRow> byPid)
    {
        var seen = new HashSet<int> { row.Pid };
        while (byPid.TryGetValue(row.ParentPid, out var parent) && seen.Add(parent.Pid))
        {
            yield return parent;
            row = parent;
        }
    }

    private static bool Is(ProcessRow row, string exe) => string.Equals(row.Exe, exe, StringComparison.OrdinalIgnoreCase);

    private static AudioProcessGroup ToGroup(ProcessRow root, List<ProcessRow> rows, Rules rules)
    {
        var exe = root.Exe.ToLowerInvariant();
        var name = MeetingApps.ForExe(exe, rules.Os)?.Name
            ?? (rules.OtherDisplayNames.TryGetValue(exe, out var known) ? known
                : rules.StripExtension ? Path.GetFileNameWithoutExtension(exe) : exe);
        return new AudioProcessGroup(name, exe, root.Pid, rows.Select(r => r.Pid).Order().ToList(), NeedsGlobalTap: false);
    }
}
