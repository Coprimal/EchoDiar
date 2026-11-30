using System.Text;
using System.Text.Json;
using EchoDiar.Core.Model;

namespace EchoDiar.Tests.Core;

// Guards notes.md reading (the same string as macOS from the same bytes) and the bookmarks.json changes: order at an
// equal time, unknown ids, and a corrupt file that a change never overwrites. macOS NotesAndBookmarksTests uses the same
// inputs and expectations.
public sealed class NotesAndBookmarksTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));

    public NotesAndBookmarksTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void NotesReadLikeMacOS()
    {
        // Shared input (same as macOS): a UTF-8 BOM, then text with an invalid byte (0xFF).
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Ghi chú "), 0xFF, .. Encoding.UTF8.GetBytes(" ok\n")];
        File.WriteAllBytes(Path.Combine(_dir, Conversation.NotesFileName), bytes);

        Assert.Equal("Ghi chú � ok\n", Conversation.ReadNotes(_dir));
        Assert.Equal("", Conversation.ReadNotes(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void BookmarkChangesKeepTheOrderAndSkipUnknownIds()
    {
        var path = Path.Combine(_dir, Conversation.BookmarksFileName);

        Conversation.AppendBookmark(5, "first", _dir);
        Conversation.AppendBookmark(5, "second", _dir);
        Conversation.AppendBookmark(2, "earlier", _dir);
        Assert.Equal(["earlier", "first", "second"], Conversation.ReadBookmarks(_dir).Select(b => b.Label));

        var before = File.ReadAllBytes(path);
        Conversation.RenameBookmark(Guid.NewGuid(), "renamed", _dir);
        Conversation.DeleteBookmark(Guid.NewGuid(), _dir);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void CorruptBookmarksAreNeverOverwritten()
    {
        var path = Path.Combine(_dir, Conversation.BookmarksFileName);
        var corrupt = Encoding.UTF8.GetBytes("{\"version\":1,\"bookmarks\":[{");
        File.WriteAllBytes(path, corrupt);

        Assert.ThrowsAny<JsonException>(() => Conversation.AppendBookmark(1, "new", _dir));
        Assert.ThrowsAny<JsonException>(() => Conversation.RenameBookmark(Guid.NewGuid(), "renamed", _dir));
        Assert.ThrowsAny<JsonException>(() => Conversation.DeleteBookmark(Guid.NewGuid(), _dir));
        Assert.Equal(corrupt, File.ReadAllBytes(path));
    }
}
