@testable import EchoCore
import Foundation
import Testing

/// Guards `VoiceStore`, the one writer of the remembered voices: what it keeps, what it deletes and that nobody else
/// can read it. The C# twin (windows/tests/EchoDiar.Tests/Core/VoiceStoreTests.cs) runs the same steps.
final class VoiceStoreTests {
    private let fm = FileManager.default
    private let folder: URL
    private let file: URL
    private let unreadable: URL

    /// A measured embedder; its similarity limit is about 0.79.
    private static let embedder = "pyannote-community-1@df2625ac79a7ac6b65ad868fee6d80f320da4232#2"
    private static let otherEmbedder =
        "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced@0743f301363dec56491a490f6d6cbc9d67f9a3bf#2"

    init() throws {
        folder = fm.temporaryDirectory.appendingPathComponent("voices-\(UUID().uuidString)", isDirectory: true)
        file = folder.appendingPathComponent("voices.json")
        unreadable = folder.appendingPathComponent("voices.unreadable.json")
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
    }

    deinit { try? fm.removeItem(at: folder) }

    private func sample(_ seconds: Double, _ vector: [Float] = [1, 0], embedder: String = embedder) -> VoiceStore.Sample {
        VoiceStore.Sample(embedder: embedder, vector: vector, createdAt: Date(timeIntervalSinceReferenceDate: seconds))
    }

    @discardableResult
    private func remember(_ name: String, _ sample: VoiceStore.Sample, in store: VoiceStore) async throws -> String {
        #expect(try await store.remember(sample, ticket: store.ticket(for: name)))
        return try #require(await store.people.first { $0.name == name }).id
    }

    /// The seconds of each person's samples, by name.
    private func seconds(_ store: VoiceStore) async -> [String: [Double]] {
        Dictionary(uniqueKeysWithValues: await store.people.map { person in
            (person.name, person.samples.map(\.createdAt.timeIntervalSinceReferenceDate))
        })
    }

    @Test func readsTheFormatOfBothApps() async throws {
        // The same text is in the C# test.
        let json = #"""
        {"people":[{"id":"6F9619FF-8B86-4011-B42D-00C04FC964FF","name":"Thị Ánh","samples":[
        {"createdAt":788918400.25,"embedder":"model@1#2","vector":[0.6,-0.8,1e-05]}]}]}
        """#
        let expected = [VoiceStore.Person(
            id: "6F9619FF-8B86-4011-B42D-00C04FC964FF", name: "Thị Ánh",
            samples: [sample(788_918_400.25, [0.6, -0.8, 0.00001], embedder: "model@1#2")])]
        try Data(json.utf8).write(to: file)
        let store = VoiceStore(directory: folder)
        #expect(await store.people == expected)

        // A rewrite keeps every value.
        let id = try await remember("Bob", sample(1), in: store)
        try await store.delete(id)
        #expect(await VoiceStore(directory: folder).people == expected)
    }

    @Test func fileStaysOwnerOnly() async throws {
        #expect(fm.createFile(
            atPath: file.path, contents: Data(#"{"people":[]}"#.utf8), attributes: [.posixPermissions: 0o644]))
        let store = VoiceStore(directory: folder)
        for second in 1...2 {
            try await remember("Anna", sample(Double(second)), in: store)
            #expect(try fm.attributesOfItem(atPath: file.path)[.posixPermissions] as? Int == 0o600)
        }
        #expect(try fm.contentsOfDirectory(atPath: folder.path) == ["voices.json"])
    }

    @Test func deleteAllLeavesNoVoiceprint() async throws {
        let store = VoiceStore(directory: folder)
        try await remember("Anna", sample(1), in: store)
        try Data("{ not json".utf8).write(to: unreadable)
        try Data("cut off".utf8).write(to: folder.appendingPathComponent(".voices.json.0123.tmp"))
        try Data("{}".utf8).write(to: folder.appendingPathComponent("settings.json"))

        try await store.deleteAll()

        #expect(await store.people.isEmpty)
        #expect(await !store.hasUnreadableFile)
        #expect(try fm.contentsOfDirectory(atPath: folder.path) == ["settings.json"])

        // A file that cannot be removed (a directory in its place) fails the call, but keeps no other one.
        try fm.createDirectory(at: file, withIntermediateDirectories: false)
        try Data("{ not json".utf8).write(to: unreadable)
        try Data("cut off".utf8).write(to: folder.appendingPathComponent(".voices.json.0123.tmp"))
        await #expect(throws: POSIXError.self) { try await store.deleteAll() }
        #expect(try Set(fm.contentsOfDirectory(atPath: folder.path)) == ["settings.json", "voices.json"])
    }

    @Test func lateRememberIsDropped() async throws {
        let store = VoiceStore(directory: folder)
        let anna = try await remember("Anna", sample(1), in: store)
        let bob = try await remember("Bob", sample(1), in: store)

        // Deleted under the name it got meanwhile.
        let forAnna = try await store.ticket(for: "Anna")
        let forCarl = try await store.ticket(for: "Carl")
        try await store.rename(anna, to: "Anne")
        try await store.delete(anna)
        #expect(try await !store.remember(sample(2), ticket: forAnna))
        // The voice to move was deleted, though not the name it goes to.
        #expect(try await !store.remember(sample(2), ticket: forCarl, movingFrom: [bob, anna]))
        // Somebody else's delete changes nothing.
        #expect(try await store.remember(sample(2), ticket: forCarl))

        let forBob = try await store.ticket(for: "Bob")
        let forDora = try await store.ticket(for: "Dora")
        try await store.delete(bob)
        #expect(try await !store.remember(sample(2), ticket: forBob))
        try await store.deleteAll()
        #expect(try await !store.remember(sample(2), ticket: forDora))
        #expect(await store.people.isEmpty)

        // Remembered again after the delete.
        try await remember("Bob", sample(3), in: store)

        // Cancelled right before the write.
        let (forEve, late) = (try await store.ticket(for: "Eve"), sample(4))
        let cancelled = Task {
            withUnsafeCurrentTask { $0?.cancel() }
            return try await store.remember(late, ticket: forEve)
        }
        await #expect(throws: CancellationError.self) { try await cancelled.value }
        #expect(await seconds(store) == ["Bob": [3]])
    }

    @Test func lateRememberFollowsARename() async throws {
        let store = VoiceStore(directory: folder)
        let bob = try await remember("Bob", sample(1), in: store)
        let ticket = try await store.ticket(for: "Bob")
        try await store.rename(bob, to: "Robert")
        #expect(await store.peopleAlike(sample(2), ticket: ticket).isEmpty)
        #expect(try await store.remember(sample(2), ticket: ticket))
        #expect(await seconds(store) == ["Robert": [1, 2]])
    }

    @Test func sameNameIsOnePersonWithTheNewestThree() async throws {
        let store = VoiceStore(directory: folder)
        let anna = try await remember("Anna", sample(1, embedder: Self.otherEmbedder), in: store)
        for second in [5.0, 2, 4, 3] {
            #expect(try await store.remember(sample(second), ticket: store.ticket(for: " aNNa\n")))
        }
        #expect(await seconds(store) == ["Anna": [1, 3, 4, 5]])

        try await remember("Bob", sample(6), in: store)
        try await store.rename(anna, to: "ANNA")
        try await store.rename(anna, to: "bob ")
        #expect(await seconds(store) == ["bob": [1, 4, 5, 6]])
        #expect(await store.people.map(\.id) == [anna])
        #expect(await VoiceStore(directory: folder).people == store.people)
    }

    @Test func moveTakesOnlyTheAlikeSamplesOfThatPerson() async throws {
        let store = VoiceStore(directory: folder)
        let wrong = try await remember("Ana", sample(1), in: store)
        try await remember("Ana", sample(2, [0, 1]), in: store)
        try await remember("Ana", sample(3, embedder: Self.otherEmbedder), in: store)
        try await remember("Bob", sample(4), in: store)

        #expect(try await store.remember(sample(5, [0.9, 0.1]), ticket: store.ticket(for: "Anna"), movingFrom: [wrong]))
        #expect(await seconds(store) == ["Ana": [2, 3], "Bob": [4], "Anna": [1, 5]])

        // Nothing left: the person goes. The own name of the person is a plain "Remember".
        let anna = try #require(await store.people.first { $0.name == "Anna" }).id
        #expect(try await store.remember(sample(6), ticket: store.ticket(for: "Bob"), movingFrom: [anna]))
        #expect(await seconds(store) == ["Ana": [2, 3], "Bob": [4, 5, 6]])
        #expect(try await store.remember(sample(7, [0, 1]), ticket: store.ticket(for: "ana"), movingFrom: [wrong]))
        #expect(await seconds(store) == ["Ana": [2, 3, 7], "Bob": [4, 5, 6]])

        // From two people at once.
        let carl = try await remember("Carl", sample(8, [0.9, 0.1]), in: store)
        let bob = try #require(await store.people.first { $0.name == "Bob" }).id
        #expect(try await store.remember(sample(9), ticket: store.ticket(for: "Dora"), movingFrom: [bob, carl]))
        #expect(await seconds(store) == ["Ana": [2, 3, 7], "Dora": [6, 8, 9]])
    }

    @Test func unusableFileIsNeverWrittenOver() async throws {
        // Does not decode: set aside, in place of an older one.
        try Data("older".utf8).write(to: unreadable)
        let bad = Data(#"{"people":[{"id":"1"}]}"#.utf8)
        try bad.write(to: file)
        let store = VoiceStore(directory: folder)
        #expect(await store.hasUnreadableFile)
        try await remember("Anna", sample(1), in: store)
        #expect(try Data(contentsOf: unreadable) == bad)
        #expect(try Set(fm.contentsOfDirectory(atPath: folder.path)) == ["voices.json", "voices.unreadable.json"])

        // Cannot be read (a directory in its place): stays, and saving fails until it can be read.
        let saved = try Data(contentsOf: file)
        try fm.removeItem(at: file)
        try fm.removeItem(at: unreadable)
        try fm.createDirectory(at: file, withIntermediateDirectories: false)
        let blocked = VoiceStore(directory: folder)
        #expect(await blocked.hasUnreadableFile)
        await #expect(throws: VoiceStore.StoreError.blocked) {
            try await blocked.remember(self.sample(2), ticket: blocked.ticket(for: "Bob"))
        }
        #expect(try fm.contentsOfDirectory(atPath: file.path).isEmpty)
        #expect(!fm.fileExists(atPath: unreadable.path))
        try fm.removeItem(at: file)
        try saved.write(to: file)
        try await remember("Bob", sample(2), in: blocked)
        #expect(await seconds(blocked) == ["Anna": [1], "Bob": [2]])
    }

    @Test func defaultLabelsAreRefused() async throws {
        let store = VoiceStore(directory: folder)
        let anna = try await remember("Anna", sample(1), in: store)
        for name in ["", " \n", "me", "Speaker 2", "SPEAKER  12 ", "speaker3"] {
            await #expect(throws: VoiceStore.StoreError.invalidName) { try await store.ticket(for: name) }
            await #expect(throws: VoiceStore.StoreError.invalidName) { try await store.rename(anna, to: name) }
        }
        for name in ["Speaker", "Speaker Two", "Megan"] { _ = try await store.ticket(for: name) }
    }
}
