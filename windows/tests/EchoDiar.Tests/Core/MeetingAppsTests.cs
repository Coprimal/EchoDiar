using EchoDiar.Core;

namespace EchoDiar.Tests.Core;

// Port of macOS MeetingAppsTests: the apps used in mainland China are detected, and each app the user sees has its own
// key (its row in Recording settings and its "Always"/"Ignore" choice).
public sealed class MeetingAppsTests
{
    [Theory]
    [InlineData("WeMeetApp.exe", "Tencent Meeting")]
    [InlineData("wxwork.exe", "WeCom")]
    [InlineData("Feishu.exe", "Feishu / Lark")]
    [InlineData("lark.exe", "Feishu / Lark")]
    [InlineData("DingTalk.exe", "DingTalk")]
    public void ChineseMeetingAppsAreKnown(string exe, string name)
    {
        var app = MeetingApps.ForExe(exe);
        Assert.NotNull(app);
        Assert.Equal(name, app.Name);
        Assert.False(app.IsBrowser);
    }

    [Fact]
    public void EveryAppHasItsOwnKey()
    {
        var keys = MeetingApps.Known.Select(app => app.AppExe).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var exes = MeetingApps.Known.SelectMany(app => app.Exes).ToList();
        Assert.Equal(exes.Count, exes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(exes, exe => Assert.Equal(exe.ToLowerInvariant(), exe));
    }
}
