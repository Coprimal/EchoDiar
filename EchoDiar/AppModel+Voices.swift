import EchoAudio
import EchoCore
import EchoTranscribe
import Foundation

/// Remembered voices: `voiceStore` keeps them in `voices.json` beside `settings.json`, and `pipeline` computes them.
/// `rememberedVoices` is read again after every change, so what Settings lists is what the file holds. Names never reach
/// the log.
extension AppModel {
    /// What Settings shows of `VoiceStore`: no voice data.
    struct RememberedVoices: Equatable {
        struct Person: Identifiable, Equatable {
            let id: String
            let name: String
        }

        /// In the order they were remembered.
        var people: [Person] = []
        /// A voices file could not be read; it may hold voices (`VoiceStore.hasUnreadableFile`).
        var hasUnreadableFile = false
    }

    struct VoiceKey: Hashable {
        let conversationID: UUID
        /// The speaker's id in the transcript.
        let speaker: String
    }

    /// A "Remember this voice" that is not done: saved and dropped ones are removed.
    struct VoiceAttempt {
        enum Step {
            case saving
            /// The voice is like that of another remembered person: waits for `answerVoiceQuestion`.
            case soundsLike(PendingVoice)
            /// The whole sentence to show.
            case failed(String)
        }

        /// Tells this attempt from a later one of the same speaker, whose step its result must not overwrite.
        let token: UUID
        let name: String
        var step: Step
        let task: Task<Void, Never>
    }

    /// Reads the voices on the store's actor, off the main thread.
    func loadRememberedVoices() async {
        rememberedVoices = await voiceStore.summary
    }

    // MARK: - Remember

    /// Whether a voice can be remembered under `name`: not blank, nor a default label ("Me", "Speaker 2"), in English,
    /// as the store refuses them (`VoiceStore.StoreError.invalidName`), or in the app's language.
    nonisolated static func canRememberVoice(as name: String) -> Bool {
        func letters(_ text: String) -> String {
            text.lowercased().filter { !$0.isWhitespace && !$0.isWholeNumber }
        }
        let id = name.contains(where: \.isWholeNumber) ? Transcript.Speaker.system(1) : Transcript.Speaker.me
        return !name.allSatisfy(\.isWhitespace)
            && ![Transcript.defaultName(for: id), TranscriptView.defaultName(for: id)]
                .contains { letters($0) == letters(name) }
    }

    /// Saves the voice of `speaker` under `name` in the background, in place of an earlier attempt for them.
    /// `segments`: all of the transcript's, as shown at the click.
    func rememberVoice(
        of speaker: String, in conversation: Conversation, segments: [Transcript.Segment], as name: String
    ) {
        let folder = conversation.folder
        startVoiceAttempt(VoiceKey(conversationID: conversation.id, speaker: speaker), name: name) { [pipeline] in
            // Not passed on as nil: the microphone could then count as the system channel.
            guard let session = try? RecordingSession.read(from: folder) else { return .failed }
            return try await pipeline.rememberVoice(
                folder: folder,
                // As in `submitTranscription`.
                systemFileName: session.audioFileName == AudioCompressor.micFileName
                    ? AudioCompressor.systemFileName : nil,
                speaker: speaker, segments: segments, name: name)
        }
    }

    /// The answer to "Is this the same person?"; the next step can be the same question about somebody else.
    func answerVoiceQuestion(_ key: VoiceKey, samePerson: Bool) {
        guard let attempt = voiceAttempts[key], case .soundsLike(let pending) = attempt.step else { return }
        startVoiceAttempt(key, name: attempt.name) { [pipeline] in
            try await pipeline.rememberVoice(pending, samePerson: samePerson)
        }
    }

    /// Forgets the attempt and cancels it: the speaker got another name, or the user dismissed its failure.
    func dropVoiceAttempt(_ key: VoiceKey) {
        voiceAttempts.removeValue(forKey: key)?.task.cancel()
    }

    /// Drops the attempts of deleted conversations: a voice is not saved after its source is gone.
    func dropVoiceAttempts(notIn conversations: [Conversation]) {
        for key in voiceAttempts.keys where !conversations.contains(where: { $0.id == key.conversationID }) {
            dropVoiceAttempt(key)
        }
    }

    /// `body` runs off the main thread and throws only when cancelled.
    private func startVoiceAttempt(
        _ key: VoiceKey, name: String, _ body: @escaping @Sendable () async throws -> RememberVoiceResult
    ) {
        dropVoiceAttempt(key)
        let token = UUID()
        let task = Task {
            guard let result = try? await body() else { return }
            if case .saved = result { await loadRememberedVoices() }
            guard voiceAttempts[key]?.token == token else { return }
            if let step = Self.step(after: result, name: name) {
                voiceAttempts[key]?.step = step
            } else {
                voiceAttempts[key] = nil
            }
        }
        voiceAttempts[key] = VoiceAttempt(token: token, name: name, step: .saving, task: task)
    }

    /// Nil when there is nothing more to show.
    private static func step(after result: RememberVoiceResult, name: String) -> VoiceAttempt.Step? {
        switch result {
        case .saved, .dropped:
            nil
        case .soundsLike(let pending):
            .soundsLike(pending)
        case .audioMissing:
            .failed(String(localized: "Could not remember the voice of \(name): the audio is missing."))
        case .modelMissing:
            .failed(String(localized: "Could not remember the voice of \(name): the speaker model is not installed."))
        case .tooLittleSpeech:
            .failed(String(localized: "Could not remember the voice of \(name): there is too little clear speech (about a minute is needed)."))
        case .severalVoices:
            .failed(String(localized: "Could not remember the voice of \(name): several people seem to share this speaker."))
        case .failed:
            .failed(String(localized: "Could not remember the voice of \(name): something went wrong."))
        }
    }

    // MARK: - Settings

    /// Another remembered person with the name (trimmed, any case), whose voice a rename of `id` to it joins.
    func rememberedPerson(named name: String, besides id: String) -> RememberedVoices.Person? {
        let name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        return rememberedVoices.people.first {
            $0.id != id && $0.name.caseInsensitiveCompare(name) == .orderedSame
        }
    }

    /// Returns why it failed, nil when done; so do the deletions below.
    func renameRememberedVoice(_ id: String, to name: String) async -> String? {
        await changeVoices("rename a voice") { try await $0.rename(id, to: name) } failure: {
            String(localized: "The voice could not be renamed: \($0)")
        }
    }

    func deleteRememberedVoice(_ id: String) async -> String? {
        let failure = await changeVoices("delete a voice") { try await $0.delete(id) } failure: {
            String(localized: "The voice could not be deleted: \($0)")
        }
        if failure == nil { settleVoiceQuestions { $0 == id } }
        return failure
    }

    func deleteAllRememberedVoices() async -> String? {
        let failure = await changeVoices("delete all voices") { try await $0.deleteAll() } failure: {
            String(localized: "The voices could not be deleted: \($0)")
        }
        if failure == nil { settleVoiceQuestions { _ in true } }
        return failure
    }

    private func changeVoices(
        _ action: String, _ change: @MainActor (VoiceStore) async throws -> Void, failure: (_ reason: String) -> String
    ) async -> String? {
        var message: String?
        do {
            try await change(voiceStore)
        } catch {
            AppLog.error("voices", "could not \(action): \(AppLog.describe(error))")
            message = failure(error.localizedDescription)
        }
        // Also after a failure: a voice that is still in the file stays in the list.
        await loadRememberedVoices()
        return message
    }

    /// Answers the open questions about people just deleted: nobody is left to be the same person. The store drops the
    /// new voice when its own person, or everyone, was deleted.
    private func settleVoiceQuestions(about isDeleted: (_ personID: String) -> Bool) {
        for (key, attempt) in voiceAttempts {
            guard case .soundsLike(let pending) = attempt.step, isDeleted(pending.personID) else { continue }
            answerVoiceQuestion(key, samePerson: false)
        }
    }
}

private extension VoiceStore {
    /// Read in one step, so it never mixes two states of the store.
    var summary: AppModel.RememberedVoices {
        AppModel.RememberedVoices(
            people: people.map { .init(id: $0.id, name: $0.name) }, hasUnreadableFile: hasUnreadableFile)
    }
}
