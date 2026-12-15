using System.IO.Compression;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;

namespace EchoDiar.Tests.Core;

// The logs export, mirroring the macOS DiagnosticReportTests: which files the zip holds and that every one is
// redacted, that the settings summary never names a custom provider, and the issue link's length cap. Temp folders
// only, never %LOCALAPPDATA%\EchoDiar.
public sealed class DiagnosticReportTests
{
    private const string Home = @"C:\Users\Alex";
    private const string Library = @"C:\Users\Alex\AppData\Local\EchoDiar";

    private static DiagnosticReport.SystemInfo Info(IReadOnlyList<string> settings) => new(
        AppName: "EchoDiar", Version: "1.9.0", Build: "190", Configuration: "Release", OSName: "Windows",
        OSVersion: "11 24H2", OSBuild: "26100.4351", CPUArch: "arm64", ProcessArch: "arm64", IsTranslated: false,
        UniversalSlice: null, MemoryBytes: 16_000_000_000, FreeDiskBytes: 120_000_000_000, UILanguage: "en-US",
        Locale: "en-US", Settings: settings);

    [Fact]
    public void ZipHoldsOnlyRedactedLogsAndSystemInfo()
    {
        var root = Path.Combine(Path.GetTempPath(), $"DiagnosticReportTests-{Guid.NewGuid():N}");
        try
        {
            var logs = Path.Combine(root, "Logs");
            var staging = Path.Combine(root, "Staging");
            var zip = Path.Combine(root, "export.zip");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "app.log"),
                @"2026-12-14T10:31:02.417+01:00 ERROR [export] could not write C:\Users\Alex\Documents\Weekly sync with Anna.pdf" + "\n");
            File.WriteAllText(Path.Combine(logs, "app.log.1"), "older line from alex@example.com\n");
            // Raw exception text, which the redactor cannot clean: never exported.
            foreach (var name in new[] { "crash.log", "crash.log.1", "startup.log" })
                File.WriteAllText(Path.Combine(logs, name), "System.IO.IOException: could not open Weekly sync.docx\n");
            File.WriteAllText(Path.Combine(logs, "url.log"),
                "2026-12-14T10:31:02.4170000+01:00 received \"echodiar://open/ab12cd34?title=Weekly%20sync\" parsed: open ab12cd34\n");
            File.WriteAllText(Path.Combine(logs, "session.open"), "2026-12-14T09:00:00Z");
            File.WriteAllText(Path.Combine(logs, "notes.txt"), "unrelated");
            File.WriteAllText(zip, "an older export");

            DiagnosticReport.Stage(logs, crashReportsDirectory: null,
                Info([@"Imported: C:\Users\Alex\Desktop\Weekly sync.m4a"]), staging, DateTimeOffset.Now,
                new Redactor(Home, Library));
            DiagnosticReport.CreateZip(staging, zip);

            using var archive = ZipFile.OpenRead(zip);
            Assert.Equal(
                new[] { "Logs/app.log", "Logs/app.log.1", "Logs/url.log", "system-info.txt" },
                archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var text = reader.ReadToEnd();
                Assert.NotEmpty(text);
                foreach (var secret in new[] { "Alex", "alex", "Weekly" })
                    Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{entry.FullName}: {text}");
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SettingsSummaryNeverNamesACustomProvider()
    {
        var custom = ProviderConfig.Custom("Acme Internal GPT", "https://llm.acme-corp.example/v1");
        var settings = new AppSettings
        {
            Providers = [custom],
            DefaultASRModelID = "cloud:" + custom.Id,
            SummaryAIProviderID = custom.Id,
            ChatAIProviderID = custom.Id,
        };

        var text = string.Join("\n", DiagnosticReport.SettingsSummary(settings));
        Assert.Contains("custom (openAICompatible)", text);
        foreach (var secret in new[] { custom.DisplayName, custom.BaseURL, "acme-corp", custom.Id })
            Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{secret} in {text}");
    }

    // The values Redactor.SetProviderLiterals gets after the settings load and each change (macOS
    // providerLiteralsNameCustomProvidersMovedPresetsAndHeaders).
    [Fact]
    public void ProviderLiteralsNameCustomProvidersMovedPresetsAndHeaders()
    {
        var custom = ProviderConfig.Custom("Acme Internal GPT", "https://LLM.acme-corp.example/v1");
        var presets = ProviderConfig.Presets();
        var azure = presets.First(p => p.Id == "azure") with { BaseURL = "https://my-resource.openai.azure.com/openai/v1" };
        var openAI = presets.First(p => p.Id == "openai") with { ExtraHeaders = new() { ["OpenAI-Organization"] = "org-secret123" } };
        var settings = new AppSettings { Providers = [custom, azure, openAI] };

        var literals = DiagnosticReport.ProviderLiterals(settings).ToHashSet(StringComparer.Ordinal);
        // The host as typed and as .NET errors print it (lowercase).
        Assert.Superset(new HashSet<string>(StringComparer.Ordinal)
        {
            "Acme Internal GPT", "https://LLM.acme-corp.example/v1", "LLM.acme-corp.example", "llm.acme-corp.example",
            "https://my-resource.openai.azure.com/openai/v1", "my-resource.openai.azure.com", "org-secret123",
        }, literals);
        // A preset at its default base URL and its name are public.
        Assert.DoesNotContain("https://api.openai.com/v1", literals);
        Assert.DoesNotContain("OpenAI", literals);
    }

    [Fact]
    public void IssueURLStaysUnder1800Characters()
    {
        const string prefix = "https://github.com/Coprimal/EchoDiar/issues/new?template=bug_report.yml&environment=";
        const string line = "Version: 1.9.0 & Ünïcode 🎙️ #1 a+b=c/d?e\n";
        var summary = string.Concat(Enumerable.Repeat(line, 5_000 / line.Length + 1))[..5_000];

        var url = DiagnosticReport.IssueURL(summary).AbsoluteUri;

        Assert.True(url.Length <= 1_800, $"{url.Length} characters");
        Assert.StartsWith(prefix, url, StringComparison.Ordinal);
        var query = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
        Assert.Equal(2, query.Split('&').Length);
        var environment = Uri.UnescapeDataString(url[prefix.Length..]);
        Assert.NotEmpty(environment);
        Assert.StartsWith(environment, summary, StringComparison.Ordinal);
    }
}
