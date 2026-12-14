namespace EchoDiar.Linux.Core.Shell;

/// <summary>
/// Which window's title names a detected browser meeting, from the helper's <c>ListWindows</c> (the Linux side of
/// windows/src/EchoDiar.Platform/Audio/BrowserWindowTitle.cs): windows of the group's root process win, and only when it
/// has none do windows of the group's other pids count. Among them the focused window, else the topmost (the list is in
/// the compositor's stacking order, bottom to top). Minimized windows count: a meeting can go on in a minimized
/// browser. Windows without a title are skipped.
/// </summary>
public static class BrowserTitleChoice
{
    /// <summary>The chosen title, or null when the group has no titled window.</summary>
    public static string? Choose(IReadOnlyList<ShellWindow> windows, int rootPid, IReadOnlyList<int> pids)
    {
        List<ShellWindow> root = [], rest = [];
        foreach (var window in windows)
        {
            if (window.Title.Length == 0 || window.Pid <= 0) continue;
            if (window.Pid == rootPid) root.Add(window);
            else if (pids.Contains(window.Pid)) rest.Add(window);
        }
        var candidates = root.Count > 0 ? root : rest;
        if (candidates.Count == 0) return null;
        return (candidates.FindLast(window => window.Focused) ?? candidates[^1]).Title;
    }
}
