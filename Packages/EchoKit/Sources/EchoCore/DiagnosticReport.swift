import Foundation

/// The pieces of the logs export and the issue link, shared in shape with the Windows port: the system-info text
/// (also the launch header), the non-sensitive settings summary, the issue link and the staging of the files the
/// export zips. Nothing here reads the system: the app collects `SystemInfo` and passes it in.
public enum DiagnosticReport {
    /// What `system-info.txt` and the launch header show. `settings` is `settingsSummary(_:)`.
    public struct SystemInfo: Equatable, Sendable {
        public var appName: String
        public var version: String
        public var build: String
        /// `Debug` or `Release`.
        public var configuration: String
        public var osName: String
        public var osVersion: String
        public var osBuild: String
        public var cpuArch: String
        public var processArch: String
        /// The process runs under Rosetta.
        public var isTranslated: Bool
        /// The slice of a Universal binary that runs; nil = not Universal.
        public var universalSlice: String?
        public var memoryBytes: UInt64
        /// Free space on the library volume; nil = unknown.
        public var freeDiskBytes: UInt64?
        public var uiLanguage: String
        public var locale: String
        /// `Key: value` lines from `settingsSummary(_:)`.
        public var settings: [String]

        public init(
            appName: String, version: String, build: String, configuration: String, osName: String,
            osVersion: String, osBuild: String, cpuArch: String, processArch: String, isTranslated: Bool,
            universalSlice: String?, memoryBytes: UInt64, freeDiskBytes: UInt64?, uiLanguage: String, locale: String,
            settings: [String]
        ) {
            self.appName = appName
            self.version = version
            self.build = build
            self.configuration = configuration
            self.osName = osName
            self.osVersion = osVersion
            self.osBuild = osBuild
            self.cpuArch = cpuArch
            self.processArch = processArch
            self.isTranslated = isTranslated
            self.universalSlice = universalSlice
            self.memoryBytes = memoryBytes
            self.freeDiskBytes = freeDiskBytes
            self.uiLanguage = uiLanguage
            self.locale = locale
            self.settings = settings
        }
    }

    /// One `Key: value` line per field, then the settings summary lines. Also the launch header.
    public static func systemInfoText(_ info: SystemInfo) -> String {
        (fields(info).map { "\($0.key): \($0.value)" } + info.settings).joined(separator: "\n")
    }

    /// The non-sensitive settings, one `Key: value` line each: transcription provider and model, diarization, the
    /// summary and chat AI providers and models, screen recording, launch at login. Preset providers show their id,
    /// custom ones `custom (<kind>)`; never keys, base URLs, display names, headers, hosts or paths.
    public static func settingsSummary(_ settings: AppSettings) -> [String] {
        let transcription: (provider: String, model: String)
        if let id = settings.defaultASRModelID, id.hasPrefix(cloudPrefix) {
            let providerID = String(id.dropFirst(cloudPrefix.count))
            let model = settings.providers.first { $0.id == providerID }?.transcriptionModel ?? ""
            transcription = (providerLabel(providerID, settings), model.isEmpty ? "default" : model)
        } else {
            transcription = ("on-device", settings.defaultASRModelID ?? "default")
        }
        return [
            "Transcription provider: \(transcription.provider)",
            "Transcription model: \(transcription.model)",
            "Diarization: \(onOff(settings.diarization))",
            "Summary AI provider: \(settings.summaryAIProviderID.map { providerLabel($0, settings) } ?? "automatic")",
            "Summary AI model: \(modelLabel(settings.summaryAIModel))",
            "Chat AI provider: \(settings.chatAIProviderID.map { providerLabel($0, settings) } ?? "automatic")",
            "Chat AI model: \(modelLabel(settings.chatAIModel))",
            "Screen recording: \(onOff(settings.screenRecordingEnabled))",
            "Launch at login: \(onOff(settings.launchAtLogin))",
        ]
    }

    /// The provider values the log must never show, for `Redactor.setProviderLiterals(_:)` after the settings load and
    /// after each change: every custom provider's base URL, host and display name; the base URL and host of every
    /// preset whose base URL differs from the preset's default (Azure resources, LAN servers); every `extraHeaders`
    /// value. API keys are not here: `KeychainStore` registers them where they are read or saved.
    public static func providerLiterals(_ settings: AppSettings) -> [String] {
        var literals: [String] = []
        for config in settings.providers {
            let base = config.baseURL.trimmingCharacters(in: .whitespacesAndNewlines)
            let presetBase = config.preset.flatMap { slug in ProviderConfig.presets.first { $0.id == slug } }?.baseURL
            if config.preset == nil { literals.append(config.displayName) }
            if base != presetBase {
                literals.append(base)
                if let host = URL(string: base)?.host { literals.append(host) }
            }
            literals += config.extraHeaders.values
        }
        return literals
    }

    /// The short text the issue link prefills: version, build, configuration, OS, architectures and the transcription
    /// and AI provider lines of the settings summary (not the models: a custom model name is free text).
    public static func environmentSummary(_ info: SystemInfo) -> String {
        let system = fields(info).filter { environmentFields.contains($0.key) }.map { "\($0.key): \($0.value)" }
        let settings = info.settings.filter { line in environmentSettings.contains { line.hasPrefix($0) } }
        return (system + settings).joined(separator: "\n")
    }

    /// The new-issue link with the bug report form's `environment` field prefilled with `summary`. The whole URL is
    /// at most 1,800 characters: whole characters are dropped from the end of the summary until it fits.
    public static func issueURL(summary: String) -> URL {
        var encoded = ""
        for character in summary {
            let piece = String(character).addingPercentEncoding(withAllowedCharacters: unreserved) ?? ""
            if issuePrefix.count + encoded.count + piece.count > issueURLLimit { break }
            encoded += piece
        }
        return URL(string: issuePrefix + encoded)!
    }

    /// Fills `staging` with what the export zips, every text file redacted: `Logs/` = the `exportedLogs` files of
    /// `logsDirectory` (`redact`), `CrashReports/` = the 5 newest `EchoDiar*.ips` of `crashReportsDirectory` modified
    /// in the 30 days before `now` (`redactCrashReport`), and `system-info.txt`. Nothing else is copied (not the
    /// `session.open` marker, nor Windows' `crash.log`, raw exception text). A missing folder or an unreadable or
    /// non-UTF-8 file is skipped; only creating the staging folders or writing a staged file throws.
    public static func stage(
        logsDirectory: URL, crashReportsDirectory: URL?, systemInfo: SystemInfo, into staging: URL, now: Date,
        redactor: Redactor = .shared
    ) throws {
        let fileManager = FileManager.default
        try fileManager.createDirectory(at: staging, withIntermediateDirectories: true)

        let logs = files(in: logsDirectory).filter { isLogName($0.url.lastPathComponent) }
        try copy(logs.map(\.url), into: staging.appendingPathComponent("Logs"), redact: redactor.redact)

        if let crashReportsDirectory {
            let oldest = now.addingTimeInterval(-crashReportMaxAge)
            let reports = files(in: crashReportsDirectory)
                .filter { file in
                    let name = file.url.lastPathComponent
                    return name.hasPrefix("EchoDiar") && name.hasSuffix(".ips") && file.modified >= oldest
                }
                .sorted { a, b in
                    a.modified != b.modified ? a.modified > b.modified : a.url.lastPathComponent < b.url.lastPathComponent
                }
                .prefix(maxCrashReports)
            try copy(reports.map(\.url), into: staging.appendingPathComponent("CrashReports"),
                     redact: redactor.redactCrashReport)
        }

        let text = redactor.redact(systemInfoText(systemInfo)) + "\n"
        try Data(text.utf8).write(to: staging.appendingPathComponent("system-info.txt"), options: .atomic)
    }

    /// `EchoDiar-logs-<version>-<yyyyMMdd-HHmmss>.zip`, in local time.
    public static func fileName(version: String, now: Date) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = .current
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        return "EchoDiar-logs-\(version)-\(formatter.string(from: now)).zip"
    }

    // MARK: - Private

    /// The longest issue link `issueURL(summary:)` returns.
    private static let issueURLLimit = 1_800
    private static let cloudPrefix = "cloud:"
    private static let issuePrefix =
        "https://github.com/Coprimal/EchoDiar/issues/new?template=bug_report.yml&environment="
    /// RFC 3986 unreserved characters: everything else (`&`, `=`, `+`, `#`, ...) is percent-encoded.
    private static let unreserved = CharacterSet(
        charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
    private static let environmentFields: Set<String> = [
        "Version", "Build", "Configuration", "OS", "OS version", "OS build", "CPU architecture",
        "Process architecture", "Rosetta", "Universal slice",
    ]
    private static let environmentSettings = ["Transcription provider:", "Summary AI provider:", "Chat AI provider:"]
    private static let crashReportMaxAge: TimeInterval = 30 * 86_400
    private static let maxCrashReports = 5

    private static func fields(_ info: SystemInfo) -> [(key: String, value: String)] {
        var fields: [(key: String, value: String)] = [
            ("App", info.appName),
            ("Version", info.version),
            ("Build", info.build),
            ("Configuration", info.configuration),
            ("OS", info.osName),
            ("OS version", info.osVersion),
            ("OS build", info.osBuild),
            ("CPU architecture", info.cpuArch),
            ("Process architecture", info.processArch),
            ("Rosetta", info.isTranslated ? "yes" : "no"),
        ]
        if let slice = info.universalSlice { fields.append(("Universal slice", slice)) }
        fields.append(("Memory", gigabytes(info.memoryBytes)))
        fields.append(("Free disk space", info.freeDiskBytes.map(gigabytes) ?? "unknown"))
        fields.append(("UI language", info.uiLanguage))
        fields.append(("Locale", info.locale))
        return fields
    }

    /// One decimal, 10^9 bytes, `.` as separator whatever the locale (`12.3 GB`).
    private static func gigabytes(_ bytes: UInt64) -> String {
        String(format: "%.1f GB", Double(bytes) / 1_000_000_000)
    }

    private static func onOff(_ value: Bool) -> String { value ? "on" : "off" }

    private static func modelLabel(_ model: String?) -> String {
        guard let model, !model.isEmpty else { return "default" }
        return model
    }

    /// A custom provider (a saved config with no preset) as `custom (<kind>)`; any other id (a preset slug, an
    /// in-app catalog entry) as is. Never a display name or URL. Also the provider of the transcription log lines.
    public static func providerLabel(_ id: String, _ settings: AppSettings) -> String {
        if let config = settings.providers.first(where: { $0.id == id }), config.preset == nil {
            return "custom (\(config.kind.rawValue))"
        }
        return id
    }

    /// The only logs exported, the same list as the Windows port (macOS writes `app.log` only). An allowlist: the zip
    /// goes into public issues, and a log holding raw exception text (`crash.log`, `startup.log`) can quote titles and
    /// file names that the redactor does not recognize.
    private static let exportedLogs = ["app.log", "url.log", "playback.log"]

    /// One of `exportedLogs`, or one followed by `.<digits>` (`app.log.1`).
    private static func isLogName(_ name: String) -> Bool {
        exportedLogs.contains { log in
            if name == log { return true }
            guard name.hasPrefix(log + ".") else { return false }
            let suffix = name.dropFirst(log.count + 1)
            return !suffix.isEmpty && suffix.allSatisfy(\.isASCIIDigit)
        }
    }

    /// The regular files of `folder` with their modification dates; empty when it cannot be read.
    private static func files(in folder: URL) -> [(url: URL, modified: Date)] {
        let keys: [URLResourceKey] = [.isRegularFileKey, .contentModificationDateKey]
        let urls = (try? FileManager.default.contentsOfDirectory(
            at: folder, includingPropertiesForKeys: keys, options: [.skipsHiddenFiles])) ?? []
        return urls.compactMap { url in
            guard let values = try? url.resourceValues(forKeys: Set(keys)), values.isRegularFile == true else {
                return nil
            }
            return (url, values.contentModificationDate ?? .distantPast)
        }
    }

    /// Writes each readable UTF-8 file of `urls`, redacted, under the same name in `folder` (created only when one
    /// is written). Never copies raw bytes.
    private static func copy(_ urls: [URL], into folder: URL, redact: (String) -> String) throws {
        var created = false
        for url in urls {
            guard let data = try? Data(contentsOf: url), let text = String(data: data, encoding: .utf8) else {
                continue
            }
            if !created {
                try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                created = true
            }
            try Data(redact(text).utf8).write(to: folder.appendingPathComponent(url.lastPathComponent),
                                              options: .atomic)
        }
    }
}

private extension Character {
    var isASCIIDigit: Bool { isASCII && isNumber }
}
