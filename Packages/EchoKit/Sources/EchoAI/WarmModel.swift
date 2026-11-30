import EchoCore
import Foundation
import Synchronization

/// An in-app chat model kept loaded between the questions of one conversation (`AIService.ask` with a
/// `LocalLLMProvider` that `keepsWarm`). Its own task holds `ModelLoadGate` (owner `.llm`) with the loaded model and
/// lends the generator to each question in turn; the question runs in its job's task and gives it back when done. When
/// no question holds it, the holder ends (unloads the model and leaves the gate) as soon as another owner waits for the
/// gate, after `idle` without a question, or on `quit()`; a question that comes once it has ended needs a new holder.
final class WarmModel: Sendable {
    /// The conversation, provider and model a holder answers for.
    struct Key: Equatable, Sendable {
        var conversation: UUID
        var providerID: String
        var model: String
    }

    /// `ending` = end once the question holding the generator (or waiting for its first lease) gives it back.
    private enum Phase {
        /// Waiting for the gate or loading the model.
        case starting(ending: Bool)
        /// A question holds the generator.
        case lent(any LocalLLMGenerator, ending: Bool)
        case warm(any LocalLLMGenerator)
        case ended
    }

    private enum Event: Sendable {
        case taken, returned, ended
    }

    /// The first question's lease: the holder may hand it over before or after the question waits for it.
    private enum FirstLease {
        case waiting(CheckedContinuation<any LocalLLMGenerator, any Error>?)
        case ready(Result<any LocalLLMGenerator, any Error>)
        case taken
    }

    let key: Key
    private let phase = Mutex(Phase.starting(ending: false))
    private let first = Mutex(FirstLease.waiting(nil))
    private let task = Mutex<Task<Void, Never>?>(nil)
    private let events: AsyncStream<Event>
    private let send: AsyncStream<Event>.Continuation

    init(key: Key) {
        self.key = key
        (events, send) = AsyncStream.makeStream()
    }

    /// Starts the holder's task: waits for the gate (`acquired` once it has it), loads the model and lends it to the
    /// question that waits in `firstLease()`.
    func start(
        gate: ModelLoadGate, provider: any LocalLLMProvider, model: String, idle: Duration,
        acquired: @escaping @Sendable () -> Void
    ) {
        let task = Task(priority: .utility) { [self] in
            do {
                try await gate.withExclusiveModel(owner: .llm) {
                    acquired()
                    try await provider.withLoadedChatModel(model: model) { generator in
                        let lent = phase.withLock { phase in
                            guard case .starting(let ending) = phase else { return false }
                            phase = .lent(generator, ending: ending)
                            return true
                        }
                        guard lent else { throw CancellationError() }
                        deliver(.success(generator))
                        await serve(gate: gate, idle: idle)
                    }
                }
            } catch {
                phase.withLock { $0 = .ended }
                deliver(.failure(error))
            }
            // A lease nobody took is no longer valid, and an ended holder keeps no model alive.
            first.withLock { first in
                if case .ready(.success) = first { first = .ready(.failure(CancellationError())) }
            }
            send.finish()
        }
        self.task.withLock { $0 = task }
    }

    /// The generator for the question that started the holder; throws when the holder could not load it, and
    /// `CancellationError` when the question is cancelled before (which ends the holder).
    func firstLease() async throws -> any LocalLLMGenerator {
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                let ready = first.withLock { first -> Result<any LocalLLMGenerator, any Error>? in
                    guard case .ready(let result) = first else {
                        first = .waiting(continuation)
                        return nil
                    }
                    first = .taken
                    return result
                }
                if let ready { continuation.resume(with: ready) }
            }
        } onCancel: {
            endIfStarting()
        }
    }

    /// The generator when the holder is warm and no question holds it; nil when it is starting, lent or ended.
    func borrow() -> (any LocalLLMGenerator)? {
        let generator = phase.withLock { phase -> (any LocalLLMGenerator)? in
            guard case .warm(let generator) = phase else { return nil }
            phase = .lent(generator, ending: false)
            return generator
        }
        if generator != nil { send.yield(.taken) }
        return generator
    }

    /// Gives back the generator of `firstLease()` or `borrow()`: the holder is warm again at once (the next question
    /// can borrow it), or ended when it was to end.
    func giveBack() {
        let event = phase.withLock { phase -> Event? in
            guard case .lent(let generator, let ending) = phase else { return nil }
            phase = ending ? .ended : .warm(generator)
            return ending ? .ended : .returned
        }
        if let event { send.yield(event) }
    }

    /// Ends the holder once no question needs it: at once when warm, else once the question holding it (or waiting
    /// for its first lease) gives it back.
    func retire() {
        let ended = phase.withLock { phase -> Bool in
            switch phase {
            case .warm:
                phase = .ended
                return true
            case .lent(let generator, _):
                phase = .lent(generator, ending: true)
            case .starting:
                phase = .starting(ending: true)
            case .ended:
                break
            }
            return false
        }
        if ended { send.yield(.ended) }
    }

    /// Ends the holder (app quit, its conversation deleted): `retire()`, and cancels its wait for the gate or its
    /// load when starting.
    func quit() {
        retire()
        endIfStarting()
    }

    private func endIfStarting() {
        let starting = phase.withLock { phase -> Bool in
            guard case .starting = phase else { return false }
            phase = .ended
            return true
        }
        if starting { task.withLock { $0 }?.cancel() }
    }

    /// Ends a warm holder; nothing while a question holds it (it checks again once the generator is given back).
    private func endIfWarm() {
        let ended = phase.withLock { phase -> Bool in
            guard case .warm = phase else { return false }
            phase = .ended
            return true
        }
        if ended { send.yield(.ended) }
    }

    private func deliver(_ result: Result<any LocalLLMGenerator, any Error>) {
        let waiting = first.withLock { first -> CheckedContinuation<any LocalLLMGenerator, any Error>?? in
            guard case .waiting(let continuation) = first else { return nil }
            first = continuation == nil ? .ready(result) : .taken
            return continuation
        }
        if case .some(.some(let continuation)) = waiting { continuation.resume(with: result) }
    }

    /// Lends the generator until the holder ends; returns once no question holds it, so the model can be unloaded.
    /// Each event only wakes it: the phase (set by `borrow`, `giveBack`, `retire`) says what to do, as events may
    /// come in another order than the phase changes.
    private func serve(gate: ModelLoadGate, idle: Duration) async {
        var watchers: [Task<Void, Never>] = []
        defer { for watcher in watchers { watcher.cancel() } }
        for await _ in events {
            for watcher in watchers { watcher.cancel() }
            watchers = []
            let (warm, ended) = phase.withLock { phase -> (Bool, Bool) in
                switch phase {
                case .warm: (true, false)
                case .ended: (false, true)
                case .starting, .lent: (false, false)
                }
            }
            if ended { return }
            if warm {
                watchers = [
                    Task { [self] in
                        await gate.waitForContention()
                        if !Task.isCancelled { endIfWarm() }
                    },
                    Task { [self] in
                        try? await Task.sleep(for: idle)
                        if !Task.isCancelled { endIfWarm() }
                    },
                ]
            }
        }
    }
}

/// The warm chat model of an `AIService` (at most one is lent at a time) and how long it stays loaded unused.
final class WarmModels: Sendable {
    private let current = Mutex<WarmModel?>(nil)
    private let idle = Mutex<Duration>(.seconds(2 * 60))

    func setIdle(_ idle: Duration) {
        self.idle.withLock { $0 = idle }
    }

    /// Ends the warm holder, if any (app quit).
    func quit() {
        current.withLock { $0 }?.quit()
    }

    /// Ends the holder of `conversation`, if any (the conversation is deleted).
    func quit(conversation: UUID) {
        current.withLock { $0?.key.conversation == conversation ? $0 : nil }?.quit()
    }

    /// The generator for a question about `key`: the warm holder's when it answers for `key` and no other owner waits
    /// for the gate, else a new holder's once it has the gate and the model (`waiting` first, then `loading` once it
    /// has the gate). The caller gives it back to the returned holder.
    func lend(
        _ key: WarmModel.Key, provider: any LocalLLMProvider, gate: ModelLoadGate,
        waiting: @escaping @Sendable () -> Void, loading: @escaping @Sendable () -> Void
    ) async throws -> (holder: WarmModel, generator: any LocalLLMGenerator) {
        if let holder = current.withLock({ $0?.key == key ? $0 : nil }), await !gate.isContended,
           let generator = holder.borrow() {
            return (holder, generator)
        }
        waiting()
        // At most one holder: the one replaced ends once no question needs it (a warm one at once).
        let holder = WarmModel(key: key)
        let replaced = current.withLock { current in
            defer { current = holder }
            return current
        }
        replaced?.retire()
        holder.start(gate: gate, provider: provider, model: key.model, idle: idle.withLock { $0 }, acquired: loading)
        return (holder, try await holder.firstLease())
    }
}
