using System.Globalization;

namespace EchoDiar.Linux.Core.Audio;

/// <summary>
/// Which streams a process-tree capture records, as on Windows (PROCESS_LOOPBACK_MODE): the target tree only
/// (<c>LoopbackCapture.ForProcessTree</c>) or everything but the target tree (<c>LoopbackCapture.AllExcept</c>).
/// </summary>
public enum ProcessLoopbackMode
{
    IncludeTargetProcessTree,
    ExcludeTargetProcessTree,
}

/// <summary>One Pulse stream (a sink input that plays, or a source output that records) and the process it belongs to.</summary>
/// <param name="Index">The sink input or source output index (<c>pa_stream_set_monitor_stream</c> takes it).</param>
/// <param name="Pid">The host PID from <see cref="AudioStreamSelection.ResolvePid"/>; null when not attributable.</param>
public sealed record AudioStream(uint Index, int? Pid);

/// <summary>
/// Attributes PipeWire streams (seen through pipewire-pulse) to processes and picks the ones a process-tree capture
/// records. Pure: process-tree membership comes from an injected parent-PID lookup, not from /proc.
/// </summary>
public static class AudioStreamSelection
{
    private const string ProcessId = "application.process.id";
    private const string SecurityPid = "pipewire.sec.pid";
    private const string Access = "pipewire.access";
    private const string PortalAppId = "pipewire.access.portal.app_id";

    /// <summary>
    /// The host PID of a stream's client, or null when it has none. Rule (spikes/decisions.md 1.2):
    /// <c>application.process.id</c>, except for a portal-sandboxed native client (<c>pipewire.access.portal.app_id</c>
    /// present, or <c>pipewire.access=portal</c>), whose <c>application.process.id</c> is a sandbox PID: then
    /// <c>pipewire.sec.pid</c>. For a pulse-protocol client (browsers, Electron, snaps with <c>pipewire.snap.id</c>)
    /// <c>pipewire.sec.pid</c> is pipewire-pulse itself, so it is never used there.
    /// </summary>
    /// <param name="streamProps">The sink input's or source output's proplist.</param>
    /// <param name="clientProps">Its client's proplist (<c>pa_context_get_client_info</c>), where the PID and access
    /// keys live; null when the stream has no client. A key in both is taken from the client, which the server sets.</param>
    // Accepted limit: application.process.id is set by the client, so a process of the same user can claim another
    // PID and be mis-attributed (recorded by a per-app capture, or left out of "all system audio except EchoDiar").
    // Accepted because a same-user process can already read EchoDiar's data; pipewire.sec.pid, which the server sets,
    // is used where the rule above allows it. Only plain digits are taken.
    public static int? ResolvePid(IReadOnlyDictionary<string, string> streamProps, IReadOnlyDictionary<string, string>? clientProps)
    {
        string? Get(string key) =>
            clientProps is not null && clientProps.TryGetValue(key, out var value) ? value : streamProps.GetValueOrDefault(key);

        var sandboxed = Get(PortalAppId) is not null || Get(Access) == "portal";
        return int.TryParse(Get(sandboxed ? SecurityPid : ProcessId), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            && pid > 0 ? pid : null;
    }

    /// <summary>
    /// The streams a capture of the tree rooted at <paramref name="rootPid"/> records, in their order. A stream without
    /// a PID is never in the tree, as on Windows: excluded from an include selection, kept in an exclude selection.
    /// A root of 0 or less has an empty tree.
    /// </summary>
    /// <param name="parentOf">The parent PID of a process, or null when unknown (exited).</param>
    public static List<AudioStream> Select(
        IEnumerable<AudioStream> streams, int rootPid, ProcessLoopbackMode mode, Func<int, int?> parentOf)
    {
        var include = mode == ProcessLoopbackMode.IncludeTargetProcessTree;
        return streams.Where(s => InTree(s.Pid, rootPid, parentOf) == include).ToList();
    }

    /// <summary>Whether <paramref name="pid"/> is the root or descends from it; stops at an unknown parent, pid 0 or a cycle (pid reuse).</summary>
    public static bool InTree(int? pid, int rootPid, Func<int, int?> parentOf)
    {
        if (pid is not > 0 || rootPid <= 0) return false;
        var seen = new HashSet<int>();
        for (int? current = pid; current is > 0 && seen.Add(current.Value); current = parentOf(current.Value))
        {
            if (current == rootPid) return true;
        }
        return false;
    }
}
