using EchoDiar.Linux.Core.Hotkeys;

namespace EchoDiar.Linux.Tests.Hotkeys;

// Guards one action per press of a global shortcut (QA 18.2: holding Ctrl+Alt+R 2.5 s started 13 recordings, as the
// portal sends Activated for each key repeat), as Windows' MOD_NOREPEAT, whether the repeats come as presses only or as
// release + press pairs, and whether Deactivated comes at all.
public sealed class ShortcutPressFilterTests
{
    private const string Record = "1-CTRL-ALT-r";

    /// <summary>A 2.5 s hold with GNOME's repeat (500 ms delay, 30 ms interval): the press times after the first.</summary>
    private static IEnumerable<long> Repeats(long start) { for (var t = start + 500; t <= start + 2500; t += 30) yield return t; }

    [Fact]
    public void AHeldShortcutIsOnePress()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Record, 0));
        Assert.All(Repeats(0), t => Assert.False(filter.Activated(Record, t)));
        filter.Deactivated(Record, 2510);
        Assert.True(filter.Activated(Record, 3000));
    }

    [Fact]
    public void RepeatsSentAsReleaseAndPressAreNoPresses()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Record, 0));
        foreach (var t in Repeats(0))
        {
            filter.Deactivated(Record, t);
            Assert.False(filter.Activated(Record, t + 1));
        }
    }

    [Fact]
    public void WithoutDeactivatedTheKeysCountAsReleasedAfterTheExpiry()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Record, 0));
        Assert.All(Repeats(0), t => Assert.False(filter.Activated(Record, t)));
        var lastRepeat = Repeats(0).Last();
        Assert.False(filter.Activated(Record, lastRepeat + ShortcutPressFilter.HeldExpiry - 1));
        Assert.True(filter.Activated(Record, lastRepeat + 3 * ShortcutPressFilter.HeldExpiry));
    }

    [Fact]
    public void TwoShortcutsAreFilteredApart()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Record, 0));
        Assert.True(filter.Activated("3-CTRL-ALT-k", 10));
    }
}

// Guards a held global record shortcut against also running the in-app Ctrl+R (QA 18.2): the main window gets the focus
// with the key held, and XWayland then repeats it without end.
public sealed class ShortcutKeyShieldTests
{
    [Fact]
    public void RepeatsAreRefusedUntilCtrlIsUpAndTheKeyWasQuiet()
    {
        var shield = new ShortcutKeyShield();
        shield.Arm(0);
        shield.CtrlPressed(10); // the held Ctrl, sent along with the focus
        for (var t = 500L; t < 4000; t += 30) Assert.True(shield.Refuses(ctrlDown: true, t));
        shield.CtrlReleased(4000);
        for (var t = 4010L; t < 6000; t += 30) Assert.True(shield.Refuses(ctrlDown: false, t));
        Assert.False(shield.Refuses(ctrlDown: true, 6000 + ShortcutKeyShield.Quiet));
    }

    [Fact]
    public void ALateFirstRepeatIsRefusedWhileCtrlIsStillHeld()
    {
        var shield = new ShortcutKeyShield();
        shield.Arm(0);
        Assert.True(shield.Refuses(ctrlDown: true, 2 * ShortcutKeyShield.Quiet));
    }

    [Fact]
    public void ANewCtrlPressLaterWorksWhenTheReleaseWentToAnotherWindow()
    {
        var shield = new ShortcutKeyShield();
        shield.Arm(0);
        shield.CtrlPressed(5000);
        Assert.False(shield.Refuses(ctrlDown: true, 5100));
    }

    [Fact]
    public void WithoutAGlobalPressNothingIsRefused() =>
        Assert.False(new ShortcutKeyShield().Refuses(ctrlDown: true, 10));
}
