using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Model;

namespace EchoDiar.Tests.Core;

// Ports of macOS LibraryStoreAudioFilesTests and LibraryStoreReloadTests.
public sealed class LibraryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));

    public LibraryStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // AudioFiles decides what audio-only deletion moves to the Recycle Bin: only the folder's own audio files.
    [Fact]
    public void AudioFilesListsOnlyTheRealAudioFilesOfTheFolder()
    {
        var folder = Path.Combine(_dir, "conversation");
        var outside = Path.Combine(_dir, "outside.m4a");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        foreach (var name in new[] { "audio.m4a", "audio.caf", "transcript.json", "summary.md", "chat.json", ".x.m4a", "sub/y.m4a" })
        {
            File.WriteAllText(Path.Combine(folder, name), "x");
        }
        File.WriteAllText(outside, "x");
        File.CreateSymbolicLink(Path.Combine(folder, "z.m4a"), outside);

        Assert.Equal(["audio.caf", "audio.m4a"], LibraryStore.AudioFiles(folder).Select(Path.GetFileName));
    }

    // ReloadAsync is how a job's step change reaches the library without a rescan: it picks up the folder's new
    // metadata, and drops a folder that is gone.
    [Fact]
    public async Task ReloadsOneConversationAndDropsAGoneFolder()
    {
        Conversation Make(string name, double minutesAgo)
        {
            var folder = Path.Combine(_dir, name);
            Directory.CreateDirectory(folder);
            var conversation = new Conversation
            {
                Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
                Status = ConversationStatus.Ready, Folder = folder,
            };
            conversation.Write();
            return conversation;
        }
        var older = Make("a", 2);
        var newer = Make("b", 1);
        var store = new LibraryStore(_dir, new DeletingTrash());
        await store.RefreshAsync();

        older.Status = ConversationStatus.Transcribing;
        older.Write();
        await store.ReloadAsync(older.Id);
        Assert.Equal([ConversationStatus.Ready, ConversationStatus.Transcribing], store.Conversations.Select(c => c.Status));

        Directory.Delete(newer.Folder, recursive: true);
        await store.ReloadAsync(newer.Id);
        Assert.Equal([older.Id], store.Conversations.Select(c => c.Id));
    }

    // session.json is untrusted: an audio name that Windows resolves to a DOS device (CON, NUL, COM1, even with an
    // extension, inside a folder) or alters (a trailing dot) is not a plain name, and one such folder must not fault
    // the refresh and hide the whole library.
    [Fact]
    public async Task HostileSessionDoesNotHideTheLibrary()
    {
        string[] hostileNames = ["CON.caf", "nul.m4a", "COM1.caf", "audio.caf."];
        foreach (var name in hostileNames.Concat(["PRN", "aux.caf", "LPT¹.caf", "com9.x.caf", "con .caf", "audio.caf "]))
        {
            Assert.Null(ConversationFiles.AudioPath(_dir, name));
        }
        var hostileIds = hostileNames.Select(name =>
        {
            var session = new RecordingSession { State = SessionState.Stopped, AudioFileName = name };
            session.Write(session.Folder(_dir));
            return session.Id;
        }).ToList();
        var normal = new RecordingSession { State = SessionState.Stopped };
        var normalFolder = normal.Folder(_dir);
        normal.Write(normalFolder);
        using (var writer = new CafFile.Writer(Path.Combine(normalFolder, normal.AudioFileName), 16_000, 2, CafFile.SampleFormat.Int16))
        {
            writer.Append(new short[1_600 * 2]);
        }

        var conversations = await new LibraryStore(_dir, new DeletingTrash()).RefreshAsync();

        var listed = Assert.Single(conversations, c => c.Id == normal.Id);
        Assert.Equal(0.1, listed.Duration, precision: 6);
        Assert.True(listed.HasAudio);
        foreach (var id in hostileIds)
        {
            var hostile = Assert.Single(conversations, c => c.Id == id);
            Assert.Equal(0, hostile.Duration);
            Assert.False(hostile.HasAudio);
        }
    }

    // A recording has only session.json until it is compressed: its title (typed or from the calendar) is what the
    // library lists, as a custom title; a session without one (written by an older build) gets the default title.
    [Fact]
    public async Task SessionWithoutConversationIsListedWithItsTitle()
    {
        var titled = new RecordingSession { State = SessionState.Recording, Title = "Weekly sync" };
        var untitled = new RecordingSession { State = SessionState.Stopped, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        titled.Write(titled.Folder(_dir));
        untitled.Write(untitled.Folder(_dir));

        var conversations = await new LibraryStore(_dir, new DeletingTrash()).RefreshAsync();

        var listed = Assert.Single(conversations, c => c.Id == titled.Id);
        Assert.Equal("Weekly sync", listed.Title);
        Assert.True(listed.CustomTitle);
        var old = Assert.Single(conversations, c => c.Id == untitled.Id);
        Assert.Equal(Conversation.DefaultTitle(null, untitled.StartedAt), old.Title);
        Assert.False(old.CustomTitle);
    }

    // conversation.json may arrive by sync before transcript.json: the library (and so free space, which trusts the
    // flag) must not count a transcript whose file is not in the folder, on a refresh as after a rename.
    [Fact]
    public async Task HasTranscriptNeedsTheTranscriptFile()
    {
        var folder = Path.Combine(_dir, "synced");
        Directory.CreateDirectory(folder);
        var synced = new Conversation
        {
            Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, Status = ConversationStatus.Transcribed,
            HasTranscript = true, Folder = folder,
        };
        synced.Write();
        var store = new LibraryStore(_dir, new DeletingTrash());

        await store.RefreshAsync();
        Assert.False(Assert.Single(store.Conversations).HasTranscript);

        await store.RenameAsync(synced.Id, "Renamed");
        Assert.False(Assert.Single(store.Conversations).HasTranscript);
        Assert.True(Conversation.Read(folder).HasTranscript);

        File.WriteAllText(Path.Combine(folder, Transcript.FileName), "{}");
        await store.RefreshAsync();
        Assert.True(Assert.Single(store.Conversations).HasTranscript);
    }

    // An AI title replaces a default title, and never a title the user typed: the file is re-read, so a rename that
    // reached the disk while the AI ran wins even when the in-memory list entry is stale. Port of macOS
    // LibraryStoreReloadTests.aiTitleNeverBeatsACustomTitle.
    [Fact]
    public async Task AiTitleNeverBeatsACustomTitle()
    {
        var folder = Path.Combine(_dir, "a");
        Directory.CreateDirectory(folder);
        var conversation = new Conversation
        {
            Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, Status = ConversationStatus.Ready, Folder = folder,
        };
        conversation.Write();
        var store = new LibraryStore(_dir, new DeletingTrash());
        await store.RefreshAsync();

        Assert.True(await store.ApplyAITitleAsync(conversation.Id, "  Weekly sync \n"));
        var titled = Assert.Single(store.Conversations);
        Assert.Equal("Weekly sync", titled.Title);
        Assert.True(titled.AiTitled);
        Assert.False(titled.CustomTitle);
        Assert.True(Conversation.Read(folder).AiTitled);

        conversation.Title = "Mine";
        conversation.CustomTitle = true;
        conversation.Write();
        Assert.False(await store.ApplyAITitleAsync(conversation.Id, "Budget review"));
        Assert.Equal("Mine", Conversation.Read(folder).Title);
        Assert.Equal("Weekly sync", Assert.Single(store.Conversations).Title);
    }

    // A screen recording's video can outlive its audio ("Delete audio"): deleting the transcripts afterwards must keep
    // the folder and the video, and usage counts the video in its own bucket. Port of macOS LibraryStoreVideoTests.
    [Fact]
    public async Task VideoOutlivesAudioAndTranscriptsAndIsCountedApart()
    {
        var folder = Path.Combine(_dir, "conversation");
        Directory.CreateDirectory(folder);
        var conversation = new Conversation
        {
            Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, Status = ConversationStatus.Transcribed,
            HasTranscript = true, Folder = folder,
        };
        conversation.Write();
        File.WriteAllBytes(Path.Combine(folder, "audio.m4a"), new byte[10_000]);
        var video = Path.Combine(folder, "video.mp4");
        File.WriteAllBytes(video, new byte[50_000]);
        File.WriteAllText(Path.Combine(folder, Transcript.FileName), "{}");
        var store = new LibraryStore(_dir, new DeletingTrash());
        await store.RefreshAsync();

        var usage = await store.UsageAsync(() => 7);
        Assert.Equal(50_000, usage.Video);
        Assert.Equal(LibraryStore.SizeOnDisk(folder) - 10_000 - 50_000, usage.TranscriptsAndAI);
        Assert.Equal(LibraryStore.SizeOnDisk(folder) + 7, usage.Total);
        Assert.Equal(50_000, Assert.Single(usage.Conversations).Video);

        await store.DeleteAudioAsync(conversation.Id);
        Assert.True(Assert.Single(store.Conversations).HasVideo);
        await store.DeleteTranscriptsAndAIAsync(conversation.Id);
        Assert.True(File.Exists(video));
        Assert.True(Assert.Single(store.Conversations).HasVideo);

        await store.DeleteVideoAsync(conversation.Id);
        Assert.False(File.Exists(video));
        Assert.True(File.Exists(Path.Combine(folder, Conversation.FileName)));
        Assert.False(Assert.Single(store.Conversations).HasVideo);
    }

    private sealed class DeletingTrash : IFileTrash
    {
        public void MoveToTrash(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else File.Delete(path);
        }
    }
}
