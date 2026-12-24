using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Json;
using EchoDiar.Core.Model;

namespace EchoDiar.Tests.Core;

// File-format contract with macOS: the JSON files of a conversation folder and the version/archive rules.
public sealed class FileFormatTests : IDisposable
{
    private const string WriteFixturesVariable = "ECHODIAR_WRITE_FIXTURES";
    private const string Vietnamese = "Xin chào, cuộc họp";
    // Calendar invitees: display names only, one with Vietnamese diacritics (as CrossPlatformFixturesTests.swift).
    private static readonly string[] Attendees = ["Nguyễn Thị Hương", "Anna Berg"];

    // Whole seconds plus 0.25 s: fractional, and exact as a double.
    private static readonly DateTimeOffset At = new DateTimeOffset(2026, 10, 21, 9, 30, 15, TimeSpan.Zero).AddMilliseconds(250);
    private static readonly Guid ConversationId = Guid.Parse("6F1C2A9E-3B4D-4E5F-8A7B-1C2D3E4F5A6B");
    private static readonly Guid ChatId = Guid.Parse("0A1B2C3D-4E5F-4061-8273-94A5B6C7D8E9");
    private static readonly Guid CatchUpId = Guid.Parse("5B0E3C1A-7D2F-4E8B-9A61-2C4D6E8F0A1B");
    private static readonly Guid[] BookmarkIds =
    [
        Guid.Parse("9C8B7A6D-5E4F-4A3B-8C2D-1E0F9A8B7C6D"), Guid.Parse("D1E2F3A4-B5C6-4D7E-8F90-A1B2C3D4E5F6"),
    ];
    private static readonly Guid[] TagIds =
    [
        Guid.Parse("7A1B2C3D-4E5F-4A6B-8C7D-9E0F1A2B3C4D"), Guid.Parse("E1F2A3B4-C5D6-4E7F-9A0B-1C2D3E4F5A6B"),
    ];
    private static readonly Guid ParentFolderId = Guid.Parse("3C4D5E6F-7A8B-4C9D-8E0F-1A2B3C4D5E6F");
    private static readonly Guid ChildFolderId = Guid.Parse("8F9E0D1C-2B3A-4F5E-9D6C-7B8A9F0E1D2C");
    private static readonly Guid SmartFolderId = Guid.Parse("B2C3D4E5-F6A7-4B8C-9D0E-F1A2B3C4D5E6");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));

    public FileFormatTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void EveryFileKindRoundTripsSortedWithoutNulls()
    {
        AssertRoundTrips(FullConversation());
        AssertRoundTrips(FullTranscript());
        AssertRoundTrips(FullSession());
        AssertRoundTrips(FullChat());
        AssertRoundTrips(FullChatIndex());
        AssertRoundTrips(FullSummaryIndex());
        AssertRoundTrips(FullChecklist());
        AssertRoundTrips(FullCatchUpLog());
        AssertRoundTrips(FullTags());
        AssertRoundTrips(FullFolders());

        // Sparse: null optionals must be omitted, not written as null.
        AssertRoundTrips(new Conversation { Id = ConversationId, CreatedAt = At, Status = ConversationStatus.Ready });
        AssertRoundTrips(new Transcript
        {
            Segments = [new Transcript.Segment { Id = ConversationId, Start = 1, End = 2, Channel = TranscriptChannel.System, Text = "Hi" }],
            CreatedAt = At,
        });
        AssertRoundTrips(new RecordingSession
        {
            Id = ConversationId, Pid = 1, StartedAt = At, State = SessionState.Paused, TapMode = TapMode.Global,
            Pauses = [new RecordingSession.PauseInterval { FileTime = 3, Start = At }],
        });
        AssertRoundTrips(new ChatLog { Messages = [new ChatLog.Message { Role = ChatRole.User, Text = "Hi" }] });
        AssertRoundTrips(new SummaryIndex { Summaries = [new SummaryVersion { Number = 1 }] });
        AssertRoundTrips(new CatchUpLog { CatchUps = [new CatchUp { Elapsed = 1 }] });

        // Attendees are omitted when empty, also after reading `[]`; two reads of one conversation.json stay equal (the
        // transcript view skips a reload on an equal conversation).
        var empty = """{"id":"6F1C2A9E-3B4D-4E5F-8A7B-1C2D3E4F5A6B","pid":42,"createdAt":800000000,"startedAt":800000000,"attendees":[]}"""u8;
        Assert.DoesNotContain("attendees", Encoding.UTF8.GetString(SwiftJson.Serialize(SwiftJson.Deserialize<Conversation>(empty))));
        Assert.DoesNotContain("attendees", Encoding.UTF8.GetString(SwiftJson.Serialize(SwiftJson.Deserialize<RecordingSession>(empty))));
        Assert.Equal(SwiftJson.Deserialize<Conversation>(empty), SwiftJson.Deserialize<Conversation>(empty));
        var full = SwiftJson.Serialize(FullConversation());
        Assert.Equal(SwiftJson.Deserialize<Conversation>(full), SwiftJson.Deserialize<Conversation>(full));

        // So are the recognized speakers of a transcript; a file without the key reads as none.
        var unmarked = SwiftJson.Serialize(SwiftJson.Deserialize<Transcript>("""{"createdAt":800000000,"recognizedSpeakers":[]}"""u8));
        Assert.DoesNotContain("recognizedSpeakers", Encoding.UTF8.GetString(unmarked));
        Assert.Empty(SwiftJson.Deserialize<Transcript>(unmarked).RecognizedSpeakers);
        Assert.Equal(["s2"], SwiftJson.Deserialize<Transcript>(SwiftJson.Serialize(FullTranscript())).RecognizedSpeakers);
    }

    [Fact]
    public void UnknownEnumValuesFallBackToUnknown()
    {
        var conversation = SwiftJson.Deserialize<Conversation>(Encoding.UTF8.GetBytes(
            $$"""{"id":"{{ConversationId}}","createdAt":1.5,"status":"foo"}"""));
        var session = SwiftJson.Deserialize<RecordingSession>(Encoding.UTF8.GetBytes(
            $$"""{"id":"{{ConversationId}}","pid":1,"startedAt":0,"state":"bar"}"""));

        Assert.Equal(ConversationStatus.Unknown, conversation.Status);
        Assert.Equal(SessionState.Unknown, session.State);
        Assert.Null(session.Title);
        Assert.Equal("unknown", JsonNode.Parse(SwiftJson.Serialize(conversation))!["status"]!.GetValue<string>());
        Assert.Equal("unknown", JsonNode.Parse(SwiftJson.Serialize(session))!["state"]!.GetValue<string>());
    }

    // As macOS (`try?`): a partial video block reads as no video instead of failing the session (and its audio).
    [Fact]
    public void PartialVideoReadsAsNoVideoAndUnknownSourceAsUnknown()
    {
        RecordingSession Session(string video) => SwiftJson.Deserialize<RecordingSession>(Encoding.UTF8.GetBytes(
            $$"""{"id":"{{ConversationId}}","pid":1,"startedAt":0,"video":{{video}}}"""));

        Assert.Null(Session("""{"fileName":"video.mp4"}""").Video);
        Assert.Equal(VideoSource.Unknown, Session(
            """{"fileName":"video.mp4","source":"hologram","fps":15,"quality":0.75,"width":1280,"height":720}""").Video?.Source);
    }

    // A malformed `attendees` never fails the file: non-string and null names are skipped, a value that is not a list
    // reads as none, and the cleaned list is what is written back. The macOS twin is in CrossPlatformFixturesTests.swift.
    [Fact]
    public void AttendeesDecodeLeniently()
    {
        static byte[] Json(string attendees) => Encoding.UTF8.GetBytes(
            $$"""{"id":"{{ConversationId}}","pid":42,"createdAt":800000000,"startedAt":800000000,"title":"T","attendees":{{attendees}}}""");
        static JsonNode? Written<T>(T value) => JsonNode.Parse(SwiftJson.Serialize(value))!["attendees"];

        var session = SwiftJson.Deserialize<RecordingSession>(Json("""["A", null, 3, "B"]"""));
        var conversation = SwiftJson.Deserialize<Conversation>(Json("""["A", null, 3, "B"]"""));
        Assert.Equal(("T", "T"), (session.Title, conversation.Title));
        Assert.Equal(["A", "B"], session.Attendees);
        Assert.Equal(["A", "B"], conversation.Attendees);
        Assert.Equal("""["A","B"]""", Written(session)!.ToJsonString());
        Assert.Equal("""["A","B"]""", Written(conversation)!.ToJsonString());

        var wrongSession = SwiftJson.Deserialize<RecordingSession>(Json("\"x\""));
        var wrongConversation = SwiftJson.Deserialize<Conversation>(Json("\"x\""));
        Assert.Equal(("T", "T"), (wrongSession.Title, wrongConversation.Title));
        Assert.Empty(wrongSession.Attendees);
        Assert.Empty(wrongConversation.Attendees);
        Assert.Null(Written(wrongSession));
        Assert.Null(Written(wrongConversation));
    }

    [Fact]
    public void AppleDatesAreNumbersAndIsoDatesHaveNoFraction()
    {
        var json = JsonNode.Parse(SwiftJson.Serialize(Fixtures()))!;
        var appleSeconds = (At - new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds;
        var iso = new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$");

        foreach (var apple in new[]
                 {
                     json[Conversation.FileName]!["createdAt"], json[Transcript.FileName]!["createdAt"],
                     json[RecordingSession.FileName]!["startedAt"], json[RecordingSession.FileName]!["pauses"]![0]!["end"],
                 })
        {
            Assert.Equal(JsonValueKind.Number, apple!.GetValueKind());
            Assert.Equal(appleSeconds, apple.GetValue<double>());
        }
        foreach (var isoDate in new[]
                 {
                     json[ChatLog.FileName]!["messages"]![0]!["timestamp"], json[ChatArchive.IndexFileName]!["chats"]![0]!["archivedAt"],
                     json[Conversation.SummaryIndexFileName]!["summaries"]![0]!["createdAt"],
                     json[CatchUpLog.FileName]!["catchUps"]![0]!["createdAt"],
                 })
        {
            Assert.Matches(iso, isoDate!.GetValue<string>());
            Assert.Equal("2026-10-21T09:30:15Z", isoDate.GetValue<string>());
        }
    }

    [Fact]
    public void RetranscribingKeepsTheReplacedTranscript()
    {
        TranscriptOf("First.", "whisper").Write(_dir);
        TranscriptOf("Second.", "parakeet").Write(_dir, keepingPrevious: true);

        Assert.True(File.Exists(Path.Combine(_dir, Transcript.VersionsFolderName, "v1.json")));
        Assert.Equal(["Second."], Transcript.Read(_dir).Segments.Select(s => s.Text));
        var versions = Transcript.ReadVersions(_dir);
        Assert.Equal([1, 2], versions.Select(v => v.Number));
        Assert.Equal(["First.", "Second."], versions.Select(v => v.Transcript.Segments.Single().Text));
        Assert.Equal(["whisper", "parakeet"], versions.Select(v => v.Transcript.EngineID));

        var renamed = Transcript.Read(_dir);
        renamed.SpeakerNames[Transcript.Speaker.Me] = "Thi";
        renamed.Write(_dir);

        Assert.Equal([1, 2], Transcript.ReadVersions(_dir).Select(v => v.Number));
    }

    [Fact]
    public void FirstResummaryKeepsTheSummaryFromBeforeVersions()
    {
        var conversation = new Conversation
        {
            Id = ConversationId, Title = "Weekly sync", CreatedAt = At, Status = ConversationStatus.Transcribed, Folder = _dir,
        };
        conversation.Write();
        File.WriteAllText(Path.Combine(_dir, Conversation.SummaryFileName), "Old.");

        conversation.WriteSummary("New.", provider: "anthropic", model: "claude-sonnet");

        var versions = Conversation.ReadSummaryVersions(_dir);
        Assert.Equal([1, 2], versions.Select(v => v.Number));
        Assert.Equal(["Old.", "New."], versions.Select(v => v.Text));
        Assert.Null(versions[0].Model);
        Assert.Equal("claude-sonnet", versions[1].Model);
        Assert.Equal("Old.", File.ReadAllText(Path.Combine(_dir, Conversation.SummariesFolderName, "v1.md")));
        Assert.Equal("New.", Conversation.ReadSummary(_dir));
        Assert.True(Conversation.Read(_dir).HasSummary);
    }

    // Checks belong to one summary version (SummaryVersionsTests.swift): a new version starts from its own Markdown, the
    // old one keeps its ticks; a set writes the chosen state, so doing it twice changes nothing, and a set of a line
    // that is no task changes nothing. The version keeps its template.
    [Fact]
    public void ChecksStayWithTheirSummaryVersion()
    {
        const string first = "- [ ] Send the deck\n  - [x] Book the room\nnot a task";
        const string second = "- [ ] Send the deck\n- [ ] Call Lan";
        var conversation = new Conversation
        {
            Id = ConversationId, Title = "Weekly sync", CreatedAt = At, Status = ConversationStatus.Transcribed, Folder = _dir,
        };
        conversation.WriteSummary(first, template: "standard");

        Assert.Equal([0, 1], Checklist.Set(1, 0, true, first, _dir).Order());
        Assert.Equal([0, 1], Checklist.Set(1, 0, true, first, _dir).Order());
        Assert.Equal([0, 1], Checklist.Set(1, 2, true, first, _dir).Order());
        conversation.WriteSummary(second);

        Assert.Equal(["standard", null], Conversation.ReadSummaryVersions(_dir).Select(v => v.Template));
        var checklist = Checklist.Read(_dir);
        Assert.Equal([0, 1], checklist.Checked(1, first).Order());
        Assert.Empty(checklist.Checked(2, second));
        Assert.True(File.Exists(Path.Combine(_dir, Conversation.SummariesFolderName, Checklist.FileName)));
        // Only summaries/ is ever created, never a missing conversation folder.
        var missing = Path.Combine(_dir, "missing");
        Assert.ThrowsAny<IOException>(() => Checklist.Set(1, 0, true, first, missing));
        Assert.False(Directory.Exists(missing));
        // An unreadable file throws and stays as it is, so other versions' checks are never lost.
        var file = Path.Combine(_dir, Conversation.SummariesFolderName, Checklist.FileName);
        byte[] corrupt = "not json"u8.ToArray();
        File.WriteAllBytes(file, corrupt);
        Assert.ThrowsAny<JsonException>(() => Checklist.Set(1, 0, false, first, _dir));
        Assert.Equal(corrupt, File.ReadAllBytes(file));
    }

    // Swift: a null required key or array element fails the decode (the corrupt-file fallback); a null optional key
    // reads as its default. Neither may leave a null in a non-nullable property.
    [Theory]
    [InlineData(Conversation.SummaryIndexFileName, """{"version":1,"summaries":null}""")]
    [InlineData(Conversation.SummaryIndexFileName, """{"version":1,"summaries":[null]}""")]
    [InlineData(ChatLog.FileName, """{"version":1,"messages":null}""")]
    [InlineData(ChatLog.FileName, """{"version":1,"messages":[null]}""")]
    [InlineData(ChatLog.FileName, """{"version":1,"messages":[{"role":"assistant","text":"A","references":[null]}]}""")]
    public void NullValuesInHostileJsonFallBackLikeMalformedJson(string fileName, string json)
    {
        if (fileName == ChatLog.FileName)
        {
            File.WriteAllText(Path.Combine(_dir, fileName), json);
            Assert.Empty(ChatLog.Read(_dir).Messages);
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(_dir, Conversation.SummariesFolderName));
            File.WriteAllText(Path.Combine(_dir, Conversation.SummariesFolderName, fileName), json);
            Assert.Empty(Conversation.ReadSummaryVersions(_dir));
        }
    }

    // catchups.json: a malformed entry is skipped, not fatal; a file that is not a catch-up log throws, so an append
    // never overwrites it (CatchUpLogTests.swift).
    [Fact]
    public void CatchUpLoadSkipsMalformedEntriesAndThrowsOnAnUnreadableFile()
    {
        var path = Path.Combine(_dir, CatchUpLog.FileName);
        Assert.Empty(CatchUpLog.Load(_dir).CatchUps);

        File.WriteAllText(path, """
            {"version": 1, "catchUps": [
              {"elapsed": 1, "text": 5},
              {"elapsed": 2, "createdAt": "yesterday"},
              {"elapsed": 3, "throughLineID": 7, "text": "## Now"},
              5
            ]}
            """);
        var catchUps = CatchUpLog.Load(_dir).CatchUps;
        Assert.Equal([3.0], catchUps.Select(c => c.Elapsed));
        Assert.Equal("## Now", catchUps[0].Text);

        File.WriteAllText(path, "not json");
        Assert.ThrowsAny<JsonException>(() => CatchUpLog.Load(_dir));
        File.WriteAllText(path, """{"catchUps": 5}""");
        Assert.ThrowsAny<JsonException>(() => CatchUpLog.Load(_dir));
    }

    // catchups.json is untrusted: a repeated id keeps its first entry (the cards are keyed by id), and the times are
    // finite within 7 days (TimeSpan throws on a huge one), so every reader is safe (CatchUpLogTests.swift).
    [Fact]
    public void CatchUpDecodeDropsRepeatedIdsAndClampsTimes()
    {
        var catchUps = CatchUpLog.Decode("""
            {"catchUps": [
              {"id": "5B0E3C1A-7D2F-4E8B-9A61-2C4D6E8F0A1B", "elapsed": 1e300, "throughTime": 1e300, "throughLineID": -7, "text": "first"},
              {"id": "5B0E3C1A-7D2F-4E8B-9A61-2C4D6E8F0A1B", "elapsed": 2, "text": "again"},
              {"elapsed": -5, "throughTime": -1, "throughLineID": 3}
            ]}
            """u8).CatchUps;
        Assert.Equal(["first", ""], catchUps.Select(c => c.Text));
        Assert.Equal([7 * 24 * 3600.0, 0], catchUps.Select(c => c.Elapsed));
        Assert.Equal([7 * 24 * 3600.0, 0], catchUps.Select(c => c.ThroughTime));
        Assert.Equal([-1, 3], catchUps.Select(c => c.ThroughLineID));
    }

    [Fact]
    public void ResumeRestoresTheArchivedChatAndArchivesTheOpenOne()
    {
        var reference = new ChatLog.Reference { Number = 1, ConversationID = ConversationId, Title = "Planning" };
        new ChatLog
        {
            Messages =
            [
                new ChatLog.Message { Role = ChatRole.User, Text = "What was decided?" },
                new ChatLog.Message { Role = ChatRole.Assistant, Text = "Ship on Friday.", References = [reference] },
            ],
        }.Write(_dir);
        var first = ChatArchive.Archive(_dir);
        Assert.NotNull(first);
        Assert.True(first.NeedsTitle);
        Assert.Equal("What was decided?", first.Entry.Title);
        Assert.Empty(ChatLog.Read(_dir).Messages);
        WriteChat("Who owns the budget?");

        var open = ChatArchive.Resume(first.Entry.Id, _dir);

        Assert.NotNull(open);
        var resumed = ChatLog.Read(_dir).Messages;
        Assert.Equal(["What was decided?", "Ship on Friday."], resumed.Select(m => m.Text));
        Assert.Null(resumed[0].References);
        Assert.Equal([reference], resumed[1].References!);
        Assert.Equal([open.Entry], ChatArchive.Entries(_dir));
        Assert.Equal("Who owns the budget?", open.Entry.Title);
        Assert.False(File.Exists(Path.Combine(_dir, ChatArchive.FolderName, $"{first.Entry.Id.ToString("D").ToUpperInvariant()}.json")));
    }

    [Fact]
    public void SearchFindsAChatByItsTitleOrMessagesIgnoringCaseAndAccents()
    {
        WriteChat("Ngân sách quý tới?", "Tăng 10% so với quý này.");
        var entry = ChatArchive.Archive(_dir)!.Entry;
        var text = ChatArchive.SearchTexts(_dir).GetValueOrDefault(entry.Id);

        Assert.True(ChatArchive.Matches(entry.Title, text, "  "));
        Assert.True(ChatArchive.Matches(entry.Title, text, "ngan sach"));
        Assert.True(ChatArchive.Matches(entry.Title, text, " TĂNG 10% "));
        Assert.False(ChatArchive.Matches(entry.Title, null, "tăng"));
        Assert.False(ChatArchive.Matches(entry.Title, text, "launch"));
        Assert.True(ChatArchive.Matches(entry.Title, text, "10 tăng"));
        Assert.False(ChatArchive.Matches(entry.Title, text, "ngan sachh"));
        Assert.True(ChatArchive.Matches(entry.Title, text, "ngan sachh", typos: true));
    }

    [Fact]
    public void TitledChatKeepsItsTitleAndEmptyChatIsNotArchived()
    {
        WriteChat("What was decided?", "Ship on Friday.");
        var first = ChatArchive.Archive(_dir);
        Assert.NotNull(first);
        ChatArchive.SetTitle("Release date", first.Entry.Id, _dir);

        Assert.Null(ChatArchive.Resume(first.Entry.Id, _dir));
        var again = ChatArchive.Archive(_dir);

        Assert.NotNull(again);
        Assert.False(again.NeedsTitle);
        Assert.Equal("Release date", again.Entry.Title);
        Assert.Null(ChatArchive.Archive(_dir));
        Assert.Equal(["Release date"], ChatArchive.Entries(_dir).Select(e => e.Title));
    }

    // macos-written.json comes from the macOS encoders (CrossPlatformFixturesTests.swift): each file kind must decode and
    // re-encode to the same JSON. Parsed nodes are compared, as Swift writes `"k" : v` and escapes `/` as `\/`.
    [Fact]
    public void MacOSWrittenFilesRoundTrip()
    {
        var macos = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "macos-written.json")))!
            .AsObject();

        Assert.Equal(Fixtures().Keys.Order(StringComparer.Ordinal), macos.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(ChatLog.Decode(Encoding.UTF8.GetBytes(macos[ChatLog.FileName]!.ToJsonString())).Messages, m => m.Live == true);
        // The screen recording and "screen only" keys (typed since Phase 2) and one neither app knows yet survive.
        Assert.NotNull(macos[RecordingSession.FileName]!["video"]);
        Assert.True(macos[RecordingSession.FileName]!["skipsTranscription"]!.GetValue<bool>());
        Assert.True(macos[Conversation.FileName]!["skipsTranscription"]!.GetValue<bool>());
        // A conversation.json Windows builds from a marked session (missing file) keeps the mark and the calendar
        // invitees, as on macOS.
        var markedSession = SwiftJson.Deserialize<RecordingSession>(
            Encoding.UTF8.GetBytes(macos[RecordingSession.FileName]!.ToJsonString()));
        Assert.True(Conversation.FromSession(markedSession, "folder", 1).SkipsTranscription);
        Assert.Equal(Attendees, markedSession.Attendees);
        Assert.Equal(Attendees, Conversation.FromSession(markedSession, "folder", 1).Attendees);
        // The AI title mark; the tags (the unknown color key kept) and the folder tree with its smart folder.
        Assert.True(macos[Conversation.FileName]!["aiTitled"]!.GetValue<bool>());
        Assert.True(SwiftJson.Deserialize<Conversation>(Encoding.UTF8.GetBytes(macos[Conversation.FileName]!.ToJsonString())).AiTitled);
        var tags = SwiftJson.Deserialize<LibraryTags>(Encoding.UTF8.GetBytes(macos[LibraryTags.FileName]!.ToJsonString())).Tags;
        Assert.Equal(TagIds, tags.Select(t => t.Id));
        Assert.Equal(["Khách hàng", "Roadmap"], tags.Select(t => t.Name));
        Assert.Equal([Vietnamese, ""], tags.Select(t => t.Description));
        Assert.Equal(["teal", "chartreuse"], tags.Select(t => t.Color));
        Assert.All(tags, t => Assert.Equal([ConversationId], t.ConversationIDs));
        var folders = SwiftJson.Deserialize<LibraryFolders>(Encoding.UTF8.GetBytes(macos[LibraryFolders.FileName]!.ToJsonString()));
        Assert.Equal([ParentFolderId, ChildFolderId], folders.Folders.Select(f => f.Id));
        Assert.Equal(new Guid?[] { null, ParentFolderId }, folders.Folders.Select(f => f.ParentID));
        Assert.Equal(["", Vietnamese], folders.Folders.Select(f => f.Description));
        Assert.Equal([ConversationId], folders.Folders[1].ConversationIDs);
        Assert.Equal("Dự án / Sao Mai", folders.Path(ChildFolderId));
        Assert.Equal(SmartFolderId, Assert.Single(folders.SmartFolders).Id);
        Assert.Equal("Tóm tắt Zoom", folders.SmartFolders[0].Name);
        Assert.Equal(SmartFilter(), folders.SmartFolders[0].Filter);
        macos[RecordingSession.FileName]!["futureKey"] = JsonNode.Parse("""{"a":1,"b":[null,"ü/"]}""");
        foreach (var (name, json) in macos)
        {
            var bytes = Encoding.UTF8.GetBytes(json!.ToJsonString());
            var reencoded = name switch
            {
                Conversation.FileName => SwiftJson.Serialize(SwiftJson.Deserialize<Conversation>(bytes)),
                Transcript.FileName => SwiftJson.Serialize(SwiftJson.Deserialize<Transcript>(bytes)),
                RecordingSession.FileName => SwiftJson.Serialize(SwiftJson.Deserialize<RecordingSession>(bytes)),
                ChatLog.FileName => ChatLog.Decode(bytes).Encoded(),
                ChatArchive.IndexFileName => SwiftJson.Serialize(SwiftJson.Deserialize<ChatArchive.Index>(bytes)),
                Conversation.SummaryIndexFileName => SwiftJson.Serialize(SwiftJson.Deserialize<SummaryIndex>(bytes)),
                Checklist.FileName => Checklist.Decode(bytes).Encoded(),
                CatchUpLog.FileName => CatchUpLog.Decode(bytes).Encoded(),
                Conversation.BookmarksFileName => BookmarkList.Decode(bytes).Encoded(),
                LibraryTags.FileName => SwiftJson.Serialize(SwiftJson.Deserialize<LibraryTags>(bytes)),
                LibraryFolders.FileName => SwiftJson.Serialize(SwiftJson.Deserialize<LibraryFolders>(bytes)),
                _ => throw new InvalidDataException($"Unexpected file kind {name}"),
            };

            Assert.True(JsonNode.DeepEquals(json, JsonNode.Parse(reencoded)),
                $"{name} changed on re-encode:\n{json.ToJsonString()}\n{Encoding.UTF8.GetString(reencoded)}");
        }
    }

    // Writes the fixture 3.4's Swift test decodes with the EchoCore types.
    [Fact]
    public void WritesWindowsJsonFixture()
    {
        SkipUnlessWritingFixtures();
        var path = Path.Combine(SourceFixtures(), "windows-written.json");

        SwiftJson.Write(path, Fixtures());

        Assert.Contains(Vietnamese, File.ReadAllText(path, Encoding.UTF8));
    }

    // Writes the CAF 3.4's Swift test opens with AVAudioFile: ch0 a 440 Hz sine at amplitude 0.5, ch1 silence, 1 s.
    [Fact]
    public void WritesWindowsSineCafFixture()
    {
        SkipUnlessWritingFixtures();
        const int rate = 16_000;
        var path = Path.Combine(SourceFixtures(), "windows-sine.caf");
        var samples = new short[rate * 2];
        for (var i = 0; i < rate; i++)
            samples[i * 2] = (short)Math.Round(0.5 * short.MaxValue * Math.Sin(2 * Math.PI * 440 * i / rate));

        using (var writer = new CafFile.Writer(path, rate, 2, CafFile.SampleFormat.Int16))
        {
            writer.Append(samples);
        }

        using var reader = new CafFile.Reader(path);
        Assert.Equal(rate, reader.Frames);
    }

    private static void AssertRoundTrips<T>(T value)
    {
        var first = SwiftJson.Serialize(value);
        var second = SwiftJson.Serialize(SwiftJson.Deserialize<T>(first));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first), JsonNode.Parse(second)),
            $"{typeof(T).Name} changed on re-encode:\n{Encoding.UTF8.GetString(first)}\n{Encoding.UTF8.GetString(second)}");
        using var document = JsonDocument.Parse(first);
        AssertSortedWithoutNulls(document.RootElement, typeof(T).Name);
    }

    private static void AssertSortedWithoutNulls(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                Assert.Fail($"null at {path}");
                break;
            case JsonValueKind.Object:
                var names = element.EnumerateObject().Select(p => p.Name).ToList();
                Assert.Equal(names.Order(StringComparer.Ordinal), names);
                foreach (var property in element.EnumerateObject()) AssertSortedWithoutNulls(property.Value, $"{path}.{property.Name}");
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray()) AssertSortedWithoutNulls(item, $"{path}[{index++}]");
                break;
        }
    }

    /// <summary>One value per file kind, by file name, every optional set.</summary>
    private static Dictionary<string, object> Fixtures() => new()
    {
        [Conversation.FileName] = FullConversation(),
        [Transcript.FileName] = FullTranscript(),
        [RecordingSession.FileName] = FullSession(),
        [ChatLog.FileName] = FullChat(),
        [ChatArchive.IndexFileName] = FullChatIndex(),
        [Conversation.SummaryIndexFileName] = FullSummaryIndex(),
        // summaries/checklist.json in a conversation folder; keyed by its bare name here.
        [Checklist.FileName] = FullChecklist(),
        [CatchUpLog.FileName] = FullCatchUpLog(),
        [Conversation.BookmarksFileName] = FullBookmarkList(),
        // tags.json and folders.json live in the Conversations root, not a conversation folder.
        [LibraryTags.FileName] = FullTags(),
        [LibraryFolders.FileName] = FullFolders(),
    };

    private static Conversation FullConversation() => new()
    {
        Id = ConversationId, Title = Vietnamese, CustomTitle = true, CreatedAt = At, Duration = 61.5,
        SourceAppName = "Zoom", SourceBundleID = "Zoom.exe", Status = ConversationStatus.Transcribed,
        HasTranscript = true, HasSummary = true, SizeBytes = 1_234_567, Attendees = [.. Attendees], AiTitled = true,
    };

    private static Transcript FullTranscript() => new()
    {
        Segments =
        [
            new Transcript.Segment
            {
                Id = Guid.Parse("11111111-2222-4333-8444-555555555555"), Start = 0.5, End = 2.75,
                Channel = TranscriptChannel.Mic, Speaker = Transcript.Speaker.Me, Text = Vietnamese, Language = "vi",
            },
            new Transcript.Segment
            {
                Id = Guid.Parse("66666666-7777-4888-9999-AAAAAAAAAAAA"), Start = 3, End = 4.25,
                Channel = TranscriptChannel.System, Speaker = Transcript.Speaker.System(2), Text = "Hello", Language = "en",
            },
        ],
        SpeakerNames = { ["s2"] = "Lan" },
        RecognizedSpeakers = ["s2"],
        EngineID = "whisper", ModelID = "openai_whisper-small", EngineFallback = "parakeet",
        Notes = [Transcript.DiarizationMissingNote],
        CreatedAt = At,
    };

    private static RecordingSession FullSession() => new()
    {
        Id = ConversationId, Pid = 4242, State = SessionState.Stopped, StartedAt = At,
        SourceApps = [new RecordingSession.SourceApp { Name = "Zoom", BundleIDs = ["Zoom.exe"], Pids = [1234, 5678] }],
        TapMode = TapMode.PerApp, GlobalTapFallback = true,
        MicDeviceName = "Microphone (Realtek)", OutputDeviceName = "Speakers (Realtek)",
        Pauses = [new RecordingSession.PauseInterval { FileTime = 12.5, Start = At.AddSeconds(-30), End = At }],
        LanguageMarkers = [new RecordingSession.LanguageMarker { FileTime = 0, Language = "vi" }],
        EndReason = "user", AudioFileName = "audio.caf", Probe = true, Title = Vietnamese,
        Video = new SessionVideo { FileName = "video.mp4", Source = VideoSource.Window, Fps = 15, Quality = 0.75, Width = 1280, Height = 720 },
        Attendees = [.. Attendees],
    };

    private static ChatLog FullChat() => new()
    {
        Title = Vietnamese,
        Messages =
        [
            new ChatLog.Message { Role = ChatRole.User, Text = Vietnamese, Timestamp = At },
            new ChatLog.Message
            {
                Role = ChatRole.Assistant, Text = "Ship on Friday [00:05].", Provider = "anthropic", Model = "claude-sonnet-5-5",
                Timestamp = At.AddSeconds(5),
                References = [new ChatLog.Reference { Number = 1, ConversationID = ConversationId, Title = Vietnamese }],
            },
            new ChatLog.Message { Role = ChatRole.User, Text = "Live: " + Vietnamese, Timestamp = At.AddSeconds(10), Live = true },
        ],
    };

    private static ChatArchive.Index FullChatIndex() => new()
    {
        Chats = [new ChatArchive.Entry { Id = ChatId, Title = Vietnamese, ArchivedAt = At, MessageCount = 2 }],
    };

    private static SummaryIndex FullSummaryIndex() => new()
    {
        Summaries =
        [
            new SummaryVersion
            {
                Number = 1, CreatedAt = At, Provider = "anthropic", Model = "claude-sonnet-5-5", Stopped = true, Template = "standard",
            },
        ],
    };

    // Written sorted: [3, 0] is stored as [0, 3]. An empty set overrides the Markdown's own [x].
    private static Checklist FullChecklist() => new()
    {
        Items = [new Checklist.Entry { SummaryVersion = 1, Checked = [3, 0] }, new Checklist.Entry { SummaryVersion = 2, Checked = [] }],
    };

    private static CatchUpLog FullCatchUpLog() => new()
    {
        CatchUps =
        [
            new CatchUp
            {
                Id = CatchUpId, CreatedAt = At, Elapsed = 1234.5, ThroughLineID = 87, ThroughTime = 1220, FullPass = true,
                Text = "## Now\n- " + Vietnamese, Provider = "openai", Model = "gpt-5-mini", Stopped = true,
            },
        ],
    };

    // Sorted by time; the second one has no label, so its key is omitted.
    private static BookmarkList FullBookmarkList() => new()
    {
        Bookmarks =
        [
            new Bookmark { Id = BookmarkIds[0], Time = 12.5, Label = Vietnamese, CreatedAt = At },
            new Bookmark { Id = BookmarkIds[1], Time = 3725.25, CreatedAt = At.AddSeconds(60) },
        ],
    };

    // One Vietnamese tag with a description, one with a color key neither app knows (kept as is) and no description.
    private static LibraryTags FullTags() => new()
    {
        Tags =
        [
            new LibraryTag { Id = TagIds[0], Name = "Khách hàng", Description = Vietnamese, Color = "teal", ConversationIDs = [ConversationId] },
            new LibraryTag { Id = TagIds[1], Name = "Roadmap", Color = "chartreuse", ConversationIDs = [ConversationId] },
        ],
    };

    // A top-level folder, a subfolder with a description and the meeting, and a smart folder with every filter field.
    private static LibraryFolders FullFolders() => new()
    {
        Folders =
        [
            new LibraryFolder { Id = ParentFolderId, Name = "Dự án" },
            new LibraryFolder
            {
                Id = ChildFolderId, Name = "Sao Mai", Description = Vietnamese, ParentID = ParentFolderId, ConversationIDs = [ConversationId],
            },
        ],
        SmartFolders = [new SmartFolder { Id = SmartFolderId, Name = "Tóm tắt Zoom", Filter = SmartFilter() }],
    };

    private static LibraryFilter SmartFilter() => new()
    {
        TagIDs = [.. TagIds], SourceApps = ["Zoom", "Microsoft Teams"], Folder = FolderCondition.Folder(ParentFolderId), HasSummary = true,
    };

    private static Transcript TranscriptOf(string text, string engineID) => new()
    {
        Segments = [new Transcript.Segment { Start = 0, End = 1, Channel = TranscriptChannel.Mic, Speaker = Transcript.Speaker.Me, Text = text }],
        EngineID = engineID,
    };

    private void WriteChat(params string[] texts) =>
        new ChatLog
        {
            Messages = texts.Select((text, i) => new ChatLog.Message { Role = i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, Text = text }).ToList(),
        }.Write(_dir);

    private static void SkipUnlessWritingFixtures()
    {
        if (Environment.GetEnvironmentVariable(WriteFixturesVariable) != "1")
            Assert.Skip($"Set {WriteFixturesVariable}=1 to write the fixture into the source Fixtures folder.");
    }

    /// <summary>The source <c>Fixtures</c> folder (not bin), so a written fixture can be committed.</summary>
    private static string SourceFixtures([CallerFilePath] string file = "")
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "Fixtures"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
