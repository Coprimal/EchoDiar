using EchoDiar.Linux.Core.Hotkeys;

namespace EchoDiar.Linux.Tests.Hotkeys;

// Guards Cancel in GNOME's "Add Keyboard Shortcuts" dialog (QA 18.2): it refuses only the shortcut the user was asked
// about, so the others (bound before, which GNOME binds again without asking) keep working and a Reset to them is not
// reported as refused.
public sealed class ShortcutRefusalTests
{
    private static readonly string[] Asked = ["1-CTRL-ALT-r", "2-CTRL-ALT-q", "3-CTRL-ALT-k"];

    [Fact]
    public void ACancelRefusesOnlyTheNewShortcut() =>
        Assert.Equal(["2-CTRL-ALT-q"], ShortcutRefusal.Refused(Asked, new HashSet<string> { "1-CTRL-ALT-r", "2-CTRL-ALT-p", "3-CTRL-ALT-k" }));

    [Fact]
    public void AtTheFirstBindEveryShortcutIsNew() =>
        Assert.Equal(Asked.ToHashSet(), ShortcutRefusal.Refused(Asked, new HashSet<string>()));

    [Fact]
    public void WithNothingNewEverythingIsRefusedSoTheSameSetIsNotBoundAgain() =>
        Assert.Equal(Asked.ToHashSet(), ShortcutRefusal.Refused(Asked, Asked.ToHashSet()));
}
