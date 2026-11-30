import EchoCore
import Foundation
import Synchronization
import Testing

/// Guards the warm-holder contract of `ModelLoadGate` (recording priority, no stalls): an LLM that keeps the gate past
/// its job leaves as soon as another owner waits, a recording transcriber as well as another LLM job, and that owner
/// gets the gate next. `waitForContention()` returns at once when an owner already waits, and when cancelled.
struct ModelLoadGateTests {
    @Test(.timeLimit(.minutes(1)), arguments: [ModelLoadGate.Owner.liveTranscript, .llm])
    func warmHolderLeavesForTheNextWaiter(waiter: ModelLoadGate.Owner) async throws {
        let gate = ModelLoadGate()
        let log = Mutex<[String]>([])
        let (held, holding) = AsyncStream<Void>.makeStream()
        let holder = Task {
            try await gate.withExclusiveModel(owner: .llm) {
                holding.yield()
                // Warm, no job: stays until another owner waits.
                await gate.waitForContention()
                log.withLock { $0.append("holder left") }
            }
        }
        for await _ in held { break }

        try await gate.withExclusiveModel(owner: waiter) {
            log.withLock { $0.append("\(waiter.rawValue) acquired") }
        }
        try await holder.value

        #expect(log.withLock { $0 } == ["holder left", "\(waiter.rawValue) acquired"])
    }

    @Test(.timeLimit(.minutes(1)))
    func waitForContentionReturnsAtOnceWhenAnOwnerAlreadyWaits() async throws {
        let gate = ModelLoadGate()
        let (held, holding) = AsyncStream<Void>.makeStream()
        let holder = Task {
            try await gate.withExclusiveModel(owner: .llm) {
                holding.yield()
                while await !gate.isContended { await Task.yield() }
                await gate.waitForContention()
            }
        }
        for await _ in held { break }

        try await gate.withExclusiveModel(owner: .transcriptionJob) {}
        try await holder.value
    }

    @Test(.timeLimit(.minutes(1)))
    func cancelledWaitForContentionReturns() async throws {
        let gate = ModelLoadGate()
        let watcher = Task { await gate.waitForContention() }
        try await Task.sleep(for: .milliseconds(50))
        watcher.cancel()
        await watcher.value
        #expect(await !gate.isContended)
    }
}
