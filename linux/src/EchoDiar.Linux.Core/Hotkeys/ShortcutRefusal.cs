namespace EchoDiar.Linux.Core.Hotkeys;

/// <summary>
/// Which shortcuts a cancelled <c>BindShortcuts</c> refuses. A bind always carries the whole set (a portal session binds
/// once), and GNOME's "Add Keyboard Shortcuts" dialog only asks about the shortcut ids it has not stored: its Cancel
/// refuses those, while an id it bound before would be bound again, without a dialog, in a new session. When the set has
/// no new id, everything is refused (no dialog was shown, so the refusal is not about one shortcut, and binding the same
/// set again would not end).
/// </summary>
public static class ShortcutRefusal
{
    /// <summary>The ids of <paramref name="asked"/> the cancel refuses, given the ids bound before (<paramref name="granted"/>).</summary>
    public static HashSet<string> Refused(IEnumerable<string> asked, IReadOnlySet<string> granted)
    {
        var all = asked.ToHashSet(StringComparer.Ordinal);
        var fresh = all.Where(id => !granted.Contains(id)).ToHashSet(StringComparer.Ordinal);
        return fresh.Count > 0 ? fresh : all;
    }
}
