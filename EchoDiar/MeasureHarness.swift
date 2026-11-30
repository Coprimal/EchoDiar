#if DEBUG
import AppKit
import CryptoKit
import EchoAI
import EchoAudio
import EchoTranscribe
import Foundation
import Synchronization

/// What one `--measure` run records for `result.json` (see `AppModel.runMeasureHarness`). Times are seconds after
/// Stop. Phases: `recording` until Stop (the feed with `--incremental on`), `finishing` while the recording
/// transcriber's `finish()` runs (incremental only), then in `finishRecording`'s order: compress first (`compressing`
/// until the pipeline's first event, then one per pipeline step), or transcribe first (`submitting` until the
/// pipeline's first event, one per pipeline step, `compressing` from `finished` until the `compressed` milestone, then
/// `done`). A step seen twice adds up; each phase keeps its max `phys_footprint` (1 s sampler plus a sample at every
/// change) and this process's CPU time from `getrusage` (work done in other processes, such as CoreML's, is not
/// counted).
@MainActor
final class MeasureRun {
    private struct Phase {
        let name: String
        var maxFootprint: UInt64 = 0
        var cpuSeconds: Double = 0
    }

    let out: URL
    /// Every field written to `result.json`, besides those this class computes.
    var fields: [String: Any] = [:]
    private(set) var stop: Date?
    private var phases: [Phase] = [Phase(name: "recording")]
    private var current = 0
    private var cpuMark = MeasureRun.cpuSeconds()
    private var steps: [[String: Any]] = []
    private var step: JobProgress.Step?
    private var stepFraction = 0.0
    private var firstFraction: [String: Any]?
    private var milestones: [[String: Any]] = []
    private var sampler: Task<Void, Never>?
    /// The `failed` or `needsModel` step's detail.
    private(set) var failureDetail: String?
    private(set) var stopToCompressed: Double?
    private(set) var stopToTranscript: Double?
    /// Stop until the recording transcriber's `finish()` returned (incremental only).
    private(set) var stopToPrior: Double?

    init(out: URL) {
        self.out = out
        fields["system"] = ["hwModel": Self.hardwareModel(), "macOS": ProcessInfo.processInfo.operatingSystemVersionString]
        fields["start"] = Self.conditions()
        sampler = Task { [weak self] in
            while !Task.isCancelled {
                self?.sample()
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }

    /// Seconds since Stop; 0 before it.
    private var elapsed: Double { stop.map { Date().timeIntervalSince($0) } ?? 0 }

    /// `transcribesFirst`: `finishRecording` transcribes the CAF before compressing it.
    func markStop(transcribesFirst: Bool) {
        stop = Date()
        enter(transcribesFirst ? "submitting" : "compressing")
    }

    /// Stop with a recording transcriber: `finishing` until `markPriorReady(transcribesFirst:)`.
    func markStopFinishing() {
        stop = Date()
        enter("finishing")
    }

    /// The recording transcriber's `finish()` returned; `transcribesFirst` as in `markStop(transcribesFirst:)`.
    func markPriorReady(transcribesFirst: Bool) {
        stopToPrior = elapsed
        enter(transcribesFirst ? "submitting" : "compressing")
    }

    func progress(_ progress: JobProgress) {
        if progress.step != step {
            step = progress.step
            stepFraction = progress.fraction
            steps.append(["step": progress.step.rawValue, "t": elapsed, "fraction": progress.fraction])
            // Transcribe first: the compression follows the transcription.
            enter(progress.step == .finished && stopToCompressed == nil ? "compressing" : progress.step.rawValue)
            switch progress.step {
            case .finished: stopToTranscript = elapsed
            case .failed, .needsModel: failureDetail = progress.detail ?? progress.step.rawValue
            default: break
            }
        } else if firstFraction == nil, progress.fraction > stepFraction,
                  progress.step == .transcribingMic || progress.step == .transcribingSystem {
            // "Load + first chunk": the engine's first progress report after the model load.
            firstFraction = ["step": progress.step.rawValue, "t": elapsed, "fraction": progress.fraction]
        }
    }

    func milestone(_ milestone: AppModel.FinishMilestone) {
        switch milestone {
        case .compressed(let result):
            stopToCompressed = elapsed
            if stopToTranscript != nil { enter("done") }
            milestones.append([
                "milestone": "compressed", "t": elapsed, "outputFileNames": result.outputFileNames,
                "failure": result.failure.map { String(describing: $0) } ?? NSNull(),
            ])
        case .transcribed(let succeeded):
            milestones.append(["milestone": "transcribed", "t": elapsed, "succeeded": succeeded])
        }
    }

    /// Writes `result.json` (with `error` when non-nil) to `out`.
    func write(error: String?) throws {
        sampler?.cancel()
        sample()
        account()
        var result = fields
        result["end"] = Self.conditions()
        result["stopAt"] = stop.map { ISO8601DateFormatter().string(from: $0) } ?? NSNull()
        result["steps"] = steps
        result["loadAndFirstChunk"] = firstFraction ?? NSNull()
        result["milestones"] = milestones
        result["stopToCompressed"] = stopToCompressed ?? NSNull()
        result["stopToTranscript"] = stopToTranscript ?? NSNull()
        result["phases"] = phases.map {
            ["phase": $0.name, "maxFootprintMB": Self.megabytes($0.maxFootprint), "cpuSeconds": $0.cpuSeconds]
        }
        result["maxFootprintMB"] = Self.megabytes(phases.map(\.maxFootprint).max() ?? 0)
        result["error"] = error ?? NSNull()
        let data = try JSONSerialization.data(withJSONObject: result, options: [.prettyPrinted, .sortedKeys])
        try data.write(to: out.appendingPathComponent("result.json"), options: .atomic)
    }

    private func enter(_ name: String) {
        sample()
        account()
        if let index = phases.firstIndex(where: { $0.name == name }) {
            current = index
        } else {
            phases.append(Phase(name: name))
            current = phases.count - 1
        }
    }

    private func sample() {
        phases[current].maxFootprint = max(phases[current].maxFootprint, Self.physFootprint())
    }

    /// Adds the CPU time since the last change to the current phase.
    private func account() {
        let now = Self.cpuSeconds()
        phases[current].cpuSeconds += now - cpuMark
        cpuMark = now
    }

    // MARK: - System

    nonisolated static func megabytes(_ bytes: UInt64) -> Double { (Double(bytes) / 1_048_576 * 10).rounded() / 10 }

    static func conditions() -> [String: Any] {
        let thermal = switch ProcessInfo.processInfo.thermalState {
        case .nominal: "nominal"
        case .fair: "fair"
        case .serious: "serious"
        case .critical: "critical"
        @unknown default: "unknown"
        }
        return ["thermalState": thermal, "lowPowerMode": ProcessInfo.processInfo.isLowPowerModeEnabled]
    }

    static func hardwareModel() -> String {
        var size = 0
        guard sysctlbyname("hw.model", nil, &size, nil, 0) == 0, size > 0 else { return "unknown" }
        var bytes = [CChar](repeating: 0, count: size)
        guard sysctlbyname("hw.model", &bytes, &size, nil, 0) == 0 else { return "unknown" }
        return bytes.withUnsafeBufferPointer { String(cString: $0.baseAddress!) }
    }

    /// This process's user + system CPU time.
    private static func cpuSeconds() -> Double {
        var usage = rusage()
        getrusage(RUSAGE_SELF, &usage)
        let user = Double(usage.ru_utime.tv_sec) + Double(usage.ru_utime.tv_usec) / 1_000_000
        let system = Double(usage.ru_stime.tv_sec) + Double(usage.ru_stime.tv_usec) / 1_000_000
        return user + system
    }

    /// `phys_footprint` (Activity Monitor's Memory), 0 when `task_info` fails.
    nonisolated static func physFootprint() -> UInt64 {
        var info = task_vm_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<integer_t>.size)
        let status = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count)
            }
        }
        return status == KERN_SUCCESS ? info.phys_footprint : 0
    }

    /// Other running EchoDiar processes (any build): a concurrent job would skew the run.
    static func otherInstances() -> Int {
        NSRunningApplication.runningApplications(withBundleIdentifier: SessionRecovery.appBundleID)
            .filter { $0.processIdentifier != getpid() }.count
    }
}

// MARK: - --measure-chat

/// The largest `phys_footprint` per phase of a `--measure-chat` run, sampled every 100 ms on a background task and at
/// each `enter(_:)` and `sample()` (a question can take a few seconds only).
final class FootprintPeaks: Sendable {
    private struct State {
        var phases: [(name: String, max: UInt64)] = [("start", 0)]
    }

    private let state = Mutex(State())
    private let sampler = Mutex<Task<Void, Never>?>(nil)

    init() {
        sample()
        let task = Task.detached(priority: .high) { [weak self] in
            while !Task.isCancelled {
                self?.sample()
                try? await Task.sleep(for: .milliseconds(100))
            }
        }
        sampler.withLock { $0 = task }
    }

    /// Samples, then counts the next samples for phase `name`.
    func enter(_ name: String) {
        sample()
        state.withLock { $0.phases.append((name, 0)) }
        sample()
    }

    func sample() {
        let footprint = MeasureRun.physFootprint()
        state.withLock { $0.phases[$0.phases.count - 1].max = max($0.phases[$0.phases.count - 1].max, footprint) }
    }

    /// Stops the sampler; `[{phase, maxFootprintMB}]` and the largest of them.
    func finish() -> (phases: [[String: Any]], maxMB: Double) {
        sampler.withLock { $0?.cancel() }
        sample()
        let phases = state.withLock { $0.phases }
        return (phases.map { ["phase": $0.name, "maxFootprintMB": MeasureRun.megabytes($0.max)] },
                MeasureRun.megabytes(phases.map(\.max).max() ?? 0))
    }
}

/// The generator `--measure-chat` hands to `AIService`: the loaded model's, called with a fixed `temperature` (0 =
/// greedy, comparable answers), recording per call when it started, when its first text came, and a hash of the
/// prompt (and whether it has the cached context part, the KV reuse boundary of `PromptBuilder.questionMessages`).
final class TimedGenerator: LocalLLMGenerator {
    struct Call: Sendable {
        var start: ContinuousClock.Instant
        var firstText: ContinuousClock.Instant?
        var promptSHA256: String
        var cachedContext: Bool
        var maxTokens: Int
    }

    private let base: any LocalLLMGenerator
    private let temperature: Float
    private let onFirstText: @Sendable () -> Void
    private let state = Mutex<[Call]>([])

    init(base: any LocalLLMGenerator, temperature: Float, onFirstText: @escaping @Sendable () -> Void) {
        self.base = base
        self.temperature = temperature
        self.onFirstText = onFirstText
    }

    var calls: [Call] { state.withLock { $0 } }

    func generate(
        messages: [LLMMessage], maxTokens: Int, onText: @escaping @Sendable (String) -> Void
    ) async throws -> String {
        let prompt = messages.map { "\($0.role.rawValue)\n\($0.content)" }.joined(separator: "\n\u{1E}\n")
        let hash = SHA256.hash(data: Data(prompt.utf8)).map { String(format: "%02x", $0) }.joined()
        let cached = messages.contains { $0.parts.contains(where: \.cache) }
        let index = state.withLock { calls in
            calls.append(Call(
                start: .now, firstText: nil, promptSHA256: hash, cachedContext: cached, maxTokens: maxTokens))
            return calls.count - 1
        }
        let onFirstText = onFirstText
        return try await base.generate(messages: messages, maxTokens: maxTokens, temperature: temperature) { text in
            let first = self.state.withLock { calls in
                guard calls[index].firstText == nil else { return false }
                calls[index].firstText = .now
                return true
            }
            if first { onFirstText() }
            onText(text)
        }
    }
}

/// A model `--measure-chat` loaded once for all its questions: each `AIService` job's `withLoadedModel` runs on it
/// (no load, no unload), so every question after the first finds the model warm, with `--kv-reuse` on or off.
struct HeldLocalModel: LocalLLMProvider {
    let base: any LocalLLMProvider
    let generator: TimedGenerator

    func withLoadedModel<T: Sendable>(
        model: String, _ body: @Sendable (any LocalLLMGenerator) async throws -> T
    ) async throws -> T {
        try await body(generator)
    }

    func listModels() async throws -> [String] { try await base.listModels() }

    func contextWindow(model: String) async -> Int { await base.contextWindow(model: model) }
}
#endif
