using System.Text;
using EchoDiar.Core;
using EchoDiar.Core.Model;

namespace EchoDiar.Tests.Core;

// Guards OrganizeStore, the one writer of the user's tags.json and folders.json: the first change reads the files
// before writing, an undecodable file is moved aside (never over an earlier backup) and a file that cannot be read is
// never written. The Swift twin (Packages/EchoKit/Tests/EchoCoreTests/OrganizeStoreTests.swift) runs the same steps.
public sealed class OrganizeStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));

    public OrganizeStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task StoreKeepsTheUsersFiles()
    {
        var tagsPath = Path.Combine(_dir, LibraryTags.FileName);
        var foldersPath = Path.Combine(_dir, LibraryFolders.FileName);

        // (a) A first change, with no load before it, keeps what the files hold and rewrites only the changed file.
        var tags = new LibraryTags();
        tags.Create("Kept");
        tags.Write(_dir);
        var folders = new LibraryFolders();
        folders.Create("Inbox");
        folders.Write(_dir);
        // Valid but not as the store writes it: a rewrite would drop the trailing newline.
        var foldersBytes = File.ReadAllBytes(foldersPath).Concat("\n"u8.ToArray()).ToArray();
        File.WriteAllBytes(foldersPath, foldersBytes);

        await new OrganizeStore(_dir).MutateAsync(o => { o.Tags.Create("Added"); });

        Assert.Equal(["Kept", "Added"], LibraryTags.Read(_dir).Tags.Select(t => t.Name));
        Assert.Equal(foldersBytes, File.ReadAllBytes(foldersPath));

        // (b) An undecodable tags.json is moved aside with its bytes and a fresh one is written; a second one later
        // goes to a timestamped backup and leaves the first backup as it was.
        var firstBad = Encoding.UTF8.GetBytes("{ not json");
        File.WriteAllBytes(tagsPath, firstBad);
        await new OrganizeStore(_dir).MutateAsync(o => { o.Tags.Create("Fresh"); });
        var backup = Path.Combine(_dir, "tags.unreadable.json");
        Assert.Equal(firstBad, File.ReadAllBytes(backup));
        Assert.Equal(["Fresh"], LibraryTags.Read(_dir).Tags.Select(t => t.Name));

        var secondBad = Encoding.UTF8.GetBytes("[still not tags]");
        File.WriteAllBytes(tagsPath, secondBad);
        await new OrganizeStore(_dir).MutateAsync(o => { o.Tags.Create("Again"); });
        Assert.Equal(firstBad, File.ReadAllBytes(backup));
        var stamped = Assert.Single(Directory.GetFiles(_dir, "tags.unreadable-*.json"));
        Assert.Equal(secondBad, File.ReadAllBytes(stamped));

        // (c) A folders.json that cannot be read (a directory in its place) is not moved aside and never written.
        File.Delete(foldersPath);
        Directory.CreateDirectory(foldersPath);
        var store = new OrganizeStore(_dir);
        await Assert.ThrowsAsync<OrganizeFileBlockedException>(
            () => store.MutateAsync(o => { o.Folders.Create("Lost"); }));
        Assert.True(Directory.Exists(foldersPath));
        Assert.Empty(Directory.GetFileSystemEntries(_dir, "folders.unreadable*"));

        // Once the file reads again, the same store loads it and writes it.
        Directory.Delete(foldersPath);
        var back = new LibraryFolders();
        back.Create("Back");
        back.Write(_dir);
        await store.MutateAsync(o => { o.Folders.Create("New"); });
        Assert.Equal(["Back", "New"], LibraryFolders.Read(_dir).Folders.Select(f => f.Name));
    }
}
