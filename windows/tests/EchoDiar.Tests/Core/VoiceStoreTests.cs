using System.Text;
using EchoDiar.Core;

namespace EchoDiar.Tests.Core;

// Guards VoiceStore, the one writer of the remembered voices: what it keeps, what it deletes and that nobody else can
// read it. The Swift twin (Packages/EchoKit/Tests/EchoCoreTests/VoiceStoreTests.swift) runs the same steps.
public sealed class VoiceStoreTests : IDisposable
{
    // A measured embedder; its similarity limit is about 0.79.
    private const string Embedder = "pyannote-community-1@df2625ac79a7ac6b65ad868fee6d80f320da4232#2";
    private const string OtherEmbedder =
        "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced@0743f301363dec56491a490f6d6cbc9d67f9a3bf#2";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;
    private readonly string _unreadable;

    public VoiceStoreTests()
    {
        _file = Path.Combine(_dir, "voices.json");
        _unreadable = Path.Combine(_dir, "voices.unreadable.json");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static VoiceStore.Sample Sample(double seconds, float[]? vector = null, string embedder = Embedder) => new()
    {
        Embedder = embedder,
        Vector = vector ?? [1, 0],
        CreatedAt = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(seconds),
    };

    private static async Task<string> Remember(VoiceStore store, string name, VoiceStore.Sample sample)
    {
        Assert.True(await store.RememberAsync(sample, await store.TicketAsync(name)));
        return (await store.PeopleAsync()).First(p => p.Name == name).Id;
    }

    /// <summary>The people as text, with the seconds of each sample.</summary>
    private static async Task<string> Seconds(VoiceStore store) => string.Join("; ", (await store.PeopleAsync()).Select(p =>
        $"{p.Name}: {string.Join(" ", p.Samples.Select(s => (s.CreatedAt - Sample(0).CreatedAt).TotalSeconds))}"));

    private IEnumerable<string?> FileNames() => Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order();

    [Fact]
    public async Task ReadsTheFormatOfBothApps()
    {
        // The same text is in the Swift test.
        const string json = """
            {"people":[{"id":"6F9619FF-8B86-4011-B42D-00C04FC964FF","name":"Thị Ánh","samples":[
            {"createdAt":788918400.25,"embedder":"model@1#2","vector":[0.6,-0.8,1e-05]}]}]}
            """;
        File.WriteAllText(_file, json);
        var store = new VoiceStore(_dir);
        await Check(store);

        // A rewrite keeps every value.
        await store.DeleteAsync(await Remember(store, "Bob", Sample(1)));
        await Check(new VoiceStore(_dir));

        static async Task Check(VoiceStore store)
        {
            var person = Assert.Single(await store.PeopleAsync());
            Assert.Equal("6F9619FF-8B86-4011-B42D-00C04FC964FF", person.Id);
            Assert.Equal("Thị Ánh", person.Name);
            var sample = Assert.Single(person.Samples);
            Assert.Equal("model@1#2", sample.Embedder);
            Assert.Equal([0.6f, -0.8f, 0.00001f], sample.Vector);
            Assert.Equal(Sample(788_918_400.25).CreatedAt, sample.CreatedAt);
        }
    }

    [Fact]
    public async Task FileStaysOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no file modes; the folder is the user's own.");
            return; // The platform check of the compiler does not know that Skip throws.
        }
        File.WriteAllText(_file, """{"people":[]}""");
        File.SetUnixFileMode(_file, (UnixFileMode)0b110_100_100);
        var store = new VoiceStore(_dir);
        for (var second = 1; second <= 2; second++)
        {
            await Remember(store, "Anna", Sample(second));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_file));
        }
        Assert.Equal(["voices.json"], FileNames());
    }

    [Fact]
    public async Task DeleteAllLeavesNoVoiceprint()
    {
        var store = new VoiceStore(_dir);
        await Remember(store, "Anna", Sample(1));
        File.WriteAllText(_unreadable, "{ not json");
        File.WriteAllText(Path.Combine(_dir, ".voices.json.0123.tmp"), "cut off");
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{}");

        await store.DeleteAllAsync();

        Assert.Empty(await store.PeopleAsync());
        Assert.False(await store.HasUnreadableFileAsync());
        Assert.Equal(["settings.json"], FileNames());

        // A file that cannot be removed (a directory in its place) fails the call, but keeps no other one.
        Directory.CreateDirectory(_file);
        File.WriteAllText(_unreadable, "{ not json");
        File.WriteAllText(Path.Combine(_dir, ".voices.json.0123.tmp"), "cut off");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.DeleteAllAsync());
        Assert.Equal(["settings.json", "voices.json"], FileNames());
    }

    [Fact]
    public async Task LateRememberIsDropped()
    {
        var store = new VoiceStore(_dir);
        var anna = await Remember(store, "Anna", Sample(1));
        var bob = await Remember(store, "Bob", Sample(1));

        // Deleted under the name it got meanwhile.
        var forAnna = await store.TicketAsync("Anna");
        var forCarl = await store.TicketAsync("Carl");
        await store.RenameAsync(anna, "Anne");
        await store.DeleteAsync(anna);
        Assert.False(await store.RememberAsync(Sample(2), forAnna));
        // The voice to move was deleted, though not the name it goes to.
        Assert.False(await store.RememberAsync(Sample(2), forCarl, movingFrom: new HashSet<string> { bob, anna }));
        // Somebody else's delete changes nothing.
        Assert.True(await store.RememberAsync(Sample(2), forCarl));

        var forBob = await store.TicketAsync("Bob");
        var forDora = await store.TicketAsync("Dora");
        await store.DeleteAsync(bob);
        Assert.False(await store.RememberAsync(Sample(2), forBob));
        await store.DeleteAllAsync();
        Assert.False(await store.RememberAsync(Sample(2), forDora));
        Assert.Empty(await store.PeopleAsync());

        // Remembered again after the delete.
        await Remember(store, "Bob", Sample(3));
    }

    [Fact]
    public async Task LateRememberFollowsARename()
    {
        var store = new VoiceStore(_dir);
        var bob = await Remember(store, "Bob", Sample(1));
        var ticket = await store.TicketAsync("Bob");
        await store.RenameAsync(bob, "Robert");
        Assert.Empty(await store.PeopleAlikeAsync(Sample(2), ticket));
        Assert.True(await store.RememberAsync(Sample(2), ticket));
        Assert.Equal("Robert: 1 2", await Seconds(store));
    }

    [Fact]
    public async Task SameNameIsOnePersonWithTheNewestThree()
    {
        var store = new VoiceStore(_dir);
        var anna = await Remember(store, "Anna", Sample(1, embedder: OtherEmbedder));
        foreach (var second in new[] { 5, 2, 4, 3 })
            Assert.True(await store.RememberAsync(Sample(second), await store.TicketAsync(" aNNa\n")));
        Assert.Equal("Anna: 1 3 4 5", await Seconds(store));

        await Remember(store, "Bob", Sample(6));
        await store.RenameAsync(anna, "ANNA");
        await store.RenameAsync(anna, "bob ");
        Assert.Equal("bob: 1 4 5 6", await Seconds(store));
        Assert.Equal(anna, Assert.Single(await store.PeopleAsync()).Id);
        Assert.Equal("bob: 1 4 5 6", await Seconds(new VoiceStore(_dir)));
    }

    [Fact]
    public async Task MoveTakesOnlyTheAlikeSamplesOfThatPerson()
    {
        var store = new VoiceStore(_dir);
        var wrong = await Remember(store, "Ana", Sample(1));
        await Remember(store, "Ana", Sample(2, [0, 1]));
        await Remember(store, "Ana", Sample(3, embedder: OtherEmbedder));
        await Remember(store, "Bob", Sample(4));

        Assert.True(await store.RememberAsync(Sample(5, [0.9f, 0.1f]), await store.TicketAsync("Anna"), new HashSet<string> { wrong }));
        Assert.Equal("Ana: 2 3; Bob: 4; Anna: 1 5", await Seconds(store));

        // Nothing left: the person goes. The own name of the person is a plain "Remember".
        var anna = (await store.PeopleAsync()).Single(p => p.Name == "Anna").Id;
        Assert.True(await store.RememberAsync(Sample(6), await store.TicketAsync("Bob"), new HashSet<string> { anna }));
        Assert.Equal("Ana: 2 3; Bob: 4 5 6", await Seconds(store));
        Assert.True(await store.RememberAsync(Sample(7, [0, 1]), await store.TicketAsync("ana"), new HashSet<string> { wrong }));
        Assert.Equal("Ana: 2 3 7; Bob: 4 5 6", await Seconds(store));

        // From two people at once.
        var carl = await Remember(store, "Carl", Sample(8, [0.9f, 0.1f]));
        var bob = (await store.PeopleAsync()).Single(p => p.Name == "Bob").Id;
        Assert.True(await store.RememberAsync(Sample(9), await store.TicketAsync("Dora"), new HashSet<string> { bob, carl }));
        Assert.Equal("Ana: 2 3 7; Dora: 6 8 9", await Seconds(store));
    }

    [Fact]
    public async Task UnusableFileIsNeverWrittenOver()
    {
        // Does not decode: set aside, in place of an older one.
        File.WriteAllText(_unreadable, "older");
        var bad = Encoding.UTF8.GetBytes("""{"people":[{"id":"1"}]}""");
        File.WriteAllBytes(_file, bad);
        var store = new VoiceStore(_dir);
        Assert.True(await store.HasUnreadableFileAsync());
        await Remember(store, "Anna", Sample(1));
        Assert.Equal(bad, File.ReadAllBytes(_unreadable));
        Assert.Equal(["voices.json", "voices.unreadable.json"], FileNames());

        // Cannot be read (a directory in its place): stays, and saving fails until it can be read.
        var saved = File.ReadAllBytes(_file);
        File.Delete(_file);
        File.Delete(_unreadable);
        Directory.CreateDirectory(_file);
        var blocked = new VoiceStore(_dir);
        Assert.True(await blocked.HasUnreadableFileAsync());
        await Assert.ThrowsAsync<VoiceFileBlockedException>(
            async () => await blocked.RememberAsync(Sample(2), await blocked.TicketAsync("Bob")));
        Assert.Empty(Directory.GetFileSystemEntries(_file));
        Assert.False(File.Exists(_unreadable));
        Directory.Delete(_file);
        File.WriteAllBytes(_file, saved);
        await Remember(blocked, "Bob", Sample(2));
        Assert.Equal("Anna: 1; Bob: 2", await Seconds(blocked));
    }

    [Fact]
    public async Task DefaultLabelsAreRefused()
    {
        var store = new VoiceStore(_dir);
        var anna = await Remember(store, "Anna", Sample(1));
        foreach (var name in new[] { "", " \n", "me", "Speaker 2", "SPEAKER  12 ", "speaker3" })
        {
            await Assert.ThrowsAsync<VoiceNameException>(() => store.TicketAsync(name));
            await Assert.ThrowsAsync<VoiceNameException>(() => store.RenameAsync(anna, name));
        }
        foreach (var name in new[] { "Speaker", "Speaker Two", "Megan" }) await store.TicketAsync(name);
    }
}
