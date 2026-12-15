@testable import EchoCore
import Foundation
import Testing

/// The logs export: which files are staged, that every staged text file is redacted, that the settings summary never
/// names a custom provider, and the issue link's length cap. Temp folders only, never the user's library or
/// `~/Library/Logs`.
struct DiagnosticReportTests {
    private static func makeFolder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("DiagnosticReportTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    private static func write(_ text: String, to folder: URL, _ name: String, modified: Date? = nil) throws {
        let url = folder.appendingPathComponent(name)
        try Data(text.utf8).write(to: url)
        if let modified {
            try FileManager.default.setAttributes([.modificationDate: modified], ofItemAtPath: url.path)
        }
    }

    /// Regular files under `folder`, as paths relative to it.
    private static func stagedFiles(_ folder: URL) -> Set<String> {
        let base = folder.resolvingSymlinksInPath().path + "/"
        var names = Set<String>()
        let items = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: [.isRegularFileKey])
        while let url = items?.nextObject() as? URL {
            guard (try? url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true else { continue }
            names.insert(String(url.resolvingSymlinksInPath().path.dropFirst(base.count)))
        }
        return names
    }

    private static func info(settings: [String] = []) -> DiagnosticReport.SystemInfo {
        DiagnosticReport.SystemInfo(
            appName: "EchoDiar", version: "1.9.0", build: "190", configuration: "Release", osName: "macOS",
            osVersion: "15.6.1", osBuild: "24G90", cpuArch: "arm64", processArch: "arm64", isTranslated: false,
            universalSlice: nil, memoryBytes: 16_000_000_000, freeDiskBytes: 120_000_000_000, uiLanguage: "en",
            locale: "en_US", settings: settings)
    }

    @Test func stagesOnlyLogsRecentEchoDiarCrashReportsAndSystemInfo() throws {
        let root = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: root) }
        let logs = root.appendingPathComponent("Logs")
        let crashes = root.appendingPathComponent("DiagnosticReports")
        let staging = root.appendingPathComponent("Staging")
        try FileManager.default.createDirectory(at: logs, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: crashes, withIntermediateDirectories: true)
        let now = Date(timeIntervalSince1970: 1_797_000_000)
        try Self.write("line\n", to: logs, "app.log")
        try Self.write("older line\n", to: logs, "app.log.1")
        try Self.write("received\n", to: logs, "url.log")
        // Raw exception text: never exported.
        for name in ["crash.log", "crash.log.1", "startup.log"] { try Self.write("raw message\n", to: logs, name) }
        try Self.write("2026-12-14T10:00:00.000+01:00", to: logs, "session.open")
        try Self.write("unrelated", to: logs, "notes.txt")
        for hours in 1...7 {
            try Self.write("{}", to: crashes, "EchoDiar-\(hours)h.ips", modified: now.addingTimeInterval(-3600 * Double(hours)))
        }
        try Self.write("{}", to: crashes, "EchoDiar-40d.ips", modified: now.addingTimeInterval(-40 * 86_400))
        try Self.write("{}", to: crashes, "OtherApp-1h.ips", modified: now.addingTimeInterval(-3600))

        try DiagnosticReport.stage(
            logsDirectory: logs, crashReportsDirectory: crashes, systemInfo: Self.info(), into: staging, now: now,
            redactor: Redactor(home: "/Users/alex", library: "/Users/alex/Library/Application Support/EchoDiar"))

        let expected = Set(["Logs/app.log", "Logs/app.log.1", "Logs/url.log", "system-info.txt"])
            .union((1...5).map { "CrashReports/EchoDiar-\($0)h.ips" })
        #expect(Self.stagedFiles(staging) == expected)
    }

    @Test func stagedFilesAreRedacted() throws {
        let root = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: root) }
        let logs = root.appendingPathComponent("Logs")
        let crashes = root.appendingPathComponent("DiagnosticReports")
        let staging = root.appendingPathComponent("Staging")
        try FileManager.default.createDirectory(at: logs, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: crashes, withIntermediateDirectories: true)
        let now = Date()
        try Self.write(
            "2026-12-14T10:31:02.417+01:00 ERROR [export] could not write /Users/alex/Documents/Weekly sync with Anna.pdf\n",
            to: logs, "app.log")
        let crashKey = "8A1C2B3D-0F4E-4A5B-9C6D-7E8F90A1B2C3"
        let sleepWake = "11112222-3333-4444-5555-666677778888"
        let ips = """
            {"app_name":"EchoDiar","bug_type":"309","os_version":"macOS 15.6.1 (24G90)"}
            {
              "crashReporterKey" : "\(crashKey)",
              "sleepWakeUUID" : "\(sleepWake)",
              "procPath" : "\\/Users\\/alex\\/Documents\\/Weekly sync with Anna.m4a"
            }
            """
        try Self.write(ips, to: crashes, "EchoDiar-2026-12-14-103102.ips", modified: now.addingTimeInterval(-60))

        try DiagnosticReport.stage(
            logsDirectory: logs, crashReportsDirectory: crashes,
            systemInfo: Self.info(settings: ["Imported: /Users/alex/Desktop/Interview.m4a"]), into: staging, now: now,
            redactor: Redactor(home: "/Users/alex", library: "/Users/alex/Library/Application Support/EchoDiar"))

        let staged = Self.stagedFiles(staging)
        #expect(staged.count == 3)
        for name in staged {
            let text = try String(contentsOf: staging.appendingPathComponent(name), encoding: .utf8)
            #expect(!text.contains("alex"), "\(name): \(text)")
            #expect(!text.contains("Weekly sync"), "\(name): \(text)")
            #expect(!text.contains(crashKey) && !text.contains(sleepWake), "\(name): \(text)")
        }
    }

    @Test func settingsSummaryNeverNamesACustomProvider() {
        let custom = ProviderConfig.custom(displayName: "Acme Internal GPT", baseURL: "https://llm.acme-corp.example/v1")
        var settings = AppSettings(providers: [custom])
        settings.defaultASRModelID = "cloud:" + custom.id
        settings.summaryAIProviderID = custom.id
        settings.chatAIProviderID = custom.id

        let text = DiagnosticReport.settingsSummary(settings).joined(separator: "\n")
        #expect(text.contains("custom (openAICompatible)"))
        for secret in [custom.displayName, custom.baseURL, "acme-corp", custom.id] {
            #expect(!text.contains(secret), "\(secret) in \(text)")
        }
    }

    @Test func providerLiteralsNameCustomProvidersMovedPresetsAndHeaders() {
        let custom = ProviderConfig.custom(displayName: "Acme Internal GPT", baseURL: "https://llm.acme-corp.example/v1")
        var azure = ProviderConfig.presets.first { $0.id == "azure" }!
        azure.baseURL = "https://my-resource.openai.azure.com/openai/v1"
        var openAI = ProviderConfig.presets.first { $0.id == "openai" }!
        openAI.extraHeaders = ["OpenAI-Organization": "org-secret123"]
        let settings = AppSettings(providers: [custom, azure, openAI])

        let literals = Set(DiagnosticReport.providerLiterals(settings))
        #expect(literals.isSuperset(of: [
            "Acme Internal GPT", "https://llm.acme-corp.example/v1", "llm.acme-corp.example",
            "https://my-resource.openai.azure.com/openai/v1", "my-resource.openai.azure.com", "org-secret123",
        ]))
        // A preset at its default base URL and its name are public.
        #expect(!literals.contains("https://api.openai.com/v1") && !literals.contains("OpenAI"))
    }

    @Test func issueURLStaysUnder1800Characters() throws {
        let line = "Version: 1.9.0 & Ünïcode 🎙️ #1 a+b=c/d?e\n"
        let summary = String(String(repeating: line, count: 5_000 / line.count + 1).prefix(5_000))
        let url = DiagnosticReport.issueURL(summary: summary)
        let text = url.absoluteString
        #expect(text.count <= 1_800)
        #expect(text.hasPrefix("https://github.com/Coprimal/EchoDiar/issues/new?template=bug_report.yml&environment="))
        let items = try #require(URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems)
        #expect(items.count == 2)
        let environment = try #require(items.first { $0.name == "environment" }?.value)
        #expect(!environment.isEmpty)
        #expect(summary.hasPrefix(environment))
    }
}
