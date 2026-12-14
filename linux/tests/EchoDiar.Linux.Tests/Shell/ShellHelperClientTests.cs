using System.Text;
using EchoDiar.Linux.Core.Shell;

namespace EchoDiar.Linux.Tests.Shell;

// Guards the app's ShellHelper client logic: the socket reader never buffers more than MaxLineBytes of one untrusted
// line; installing the extension never rewrites the user's enabled-extensions list unless it read it exactly; and a
// browser meeting's title comes from the browser's own window, as on Windows.
public sealed class ShellHelperClientTests
{
    [Fact]
    public void TheFramerJoinsSplitLinesAndDropsAnOversizeLineOnly()
    {
        var framer = new ShellLineFramer();
        Assert.Empty(framer.Push("{\"a\":"u8));
        var lines = framer.Push("1}\n\n{\"b\":2}\n{\"c\""u8);
        Assert.Equal(["{\"a\":1}", "{\"b\":2}"], lines.Select(line => Encoding.UTF8.GetString(line)));

        // The rest of the pending line, then more than MaxLineBytes without a newline, in chunks: the whole line goes.
        Assert.Empty(framer.Push(":3"u8));
        var chunk = new byte[ShellHelperContract.MaxLineBytes / 2];
        Array.Fill(chunk, (byte)'x');
        for (var i = 0; i < 3; i++) Assert.Empty(framer.Push(chunk));
        var after = framer.Push("}\n{\"d\":4}\n"u8);

        Assert.Equal(["{\"d\":4}"], after.Select(line => Encoding.UTF8.GetString(line)));
        Assert.Equal(1, framer.OversizeLines);
    }

    [Theory]
    [InlineData("@as []\n", new string[0])]
    [InlineData("['vmpal-tools@tableplus.com', \"it's@x\", 'a\\\\b']", new[] { "vmpal-tools@tableplus.com", "it's@x", "a\\b" })]
    public void EnabledExtensionsRoundTripWithTheOtherEntriesKept(string printed, string[] expected)
    {
        var items = GSettingsText.ParseStringArray(printed);
        Assert.Equal(expected, items);
        Assert.Equal(expected, GSettingsText.ParseStringArray(GSettingsText.FormatStringArray(items!)));
    }

    [Theory]
    [InlineData("['a', 'b'")] // cut off
    [InlineData("['a' 'b']")]
    [InlineData("['a\\nb']")] // an escape the parser does not know
    [InlineData("No such schema 'org.gnome.shell'")]
    public void AnEnabledExtensionsValueThatDoesNotParseIsNeverRewritten(string printed) =>
        Assert.Null(GSettingsText.ParseStringArray(printed));

    [Fact]
    public void TheBrowserTitleIsTheRootProcessFocusedOrTopmostWindow()
    {
        static ShellWindow W(ulong id, string title, int pid, bool focused = false, bool minimized = false) =>
            new(id, title, "firefox_firefox", pid, new ShellRect(0, 0, 10, 10), 0, ShellClient.Wayland, minimized, focused);

        // Bottom to top. The focused window of another group pid loses to the root's windows.
        ShellWindow[] windows =
        [
            W(1, "Meet - abc-defg-hij", 100, minimized: true),
            W(2, "", 100),
            W(3, "Other app", 999, focused: true),
            W(4, "Inbox", 100),
            W(5, "Helper window", 101, focused: true),
        ];
        Assert.Equal("Inbox", BrowserTitleChoice.Choose(windows, 100, [100, 101]));
        Assert.Equal("Meet - abc-defg-hij", BrowserTitleChoice.Choose([W(1, "Meet - abc-defg-hij", 100, focused: true, minimized: true), W(4, "Inbox", 100)], 100, [100]));
        Assert.Equal("Helper window", BrowserTitleChoice.Choose(windows, 200, [101]));
        Assert.Null(BrowserTitleChoice.Choose(windows, 300, [300]));
    }
}
