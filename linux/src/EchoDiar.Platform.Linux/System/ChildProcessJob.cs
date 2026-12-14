using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// The processes EchoDiar starts (the AI CLIs, <c>foundry service status</c>): when EchoDiar exits or dies, each one
/// and every process under it is killed, as the Windows Job Object with KILL_ON_JOB_CLOSE does. A normal stop still
/// kills the process tree itself; this only covers EchoDiar ending.
/// <para>
/// Two mechanisms:
/// <list type="bullet">
/// <item>In process: on <see cref="AppDomain.ProcessExit"/> (a normal exit, and SIGTERM, which .NET turns into one),
/// on <see cref="AppDomain.UnhandledException"/> (a managed crash) and on <see cref="Dispose"/>, each member's tree is
/// killed (<see cref="Process.Kill(bool)"/>).</item>
/// <item>A watchdog, for the deaths no managed code sees (SIGKILL, a native crash, the out-of-memory killer): a small
/// <c>/bin/sh</c> started on the first <see cref="Assign"/> that is told each member on its stdin. When EchoDiar dies,
/// the kernel closes that pipe; at end of file the watchdog stops and kills each member still running (same pid
/// and start time) and its descendants (<c>pgrep -P</c>), then exits. .NET opens the pipe close-on-exec, so no other
/// child keeps it open. It ignores SIGINT, SIGHUP, SIGTERM and SIGQUIT, so it outlives EchoDiar for that.</item>
/// </list>
/// </para>
/// <para>
/// Why not a process group or <c>PR_SET_PDEATHSIG</c>: both must be set in the child between fork and exec, and
/// <see cref="Process"/> (which CLIRunner and LocalHostDiscovery use, then call <see cref="Assign"/>) offers no hook
/// there; <c>setpgid</c> on a child that has already exec'd fails (EACCES). A <c>setpriv --pdeathsig</c> wrapper would
/// also be wrong here: the signal follows the death of the forking thread, and .NET starts processes from thread-pool
/// threads that retire when idle, which would kill a long-running CLI at random.
/// </para>
/// <para>
/// Residual gaps: a descendant that has left a member's tree before EchoDiar ends (its parent exited, so it was
/// reparented to init or a subreaper; a daemon that double-forks) is not found; a child a member starts in the
/// instant between the tree walk and the kill survives (the watchdog stops each process first to narrow it); the
/// watchdog itself can be SIGKILLed. (Unlike on Windows, a child a member starts before <see cref="Assign"/> runs is
/// covered: it is a descendant.)
/// </para>
/// </summary>
/// <remarks>
/// <c>AppServices.OnChildStarted</c> passes <c>ChildProcessJob.Shared.Assign</c> as the <c>onStarted</c> hook of every
/// <c>CLIRunner</c> and of <c>LocalHostDiscovery.ScanAsync</c>.
/// </remarks>
public sealed class ChildProcessJob : IDisposable
{
    /// <summary>
    /// The watchdog (POSIX sh, run with <c>set -f</c> so no field is globbed). Reads <c>pid start-ticks</c> lines
    /// until end of file, then kills each member that still has that start time, depth first, stopping each process
    /// before walking its children.
    /// </summary>
    private const string WatchdogScript = """
        trap '' INT HUP TERM QUIT
        set -f
        exec >/dev/null 2>&1
        ticks() {
          { read -r s < "/proc/$1/stat"; } 2>/dev/null || return 1
          s=${s##*) }
          set -- $s
          echo "${20}"
        }
        tree() {
          kill -STOP "$1"
          for c in $(pgrep -P "$1"); do tree "$c"; done
          kill -KILL "$1"
        }
        members=
        while read -r pid start; do
          case "$pid$start" in *[!0-9]*|'') continue ;; esac
          members="$members $pid:$start"
        done
        for m in $members; do
          pid=${m%%:*}
          [ "$(ticks "$pid")" = "${m#*:}" ] && tree "$pid"
        done
        """;

    private static readonly Lazy<ChildProcessJob> s_shared = new(() => new ChildProcessJob());

    private readonly Lock _lock = new();
    private readonly List<Member> _members = [];
    private Process? _watchdog;
    private bool _disposed;

    /// <summary>The job for the app's lifetime, created on first use and never disposed (disposing kills its members).</summary>
    public static ChildProcessJob Shared => s_shared.Value;

    /// <summary>A separate job; disposing it kills its processes.</summary>
    internal ChildProcessJob()
    {
        AppDomain.CurrentDomain.ProcessExit += OnAppEnding;
        AppDomain.CurrentDomain.UnhandledException += OnAppEnding;
    }

    /// <summary>
    /// Adds a started process (and so every process under it) to the job. A process that has already exited is
    /// ignored. Does not throw for a watchdog that cannot start: that is logged, and the in-process kill on exit still
    /// covers the process (CLIRunner would otherwise kill every CLI it starts).
    /// </summary>
    public void Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        Member member;
        try
        {
            var pid = process.Id;
            if (ProcStat.Read(pid) is not { } stat || stat.HasExited) return;
            member = new Member(pid, stat.StartTicks);
        }
        catch (InvalidOperationException)
        {
            return; // exited and disposed
        }
        if (process.HasExited) return; // the pid could already name another process
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Prune();
            _members.Add(member);
            Tell(member);
        }
    }

    /// <summary>Kills the job's processes and stops its watchdog. Never call it on <see cref="Shared"/>.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        AppDomain.CurrentDomain.ProcessExit -= OnAppEnding;
        AppDomain.CurrentDomain.UnhandledException -= OnAppEnding;
        KillAll();
    }

    private void OnAppEnding(object? sender, EventArgs e) => KillAll();

    /// <summary>Kills every member still running (same pid and start time) with its tree, then lets the watchdog go.</summary>
    private void KillAll()
    {
        Member[] members;
        Process? watchdog;
        lock (_lock)
        {
            members = [.. _members];
            _members.Clear();
            watchdog = _watchdog;
            _watchdog = null;
        }
        foreach (var member in members)
        {
            try
            {
                if (!member.IsRunning()) continue;
                using var process = Process.GetProcessById(member.Pid);
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e)
            {
                Debug.WriteLine($"EchoDiar: could not kill child process {member.Pid}: {e.Message}");
            }
        }
        // End of file: the members are dead already, so the watchdog finds nothing to kill and exits.
        try
        {
            watchdog?.StandardInput.Close();
            watchdog?.Dispose();
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: could not close the child process watchdog: {e.Message}");
        }
    }

    /// <summary>Drops members that have exited. Under the lock.</summary>
    private void Prune()
    {
        _members.RemoveAll(member =>
        {
            try
            {
                return !member.IsRunning();
            }
            catch (Exception)
            {
                return false; // unreadable: keep it
            }
        });
    }

    /// <summary>
    /// Tells the watchdog about a member, starting it (or a new one, given every member) when needed. Under the lock.
    /// Logs a failure.
    /// </summary>
    private void Tell(Member member)
    {
        try
        {
            if (_watchdog is { } running && !running.HasExited)
            {
                Write(running, member);
                return;
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // It died: a new one gets every member below.
        }
        try
        {
            _watchdog?.Dispose();
            _watchdog = null;
            var watchdog = StartWatchdog();
            foreach (var known in _members) Write(watchdog, known);
            _watchdog = watchdog;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: no child process watchdog, children may outlive a crash: {e.Message}");
        }
    }

    private static void Write(Process watchdog, Member member)
    {
        watchdog.StandardInput.Write(string.Create(CultureInfo.InvariantCulture, $"{member.Pid} {member.StartTicks}\n"));
        watchdog.StandardInput.Flush();
    }

    private static Process StartWatchdog()
    {
        var info = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false), // no BOM before the first line
            WorkingDirectory = "/",
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(WatchdogScript);
        info.ArgumentList.Add("echodiar-child-watchdog"); // $0
        try
        {
            return Process.Start(info) ?? throw new InvalidOperationException("/bin/sh did not start.");
        }
        catch (Win32Exception e)
        {
            throw new InvalidOperationException($"/bin/sh did not start: {e.Message}", e);
        }
    }

    /// <summary>A process by pid and start time: a reused pid is another member.</summary>
    private readonly record struct Member(int Pid, ulong StartTicks)
    {
        /// <summary>Still this process and not exited. Throws when its entry cannot be read.</summary>
        public bool IsRunning() =>
            ProcStat.Read(Pid) is { } current && current.StartTicks == StartTicks && !current.HasExited;
    }
}
