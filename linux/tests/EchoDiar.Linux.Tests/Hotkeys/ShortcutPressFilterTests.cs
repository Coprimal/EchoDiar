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

    // The release, as captured in the VM (QA 18.2 batch 7, GNOME 50: delay 500, interval 30): the main window and the
    // screen picker wait for it.
    private static readonly long GnomeWait = KeyRepeat.ReleaseWait("true", "uint32 500", "uint32 30");

    [Fact]
    public void ATapIsReleasedAtItsDeactivated()
    {
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(Record, 0));
        Assert.Equal(GnomeWait, filter.ReleaseWait(Record, 0));
        filter.Deactivated(Record, 40);
        Assert.Equal(ShortcutPressFilter.ReleaseSettle, filter.ReleaseWait(Record, 40));
        Assert.Equal(0, filter.ReleaseWait(Record, 40 + ShortcutPressFilter.ReleaseSettle));
        Assert.Null(filter.ReleaseWait(Record, GnomeWait)); // told once
    }

    [Fact]
    public void ATapWithAltUpFirstIsReleasedAfterTheRepeatDelayAndTheNextTapCounts()
    {
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(Record, 0));
        Assert.Equal(1, filter.ReleaseWait(Record, GnomeWait - 1));
        Assert.Equal(0, filter.ReleaseWait(Record, GnomeWait));
        Assert.True(filter.Activated(Record, GnomeWait + 100));
    }

    [Fact]
    public void ALongHoldWithAltUpFirstIsOnePressReleasedOnlyAfterTheLastRepeat()
    {
        // Captured: 6.5 s, the first repeat after 501 ms, then every 28 to 38 ms; no Deactivated.
        var filter = new ShortcutPressFilter { HeldWait = GnomeWait };
        Assert.True(filter.Activated(Record, 0));
        var last = 501L;
        for (var t = last; t <= 6500; t += t % 2 == 0 ? 38 : 29)
        {
            Assert.True(filter.ReleaseWait(Record, t) > 0);
            Assert.False(filter.Activated(Record, t));
            last = t;
        }
        Assert.Equal(1, filter.ReleaseWait(Record, last + GnomeWait - 1));
        Assert.Equal(0, filter.ReleaseWait(Record, last + GnomeWait));
    }

    [Theory]
    [InlineData("true", "uint32 500", "uint32 30", 750)]
    [InlineData("true\n", "uint32 2000\n", "uint32 30\n", 2250)]
    [InlineData("true", "uint32 200", "uint32 1000", 1250)]
    [InlineData("false", "uint32 500", "uint32 30", KeyRepeat.NoRepeatWait)]
    [InlineData(null, null, null, KeyRepeat.UnknownWait)]
    [InlineData("true", "fast", "uint32 30", KeyRepeat.UnknownWait)]
    public void TheWaitFollowsTheKeyboardSettings(string? repeat, string? delay, string? interval, long expected) =>
        Assert.Equal(expected, KeyRepeat.ReleaseWait(repeat, delay, interval));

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
    public void ArmedAgainWhenTheWindowComesAfterALongHoldTheHeldKeysAreRefused()
    {
        var shield = new ShortcutKeyShield();
        shield.Arm(0);
        shield.Arm(6500);
        shield.CtrlPressed(6510); // the held Ctrl, sent along with the focus
        for (var t = 6520L; t < 9000; t += 30) Assert.True(shield.Refuses(ctrlDown: true, t));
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
