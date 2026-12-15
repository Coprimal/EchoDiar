import Foundation

/// The start of a session that did not end with `AppLog.endSession()`: a crash, a force quit or a power cut.
public struct PreviousSession: Equatable, Sendable {
    /// From `Logs/session.open`; its modification date when the content does not parse.
    public var startedAt: Date
}

/// An error whose text can quote a provider's answer or the user's content (a question, a title, a path):
/// `AppLog.describe(_:)` logs its `logDescription` instead of its `localizedDescription`.
public protocol LogSafeError: Error {
    /// Fixed text for app.log, the same on Windows: no response body, provider name, path or user content.
    var logDescription: String { get }
}

/// The diagnostic log: `Logs/app.log` (rotated past 2 MB to `app.log.1`, `app.log.2`), one line per call:
/// `2026-12-14T10:31:02.417+01:00 ERROR [transcribe] …`. Every message goes through `Redactor.shared`, then is escaped
/// onto one line and capped at 4000 characters, before it is written and before it is forwarded to
/// `NSLog("EchoDiar: …")`. Calls never block and never throw; until
/// `configure(logsDirectory:)` (tests, harness launches, EchoDiarMCP) the log only forwards to NSLog. Debug lines exist
/// only in Debug builds. Errors are logged only through `describe(_:)`.
public enum AppLog {
    public static func debug(_ category: String, _ message: String) {
        #if DEBUG
            AppLogger.shared.log(.debug, category, message)
        #endif
    }

    public static func info(_ category: String, _ message: String) {
        AppLogger.shared.log(.info, category, message)
    }

    public static func warning(_ category: String, _ message: String) {
        AppLogger.shared.log(.warning, category, message)
    }

    public static func error(_ category: String, _ message: String) {
        AppLogger.shared.log(.error, category, message)
    }

    /// An error line written before it returns, after every pending line: for crash paths.
    public static func errorSync(_ category: String, _ message: String) {
        AppLogger.shared.errorSync(category, message)
    }

    /// Waits until every pending line is written.
    public static func flushSync() {
        AppLogger.shared.flushSync()
    }

    /// Starts writing `app.log` in `logsDirectory` (created when missing) and sets the redactor's library root to its
    /// parent folder.
    public static func configure(logsDirectory: URL) {
        AppLogger.shared.configure(logsDirectory: logsDirectory)
    }

    /// Writes `Logs/session.open` and returns the previous session when its marker was still there. `nil` when
    /// unconfigured.
    public static func beginSession() -> PreviousSession? {
        AppLogger.shared.beginSession()
    }

    /// Removes `Logs/session.open`: the session ended cleanly.
    public static func endSession() {
        AppLogger.shared.endSession()
    }

    /// The only way to log an error. A file-system error (`NSCocoaErrorDomain` file codes 0...1023 or
    /// `NSPOSIXErrorDomain`), found on the error itself or down its `NSUnderlyingError` chain, gives only that error's
    /// `<domain> <code>` (its text quotes file names); a `LogSafeError` gives `<type>: <redacted logDescription>`; any
    /// other gives `<type>: <redacted localizedDescription>`; both at most 300 characters.
    public static func describe(_ error: Error) -> String {
        AppLogger.shared.describe(error)
    }
}

/// The logger behind `AppLog`; tests make their own in temp folders. Mutable state is touched only on `queue`.
final class AppLogger: @unchecked Sendable {
    enum Level: String {
        case debug = "DEBUG"
        case info = "INFO "
        case warning = "WARN "
        case error = "ERROR"
    }

    static let shared = AppLogger(redactor: .shared)

    static let fileName = "app.log"
    static let markerName = "session.open"
    /// `describe(_:)` cap, type name included.
    static let maxDescription = 300
    /// Message cap in app.log, counted after escaping.
    static let maxMessage = 4000

    let redactor: Redactor
    let maxFileSize: Int
    private let queue = DispatchQueue(label: "dinh.thi.EchoDiar.AppLog")
    private let onQueueKey = DispatchSpecificKey<Bool>()
    private var directory: URL?
    /// Size of `app.log`, read once after `configure`.
    private var fileSize: Int?
    /// Local time with offset and milliseconds; `xxxxx` writes `+00:00` in UTC, never `Z`.
    private let stamp: DateFormatter = {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.calendar = Calendar(identifier: .gregorian)
        formatter.timeZone = .autoupdatingCurrent
        formatter.dateFormat = "yyyy-MM-dd'T'HH:mm:ss.SSSxxxxx"
        return formatter
    }()

    init(redactor: Redactor = Redactor(), maxFileSize: Int = 2 * 1024 * 1024) {
        self.redactor = redactor
        self.maxFileSize = maxFileSize
        queue.setSpecific(key: onQueueKey, value: true)
    }

    func configure(logsDirectory: URL) {
        redactor.setLibrary(logsDirectory.deletingLastPathComponent().path)
        queue.async {
            self.directory = logsDirectory
            self.fileSize = nil
            try? FileManager.default.createDirectory(at: logsDirectory, withIntermediateDirectories: true)
        }
    }

    func log(_ level: Level, _ category: String, _ message: String) {
        let now = Date()
        queue.async { self.emit(level, category, message, at: now) }
    }

    func errorSync(_ category: String, _ message: String) {
        let now = Date()
        onQueue { emit(.error, category, message, at: now) }
    }

    func flushSync() {
        onQueue {}
    }

    func beginSession() -> PreviousSession? {
        onQueue {
            guard let directory else { return nil }
            let marker = directory.appendingPathComponent(Self.markerName)
            let previous = Self.readMarker(marker)
            try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            try? Data(Date().formatted(.iso8601).utf8).write(to: marker, options: .atomic)
            return previous
        }
    }

    func endSession() {
        onQueue {
            guard let directory else { return }
            try? FileManager.default.removeItem(at: directory.appendingPathComponent(Self.markerName))
        }
    }

    func describe(_ error: Error) -> String {
        if let file = Self.fileSystemError(error as NSError) { return "\(file.domain) \(file.code)" }
        let message = (error as? LogSafeError)?.logDescription ?? error.localizedDescription
        let text = "\(String(describing: type(of: error))): \(redactor.redact(message))"
        return text.count > Self.maxDescription ? String(text.prefix(Self.maxDescription - 1)) + "…" : text
    }

    // MARK: - On the queue

    /// Runs `body` on the queue and waits; runs it in place when already there (a crash while writing).
    private func onQueue<T>(_ body: () -> T) -> T {
        DispatchQueue.getSpecific(key: onQueueKey) == true ? body() : queue.sync(execute: body)
    }

    private func emit(_ level: Level, _ category: String, _ message: String, at date: Date) {
        let text = Self.oneLine(redactor.redact(message))
        NSLog("EchoDiar: %@", "\(level.rawValue) [\(category)] \(text)")
        guard directory != nil else { return }
        append("\(stamp.string(from: date)) \(level.rawValue) [\(category)] \(text)\n")
    }

    /// The message on one line, as on Windows (web text and exception messages can't forge or split a line):
    /// U+0000–U+001F and U+007F as `\xNN`, U+0085, U+2028 and U+2029 as `\uNNNN`; then past `maxMessage` Characters
    /// the first `maxMessage` and `… (<count> characters)`.
    private static func oneLine(_ message: String) -> String {
        var escaped = String.UnicodeScalarView()
        for scalar in message.unicodeScalars {
            switch scalar.value {
            case 0x00...0x1F, 0x7F: escaped.append(contentsOf: String(format: "\\x%02X", scalar.value).unicodeScalars)
            case 0x85, 0x2028, 0x2029: escaped.append(contentsOf: String(format: "\\u%04X", scalar.value).unicodeScalars)
            default: escaped.append(scalar)
            }
        }
        let text = String(escaped)
        // A Character is at least one UTF-16 unit: short text needs no count.
        guard text.utf16.count > maxMessage else { return text }
        let count = text.count
        return count > maxMessage ? "\(text.prefix(maxMessage))… (\(count) characters)" : text
    }

    private func append(_ line: String) {
        guard let directory else { return }
        let url = directory.appendingPathComponent(Self.fileName)
        let data = Data(line.utf8)
        var size = fileSize ?? Self.size(of: url)
        if size > 0, size + data.count > maxFileSize {
            rotate(in: directory)
            size = 0
        }
        if let handle = try? FileHandle(forWritingTo: url) {
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
            try? handle.close()
        } else {
            try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            FileManager.default.createFile(atPath: url.path, contents: data)
        }
        fileSize = size + data.count
    }

    /// app.log → app.log.1 → app.log.2; the old app.log.2 is dropped.
    private func rotate(in directory: URL) {
        let manager = FileManager.default
        let file = { (suffix: String) in directory.appendingPathComponent(Self.fileName + suffix) }
        try? manager.removeItem(at: file(".2"))
        try? manager.moveItem(at: file(".1"), to: file(".2"))
        try? manager.moveItem(at: file(""), to: file(".1"))
    }

    private static func size(of url: URL) -> Int {
        let attributes = try? FileManager.default.attributesOfItem(atPath: url.path)
        return (attributes?[.size] as? NSNumber)?.intValue ?? 0
    }

    private static func readMarker(_ url: URL) -> PreviousSession? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        let text = String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
        if let date = try? Date(text, strategy: .iso8601) { return PreviousSession(startedAt: date) }
        let attributes = try? FileManager.default.attributesOfItem(atPath: url.path)
        return PreviousSession(startedAt: attributes?[.modificationDate] as? Date ?? Date())
    }

    /// The error itself or the first error down its `NSUnderlyingError` chain that is a file-system error.
    private static func fileSystemError(_ error: NSError) -> NSError? {
        var current: NSError? = error
        for _ in 0..<8 {
            guard let candidate = current else { return nil }
            if candidate.domain == NSPOSIXErrorDomain { return candidate }
            if candidate.domain == NSCocoaErrorDomain, (0...1023).contains(candidate.code) { return candidate }
            current = (candidate.userInfo[NSUnderlyingErrorKey] as? Error).map { $0 as NSError }
        }
        return nil
    }
}
