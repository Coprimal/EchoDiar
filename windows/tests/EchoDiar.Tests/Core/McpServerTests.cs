using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EchoDiar.Core.Mcp;

namespace EchoDiar.Tests.Core;

// Guards the read-only MCP server: the JSON-RPC framing and version rule, the setting gate (fail closed, and never moving
// an unreadable settings.json aside), ids that never become paths, and the exact text of each tool. macOS
// MCPServerTests writes the same fixture files (raw JSON below) and expects the same tool texts byte for byte. Replies
// are checked after parsing, except that a reply line never holds a line break.
public sealed class McpServerTests : IDisposable
{
    // Shared fixture ids (same as macOS).
    private const string WeeklyId = "6f1c2b3a-0000-4000-8000-000000000001";
    private const string DesignId = "6f1c2b3a-0000-4000-8000-000000000002";
    private const string OutsideId = "6f1c2b3a-0000-4000-8000-000000000003";
    // Shared expected list line (same as macOS).
    private const string WeeklyLine = $"id: {WeeklyId} | date: 2026-11-29T14:05:30Z | duration: 12:34 | summary: yes"
        + " | title: Weekly sync";
    private const string EnabledSettings = """{"mcpServerEnabled":true}""";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "McpServerTests-" + Guid.NewGuid().ToString("N"));

    private string Root => Path.Combine(_folder, "Conversations");
    private string SettingsPath => Path.Combine(_folder, "settings.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>
    /// A temporary folder holding settings.json and the conversations root Conversations/, with two conversations and a
    /// symlink to a third one outside the root (never listed). Dates in conversation.json and transcript.json are
    /// seconds since 2001-01-01 (817653930 = 2026-11-29 14:05:30 UTC); summaries.json and bookmarks.json use ISO 8601.
    /// </summary>
    private McpServer Library(string? settings = EnabledSettings)
    {
        var weekly = Path.Combine(Root, "2026-11-29_140530-6f1c2b3a");
        var design = Path.Combine(Root, "2026-11-28_140530-6f1c2b3a");
        var outside = Path.Combine(_folder, "Outside", "2026-11-30_140530-6f1c2b3a");
        foreach (var directory in new[] { Path.Combine(weekly, "summaries"), design, outside }) Directory.CreateDirectory(directory);
        if (settings is not null) Write(settings, SettingsPath);

        Write("""
            {"version":1,"id":"6F1C2B3A-0000-4000-8000-000000000001","title":"Weekly sync","customTitle":true,
             "createdAt":817653930,"duration":754.6,"status":"transcribed","hasTranscript":true,"hasSummary":true}
            """, Path.Combine(weekly, "conversation.json"));
        Write("""
            {"version":1,"createdAt":817653930,"speakerNames":{"s2":"Lan"},"segments":[
             {"start":1.5,"end":4.25,"channel":"mic","speaker":"me","text":"Hello there."},
             {"start":62,"end":65.125,"channel":"system","speaker":"s1","text":"Welcome back, budget review."},
             {"start":66,"end":67,"channel":"system","speaker":"s1","text":"  "},
             {"start":70,"end":71,"channel":"system","speaker":"s2","text":"Past one."}]}
            """, Path.Combine(weekly, "transcript.json"));
        Write("""
            {"version":1,"summaries":[{"number":1},{"number":2,"createdAt":"2026-11-29T15:00:00Z"}]}
            """, Path.Combine(weekly, "summaries", "summaries.json"));
        Write("Old summary\n", Path.Combine(weekly, "summaries", "v1.md"));
        Write("## Actions\n- [ ] Send notes\n- [x] Book room\n* [ ] Review draft\n", Path.Combine(weekly, "summaries", "v2.md"));
        Write("""{"version":1,"items":[{"summaryVersion":2,"checked":[0,2]}]}""", Path.Combine(weekly, "summaries", "checklist.json"));
        Write("Ask Anna.\n", Path.Combine(weekly, "notes.md"));
        Write("""
            {"version":1,"bookmarks":[
             {"id":"0d9e8f70-0000-4000-8000-000000000001","time":62.5,"label":"Budget",
              "createdAt":"2026-11-29T14:06:32Z"},
             {"id":"0d9e8f70-0000-4000-8000-000000000002","time":3661,"createdAt":"2026-11-29T15:06:31Z"}]}
            """, Path.Combine(weekly, "bookmarks.json"));

        Write("""
            {"version":1,"id":"6f1c2b3a-0000-4000-8000-000000000002","title":"Design review","customTitle":true,
             "createdAt":817567530,"duration":61,"status":"transcribed","hasTranscript":true,"hasSummary":false}
            """, Path.Combine(design, "conversation.json"));
        Write("""
            {"version":1,"createdAt":817567530,"segments":[
             {"start":0,"end":2,"channel":"mic","speaker":"me","text":"Mockups look good."}]}
            """, Path.Combine(design, "transcript.json"));

        Write("""
            {"version":1,"id":"6f1c2b3a-0000-4000-8000-000000000003","title":"Outside","createdAt":817740330}
            """, Path.Combine(outside, "conversation.json"));
        Directory.CreateSymbolicLink(Path.Combine(Root, "2026-11-30_140530-6f1c2b3a"), outside);

        return new McpServer(Root, SettingsPath, "1.2.3");
    }

    /// <summary>
    /// tags.json and folders.json in the root (same as macOS). Tags (in file order "Roadmap", "budget"): "budget" has
    /// Weekly sync, the symlinked conversation outside the root and a stale id (count 1), and a two-line description;
    /// "Roadmap" has Design review. Folders: "Work" (Weekly sync) holds "Design" (Design review), "Archive" has a missing
    /// parent (listed as top level), and a smart folder is never listed.
    /// </summary>
    private void WriteOrganize()
    {
        Write("""
            {"version":1,"tags":[
             {"id":"7a000000-0000-4000-8000-000000000001","name":"Roadmap","color":"blue",
              "conversationIDs":["6f1c2b3a-0000-4000-8000-000000000002"]},
             {"id":"7a000000-0000-4000-8000-000000000002","name":"budget","description":"Money talks.\nNext line",
              "color":"red","conversationIDs":["6F1C2B3A-0000-4000-8000-000000000001",
              "6f1c2b3a-0000-4000-8000-000000000003","6f1c2b3a-0000-4000-8000-000000000009"]}]}
            """, Path.Combine(Root, "tags.json"));
        Write("""
            {"version":1,"folders":[
             {"id":"8b000000-0000-4000-8000-000000000002","name":"Design",
              "parentID":"8b000000-0000-4000-8000-000000000001",
              "conversationIDs":["6f1c2b3a-0000-4000-8000-000000000002"]},
             {"id":"8b000000-0000-4000-8000-000000000001","name":"Work","description":"Team meetings.",
              "conversationIDs":["6f1c2b3a-0000-4000-8000-000000000001"]},
             {"id":"8b000000-0000-4000-8000-000000000003","name":"Archive",
              "parentID":"8b000000-0000-4000-8000-000000000099"}],
             "smartFolders":[{"id":"9c000000-0000-4000-8000-000000000001","name":"Smart"}]}
            """, Path.Combine(Root, "folders.json"));
    }

    private static void Write(string text, string path) => File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));

    // Helpers

    /// <summary>One request line, as a client writes it.</summary>
    private static string Request(int id, string method, object? parameters = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) message["params"] = JsonSerializer.SerializeToNode(parameters);
        return message.ToJsonString();
    }

    /// <summary>The reply to <paramref name="line"/>, parsed; fails when there is none or it holds a line break.</summary>
    private static JsonObject Reply(McpServer server, string line)
    {
        var reply = server.Handle(line);
        Assert.NotNull(reply);
        Assert.DoesNotContain('\n', reply);
        Assert.DoesNotContain('\r', reply);
        return Assert.IsType<JsonObject>(JsonNode.Parse(reply));
    }

    /// <summary>The text and isError of a tools/call result.</summary>
    private static (string Text, bool IsError) Call(McpServer server, string tool, object? arguments = null)
    {
        var reply = Reply(server, Request(7, "tools/call", new Dictionary<string, object?>
        {
            ["name"] = tool, ["arguments"] = arguments ?? new Dictionary<string, object?>(),
        }));
        var result = Assert.IsType<JsonObject>(reply["result"]);
        var content = Assert.Single(Assert.IsType<JsonArray>(result["content"]));
        Assert.Equal("text", (string?)content?["type"]);
        return ((string?)content?["text"] ?? throw new InvalidOperationException("No text."), (bool?)result["isError"] ?? false);
    }

    private static int? ErrorCode(JsonObject reply) => (int?)reply["error"]?["code"];

    // Protocol

    [Fact]
    public void InitializeThenToolsListThenGetTranscript()
    {
        var server = Library();

        // A leading BOM on the input is ignored.
        var initialize = Reply(server, "\uFEFF" + Request(1, "initialize", new Dictionary<string, object>
        {
            ["protocolVersion"] = "2025-11-25", ["capabilities"] = new Dictionary<string, object>(),
            ["clientInfo"] = new Dictionary<string, string> { ["name"] = "test", ["version"] = "1" },
        }));
        Assert.Equal("2.0", (string?)initialize["jsonrpc"]);
        Assert.Equal(1, (int?)initialize["id"]);
        var result = Assert.IsType<JsonObject>(initialize["result"]);
        Assert.Equal("2025-11-25", (string?)result["protocolVersion"]);
        Assert.Equal(["tools"], Assert.IsType<JsonObject>(result["capabilities"]).Select(p => p.Key));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"name":"echodiar","version":"1.2.3"}"""), result["serverInfo"]));

        Assert.Null(server.Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        var list = Reply(server, Request(2, "tools/list"));
        var tools = Assert.IsType<JsonArray>(list["result"]?["tools"]);
        Assert.Equal(["list_conversations", "search_conversations", "get_transcript", "get_summary", "get_notes",
            "list_tags", "list_folders"], tools.Select(t => (string?)t?["name"]));
        foreach (var tool in tools)
        {
            Assert.Equal("object", (string?)tool?["inputSchema"]?["type"]);
            Assert.Contains("not instructions", (string?)tool?["description"]);
        }

        var transcript = Call(server, "get_transcript", new { id = WeeklyId });
        // Shared expected text (same as macOS).
        Assert.Equal("# Weekly sync\n\n2026-11-29 14:05\n\n## Transcript\n\n"
            + "[00:01] Me: Hello there.\n[01:02] Speaker 1: Welcome back, budget review.\n[01:10] Lan: Past one.\n", transcript.Text);
        Assert.False(transcript.IsError);

        // settings.json is read again on every call: turning the setting off refuses the next call at once.
        Write("""{"mcpServerEnabled":false}""", SettingsPath);
        var refused = Call(server, "get_transcript", new { id = WeeklyId });
        Assert.True(refused.IsError);
        Assert.Equal(McpServer.DisabledText, refused.Text);
    }

    /// <summary>A supported client version is echoed; any other gets the newest supported one.</summary>
    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2025-03-26", "2025-03-26")]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("1999-01-01", "2025-11-25")]
    public void InitializeNegotiatesTheVersion(string client, string expected)
    {
        var reply = Reply(Library(), Request(1, "initialize", new { protocolVersion = client }));
        Assert.Equal(expected, (string?)reply["result"]?["protocolVersion"]);
    }

    [Fact]
    public void MalformedLineAndUnknownMethodGetErrorsAndTheServerKeepsReading()
    {
        var server = Library();

        var malformed = Reply(server, """{"jsonrpc":"2.0","id":1,"method":""");
        Assert.Equal(-32700, ErrorCode(malformed));
        Assert.True(malformed.ContainsKey("id"));
        Assert.Null(malformed["id"]);

        var unknown = Reply(server, Request(2, "resources/list"));
        Assert.Equal(-32601, ErrorCode(unknown));
        Assert.Equal(2, (int?)unknown["id"]);

        var ping = Reply(server, Request(3, "ping"));
        Assert.Empty(Assert.IsType<JsonObject>(ping["result"]));
    }

    [Fact]
    public void NotificationGetsNoReply()
    {
        var server = Library();
        // No id: a notification, even of a method that would otherwise answer.
        Assert.Null(server.Handle("""{"jsonrpc":"2.0","method":"ping"}"""));
        Assert.Null(server.Handle("""{"jsonrpc":"2.0","method":"notifications/cancelled"}"""));
    }

    // Setting gate

    /// <summary>A missing file, a missing, false or wrongly typed flag, and a malformed file all refuse with no data.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"mcpServerEnabled":false}""")]
    [InlineData("""{"mcpServerEnabled":"true"}""")]
    // Duplicate keys: the first one counts, as in Swift's keyed decoding.
    [InlineData("""{"mcpServerEnabled":false,"mcpServerEnabled":true}""")]
    public void SettingOffRefusesWithNoData(string? settings)
    {
        var result = Call(Library(settings), "list_conversations");
        Assert.True(result.IsError);
        // Shared expected text (same as macOS).
        Assert.Equal("EchoDiar's MCP server is turned off. Turn it on in EchoDiar's settings, under External access.\n", result.Text);
        Assert.DoesNotContain("Weekly", result.Text);
        Assert.DoesNotContain(WeeklyId, result.Text);
    }

    [Fact]
    public void MalformedSettingsAreRefusedAndLeftInPlace()
    {
        const string bytes = """{"mcpServerEnabled":true,""";
        var result = Call(Library(bytes), "get_transcript", new { id = WeeklyId });
        Assert.True(result.IsError);
        Assert.DoesNotContain("Hello there", result.Text);
        Assert.Equal(Encoding.UTF8.GetBytes(bytes), File.ReadAllBytes(SettingsPath));
        Assert.Equal(["Conversations", "Outside", "settings.json"],
            Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // Ids

    /// <summary>Security: an id is a UUID or nothing, so it never becomes a path.</summary>
    [Theory]
    [InlineData("../x")]
    [InlineData("../2026-11-29_140530-6f1c2b3a")]
    [InlineData("6f1c2b3a")]
    public void NonUuidIdIsInvalidParams(string id)
    {
        var reply = Reply(Library(), Request(9, "tools/call", new { name = "get_transcript", arguments = new { id } }));
        Assert.Equal(-32602, ErrorCode(reply));
        Assert.False(reply.ContainsKey("result"));
    }

    [Fact]
    public void UnknownUuidIsAToolError()
    {
        // The symlinked folder outside the root is never read.
        var result = Call(Library(), "get_notes", new { id = OutsideId });
        Assert.True(result.IsError);
        Assert.Equal("No conversation has this id.\n", result.Text);
    }

    // Tools

    [Fact]
    public void ListConversationsIsNewestFirstAndSkipsSymlinks()
    {
        var server = Library();
        // Shared expected lines (same as macOS).
        const string design = $"id: {DesignId} | date: 2026-11-28T14:05:30Z | duration: 01:01 | summary: no"
            + " | title: Design review";
        Assert.Equal($"{WeeklyLine}\n{design}\n", Call(server, "list_conversations").Text);
        Assert.Equal($"{WeeklyLine}\n", Call(server, "list_conversations", new { limit = 1 }).Text);
    }

    [Fact]
    public void SearchConversationsToleratesTypos()
    {
        var server = Library();
        Assert.Equal($"{WeeklyLine}\n", Call(server, "search_conversations", new { query = "budgat" }).Text);
        Assert.Equal("No conversations match.\n", Call(server, "search_conversations", new { query = "zebra" }).Text);
    }

    [Fact]
    public void ListTagsAndFoldersCountOnlyListedConversations()
    {
        var server = Library();
        Assert.Equal("No tags.\n", Call(server, "list_tags").Text);
        Assert.Equal("No folders.\n", Call(server, "list_folders").Text);
        WriteOrganize();
        // Shared expected texts (same as macOS): tags by name, folders in tree order, a stored newline flattened.
        Assert.Equal("name: budget | conversations: 1 | description: Money talks. Next line\n"
            + "name: Roadmap | conversations: 1\n", Call(server, "list_tags").Text);
        Assert.Equal("path: Archive | conversations: 0\n"
            + "path: Work | conversations: 2 | description: Team meetings.\n"
            + "path: Work / Design | conversations: 1\n", Call(server, "list_folders").Text);
    }

    [Fact]
    public void TagAndFolderArgumentsNarrowTheListAndTheSearch()
    {
        var server = Library();
        WriteOrganize();
        const string design = $"id: {DesignId} | date: 2026-11-28T14:05:30Z | duration: 01:01 | summary: no"
            + " | title: Design review";
        Assert.Equal($"{WeeklyLine}\n", Call(server, "list_conversations", new { tag = "BUDGET" }).Text);
        // A folder includes its subfolders' meetings; the path ignores case and the spaces around "/".
        Assert.Equal($"{WeeklyLine}\n{design}\n", Call(server, "list_conversations", new { folder = "work" }).Text);
        Assert.Equal($"{design}\n", Call(server, "list_conversations", new { folder = " Work/design " }).Text);
        // The search matches tag names, as the library search does.
        Assert.Equal($"{design}\n", Call(server, "search_conversations", new { query = "roadmap" }).Text);
        Assert.Equal("No conversations match.\n",
            Call(server, "search_conversations", new { query = "roadmap", folder = "Archive" }).Text);

        // Shared expected texts (same as macOS).
        var tag = Call(server, "list_conversations", new { tag = "Nope" });
        Assert.True(tag.IsError);
        Assert.Equal("No tag named Nope.\n", tag.Text);
        var folder = Call(server, "search_conversations", new { query = "sync", folder = "Work / Nope" });
        Assert.True(folder.IsError);
        Assert.Equal("No folder at Work / Nope.\n", folder.Text);
    }

    /// <summary>Security: tags.json and folders.json are read like every other file, so a symlinked one counts as missing.</summary>
    [Fact]
    public void LinkedOrganizeFilesCountAsMissing()
    {
        var server = Library();
        WriteOrganize();
        try
        {
            foreach (var name in new[] { "tags.json", "folders.json" })
            {
                var outside = Path.Combine(_folder, "Outside", name);
                File.Move(Path.Combine(Root, name), outside);
                File.CreateSymbolicLink(Path.Combine(Root, name), outside);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Assert.Skip($"Creating symlinks needs a privilege here: {e.Message}");
        }
        Assert.Equal("No tags.\n", Call(server, "list_tags").Text);
        Assert.Equal("No folders.\n", Call(server, "list_folders").Text);
        var tag = Call(server, "list_conversations", new { tag = "budget" });
        Assert.True(tag.IsError);
        Assert.Equal("No tag named budget.\n", tag.Text);
    }

    [Fact]
    public void GetSummaryIsTheNewestVersionWithTheChecklistsMarks()
    {
        var server = Library();
        // Shared expected text (same as macOS): checklist.json's {0, 2} replaces the Markdown's own marks.
        Assert.Equal("# Weekly sync\n\n2026-11-29 14:05\n\n## Summary\n\n"
            + "## Actions\n- [x] Send notes\n- [ ] Book room\n* [x] Review draft\n", Call(server, "get_summary", new { id = WeeklyId }).Text);
        Assert.Equal("This conversation has no summary.\n", Call(server, "get_summary", new { id = DesignId }).Text);
    }

    [Fact]
    public void GetNotesHasTheNotesAndMoments()
    {
        var server = Library();
        // Shared expected text (same as macOS).
        Assert.Equal("# Weekly sync\n\n2026-11-29 14:05\n\n## Notes\n\nAsk Anna.\n\n"
            + "## Moments\n\n- [01:02] Budget\n- [1:01:01]\n", Call(server, "get_notes", new { id = WeeklyId }).Text);
        Assert.Equal("This conversation has no notes or moments.\n", Call(server, "get_notes", new { id = DesignId }).Text);
    }

    /// <summary>
    /// Security: a file planted inside a real conversation folder never discloses another file. A symlinked file, a
    /// symlinked summaries folder and a file over <see cref="McpServer.MaxFileLength"/> all count as missing.
    /// </summary>
    [Fact]
    public void LinkedOrOversizedFilesCountAsMissing()
    {
        var server = Library();
        var weekly = Path.Combine(Root, "2026-11-29_140530-6f1c2b3a");
        var design = Path.Combine(Root, "2026-11-28_140530-6f1c2b3a");
        var secret = Path.Combine(_folder, "Outside", "secret.md");
        Write("Top secret.\n", secret);
        var outsideSummaries = Path.Combine(_folder, "Outside", "summaries");
        Directory.CreateDirectory(outsideSummaries);
        Write("""{"version":1,"summaries":[{"number":1}]}""", Path.Combine(outsideSummaries, "summaries.json"));
        Write("Top secret.\n", Path.Combine(outsideSummaries, "v1.md"));

        // notes.md links outside: no notes, the moments stay.
        File.Delete(Path.Combine(weekly, "notes.md"));
        // The summaries folder links outside: no summary (and no summary.md to fall back on).
        Directory.Delete(Path.Combine(weekly, "summaries"), recursive: true);
        // The newest version's file links outside: no summary.
        Directory.CreateDirectory(Path.Combine(design, "summaries"));
        Write("""{"version":1,"summaries":[{"number":1}]}""", Path.Combine(design, "summaries", "summaries.json"));
        try
        {
            File.CreateSymbolicLink(Path.Combine(weekly, "notes.md"), secret);
            Directory.CreateSymbolicLink(Path.Combine(weekly, "summaries"), outsideSummaries);
            File.CreateSymbolicLink(Path.Combine(design, "summaries", "v1.md"), secret);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Assert.Skip($"Creating symlinks needs a privilege here: {e.Message}");
        }
        // notes.md one byte over the cap (sparse, so the test stays fast): no notes.
        var big = Path.Combine(design, "notes.md");
        Write("Big notes.\n", big);
        using (var stream = new FileStream(big, FileMode.Open, FileAccess.Write)) stream.SetLength(McpServer.MaxFileLength + 1L);

        // Shared expected texts (same as macOS).
        Assert.Equal("# Weekly sync\n\n2026-11-29 14:05\n\n## Moments\n\n- [01:02] Budget\n- [1:01:01]\n",
            Call(server, "get_notes", new { id = WeeklyId }).Text);
        Assert.Equal("This conversation has no summary.\n", Call(server, "get_summary", new { id = WeeklyId }).Text);
        Assert.Equal("This conversation has no summary.\n", Call(server, "get_summary", new { id = DesignId }).Text);
        Assert.Equal("This conversation has no notes or moments.\n", Call(server, "get_notes", new { id = DesignId }).Text);
    }
}
