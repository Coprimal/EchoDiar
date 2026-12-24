using System.Text;
using EchoDiar.Core;
using EchoDiar.Core.Json;
using EchoDiar.Core.Model;
using EchoDiar.Core.Settings;

namespace EchoDiar.Tests.Core;

// Guards the library organize files (tags.json, folders.json): the per-meeting tag cap, how a new tag picks its color,
// and the folder tree's moves, deletes and depth limit. The Swift twin
// (Packages/EchoKit/Tests/EchoCoreTests/LibraryOrganizeTests.swift) runs the same cases.
public sealed class LibraryOrganizeTests
{
    // A sixth tag is refused for the meeting that already has five, in the same call that gives it to another meeting.
    [Fact]
    public void AssigningASixthTagSkipsOnlyTheFullMeeting()
    {
        var library = new LibraryTags();
        var full = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var five = Enumerable.Range(1, 5).Select(i => library.Create($"Tag {i}")!).ToList();
        foreach (var tag in five) library.Assign(tag.Id, [full]);
        var sixth = library.Create("Tag 6")!;

        var skipped = library.Assign(sixth.Id, [full, empty]);

        Assert.Equal([full], skipped);
        Assert.Equal(five.Select(t => t.Id), library.TagIDs(full));
        Assert.Equal([sixth.Id], library.TagIDs(empty));
    }

    // A new tag takes the least-used palette key; among equally used keys, the earliest in palette order.
    [Fact]
    public void NewTagTakesTheLeastUsedPaletteColor()
    {
        var library = new LibraryTags();
        var index = 0;
        foreach (var color in LibraryTags.Palette.Append("red"))
            Assert.NotNull(library.Create($"Tag {index++}", color: color));

        // Every key once, red twice: blue is the first of the least used.
        Assert.Equal("blue", library.Create("Next")!.Color);
        // Now red and blue twice: green.
        Assert.Equal("green", library.Create("After")!.Color);
    }

    // A meeting is in at most one folder: moving it into B takes it out of A.
    [Fact]
    public void MovingAMeetingIntoAFolderTakesItOutOfItsOldFolder()
    {
        var library = new LibraryFolders();
        var a = library.Create("A")!;
        var b = library.Create("B")!;
        var meeting = Guid.NewGuid();

        library.MoveConversations([meeting], a.Id);
        library.MoveConversations([meeting], b.Id);

        Assert.Equal(b.Id, library.FolderID(meeting));
        Assert.Empty(library.ConversationIDs(a.Id, new HashSet<Guid> { meeting }));
        Assert.Equal([meeting], library.ConversationIDs(b.Id, new HashSet<Guid> { meeting }));
    }

    // Deleting a folder unfiles its own meetings and moves its subfolder up one level with its meetings; the moved-up
    // subfolder takes the first free " (n)" suffix when its new siblings already use its name.
    [Fact]
    public void DeletingAFolderUnfilesItsMeetingsAndMovesItsSubfolderUp()
    {
        var library = new LibraryFolders();
        var clients = library.Create("Clients")!;
        var acme = library.Create("Acme", clients.Id)!;
        Assert.NotNull(library.Create("Acme"));
        var own = Guid.NewGuid();
        var nested = Guid.NewGuid();
        library.MoveConversations([own], clients.Id);
        library.MoveConversations([nested], acme.Id);

        library.Delete(clients.Id);

        Assert.Null(library.FolderID(own));
        Assert.Equal(acme.Id, library.FolderID(nested));
        Assert.Equal(1, library.Depth(acme.Id));
        Assert.Equal("Acme (2)", library.Path(acme.Id));
    }

    // Folders nest at most three levels: a fourth level is refused, both when created and when a two-level subtree is
    // moved under a depth-2 folder.
    [Fact]
    public void FoldersNestAtMostThreeLevels()
    {
        var library = new LibraryFolders();
        var a = library.Create("A")!;
        var b = library.Create("B", a.Id)!;
        var c = library.Create("C", b.Id)!;
        Assert.Null(library.Create("D", c.Id));

        var x = library.Create("X")!;
        var y = library.Create("Y", x.Id)!;

        Assert.False(library.Move(x.Id, b.Id));
        Assert.Equal(2, library.Depth(y.Id));
        Assert.True(library.Move(x.Id, a.Id));
        Assert.Equal("A / X / Y", library.Path(y.Id));
    }

    // A hand-edited tags.json / folders.json reads with the editing rules: names normalized (control characters,
    // newlines, a leading "#" and commas for tags, "/" for folders, the 32-character tag cap), descriptions trimmed and
    // tag descriptions cut to 120; an entry whose name is empty once normalized is skipped, its child folder top-level.
    [Fact]
    public void ReadingNormalizesHandEditedNamesAndDescriptions()
    {
        var longText = new string('d', 200);
        var tagsJson = $$"""
        {"tags": [
          {"id": "00000000-0000-0000-0000-000000000001", "color": "mauve", "description": "\n  {{longText}} \n",
           "name": "  #Weekly\nsync,\u0007 xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"},
          {"id": "00000000-0000-0000-0000-000000000002", "color": "red", "name": " \t# "}
        ]}
        """;
        var foldersJson = """
        {"folders": [
          {"id": "00000000-0000-0000-0000-000000000011", "name": " \u0001/ "},
          {"id": "00000000-0000-0000-0000-000000000012", "name": "Clients/Acme\u0001\nTeam", "description": "\n Notes \n",
           "parentID": "00000000-0000-0000-0000-000000000011"}
        ], "smartFolders": [
          {"id": "00000000-0000-0000-0000-000000000021", "name": "Open\titems"},
          {"id": "00000000-0000-0000-0000-000000000022", "name": "//"}
        ]}
        """;

        var tags = SwiftJson.Deserialize<LibraryTags>(Encoding.UTF8.GetBytes(tagsJson)).Tags;
        var library = SwiftJson.Deserialize<LibraryFolders>(Encoding.UTF8.GetBytes(foldersJson));

        Assert.Equal(["Weekly sync " + new string('x', 20)], tags.Select(t => t.Name));
        Assert.Equal(new string('d', 120), tags[0].Description);
        Assert.Equal("mauve", tags[0].Color);
        Assert.Equal(["ClientsAcme Team"], library.Folders.Select(f => f.Name));
        Assert.Equal("Notes", library.Folders[0].Description);
        Assert.Null(library.Folders[0].ParentID);
        Assert.Equal(["Open items"], library.SmartFolders.Select(s => s.Name));
    }

    // A tag name normalizes to a fixed point: every leading "#" goes (not the keycap emoji "#️⃣"), so a name the app
    // stores reads back unchanged and never turns empty or into another tag's name on the next read.
    [Fact]
    public void TagNameNormalizesTheSameTwice()
    {
        foreach (var name in new[] { "##work", "# # work", "#️⃣ Ideas", "#" + new string('a', 40) })
        {
            var once = LibraryTags.NormalizedName(name);
            Assert.NotNull(once);
            Assert.Equal(once, LibraryTags.NormalizedName(once));
        }
        Assert.Equal("work", LibraryTags.NormalizedName("##work"));
        Assert.Equal("#️⃣ Ideas", LibraryTags.NormalizedName("#️⃣ Ideas"));
        Assert.Null(LibraryTags.NormalizedName("##"));
        Assert.Null(LibraryTags.NormalizedName("# #"));

        var library = new LibraryTags();
        Assert.Null(library.Create("# #"));
        var work = library.Create("##work")!;
        Assert.Equal(work.Id, library.Create("#work")?.Id);
        var read = SwiftJson.Deserialize<LibraryTags>(SwiftJson.Serialize(library));
        Assert.Equal(["work"], read.Tags.Select(t => t.Name));
    }

    // A filter on a tag and a folder matches a meeting with the tag in a subfolder of that folder, not one with the tag
    // in another folder; a filter whose tag ids are all unknown matches nothing.
    [Fact]
    public void FilterMatchesTagsAndSubfoldersAndNothingForUnknownTags()
    {
        var organize = new Organize();
        var tag = organize.Tags.Create("Client")!;
        var parent = organize.Folders.Create("Clients")!;
        var child = organize.Folders.Create("Acme", parent.Id)!;
        var other = organize.Folders.Create("Internal")!;
        var inChild = new Conversation { Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.Now };
        var inOther = new Conversation { Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.Now };
        organize.Tags.Assign(tag.Id, [inChild.Id, inOther.Id]);
        organize.Folders.MoveConversations([inChild.Id], child.Id);
        organize.Folders.MoveConversations([inOther.Id], other.Id);

        var filter = new LibraryFilter { TagIDs = [Guid.NewGuid(), tag.Id], Folder = FolderCondition.Folder(parent.Id) };
        Assert.True(filter.Matches(inChild, organize));
        Assert.False(filter.Matches(inOther, organize));

        var unknownTags = new LibraryFilter { TagIDs = [Guid.NewGuid()] };
        Assert.False(unknownTags.Matches(inChild, organize));
    }

    // A new meeting goes into the default folder: none when it is unset, when it is no longer a folder, or while the AI
    // files meetings after transcription.
    [Fact]
    public void NewMeetingGoesIntoTheDefaultFolderUnlessTheAIFilesIt()
    {
        var library = new LibraryFolders();
        var work = library.Create("Work")!;

        Assert.Null(library.FolderForNewMeeting(new AppSettings()));
        Assert.Equal(work.Id, library.FolderForNewMeeting(new AppSettings { DefaultFolderID = work.Id }));
        var aiFiles = new AppSettings { OrganizeFilesMeetings = true, DefaultFolderID = work.Id };
        Assert.Null(library.FolderForNewMeeting(aiFiles));
        Assert.Null(library.FolderForNewMeeting(new AppSettings { DefaultFolderID = Guid.NewGuid() }));
    }

    // Deleting the default folder clears the setting; deleting its parent keeps it, as the folder moves up one level.
    [Fact]
    public void DeletingTheDefaultFolderClearsItButDeletingItsParentKeepsIt()
    {
        var library = new LibraryFolders();
        var parent = library.Create("Clients")!;
        var child = library.Create("Acme", parent.Id)!;
        var settings = new AppSettings { DefaultFolderID = child.Id };

        library.Delete(parent.Id);
        var afterParent = settings.ClearingDefaultFolder(new HashSet<Guid> { parent.Id });
        Assert.Same(settings, afterParent);
        Assert.Equal(child.Id, library.FolderForNewMeeting(afterParent));

        library.Delete(child.Id);
        var afterChild = afterParent.ClearingDefaultFolder(new HashSet<Guid> { child.Id });
        Assert.Null(afterChild.DefaultFolderID);
        Assert.Equal(child.Id, settings.DefaultFolderID);
    }

    // Merging a tag moves its meetings (also one that already has five tags) and its smart folders to the target, once
    // each, and deletes it; the target keeps its own fields. Into itself, or with an unknown id, nothing changes.
    [Fact]
    public void MergingATagMovesItsMeetingsAndSmartFoldersToTheTarget()
    {
        var organize = new Organize();
        var target = organize.Tags.Create("Hiring", "Interviews", "teal")!;
        var source = organize.Tags.Create("Recruiting", "Candidates", "red")!;
        var others = Enumerable.Range(1, 4).Select(i => organize.Tags.Create($"Tag {i}")!).ToList();
        var full = Guid.NewGuid();
        var both = Guid.NewGuid();
        foreach (var tag in others.Prepend(source)) organize.Tags.Assign(tag.Id, [full]);
        foreach (var tag in new[] { target, source }) organize.Tags.Assign(tag.Id, [both]);
        organize.Folders.SaveSmartFolder("Both", new LibraryFilter { TagIDs = [source.Id, others[0].Id, target.Id] });
        organize.Folders.SaveSmartFolder("Source", new LibraryFilter { TagIDs = [source.Id] });

        var tagsBefore = SwiftJson.Serialize(organize.Tags);
        var foldersBefore = SwiftJson.Serialize(organize.Folders);
        Assert.False(organize.MergeTag(source.Id, source.Id));
        Assert.False(organize.MergeTag(Guid.NewGuid(), target.Id));
        Assert.False(organize.MergeTag(source.Id, Guid.NewGuid()));
        Assert.Equal(tagsBefore, SwiftJson.Serialize(organize.Tags));
        Assert.Equal(foldersBefore, SwiftJson.Serialize(organize.Folders));

        Assert.True(organize.MergeTag(source.Id, target.Id));

        Assert.Equal(others.Select(t => t.Id).Prepend(target.Id), organize.Tags.TagIDs(full));
        Assert.Equal([target.Id], organize.Tags.TagIDs(both));
        Assert.Equal([target.Id, others[0].Id], organize.Folders.SmartFolders[0].Filter.TagIDs);
        Assert.Equal([target.Id], organize.Folders.SmartFolders[1].Filter.TagIDs);
        Assert.Equal(others.Select(t => t.Id).Prepend(target.Id), organize.Tags.Tags.Select(t => t.Id));
        var kept = organize.Tags.Tags[0];
        Assert.Equal(("Hiring", "Interviews", "teal"), (kept.Name, kept.Description, kept.Color));
        Assert.Equal(2, kept.ConversationIDs.Count);
    }

    // A merge whose folders.json cannot be written leaves tags.json as it was, so it can be repeated.
    [Fact]
    public async Task AMergeThatCannotWriteTheFoldersKeepsBothTags()
    {
        var root = Directory.CreateTempSubdirectory("EchoDiarTests-").FullName;
        try
        {
            var store = new OrganizeStore(root);
            var (source, target) = await store.MutateAsync(organize =>
            {
                var from = organize.Tags.Create("Recruiting")!.Id;
                var into = organize.Tags.Create("Hiring")!.Id;
                organize.Folders.SaveSmartFolder("Source", new LibraryFilter { TagIDs = [from] });
                return (from, into);
            });
            // A directory in its place: the write fails.
            var foldersPath = Path.Combine(root, LibraryFolders.FileName);
            File.Delete(foldersPath);
            Directory.CreateDirectory(foldersPath);

            await Assert.ThrowsAnyAsync<Exception>(() => store.MutateAsync(o => o.MergeTag(source, target)));
            Assert.Equal([source, target], LibraryTags.Read(root).Tags.Select(t => t.Id));

            Directory.Delete(foldersPath);
            Assert.True(await store.MutateAsync(o => o.MergeTag(source, target)));
            Assert.Equal([target], LibraryTags.Read(root).Tags.Select(t => t.Id));
            Assert.Equal([target], LibraryFolders.Read(root).SmartFolders[0].Filter.TagIDs);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
