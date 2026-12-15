using EchoDiar.Core;
using EchoDiar.Core.Audio;
using Windows.Win32.Media.Audio;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Watches known meeting apps' mic use (port of Swift <c>MeetingDetector</c>): the capture sessions of every active
/// capture endpoint (<see cref="AudioSessionWatch"/>: session notifications, state-change events and a 2 s poll,
/// refreshes debounced by 500 ms). Session processes are grouped by app as for "one app" capture
/// (<see cref="AudioProcessGrouping"/>, so WebView2 and browser utility processes count for their app); EchoDiar's
/// own process tree is left out. An app whose capture turns active is confirmed by a fresh read 3 s later:
/// <see cref="Detected"/>. <see cref="Ended"/> follows when none of its capture sessions is active any more, or its
/// processes are gone.
/// <para>
/// Events are raised on a thread-pool thread, one at a time and in order, outside the detector's lock. A handler
/// must not block (dispatch to the UI thread with TryEnqueue); it may call <see cref="Stop"/>. None is raised once
/// <see cref="Stop"/> has begun (one already running may still finish).
/// </para>
/// </summary>
public sealed class MeetingDetector : IDisposable
{
    private const string MeetingAppFlag = "--meeting-app";

    private readonly IReadOnlyList<MeetingApp> _apps;
    private readonly MeetingDetection _state;
    private readonly AudioSessionWatch _watch;

    /// <param name="apps">The table (Swift <c>init(apps:)</c>); null is <see cref="MeetingApps.Known"/>. In DEBUG
    /// builds, <c>--meeting-app &lt;exe&gt;</c> on the command line adds one more app.</param>
    public MeetingDetector(IReadOnlyList<MeetingApp>? apps = null)
    {
        _apps = apps ?? MeetingApps.Known;
#if DEBUG
        if (DebugApp(Environment.GetCommandLineArgs()) is { } extra) _apps = [.. _apps, extra];
#endif
        _state = new MeetingDetection();
        _watch = new AudioSessionWatch(includeRender: false, Refresh, _state.Reset, log => Log?.Invoke(log));
    }

    /// <summary>A known app's capture has stayed active for 3 s.</summary>
    public event Action<DetectedMeeting>? Detected;

    /// <summary>The detected app's capture stopped, or its processes are gone. Not raised by <see cref="Stop"/>.</summary>
    public event Action<DetectedMeeting>? Ended;

    /// <summary>Diagnostics (null: none): quick, never throws; called on thread-pool threads inside the lock.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>The detector's table, with the DEBUG stand-in.</summary>
    public IReadOnlyList<MeetingApp> Apps => _apps;

    /// <summary>
    /// Starts watching; apps already capturing are reported after the 3 s confirmation. Does not block (the first
    /// read runs on the thread pool). Safe to call repeatedly.
    /// </summary>
    public void Start() => _watch.Start();

    /// <summary>
    /// Unregisters everything and forgets detected apps without raising <see cref="Ended"/>. Blocks while the COM
    /// objects are released (a few ms). Safe to call repeatedly.
    /// </summary>
    public void Stop() => _watch.Stop();

    public void Dispose() => _watch.Dispose();

    /// <summary>
    /// The app of <c>--meeting-app &lt;exe&gt;</c>, or null: the exe in lowercase, with <c>.exe</c> added when missing
    /// (Get-Process lists names without it), named as given without <c>.exe</c>.
    /// </summary>
    internal static MeetingApp? DebugApp(IReadOnlyList<string> args)
    {
        var index = args.ToList().IndexOf(MeetingAppFlag);
        if (index < 0 || index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1])) return null;
        var name = args[index + 1].Trim();
        var exe = name.ToLowerInvariant();
        if (exe.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
        else exe += ".exe";
        return new MeetingApp(name, [exe]);
    }

    /// <summary>The watch's refresh (inside its lock): groups the capture sessions and updates the state.</summary>
    private IReadOnlyList<Action> Refresh(IReadOnlyList<AppSession> sessions)
    {
        var now = AudioSessionWatch.Now;
        var events = _state.Update(Candidates(sessions), now);
        if (_state.NextDue is { } due) _watch.RefreshAfter(due - now);
        return events
            .Select(e =>
            {
                Log?.Invoke($"meeting detector: {(e.Detected ? "detected" : "ended")} {e.Meeting.Exe} pid {e.Meeting.Pid} root {e.Meeting.RootPid}");
                return e.Detected ? (Action)(() => Detected?.Invoke(e.Meeting)) : () => Ended?.Invoke(e.Meeting);
            })
            .ToList();
    }

    private IReadOnlyList<MeetingDetection.Candidate> Candidates(IReadOnlyList<AppSession> sessions)
    {
        var capture = sessions.Where(s => s.Flow == EDataFlow.eCapture).ToList();
        if (capture.Count == 0) return []; // the common case: no process snapshot
        var processes = AudioSessions.Snapshot();
        var own = AudioSessions.Tree(Environment.ProcessId, processes);
        var withSession = capture.Select(s => s.Pid).ToHashSet();
        var rows = processes.Values
            .Where(p => !own.Contains(p.Pid))
            .Select(p => new ProcessRow(p.Pid, p.ParentPid, p.Exe, "", withSession.Contains(p.Pid)))
            .ToList();
        return MeetingDetection.Candidates(_apps, rows, capture.Where(s => s.Active).Select(s => s.Pid).ToHashSet());
    }
}
