import Foundation

/// The app-wide "one heavy model at a time" lock, owned by `AppModel` and shared by every module that loads an ML
/// model. A holder loads, uses and unloads its model inside `withExclusiveModel`.
///
/// Policy: the recording transcriber has priority. A waiting recording transcriber (owner `.liveTranscript`) is
/// served before any waiting batch job, and a batch job waits for the gate while the recording transcriber holds it
/// (the whole recording). A holder is never interrupted: a batch job already running finishes first, so a recording
/// transcriber started during it waits for its end. A holder that keeps its model loaded past its job (a chat model
/// kept warm between questions) leaves as soon as another owner waits: `waitForContention()`.
///
/// One exception: the voice embedder of remembered speakers (`VoiceEmbedder`, not the text `Owner.embedder`) runs
/// outside the gate, one call at a time, because as a batch owner it could wait for a whole recording, hours after
/// the user named a speaker.
public actor ModelLoadGate {
    public enum Owner: String, Sendable {
        case liveTranscript, transcriptionJob, llm
        /// A local text embedder building or querying the library index, held per batch.
        case embedder
    }

    private struct Waiter {
        let id: UUID
        let owner: Owner
        let continuation: CheckedContinuation<Void, any Error>
    }

    private var holder: Owner?
    private var waiters: [Waiter] = []
    /// The `waitForContention()` calls waiting for a waiter.
    private var contentionWatchers: [UUID: CheckedContinuation<Void, Never>] = [:]

    public init() {}

    /// Runs `body` once no other owner holds the gate; throws `CancellationError` when cancelled while waiting.
    public func withExclusiveModel<T: Sendable>(
        owner: Owner, _ body: @Sendable () async throws -> T
    ) async throws -> T {
        try await acquire(owner)
        defer { release() }
        try Task.checkCancellation()
        return try await body()
    }

    /// Whether an owner waits for the gate.
    public var isContended: Bool { !waiters.isEmpty }

    /// Returns once an owner waits for the gate (at once when one already does), or when the task is cancelled.
    public func waitForContention() async {
        guard waiters.isEmpty else { return }
        let id = UUID()
        await withTaskCancellationHandler {
            await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
                guard !Task.isCancelled, waiters.isEmpty else { return continuation.resume() }
                contentionWatchers[id] = continuation
            }
        } onCancel: {
            Task { await self.endContentionWatch(id) }
        }
    }

    private func endContentionWatch(_ id: UUID) {
        contentionWatchers.removeValue(forKey: id)?.resume()
    }

    private func acquire(_ owner: Owner) async throws {
        guard holder != nil else {
            holder = owner
            return
        }
        let id = UUID()
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, any Error>) in
                guard !Task.isCancelled else { return continuation.resume(throwing: CancellationError()) }
                let waiter = Waiter(id: id, owner: owner, continuation: continuation)
                if owner == .liveTranscript, let first = waiters.firstIndex(where: { $0.owner != .liveTranscript }) {
                    waiters.insert(waiter, at: first)
                } else {
                    waiters.append(waiter)
                }
                let watchers = contentionWatchers.values
                contentionWatchers = [:]
                for watcher in watchers { watcher.resume() }
            }
        } onCancel: {
            Task { await self.cancelWaiter(id) }
        }
    }

    /// Hands the gate to the next waiter, if any; once no model is left, gives its freed memory back to the system.
    private func release() {
        guard !waiters.isEmpty else {
            holder = nil
            MemoryRelief.trim()
            return
        }
        let next = waiters.removeFirst()
        holder = next.owner
        next.continuation.resume()
    }

    private func cancelWaiter(_ id: UUID) {
        guard let index = waiters.firstIndex(where: { $0.id == id }) else { return }
        waiters.remove(at: index).continuation.resume(throwing: CancellationError())
    }
}
