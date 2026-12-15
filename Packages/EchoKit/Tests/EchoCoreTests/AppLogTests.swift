@testable import EchoCore
import Foundation
import Testing

/// The diagnostic log: the redaction contract shared with the Windows port
/// (`windows/tests/EchoDiar.Tests/Fixtures/log-redaction.json`), the error formatter, rotation, the unconfigured
/// logger and the session marker. Every logger here writes to its own temp folder, never the user's `Logs/`.
struct AppLogTests {
    /// `windows/tests/EchoDiar.Tests/Fixtures/log-redaction.json` in this checkout.
    private static func fixture(_ file: String = #filePath) throws -> [String: Any] {
        // <root>/Packages/EchoKit/Tests/EchoCoreTests/<file>
        var root = URL(fileURLWithPath: file)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        let url = root.appendingPathComponent("windows/tests/EchoDiar.Tests/Fixtures/log-redaction.json")
        try #require(FileManager.default.fileExists(atPath: url.path))
        return try #require(try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any])
    }

    private static func makeFolder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AppLogTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    @Test func redactionMatchesEveryFixtureCase() throws {
        let cases = try #require(try Self.fixture()["cases"] as? [[String: Any]])
        #expect(!cases.isEmpty)
        for item in cases {
            let name = try #require(item["name"] as? String)
            let input = try #require(item["input"] as? String)
            let expected = try #require(item["expected"] as? String)
            let redactor = Redactor(home: item["home"] as? String, library: item["library"] as? String)
            redactor.register(literals: item["literals"] as? [String] ?? [])
            redactor.setProviderLiterals(item["providerLiterals"] as? [String] ?? [])
            let crash = item["crashReport"] as? Bool ?? false
            let run = { (text: String) in crash ? redactor.redactCrashReport(text) : redactor.redact(text) }
            // Byte for byte: String == would accept a canonically equivalent result.
            #expect(Array(run(input).utf8) == Array(expected.utf8), "\(name): \(run(input))")
            #expect(Array(run(expected).utf8) == Array(expected.utf8), "\(name) is not idempotent")
        }
    }

    /// Settings edits call `setProviderLiterals` on every keystroke: only the last set counts, keys stay.
    @Test func providerLiteralsReplaceThePreviousSetAndKeepKeys() {
        let redactor = Redactor(home: nil)
        redactor.register(literals: ["key-0123", "Alex Lab"])
        redactor.setProviderLiterals(["http", "https://", "Alex Lab", "Old Name"])
        redactor.setProviderLiterals(["Lab Server"])
        #expect(
            redactor.redact("Old Name via https://h.example/x: key-0123, Alex Lab, Lab Server")
                == "Old Name via https://h.example/x: <redacted>, <redacted>, <redacted>")
    }

    @Test func describeGivesOnlyDomainAndCodeForFileErrors() {
        let logger = AppLogger(redactor: Redactor(home: "/Users/alex"))
        let write = CocoaError(
            .fileWriteNoPermission, userInfo: [NSFilePathErrorKey: "/Users/alex/Downloads/Weekly sync with Anna.pdf"])
        #expect(logger.describe(write) == "NSCocoaErrorDomain 513")

        let posix = NSError(
            domain: NSPOSIXErrorDomain, code: 2,
            userInfo: [NSLocalizedDescriptionKey: "No such file: /Users/alex/Weekly sync.m4a"])
        let url = URLError(.cannotOpenFile, userInfo: [NSUnderlyingErrorKey: posix])
        #expect(logger.describe(url) == "NSPOSIXErrorDomain 2")
    }

    /// A provider error's text can echo the request (a question, a title): a `LogSafeError` logs its fixed text only.
    @Test func describeUsesTheLogDescriptionOfLogSafeErrors() {
        struct ProviderFailure: LogSafeError, LocalizedError {
            var errorDescription: String? { "HTTP 400: could not answer \"what did Anna say?\"" }
            var logDescription: String { "HTTP 400" }
        }
        let logger = AppLogger(redactor: Redactor(home: "/Users/alex"))
        #expect(logger.describe(ProviderFailure()) == "ProviderFailure: HTTP 400")
    }

    @Test func describeCapsOtherErrorsAt300Characters() {
        let logger = AppLogger(redactor: Redactor(home: "/Users/alex"))
        let long = NSError(
            domain: "EchoTests", code: 1, userInfo: [NSLocalizedDescriptionKey: String(repeating: "word ", count: 400)])
        let text = logger.describe(long)
        #expect(text.hasPrefix("NSError: word word"))
        #expect(text.count <= 300)
    }

    @Test func rotationKeepsThreeFiles() throws {
        let folder = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let logger = AppLogger(redactor: Redactor(home: "/Users/alex"), maxFileSize: 300)
        logger.configure(logsDirectory: folder)
        for index in 0..<60 { logger.log(.info, "test", "line \(index) with some padding text") }
        logger.flushSync()
        let names = try FileManager.default.contentsOfDirectory(atPath: folder.path)
        #expect(names.contains("app.log"))
        #expect(names.contains("app.log.1"))
        #expect(names.contains("app.log.2"))
        #expect(!names.contains("app.log.3"))
    }

    @Test func unconfiguredLoggerWritesNoFile() throws {
        let folder = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let logger = AppLogger(redactor: Redactor(home: "/Users/alex"))
        logger.log(.info, "test", "not written")
        logger.errorSync("test", "not written either")
        #expect(logger.beginSession() == nil)
        logger.endSession()
        logger.flushSync()
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder.path).isEmpty)
    }

    @Test func sessionMarkerReportsAnUncleanExit() throws {
        let folder = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }

        let crashed = AppLogger(redactor: Redactor(home: "/Users/alex"))
        crashed.configure(logsDirectory: folder.appendingPathComponent("crashed"))
        let before = Date()
        #expect(crashed.beginSession() == nil)
        let previous = try #require(crashed.beginSession())
        #expect(abs(previous.startedAt.timeIntervalSince(before)) < 5)

        let clean = AppLogger(redactor: Redactor(home: "/Users/alex"))
        clean.configure(logsDirectory: folder.appendingPathComponent("clean"))
        #expect(clean.beginSession() == nil)
        clean.endSession()
        #expect(clean.beginSession() == nil)
    }
}
