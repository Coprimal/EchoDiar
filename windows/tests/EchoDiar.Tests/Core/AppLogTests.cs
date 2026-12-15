using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using EchoDiar.Core.Diagnostics;

namespace EchoDiar.Tests.Core;

// The diagnostic log, mirroring the macOS AppLogTests: the redaction contract shared with macOS (log-redaction.json,
// byte for byte and idempotent), the error formatter, rotation, the unconfigured logger and the session marker. Every
// logger is its own instance writing to its own temp folder, never %LOCALAPPDATA%\EchoDiar\Logs.
public sealed class AppLogTests
{
    private static readonly JsonNode Fixture =
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "log-redaction.json")))!;

    private static string MakeFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"AppLogTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void RedactionMatchesEveryFixtureCase()
    {
        var cases = Fixture["cases"]!.AsArray();
        Assert.NotEmpty(cases);
        List<string> failures = [];
        foreach (var item in cases)
        {
            var name = item!["name"]!.GetValue<string>();
            var redactor = new Redactor(item["home"]?.GetValue<string>(), item["library"]?.GetValue<string>());
            redactor.Register(item["literals"]?.AsArray().Select(l => l!.GetValue<string>()) ?? []);
            redactor.SetProviderLiterals(item["providerLiterals"]?.AsArray().Select(l => l!.GetValue<string>()) ?? []);
            var crash = item["crashReport"]?.GetValue<bool>() ?? false;
            string Run(string text) => crash ? redactor.RedactCrashReport(text) : redactor.Redact(text);
            var input = item["input"]!.GetValue<string>();
            var expected = item["expected"]!.GetValue<string>();
            var output = Run(input);
            if (!Encoding.UTF8.GetBytes(output).SequenceEqual(Encoding.UTF8.GetBytes(expected)))
                failures.Add($"{name}: got {output}");
            if (Run(expected) != expected) failures.Add($"{name} is not idempotent: {Run(expected)}");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // Settings edits call SetProviderLiterals on every change: only the last set counts, keys stay.
    [Fact]
    public void ProviderLiteralsReplaceThePreviousSetAndKeepKeys()
    {
        var redactor = new Redactor(null, null);
        redactor.Register(["key-0123", "Alex Lab"]);
        redactor.SetProviderLiterals(["http", "https://", "Alex Lab", "Old Name"]);
        redactor.SetProviderLiterals(["Lab Server"]);
        Assert.Equal(
            "Old Name via https://h.example/x: <redacted>, <redacted>, <redacted>",
            redactor.Redact("Old Name via https://h.example/x: key-0123, Alex Lab, Lab Server"));
    }

    [Fact]
    public void DescribeGivesOnlyTypeAndHResultForFileErrors()
    {
        var logger = new AppLogger(new Redactor(@"C:\Users\Alex", null));

        var denied = new UnauthorizedAccessException(@"Access to the path 'C:\Users\Alex\Desktop\Weekly sync.docx' is denied.");
        Assert.Equal("UnauthorizedAccessException 0x80070005", logger.Describe(denied));

        var inner = new IOException(@"The process cannot access the file 'C:\Users\Alex\Weekly sync.m4a'.");
        var outer = new InvalidOperationException("Weekly sync could not be imported.", inner);
        var text = logger.Describe(outer);
        Assert.Equal($"IOException 0x{inner.HResult.ToString("X8", CultureInfo.InvariantCulture)}", text);
        Assert.DoesNotContain("Weekly", text);
    }

    // A provider error's message can echo the request (a question, a title): an ILogSafeError logs its fixed text only.
    private sealed class ProviderFailure() : Exception("HTTP 400: could not answer \"what did Anna say?\""), ILogSafeError
    {
        public string LogDescription => "HTTP 400";
    }

    [Fact]
    public void DescribeUsesTheLogDescriptionOfLogSafeErrors()
    {
        var logger = new AppLogger(new Redactor(@"C:\Users\Alex", null));
        Assert.Equal("ProviderFailure: HTTP 400", logger.Describe(new ProviderFailure()));
    }

    [Fact]
    public void DescribeCapsOtherErrorsAt300Characters()
    {
        var logger = new AppLogger(new Redactor(@"C:\Users\Alex", null));
        var text = logger.Describe(new InvalidOperationException(string.Concat(Enumerable.Repeat("word ", 400))));
        Assert.StartsWith("InvalidOperationException: word word", text);
        Assert.True(text.Length <= 300, $"{text.Length} characters");
    }

    [Fact]
    public void RotationKeepsThreeFiles()
    {
        var folder = MakeFolder();
        try
        {
            var logger = new AppLogger(new Redactor(@"C:\Users\Alex", null), maxFileSize: 300);
            logger.Configure(folder);
            for (var index = 0; index < 60; index++) logger.Log(AppLogger.Level.Info, "test", $"line {index} with some padding text");
            logger.Flush();
            var names = Directory.GetFiles(folder).Select(Path.GetFileName).ToHashSet();
            Assert.Contains("app.log", names);
            Assert.Contains("app.log.1", names);
            Assert.Contains("app.log.2", names);
            Assert.DoesNotContain("app.log.3", names);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void UnconfiguredLoggerWritesNoFile()
    {
        var folder = MakeFolder();
        try
        {
            var logger = new AppLogger(new Redactor(@"C:\Users\Alex", null));
            logger.Log(AppLogger.Level.Info, "test", "not written");
            logger.ErrorSync("test", "not written either");
            Assert.Null(logger.BeginSession());
            logger.EndSession();
            logger.Flush();
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void SessionMarkerReportsAnUncleanExit()
    {
        var folder = MakeFolder();
        try
        {
            var crashed = new AppLogger(new Redactor(@"C:\Users\Alex", null));
            crashed.Configure(Path.Combine(folder, "crashed"));
            var before = DateTimeOffset.Now;
            Assert.Null(crashed.BeginSession());
            var previous = crashed.BeginSession();
            Assert.NotNull(previous);
            Assert.True((previous.StartedAt - before).Duration() < TimeSpan.FromSeconds(5), $"{previous.StartedAt} vs {before}");

            var clean = new AppLogger(new Redactor(@"C:\Users\Alex", null));
            clean.Configure(Path.Combine(folder, "clean"));
            Assert.Null(clean.BeginSession());
            clean.EndSession();
            Assert.Null(clean.BeginSession());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
