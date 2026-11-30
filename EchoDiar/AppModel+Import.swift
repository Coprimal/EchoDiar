import EchoAudio
import EchoCore
import Foundation
import os
import UniformTypeIdentifiers

/// An audio file being imported (`AppModel.importAudio`): a card above the library's until the library lists its
/// conversation, then that conversation's card takes its place. In memory only, never written to disk.
struct AudioImport: Identifiable {
    enum State: Equatable {
        /// Waiting for the files dropped before it, imported one at a time.
        case queued
        case importing
        /// Imported as the conversation with this id, which the library does not list yet.
        case imported(UUID)
        /// The reason, shown on its card until it is removed.
        case failed(String)
    }

    /// The placeholder's own id (not the conversation's): `Route.conversation` while it is open.
    let id = UUID()
    /// The file name without its extension, as the imported conversation is titled.
    let title: String
    var state = State.queued
    /// Waits for the previous import, then decodes the file; cancelled when the card is removed.
    var task: Task<Void, Never>?

    var isImported: Bool {
        if case .imported = state { true } else { false }
    }

    /// The files File › Import Audio… offers and a drop on the list accepts: mp3, m4a, wav and aiff.
    static let fileTypes: [UTType] = [.mp3, .mpeg4Audio, .wav, .aiff]

    /// Whether the file at `url` is one of `fileTypes` (or a type conforming to one), by its extension.
    static func accepts(_ url: URL) -> Bool {
        guard let type = UTType(filenameExtension: url.pathExtension) else { return false }
        return fileTypes.contains { type.conforms(to: $0) }
    }
}

// MARK: - Audio import

extension AppModel {
    /// File › Import Audio… and a drop on the list: each file gets a placeholder card at once and the first one is
    /// opened in the same update, before any file is read (the detail shows `DetailLoadingPane`). The files are decoded
    /// one at a time off the main thread (`AudioImporter`, at `.utility`, `.background` while recording), with the
    /// recording language as their language marker. Each imported conversation then goes through `finishRecording`
    /// as a stopped recording (compression, then transcription and speakers as the settings say). Local only, so it
    /// works in Offline mode. A failure leaves a failed card with its reason, until it is removed.
    func importAudio(_ urls: [URL]) {
        guard !urls.isEmpty else { return }
        // The Conversations tab, so the new cards show in the sidebar.
        globalChatOpen = false
        var previous = audioImports.last?.task
        var firstID: UUID?
        for url in urls {
            let name = url.deletingPathExtension().lastPathComponent.trimmingCharacters(in: .whitespacesAndNewlines)
            var item = AudioImport(title: name.isEmpty ? url.lastPathComponent : name)
            let id = item.id, after = previous
            // `.background`: awaiting the decode must not raise its priority (`runImport`).
            let task = Task(priority: .background) { await self.runImport(id, url: url, after: after) }
            item.task = task
            previous = task
            audioImports.append(item)
            if firstID == nil { firstID = id }
        }
        if let firstID { open(firstID) }
    }

    /// The import placeholder with `id`, nil for a conversation.
    func audioImport(_ id: UUID) -> AudioImport? {
        audioImports.first { $0.id == id }
    }

    /// The card's Cancel or Remove (and ⌘⌫ on it): a queued or running import is cancelled (the importer deletes its
    /// partial folder), a failed card goes; the list shows if it was open. Not once imported: its conversation is
    /// about to be listed.
    func removeAudioImport(_ id: UUID) {
        guard let index = audioImports.firstIndex(where: { $0.id == id }), !audioImports[index].isImported else { return }
        audioImports[index].task?.cancel()
        audioImports.remove(at: index)
        if route == .conversation(id) { route = .list }
    }

    /// Called as the library emits: an imported placeholder gives way to its listed conversation, which stays open if
    /// the placeholder was, in the same update (no frame without either); Settings and the Calendar page go back to it.
    func adoptImportedConversations() {
        for item in audioImports {
            guard case .imported(let conversationID) = item.state,
                  conversations.contains(where: { $0.id == conversationID }) else { continue }
            if route == .conversation(item.id) {
                #if DEBUG
                DetailTiming.adopt(item.id, as: conversationID)
                #endif
                route = .conversation(conversationID)
            }
            adoptReturnRoutes(from: item.id, to: conversationID)
            audioImports.removeAll { $0.id == item.id }
        }
    }

    /// After `previous` ends, decodes the file at a priority picked now: this task runs at `.background`, so awaiting
    /// the decode never raises it. Skipped when the card was removed meanwhile.
    private func runImport(_ id: UUID, url: URL, after previous: Task<Void, Never>?) async {
        await previous?.value
        guard !Task.isCancelled, let index = audioImports.firstIndex(where: { $0.id == id }) else { return }
        audioImports[index].state = .importing
        let language = recordingLanguage
        let root = await library.root
        let decode = Task(priority: isRecording ? .background : .utility) {
            try await AudioImporter.importFile(url, into: root, language: language)
        }
        do {
            let conversation = try await withTaskCancellationHandler {
                try await decode.value
            } onCancel: {
                decode.cancel()
            }
            guard let index = audioImports.firstIndex(where: { $0.id == id }) else {
                // Removed after the importer's last cancellation check: its folder must not reach the library.
                Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: conversation.folder) }
                return
            }
            audioImports[index].state = .imported(conversation.id)
            // A refresh meanwhile (another import's compression) may already list it.
            adoptImportedConversations()
            // Not awaited: the next file does not wait for this one's transcription.
            Task(priority: .utility) {
                // A folder the library does not list would leave its card waiting forever: it fails instead. The
                // refresh's own list, as the library's emission may not have reached `conversations` yet.
                guard await self.library.refresh().contains(where: { $0.id == conversation.id }) else {
                    self.failUnlistedImport(id)
                    return
                }
                await self.finishRecording(conversation.folder)
            }
        } catch {
            guard !(error is CancellationError), let index = audioImports.firstIndex(where: { $0.id == id }) else {
                return
            }
            Self.importLog.error("Could not import an audio file: \(String(describing: error), privacy: .private)")
            audioImports[index].state = .failed(Self.importFailureMessage(error))
        }
    }

    /// An imported card whose conversation the library did not list: failed, so it can be removed. Not once adopted.
    private func failUnlistedImport(_ id: UUID) {
        guard let index = audioImports.firstIndex(where: { $0.id == id }), audioImports[index].isImported else { return }
        Self.importLog.error("An imported audio file's conversation is not listed")
        audioImports[index].state = .failed(String(localized: "The audio could not be imported."))
    }

    private static let importLog = Logger(subsystem: "dinh.thi.EchoDiar", category: "Import")

    /// `AudioImporterError` has no description of its own: the two a user can act on are told apart; any other error
    /// (a file system one too, whose text may hold paths) shares one.
    private static func importFailureMessage(_ error: any Error) -> String {
        switch error as? AudioImporterError {
        case .unreadable?: String(localized: "This file could not be read as audio.")
        case .empty?: String(localized: "This file contains no audio.")
        default: String(localized: "The audio could not be imported.")
        }
    }
}
