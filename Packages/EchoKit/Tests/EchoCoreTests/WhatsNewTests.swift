import EchoCore
import Foundation
import Testing

/// Who sees the "What's new" tour: people who updated, never a fresh install. Settings go through settings.json, as at
/// launch.
struct WhatsNewTests {
    @Test func updatedInstallSeesTheTourOnce() throws {
        try withTemporaryStore { store in
            try Data(#"{"version":1,"onboardingCompleted":true}"#.utf8).write(to: store.fileURL)
            var settings = store.load()
            #expect(WhatsNew.shouldShow(settings))

            // "Run setup again" leaves a pending tour pending.
            try store.save(settings.completingOnboarding())
            settings = store.load()
            #expect(WhatsNew.shouldShow(settings))

            settings.whatsNewSeen = WhatsNew.revision
            try store.save(settings)
            #expect(!WhatsNew.shouldShow(store.load()))
        }
    }

    /// No file (a fresh install), or an older build's file whose setup was never finished: no tour, before and after
    /// the wizard ends.
    @Test(arguments: [nil, #"{"version":1}"#])
    func firstSetupLeavesNothingToSee(json: String?) throws {
        try withTemporaryStore { store in
            if let json { try Data(json.utf8).write(to: store.fileURL) }
            #expect(!WhatsNew.shouldShow(store.load()))

            try store.save(store.load().completingOnboarding())
            let finished = store.load()
            #expect(finished.onboardingCompleted)
            #expect(!WhatsNew.shouldShow(finished))
        }
    }

    private func withTemporaryStore(_ body: (SettingsStore) throws -> Void) throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        try body(SettingsStore(directory: directory))
    }
}
