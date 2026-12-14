using System.Text;
using EchoDiar.Linux.Core.Shell;

namespace EchoDiar.Linux.Tests.Shell;

// Guards the app's side of the GNOME Shell helper's socket protocol (linux/gnome-extension/echodiar-helper@coprimal.dev):
// the app only trusts a server that is gnome-shell itself, and every line from the socket is untrusted input, so a
// malformed or oversize line is a parse failure (never an exception in the reader loop) and window titles from other
// apps reach the UI capped and without control characters.
public sealed class ShellHelperContractTests
{
    private const string Firefox =
        """{"id":7,"title":"Mozilla Firefox","wmClass":"firefox_firefox","pid":6483,"rect":[67,32,1277,688],"monitor":0,"client":"wayland","minimized":false,"focused":true}""";

    private static readonly ShellWindow FirefoxWindow =
        new(7, "Mozilla Firefox", "firefox_firefox", 6483, new ShellRect(67, 32, 1277, 688), 0, ShellClient.Wayland, false, true);

    private static ShellHelperMessage Parse(string line) => ShellHelperContract.Parse(Encoding.UTF8.GetBytes(line));

    private static ShellWindow WindowTitled(string jsonTitle)
    {
        var reply = Assert.IsType<ShellWindowsReply>(Parse(
            $$"""{"id":1,"result":[{"id":2,"title":{{jsonTitle}},"wmClass":{{jsonTitle}},"pid":0,"rect":[0,0,1,1],"monitor":-1,"client":"x11","minimized":true,"focused":false}],"t":1}"""));
        return Assert.Single(reply.Windows);
    }

    [Theory]
    [InlineData(5316, 5316, true)]
    [InlineData(5316, 5317, false)] // another process listens on the socket path
    [InlineData(0, 0, false)] // both lookups failed
    [InlineData(-1, -1, false)]
    public void OnlyTheProcessOwningOrgGnomeShellIsTrustedAsTheServer(long peerPid, long shellPid, bool trusted) =>
        Assert.Equal(trusted, ShellHelperContract.IsTrustedServer(peerPid, shellPid));

    [Fact]
    public void ParsesTheHelloAndTheReplies()
    {
        Assert.Equal(new ShellHello(1, 1000), Parse("""{"hello":"EchoDiar helper","version":1,"t":1000,"later":"field"}"""));

        var windows = Assert.IsType<ShellWindowsReply>(Parse($$"""{"id":3,"result":[{{Firefox}}],"t":2000}"""));
        Assert.Equal((3L, 2000L), (windows.Id, windows.T));
        Assert.Equal(FirefoxWindow, Assert.Single(windows.Windows));

        Assert.Equal(new ShellPointerReply(4, new ShellPointer(839, 120, 0, FirefoxWindow), 3000),
            Parse($$"""{"id":4,"result":{"x":839,"y":120,"monitor":0,"window":{{Firefox}}},"t":3000}"""));
        Assert.Equal(new ShellPointerReply(5, new ShellPointer(1, 2, 1, null), 3001),
            Parse("""{"id":5,"result":{"x":1,"y":2,"monitor":1,"window":null},"t":3001}"""));
    }

    [Theory]
    [InlineData("""{"signal":"ButtonPressed","button":"left","x":839,"y":120,"window":7,"t":42}""", ShellButton.Left, 7UL)]
    [InlineData("""{"signal":"ButtonPressed","button":"right","x":839,"y":120,"window":null,"t":42}""", ShellButton.Right, null)]
    [InlineData("""{"signal":"ButtonPressed","button":"middle","x":839,"y":120,"window":7,"t":42}""", ShellButton.Middle, 7UL)]
    public void ParsesButtonPresses(string line, ShellButton button, ulong? window) =>
        Assert.Equal(new ShellButtonPressed(button, 839, 120, window, 42), Parse(line));

    [Fact]
    public void ParsesGeometryChanges() =>
        Assert.Equal(new ShellWindowGeometryChanged(FirefoxWindow, 43),
            Parse($$"""{"signal":"WindowGeometryChanged","window":{{Firefox}},"t":43}"""));

    [Fact]
    public void ParsesAClosedWindow() =>
        Assert.Equal(new ShellWindowClosed(7, 44), Parse("""{"signal":"WindowClosed","window":7,"t":44}"""));

    [Theory]
    [InlineData("""{"error":"AccessDenied"}""", null, ShellHelperError.AccessDenied)]
    [InlineData("""{"id":null,"error":"BadRequest"}""", null, ShellHelperError.BadRequest)]
    [InlineData("""{"id":3,"error":"UnknownMethod"}""", 3L, ShellHelperError.UnknownMethod)]
    [InlineData("""{"id":4,"error":"Failed"}""", 4L, ShellHelperError.Failed)]
    [InlineData("""{"id":5,"error":"SomethingNew"}""", 5L, ShellHelperError.Unknown)]
    public void ParsesErrors(string line, long? id, ShellHelperError error) =>
        Assert.Equal(new ShellErrorReply(id, error), Parse(line));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"hello":"EchoDiar helper","version":1""")]
    [InlineData("""{"hello":"EchoDiar helper","version":1,"t":1} trailing""")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"hello":"EchoDiar helper","version":1}""")] // no t
    [InlineData("""{"id":1,"result":5,"t":1}""")]
    [InlineData("""{"id":"1","result":[],"t":1}""")] // the app only sends numeric ids
    [InlineData("""{"signal":"ButtonPressed","button":"back","x":1,"y":2,"window":null,"t":1}""")]
    [InlineData("""{"signal":"ButtonPressed","button":"left","x":1.5,"y":2,"window":null,"t":1}""")]
    [InlineData("""{"signal":"WindowGeometryChanged","window":{"id":1,"title":"a","wmClass":"b","pid":1,"rect":[1,2,3],"monitor":0,"client":"wayland","minimized":false,"focused":false},"t":1}""")]
    [InlineData("""{"signal":"WindowGeometryChanged","window":{"id":1,"title":"a","wmClass":"b","pid":1,"rect":[1,2,3,4],"monitor":0,"client":"mir","minimized":false,"focused":false},"t":1}""")]
    [InlineData("""{"signal":"WindowClosed","window":"7","t":1}""")] // a closed window's id must be a number
    [InlineData("""{"signal":"WindowClosed","window":-1,"t":1}""")]
    [InlineData("""{"signal":"SomethingNew","t":1}""")]
    public void MalformedLinesAreFailures(string line) =>
        Assert.IsType<ShellParseFailure>(Parse(line));

    [Fact]
    public void ALineOverTheCapIsRejected()
    {
        const string hello = """{"hello":"EchoDiar helper","version":1,"t":1}""";
        var full = hello.PadRight(ShellHelperContract.MaxLineBytes); // trailing spaces are valid JSON
        Assert.IsType<ShellHello>(Parse(full));
        Assert.IsType<ShellParseFailure>(Parse(full + " "));
    }

    [Theory]
    [InlineData("null", "")]
    [InlineData("\"Daily\\u0000 stand\\u001bup\\u007f\\u0085\\r\\n\\u2028\\u2029 - Meet\"", "Daily standup - Meet")]
    [InlineData("\"\\ud800 lone\"", "")] // not valid UTF-16: dropped, the rest of the reply still parses
    public void TitlesAndClassesAreSanitized(string jsonTitle, string expected)
    {
        var window = WindowTitled(jsonTitle);
        Assert.Equal(expected, window.Title);
        Assert.Equal(expected, window.WmClass);
    }

    [Fact]
    public void LongTitlesAreCappedAfterStrippingWithoutSplittingASurrogatePair()
    {
        var controls = string.Concat(Enumerable.Repeat("\\u0007", 300));
        var window = WindowTitled($"\"{controls}{new string('a', 255)}\\ud83d\\ude00tail\"");
        Assert.Equal(new string('a', 255), window.Title);
        Assert.Equal(new string('a', 255), window.WmClass);

        Assert.Equal(new string('b', ShellHelperContract.MaxTitleLength),
            WindowTitled($"\"{new string('b', 10_000)}\"").Title);
    }

    [Theory]
    [InlineData(ShellHelperMethod.ListWindows, 1L, "{\"id\":1,\"method\":\"ListWindows\"}\n")]
    [InlineData(ShellHelperMethod.GetPointer, 42L, "{\"id\":42,\"method\":\"GetPointer\"}\n")]
    public void BuildsRequestLines(ShellHelperMethod method, long id, string expected) =>
        Assert.Equal(expected, ShellHelperContract.Request(id, method));
}
