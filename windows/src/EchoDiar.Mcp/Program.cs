using System.Text;
using EchoDiar.Core;
using EchoDiar.Core.Mcp;
using Windows.ApplicationModel;

// echodiar-mcp.exe: EchoDiar's read-only MCP server for AI clients (macOS EchoDiarMCP/main.swift). It speaks
// newline-delimited JSON-RPC 2.0 on stdin/stdout (McpServer holds the contract) over the real library and settings
// file, and exits 0 at the end of stdin. Stdout carries only replies, one per line, each flushed at once; nothing else
// is ever written there. Both streams are raw bytes in UTF-8 without BOM, never the console code page, which would
// garble Vietnamese text.
//
// Lines are split on bytes, not with StreamReader.ReadLine, which buffers a whole line however long it is and also
// ends one at a lone \r. A line longer than MaxLineBytes is not buffered: the rest of it is skipped up to its line end,
// then it gets one parse error reply, and reading goes on.

const int MaxLineBytes = 1 << 20;

var utf8 = new UTF8Encoding(false);
var paths = new AppPaths();
var server = new McpServer(paths.Conversations, paths.SettingsFile, AppVersion());
// The reply to an over-long line, the server's own parse error.
var parseError = server.Handle("{") ?? "";

using var input = Console.OpenStandardInput();
using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n" };
var line = new MemoryStream();
var tooLong = false;
var chunk = new byte[64 * 1024];
try
{
    int count;
    while ((count = input.Read(chunk, 0, chunk.Length)) > 0)
    {
        var rest = chunk.AsSpan(0, count);
        int newline;
        while ((newline = rest.IndexOf((byte)'\n')) >= 0)
        {
            Append(rest[..newline]);
            EndLine();
            rest = rest[(newline + 1)..];
        }
        Append(rest);
    }
    // A last line without a line end.
    if (line.Length > 0 || tooLong) EndLine();
}
catch (IOException)
{
    // The client closed a pipe: nothing more to answer.
}
return 0;

void Append(ReadOnlySpan<byte> bytes)
{
    if (tooLong) return;
    if (line.Length + bytes.Length > MaxLineBytes)
    {
        tooLong = true;
        line.SetLength(0);
    }
    else
    {
        line.Write(bytes);
    }
}

void EndLine()
{
    string? reply;
    if (tooLong)
    {
        reply = parseError;
    }
    else
    {
        var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
        if (bytes.Length > 0 && bytes[^1] == (byte)'\r') bytes = bytes[..^1];
        reply = server.Handle(utf8.GetString(bytes));
    }
    line.SetLength(0);
    tooLong = false;
    if (reply is null) return;
    output.WriteLine(reply);
    output.Flush();
}

// The package version, formatted as Settings › About shows it (AboutSettingsPage.Version): "1.7.1", or "1.2.0.3" with
// a revision. Run without a package, the assembly version, formatted the same way.
static string AppVersion()
{
    try
    {
        var v = Package.Current.Id.Version;
        return Format(v.Major, v.Minor, v.Build, v.Revision);
    }
    catch (Exception)
    {
        // No package identity (an unpackaged run).
        return typeof(Program).Assembly.GetName().Version is { } v ? Format(v.Major, v.Minor, v.Build, v.Revision) : "?";
    }

    static string Format(int major, int minor, int build, int revision) =>
        revision > 0 ? $"{major}.{minor}.{build}.{revision}" : $"{major}.{minor}.{build}";
}
