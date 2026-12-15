using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using EchoDiar.Core.Json;
using EchoDiar.Core.Settings;

namespace EchoDiar.Core.Diagnostics;

/// <summary>
/// The pieces of the logs export and the issue link, shared in shape with the macOS <c>DiagnosticReport</c>: the
/// system-info text (also the launch header), the non-sensitive settings summary, the issue link, the staging of the
/// files the export zips, and the zip. Nothing here reads the system: the app collects <see cref="SystemInfo"/> and
/// passes it in.
/// </summary>
public static class DiagnosticReport
{
    /// <summary>What <c>system-info.txt</c> and the launch header show. <paramref name="Settings"/> is <see cref="SettingsSummary"/>.</summary>
    /// <param name="Configuration"><c>Debug</c> or <c>Release</c>.</param>
    /// <param name="IsTranslated">
    /// The process runs translated (macOS: Rosetta; Windows: an x64 process emulated on ARM64). The line keeps the
    /// label <c>Rosetta</c> on both, for parity.
    /// </param>
    /// <param name="UniversalSlice">The slice of a Universal binary that runs; null = not Universal (always on Windows).</param>
    /// <param name="FreeDiskBytes">Free space on the library volume; null = unknown.</param>
    /// <param name="Settings"><c>Key: value</c> lines from <see cref="SettingsSummary"/>.</param>
    public sealed record SystemInfo(
        string AppName, string Version, string Build, string Configuration, string OSName, string OSVersion,
        string OSBuild, string CPUArch, string ProcessArch, bool IsTranslated, string? UniversalSlice, ulong MemoryBytes,
        ulong? FreeDiskBytes, string UILanguage, string Locale, IReadOnlyList<string> Settings);

    /// <summary>One <c>Key: value</c> line per field, then the settings summary lines, joined with <c>\n</c>. Also the launch header.</summary>
    public static string SystemInfoText(SystemInfo info) =>
        string.Join("\n", Fields(info).Select(f => $"{f.Key}: {f.Value}").Concat(info.Settings));

    /// <summary>
    /// The non-sensitive settings, one <c>Key: value</c> line each: transcription provider and model, diarization, the
    /// summary and chat AI providers and models, screen recording, launch at login. Preset providers show their id,
    /// custom ones <c>custom (&lt;kind&gt;)</c>; never keys, base URLs, display names, headers, hosts or paths.
    /// </summary>
    public static IReadOnlyList<string> SettingsSummary(AppSettings settings)
    {
        string provider, model;
        if (settings.DefaultASRModelID is { } id && id.StartsWith(CloudPrefix, StringComparison.Ordinal))
        {
            var providerID = id[CloudPrefix.Length..];
            var transcriptionModel = settings.Providers.FirstOrDefault(p => p.Id == providerID)?.TranscriptionModel ?? "";
            provider = ProviderLabel(providerID, settings);
            model = transcriptionModel.Length == 0 ? "default" : transcriptionModel;
        }
        else
        {
            provider = "on-device";
            model = settings.DefaultASRModelID ?? "default";
        }
        return
        [
            $"Transcription provider: {provider}",
            $"Transcription model: {model}",
            $"Diarization: {OnOff(settings.Diarization)}",
            $"Summary AI provider: {(settings.SummaryAIProviderID is { } summary ? ProviderLabel(summary, settings) : "automatic")}",
            $"Summary AI model: {ModelLabel(settings.SummaryAIModel)}",
            $"Chat AI provider: {(settings.ChatAIProviderID is { } chat ? ProviderLabel(chat, settings) : "automatic")}",
            $"Chat AI model: {ModelLabel(settings.ChatAIModel)}",
            $"Screen recording: {OnOff(settings.ScreenRecordingEnabled)}",
            $"Launch at login: {OnOff(settings.LaunchAtLogin)}",
        ];
    }

    /// <summary>
    /// The provider values the log must never show, for <see cref="Redactor.SetProviderLiterals"/> after the settings
    /// load and after each change: every custom provider's base URL, host and display name; the base URL and host of
    /// every preset whose base URL differs from the preset's default (Azure resources, LAN servers); every
    /// <c>ExtraHeaders</c> value. The host both as typed and as <see cref="Uri.Host"/> gives it (lowercase, as .NET
    /// errors print it). API keys are not here: <see cref="RedactingSecretStore"/> registers them where they are read
    /// or saved.
    /// </summary>
    public static IReadOnlyList<string> ProviderLiterals(AppSettings settings)
    {
        List<string> literals = [];
        var presets = ProviderConfig.Presets();
        foreach (var config in settings.Providers)
        {
            var baseURL = config.BaseURL.Trim();
            var presetBase = config.Preset is { } slug ? presets.FirstOrDefault(p => p.Id == slug)?.BaseURL : null;
            if (config.Preset is null) literals.Add(config.DisplayName);
            if (baseURL != presetBase)
            {
                literals.Add(baseURL);
                if (Uri.TryCreate(baseURL, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
                {
                    literals.Add(uri.Host);
                    var typed = baseURL.IndexOf(uri.Host, StringComparison.OrdinalIgnoreCase);
                    if (typed >= 0) literals.Add(baseURL.Substring(typed, uri.Host.Length));
                }
            }
            literals.AddRange(config.ExtraHeaders.Values);
        }
        return literals;
    }

    /// <summary>
    /// The short text the issue link prefills: version, build, configuration, OS, architectures and the transcription
    /// and AI provider lines of the settings summary (not the models: a custom model name is free text).
    /// </summary>
    public static string EnvironmentSummary(SystemInfo info)
    {
        var system = Fields(info).Where(f => EnvironmentFields.Contains(f.Key)).Select(f => $"{f.Key}: {f.Value}");
        var settings = info.Settings.Where(line => EnvironmentSettings.Any(p => line.StartsWith(p, StringComparison.Ordinal)));
        return string.Join("\n", system.Concat(settings));
    }

    /// <summary>
    /// The new-issue link with the bug report form's <c>environment</c> field prefilled with <paramref name="summary"/>,
    /// percent-encoded except RFC 3986 unreserved characters. The whole URL is at most 1,800 characters: whole text
    /// elements (Swift Characters) are dropped from the end of the summary until it fits.
    /// </summary>
    public static Uri IssueURL(string summary)
    {
        var encoded = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(summary);
        while (elements.MoveNext())
        {
            var piece = PercentEncode(elements.GetTextElement());
            if (IssuePrefix.Length + encoded.Length + piece.Length > IssueURLLimit) break;
            encoded.Append(piece);
        }
        return new Uri(IssuePrefix + encoded);
    }

    /// <summary>
    /// Fills <paramref name="staging"/> with what the export zips, every text file redacted: <c>Logs/</c> = the
    /// <see cref="ExportedLogs"/> files of <paramref name="logsDirectory"/> (<see cref="Redactor.Redact"/>),
    /// <c>CrashReports/</c> = the 5 newest <c>EchoDiar*.ips</c> of <paramref name="crashReportsDirectory"/> modified in
    /// the 30 days before <paramref name="now"/> (<see cref="Redactor.RedactCrashReport"/>; null on Windows, which has no <c>.ips</c>), and
    /// <c>system-info.txt</c>. Nothing else is copied (not the <c>session.open</c> marker, nor <c>crash.log</c>,
    /// raw exception text: <c>app.log</c> has each crash in a safe form). A missing folder or an unreadable or non-UTF-8
    /// file is skipped; only creating the staging folders or writing a staged file throws.
    /// <paramref name="redactor"/> null = <see cref="Redactor.Shared"/>.
    /// </summary>
    public static void Stage(string logsDirectory, string? crashReportsDirectory, SystemInfo systemInfo, string staging,
        DateTimeOffset now, Redactor? redactor = null)
    {
        redactor ??= Redactor.Shared;
        Directory.CreateDirectory(staging);

        var logs = Files(logsDirectory).Where(f => IsLogName(Path.GetFileName(f.Path))).Select(f => f.Path);
        Copy(logs, Path.Combine(staging, "Logs"), redactor.Redact);

        if (crashReportsDirectory is not null)
        {
            var oldest = now - CrashReportMaxAge;
            var reports = Files(crashReportsDirectory)
                .Where(f =>
                {
                    var name = Path.GetFileName(f.Path);
                    return name.StartsWith("EchoDiar", StringComparison.Ordinal)
                        && name.EndsWith(".ips", StringComparison.Ordinal) && f.Modified >= oldest;
                })
                .OrderByDescending(f => f.Modified)
                .ThenBy(f => Path.GetFileName(f.Path), StringComparer.Ordinal)
                .Take(MaxCrashReports)
                .Select(f => f.Path);
            Copy(reports, Path.Combine(staging, "CrashReports"), redactor.RedactCrashReport);
        }

        var text = redactor.Redact(SystemInfoText(systemInfo)) + "\n";
        AtomicFile.Write(Path.Combine(staging, "system-info.txt"), Utf8.GetBytes(text));
    }

    /// <summary><c>EchoDiar-logs-&lt;version&gt;-&lt;yyyyMMdd-HHmmss&gt;.zip</c>, in local time.</summary>
    public static string FileName(string version, DateTimeOffset now) =>
        $"EchoDiar-logs-{version}-{now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.zip";

    /// <summary>Zips the contents of <paramref name="stagingDir"/> (entries relative to it, <c>/</c>-separated) to <paramref name="destination"/>, replacing an existing file.</summary>
    public static void CreateZip(string stagingDir, string destination)
    {
        if (File.Exists(destination)) File.Delete(destination);
        ZipFile.CreateFromDirectory(stagingDir, destination, CompressionLevel.Optimal, includeBaseDirectory: false);
    }

    // Private

    /// <summary>The longest issue link <see cref="IssueURL"/> returns.</summary>
    private const int IssueURLLimit = 1_800;
    private const string CloudPrefix = "cloud:";
    private const string IssuePrefix =
        "https://github.com/Coprimal/EchoDiar/issues/new?template=bug_report.yml&environment=";
    private const string Unreserved = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
    private static readonly HashSet<string> EnvironmentFields = new(StringComparer.Ordinal)
    {
        "Version", "Build", "Configuration", "OS", "OS version", "OS build", "CPU architecture",
        "Process architecture", "Rosetta", "Universal slice",
    };
    private static readonly string[] EnvironmentSettings = ["Transcription provider:", "Summary AI provider:", "Chat AI provider:"];
    private static readonly TimeSpan CrashReportMaxAge = TimeSpan.FromDays(30);
    private const int MaxCrashReports = 5;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    /// <summary>Throws on invalid bytes: a non-UTF-8 file is skipped, never copied with replacement characters.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static List<(string Key, string Value)> Fields(SystemInfo info)
    {
        List<(string Key, string Value)> fields =
        [
            ("App", info.AppName),
            ("Version", info.Version),
            ("Build", info.Build),
            ("Configuration", info.Configuration),
            ("OS", info.OSName),
            ("OS version", info.OSVersion),
            ("OS build", info.OSBuild),
            ("CPU architecture", info.CPUArch),
            ("Process architecture", info.ProcessArch),
            ("Rosetta", info.IsTranslated ? "yes" : "no"),
        ];
        if (info.UniversalSlice is { } slice) fields.Add(("Universal slice", slice));
        fields.Add(("Memory", Gigabytes(info.MemoryBytes)));
        fields.Add(("Free disk space", info.FreeDiskBytes is { } free ? Gigabytes(free) : "unknown"));
        fields.Add(("UI language", info.UILanguage));
        fields.Add(("Locale", info.Locale));
        return fields;
    }

    /// <summary>One decimal, 10^9 bytes, <c>.</c> as separator whatever the culture (<c>12.3 GB</c>).</summary>
    private static string Gigabytes(ulong bytes) =>
        (bytes / 1_000_000_000.0).ToString("F1", CultureInfo.InvariantCulture) + " GB";

    private static string OnOff(bool value) => value ? "on" : "off";

    private static string ModelLabel(string? model) => string.IsNullOrEmpty(model) ? "default" : model;

    /// <summary>
    /// A custom provider (a saved config with no preset) as <c>custom (&lt;kind&gt;)</c>, the kind as Swift writes it
    /// (<c>openAICompatible</c>); any other id (a preset slug, an in-app catalog entry) as is. Never a display name or URL.
    /// Also the provider of the transcription log lines.
    /// </summary>
    public static string ProviderLabel(string id, AppSettings settings)
    {
        var config = settings.Providers.FirstOrDefault(p => p.Id == id);
        return config is { Preset: null } ? $"custom ({JsonNamingPolicy.CamelCase.ConvertName(config.Kind.ToString())})" : id;
    }

    /// <summary>The text element's UTF-8 bytes, each outside the unreserved set as uppercase <c>%XX</c>.</summary>
    private static string PercentEncode(string element)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(element))
        {
            if (b < 0x80 && Unreserved.Contains((char)b, StringComparison.Ordinal)) builder.Append((char)b);
            else builder.Append(CultureInfo.InvariantCulture, $"%{b:X2}");
        }
        return builder.ToString();
    }

    /// <summary>
    /// The only logs exported, the same list as macOS. An allowlist: the zip goes into public issues, and a log holding
    /// raw exception text (<c>crash.log</c>, <c>startup.log</c>) can quote titles and file names that the redactor does
    /// not recognize.
    /// </summary>
    private static readonly string[] ExportedLogs = ["app.log", "url.log", "playback.log"];

    /// <summary>One of <see cref="ExportedLogs"/>, or one followed by <c>.&lt;digits&gt;</c> (<c>app.log.1</c>).</summary>
    private static bool IsLogName(string name) => ExportedLogs.Any(log =>
    {
        if (name == log) return true;
        if (!name.StartsWith(log + ".", StringComparison.Ordinal)) return false;
        var suffix = name.AsSpan(log.Length + 1);
        return !suffix.IsEmpty && !suffix.ContainsAnyExceptInRange('0', '9');
    });

    /// <summary>
    /// The regular files of <paramref name="folder"/> with their last write times; hidden ones (a leading <c>.</c> or
    /// the Hidden attribute) and links are skipped. Empty when it cannot be read.
    /// </summary>
    private static List<(string Path, DateTimeOffset Modified)> Files(string folder)
    {
        try
        {
            List<(string Path, DateTimeOffset Modified)> files = [];
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                var file = new FileInfo(path);
                if (file.Name.StartsWith('.') || (file.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0)
                    continue;
                files.Add((path, new DateTimeOffset(file.LastWriteTimeUtc)));
            }
            return files;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Writes each readable UTF-8 file of <paramref name="paths"/>, redacted, under the same name in
    /// <paramref name="folder"/> (created only when one is written). Never copies raw bytes.
    /// </summary>
    private static void Copy(IEnumerable<string> paths, string folder, Func<string, string> redact)
    {
        var created = false;
        foreach (var path in paths)
        {
            string text;
            try
            {
                // Shared with the loggers that may be appending: File.ReadAllBytes would fail on Windows (and make them fail).
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                text = StrictUtf8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
            }
            catch
            {
                continue;
            }
            if (!created)
            {
                Directory.CreateDirectory(folder);
                created = true;
            }
            AtomicFile.Write(Path.Combine(folder, Path.GetFileName(path)), Utf8.GetBytes(redact(text)));
        }
    }
}
