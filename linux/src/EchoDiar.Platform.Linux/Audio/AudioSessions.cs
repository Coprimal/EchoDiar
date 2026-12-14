using System.Globalization;
using EchoDiar.Core.Audio;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// The processes with playing streams (Pulse sink inputs, through pipewire-pulse), the Linux twin of the Windows
/// AudioSessions. Every call reads the graph and <c>/proc</c> afresh (<see cref="PulseGraph"/>). Blocking (a few
/// milliseconds): call off the UI thread.
/// <para>
/// A process has a render session (<see cref="ProcessRow.HasRenderSession"/>) when one of its sink inputs exists,
/// playing or paused (corked), so an app can be picked before its call audio starts, as on Windows. Playing
/// (<see cref="IsPlayingOutput"/>) means a sink input that is not corked. A stream belongs to the process its client's
/// PID rule names (<c>AudioStreamSelection.ResolvePid</c>).
/// </para>
/// </summary>
public static class AudioSessions
{
    private const string Deleted = " (deleted)";

    /// <summary>
    /// The apps with a sink input, grouped by <see cref="AudioProcessGrouping.Group"/>, without EchoDiar and its child
    /// processes. Without an audio server the list is empty. A process's exe is the lowercase file name of
    /// <c>/proc/&lt;pid&gt;/exe</c>, else its <c>comm</c>; its path is empty when <c>exe</c> cannot be read (another
    /// user's process).
    /// </summary>
    public static IReadOnlyList<AudioProcessGroup> Groups()
    {
        var sessions = SessionPids();
        var processes = Snapshot();
        var own = Tree(Environment.ProcessId, processes);
        var rows = processes.Values
            .Where(p => !own.Contains(p.Pid))
            .Select(p => new ProcessRow(p.Pid, p.ParentPid, p.Exe, p.Path, sessions.Contains(p.Pid)))
            .ToList();
        return AudioProcessGrouping.Group(rows);
    }

    /// <summary>
    /// Whether a process in the tree rooted at <paramref name="rootPid"/> has a sink input that is not corked
    /// (RecordingEngine.IsTargetPlayingOutput, which calls it inside the writer's lock). Never throws: false when the
    /// graph or the processes cannot be read.
    /// </summary>
    public static bool IsPlayingOutput(int rootPid)
    {
        if (rootPid <= 0) return false;
        try
        {
            var playing = PulseGraph.Query(context =>
            {
                var clients = context.Clients();
                return context.SinkInputs()
                    .Where(input => !input.Corked)
                    .Select(input => PulseGraph.Attributed(input.Index, input.Props, input.Client, clients).Pid)
                    .ToList();
            });
            return playing.Any(pid => PulseGraph.InTree(pid, rootPid));
        }
        catch (Exception)
        {
            // Total by contract: an error here must not end the writer's drain.
            return false;
        }
    }

    internal readonly record struct ProcessEntry(int Pid, int ParentPid, string Exe, string Path);

    /// <summary>The PIDs with a sink input, playing or not; empty without an audio server.</summary>
    private static HashSet<int> SessionPids()
    {
        try
        {
            return PulseGraph.Query(context =>
            {
                var clients = context.Clients();
                return context.SinkInputs()
                    .Select(input => PulseGraph.Attributed(input.Index, input.Props, input.Client, clients).Pid)
                    .OfType<int>()
                    .ToHashSet();
            });
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>Every process in <c>/proc</c> by pid, with its parent pid, exe and path; processes that exit meanwhile are skipped.</summary>
    internal static Dictionary<int, ProcessEntry> Snapshot()
    {
        var processes = new Dictionary<int, ProcessEntry>();
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories("/proc").Select(System.IO.Path.GetFileName).OfType<string>().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return processes;
        }
        foreach (var name in entries)
        {
            if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0) continue;
            try
            {
                if (ProcStat.Read(pid) is not { } stat || stat.HasExited) continue;
                var path = ExePath(pid);
                var exe = path is null ? Comm(pid) : System.IO.Path.GetFileName(path);
                if (string.IsNullOrEmpty(exe)) continue;
                processes.TryAdd(pid, new ProcessEntry(pid, stat.ParentPid, exe.ToLowerInvariant(), path ?? ""));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException)
            {
                // Exited or unreadable meanwhile: skip it.
            }
        }
        return processes;
    }

    /// <summary>
    /// <paramref name="rootPid"/> and its descendants by parent pid. Pid reuse can make cycles; each pid is visited
    /// once.
    /// </summary>
    internal static HashSet<int> Tree(int rootPid, Dictionary<int, ProcessEntry> processes)
    {
        var children = processes.Values.ToLookup(p => p.ParentPid, p => p.Pid);
        var tree = new HashSet<int> { rootPid };
        var pending = new Queue<int>([rootPid]);
        while (pending.TryDequeue(out var pid))
        {
            foreach (var child in children[pid])
            {
                if (tree.Add(child)) pending.Enqueue(child);
            }
        }
        return tree;
    }

    /// <summary>The target of <c>/proc/&lt;pid&gt;/exe</c> (without a " (deleted)" mark), or null when it cannot be read.</summary>
    private static string? ExePath(int pid)
    {
        try
        {
            var target = new FileInfo($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/exe").LinkTarget;
            if (string.IsNullOrEmpty(target)) return null;
            return target.EndsWith(Deleted, StringComparison.Ordinal) ? target[..^Deleted.Length] : target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // another user's process, a kernel thread, or exited
        }
    }

    /// <summary>The process's command name (<c>/proc/&lt;pid&gt;/comm</c>, at most 15 characters), or null.</summary>
    private static string? Comm(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/comm").TrimEnd('\n');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
