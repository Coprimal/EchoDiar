using System.Globalization;
using System.Runtime.InteropServices;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>Process liveness, for SessionRecovery.Recover's <c>isOwnerAlive</c>, read from <c>/proc</c>.</summary>
public static class ProcessInfo
{
    /// <summary>
    /// Slack for the session's start time against the process's: session.json dates may be rounded, and the clock
    /// may have been adjusted between the process start and the session start.
    /// </summary>
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether process <paramref name="pid"/> runs (a zombie has exited) and started no later than
    /// <paramref name="sessionStartedAt"/> (plus 2 s of tolerance): a process that started later has reused the pid of
    /// a dead owner (as on Windows). Total: never throws, whatever the pid or date (session.json is untrusted); pid ≤ 0
    /// is not alive. A process whose <c>/proc</c> entry exists but cannot be read or parsed counts as alive, so recovery
    /// never takes over a session a live process may still be writing. (With <c>/proc</c> mounted <c>hidepid</c>,
    /// another user's process looks gone; the owner of a session in this user's library is this user's.)
    /// </summary>
    public static bool IsAlive(int pid, DateTimeOffset sessionStartedAt)
    {
        if (pid <= 0) return false;
        try
        {
            if (ProcStat.Read(pid) is not { } stat || stat.HasExited) return false;
            // Subtract from the start time: adding to a hostile DateTimeOffset.MaxValue would overflow.
            return ProcStat.StartTime(stat) - StartTolerance <= sessionStartedAt;
        }
        catch (Exception)
        {
            return true;
        }
    }
}

/// <summary><c>/proc/&lt;pid&gt;/stat</c>: a process's state, parent and start time (proc(5)).</summary>
internal static class ProcStat
{
    private const int ScClockTicks = 2; // _SC_CLK_TCK on Linux

    /// <summary>Clock ticks per second (USER_HZ, 100 on every mainstream architecture, the fallback).</summary>
    private static readonly Lazy<long> s_clockTicks = new(() =>
    {
        try
        {
            var ticks = sysconf(ScClockTicks);
            return ticks > 0 ? ticks : 100;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return 100;
        }
    });

    /// <param name="State">The state letter (<c>R</c>, <c>S</c>, <c>Z</c>…).</param>
    /// <param name="StartTicks">The start time in clock ticks after boot: with the pid, it names one process (a reused
    /// pid has a later start).</param>
    internal readonly record struct Entry(char State, int ParentPid, ulong StartTicks)
    {
        /// <summary>A zombie or a dead process: it has exited, only its parent has not reaped it yet.</summary>
        public bool HasExited => State is 'Z' or 'X' or 'x';
    }

    /// <summary>
    /// The entry of <paramref name="pid"/>, or null when no such process exists. Throws when the entry exists but
    /// cannot be read (<see cref="UnauthorizedAccessException"/>) or parsed (<see cref="FormatException"/>).
    /// </summary>
    internal static Entry? Read(int pid)
    {
        if (pid <= 0) return null;
        string text;
        try
        {
            text = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            return null; // ESRCH: it exited between the open and the read
        }
        return Parse(text);
    }

    /// <summary>The parent PID, or null when the process is gone or its entry cannot be read or parsed. Never throws.</summary>
    internal static int? ParentOf(int pid)
    {
        try
        {
            return Read(pid)?.ParentPid;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or FormatException or IOException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a stat line. The command name (field 2) is in parentheses and may itself hold spaces and parentheses,
    /// so the fields are counted from its last <c>)</c>. Throws <see cref="FormatException"/>.
    /// </summary>
    internal static Entry Parse(string text)
    {
        var end = text.LastIndexOf(')');
        if (end < 0) throw new FormatException("A /proc stat line without a command name.");
        // Fields 3 and on: state (3), ppid (4), ..., starttime (22).
        var fields = text[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20 || fields[0].Length != 1) throw new FormatException("A short /proc stat line.");
        return new Entry(
            fields[0][0],
            int.Parse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture),
            ulong.Parse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture));
    }

    /// <summary>When the process started, on the current wall clock (boot time + its start ticks).</summary>
    internal static DateTimeOffset StartTime(Entry entry) =>
        DateTimeOffset.FromUnixTimeSeconds(BootTime()).AddSeconds(entry.StartTicks / (double)s_clockTicks.Value);

    /// <summary>Boot time in Unix seconds (<c>btime</c> of <c>/proc/stat</c>), read each time: a clock step moves it.</summary>
    private static long BootTime()
    {
        foreach (var line in File.ReadLines("/proc/stat"))
        {
            if (line.StartsWith("btime ", StringComparison.Ordinal))
                return long.Parse(line.AsSpan(6).Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
        }
        throw new FormatException("/proc/stat has no btime.");
    }

    [DllImport("libc", ExactSpelling = true)]
    private static extern long sysconf(int name);
}
