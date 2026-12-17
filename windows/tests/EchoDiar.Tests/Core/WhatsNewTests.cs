using EchoDiar.Core;
using EchoDiar.Core.Settings;

namespace EchoDiar.Tests.Core;

// Who sees the "What's new" tour: people who updated, never a fresh install (macOS WhatsNewTests). Settings go through
// settings.json, as at launch. Every test uses a temp root.
public sealed class WhatsNewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));
    private readonly SettingsStore _store;

    public WhatsNewTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new SettingsStore(new AppPaths(_dir));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void UpdatedInstallSeesTheTourOnce()
    {
        File.WriteAllText(_store.FilePath, """{"version":1,"onboardingCompleted":true}""");
        var settings = _store.Load();
        Assert.True(WhatsNew.ShouldShow(settings));

        // "Run setup again" leaves a pending tour pending.
        _store.Save(settings.CompletingOnboarding());
        settings = _store.Load();
        Assert.True(WhatsNew.ShouldShow(settings));

        _store.Save(settings with { WhatsNewSeen = WhatsNew.Revision });
        Assert.False(WhatsNew.ShouldShow(_store.Load()));
    }

    // No file (a fresh install), or an older build's file whose setup was never finished: no tour, before and after the
    // wizard ends.
    [Theory]
    [InlineData(null)]
    [InlineData("""{"version":1}""")]
    public void FirstSetupLeavesNothingToSee(string? json)
    {
        if (json is not null) File.WriteAllText(_store.FilePath, json);
        Assert.False(WhatsNew.ShouldShow(_store.Load()));

        _store.Save(_store.Load().CompletingOnboarding());
        var finished = _store.Load();
        Assert.True(finished.OnboardingCompleted);
        Assert.False(WhatsNew.ShouldShow(finished));
    }
}
