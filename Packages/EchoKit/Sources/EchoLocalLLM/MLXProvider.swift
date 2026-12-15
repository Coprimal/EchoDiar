import EchoAI
import EchoCore
import Foundation
import MLX
import MLXLLM
import MLXLMCommon
import Synchronization
import Tokenizers

/// A downloaded MLX model run in-process. `withLoadedModel` loads the model from `folder` (a `ModelStore` folder
/// passed in by the app) once for a whole job, then unloads it and empties MLX's buffer cache before it returns.
/// Callers run it inside `ModelLoadGate` (owner `.llm`): MLX memory settings are process-wide.
public struct MLXProvider: LocalLLMProvider {
    /// Catalog entry id, also the only model `listModels` reports.
    public let entryID: String
    public let folder: URL
    /// Reuse the model state after the stable prompt prefix (the transcript context of a question) for the next
    /// questions of the same load (`PrefixCache`); chat questions only (`withLoadedChatModel`).
    public let kvReuse: Bool
    /// Records what each `generate` call did (the DEBUG `--measure-chat` harness only).
    public let stats: MLXStatsRecorder?

    /// Freed GPU buffers MLX keeps for reuse while a job runs (the value mlx-swift-examples' LLMEval uses).
    static let jobCacheLimit = 20 * 1024 * 1024

    public init(entryID: String, folder: URL, kvReuse: Bool = false, stats: MLXStatsRecorder? = nil) {
        self.entryID = entryID
        self.folder = folder
        self.kvReuse = kvReuse
        self.stats = stats
    }

    public func withLoadedModel<T: Sendable>(
        model: String, _ body: @Sendable (any LocalLLMGenerator) async throws -> T
    ) async throws -> T {
        try await withLoaded(reusingPrefix: false, body)
    }

    /// `withLoadedModel` with `kvReuse` applied: the questions of one conversation share their prompt prefix.
    public func withLoadedChatModel<T: Sendable>(
        model: String, _ body: @Sendable (any LocalLLMGenerator) async throws -> T
    ) async throws -> T {
        try await withLoaded(reusingPrefix: kvReuse, body)
    }

    private func withLoaded<T: Sendable>(
        reusingPrefix: Bool, _ body: @Sendable (any LocalLLMGenerator) async throws -> T
    ) async throws -> T {
        let priorCacheLimit = Memory.cacheLimit
        Memory.cacheLimit = Self.jobCacheLimit
        // Runs once `run` has returned, so after the container (weights, KV cache) is released.
        defer { Self.unload(restoring: priorCacheLimit) }
        return try await Self.run(folder: folder, reusingPrefix: reusingPrefix, stats: stats, body)
    }

    /// Loads the model and runs `body` with it; the container (and the prefix snapshot) is released when this returns.
    private static func run<T: Sendable>(
        folder: URL, reusingPrefix: Bool, stats: MLXStatsRecorder?,
        _ body: @Sendable (any LocalLLMGenerator) async throws -> T
    ) async throws -> T {
        // Local folder only: never the Hugging Face hub loader.
        let container = try await LLMModelFactory.shared.loadContainer(from: folder, using: TransformersTokenizerLoader())
        try Task.checkCancellation()
        return try await body(Generator(
            container: container, prefixCache: reusingPrefix ? PrefixCache() : nil, stats: stats))
    }

    public func listModels() async throws -> [String] {
        [entryID]
    }

    /// `AIService` keeps the model loaded between the questions of one conversation, so `kvReuse` pays off.
    public var keepsWarm: Bool { true }

    /// The model's `max_position_embeddings` (top level or `text_config`), capped by RAM: the KV cache of a long
    /// transcript needs room next to the weights (32K tokens on 16 GB Macs and up, 8K below).
    public func contextWindow(model: String) async -> Int {
        let ramCap = ProcessInfo.processInfo.physicalMemory >= 16 << 30 ? 32_768 : 8_192
        let url = folder.appendingPathComponent("config.json")
        guard let data = try? Data(contentsOf: url),
              let config = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return ramCap }
        let textConfig = config["text_config"] as? [String: Any]
        let modelMax = (config["max_position_embeddings"] ?? textConfig?["max_position_embeddings"]) as? Int
        return min(modelMax ?? ramCap, ramCap)
    }

    private struct Generator: LocalLLMGenerator {
        let container: ModelContainer
        /// The state after the stable prompt prefix, shared by the questions of this load; nil = no reuse.
        let prefixCache: PrefixCache?
        let stats: MLXStatsRecorder?

        func generate(
            messages: [LLMMessage], maxTokens: Int, onText: @escaping @Sendable (String) -> Void
        ) async throws -> String {
            try await generate(messages: messages, maxTokens: maxTokens, temperature: nil, onText: onText)
        }

        /// Streams the answer through `onText` and returns once generation has stopped.
        func generate(
            messages: [LLMMessage], maxTokens: Int, temperature: Float?, onText: @escaping @Sendable (String) -> Void
        ) async throws -> String {
            var parameters = GenerateParameters(maxTokens: maxTokens)
            if let temperature { parameters.temperature = temperature }
            return try await container.perform { [parameters] context in
                let lmInput = try await context.processor.prepare(input: MLXProvider.userInput(messages))
                // Fed after the reused prefix: the cache then holds the model state before `start`.
                let reused = try await prefixCache?.restore(
                    prompt: lmInput, messages: messages, context: context, parameters: parameters)
                let start = reused?.start ?? 0
                // The prompt prefill inside `TokenIterator` cannot be cancelled: skip it once Cancel has come.
                try Task.checkCancellation()
                let iterator = try TokenIterator(
                    input: start == 0 ? lmInput : LMInput(tokens: lmInput.text.tokens[start...]), model: context.model,
                    cache: reused?.cache, parameters: parameters)
                let (stream, task) = generateTask(
                    promptTokenCount: lmInput.text.tokens.size, modelConfiguration: context.configuration,
                    tokenizer: context.tokenizer, iterator: iterator)
                // Ends early when this task is cancelled, which cancels `task`; awaiting it makes sure the model is
                // no longer in use before the container is released.
                var text = ""
                for await generation in stream {
                    if let chunk = generation.chunk {
                        text += chunk
                        onText(chunk)
                    }
                    if let info = generation.info, let stats {
                        stats.record(MLXCallStats(
                            promptTokens: lmInput.text.tokens.size, reusedTokens: start,
                            generatedTokens: info.generationTokenCount, generationSeconds: info.generateTime,
                            snapshotBytes: reused?.built?.bytes, snapshotSeconds: reused?.built?.seconds))
                    }
                }
                await task.value
                return text
            }
        }
    }

    #if DEBUG
    /// The text of the first `count` tokens of `text` with this model's tokenizer (DEBUG `--measure-chat`).
    public func leadingTokens(of text: String, count: Int) async throws -> String {
        let tokenizer = try await TransformersTokenizerLoader().load(from: folder)
        let tokens = tokenizer.encode(text: text, addSpecialTokens: false)
        return tokenizer.decode(tokenIds: Array(tokens.prefix(count)), skipSpecialTokens: true)
    }
    #endif

    /// The chat input for `messages`; `enable_thinking` turns off Qwen-style reasoning (other templates ignore it).
    static func userInput(_ messages: [LLMMessage]) -> UserInput {
        UserInput(chat: messages.map(chatMessage), additionalContext: ["enable_thinking": false])
    }

    private static func chatMessage(_ message: LLMMessage) -> Chat.Message {
        switch message.role {
        case .system: .system(message.content)
        case .user: .user(message.content)
        case .assistant: .assistant(message.content)
        }
    }

    /// Returns the freed buffers to the system and puts back the cache limit another MLX user may have set.
    static func unload(restoring priorCacheLimit: Int) {
        Memory.clearCache()
        Memory.cacheLimit = priorCacheLimit
    }
}

/// The model state after the stable prompt prefix of a question, reused by the next questions of the same load. The
/// prefix ends at the last prefill step (`GenerateParameters.prefillStepSize` tokens) within the first message part
/// marked `cache` (the transcript context of `PromptBuilder.questionMessages`): the prompt is then fed in the same
/// chunks as without reuse, and the greedy answer is the same (cut at the part's end, chunks differ and it was not).
/// Hybrid models (`MambaCache` layers) cannot trim a cache, so a snapshot is reused whole, and only when the new
/// prompt starts with all of its tokens (`PromptPrefix`); else it is rebuilt from the new prompt. Each question runs
/// on a copy (`KVCache.copy()`), so the snapshot itself never changes. Only used inside `ModelContainer.perform`,
/// which runs one call at a time.
final class PrefixCache: @unchecked Sendable {
    private var tokens: [Int] = []
    private var cache: [any KVCache] = []
    /// The model has a cache layer whose copy is not known to be safe: no reuse for this load.
    private var unsupported = false
    /// The snapshot's size per prefix length, measured once per load (`snapshotSize`).
    private var size: (fixed: Int, perToken: Int)?
    /// The "too big" line was logged for this load.
    private var loggedOverBudget = false

    /// The largest snapshot kept: 10 % of the Mac's RAM, at most 1.5 GB. A question needs about twice the snapshot
    /// (the snapshot plus its working copy, which grows from it), so a longer prefix is not reused: the question is
    /// then answered as without reuse.
    static let snapshotBudget = min(Int(clamping: ProcessInfo.processInfo.physicalMemory / 10), 1536 << 20)

    /// The most tokens the chat template may add after the cached part when it is rendered alone (the turn's end and
    /// the answer's header); more means the prefix renders differently inside the prompt.
    static let maxTemplateTail = 32

    /// Where `prompt` (the tokens of `messages`) starts to be fed and a cache holding the model state before it; nil
    /// = no reuse (no cached part, a prefix that does not start the prompt, cache layers that cannot be copied, or a
    /// snapshot over `snapshotBudget`).
    func restore(
        prompt: LMInput, messages: [LLMMessage], context: ModelContext, parameters: GenerateParameters
    ) async throws -> (start: Int, cache: [any KVCache], built: (bytes: Int, seconds: Double)?)? {
        guard !unsupported, let prefix = Self.stablePrefix(messages) else { return nil }
        let promptTokens = prompt.text.tokens.asArray(Int.self)
        var start = PromptPrefix.reusableLength(snapshot: tokens, prompt: promptTokens)
        if start > 0 {
            AppLog.debug("ai", "KV reuse: \(start) of \(promptTokens.count) prompt tokens reused")
            return (start, cache.map { $0.copy() }, nil)
        }
        // Dropped before a new one is built: never two snapshots at once.
        (tokens, cache) = ([], [])
        let rendered = try await context.processor.prepare(input: MLXProvider.userInput(prefix)).text.tokens
            .asArray(Int.self)
        let common = zip(rendered, promptTokens).prefix { $0 == $1 }.count
        // Cut at a prefill step: the prompt is then fed in the same chunks as without reuse, so the answer is the same.
        let boundary = common / parameters.prefillStepSize * parameters.prefillStepSize
        let snapshot = Array(promptTokens[..<boundary])
        guard rendered.count - common <= Self.maxTemplateTail,
              PromptPrefix.reusableLength(snapshot: snapshot, prompt: promptTokens) > 0 else {
            AppLog.debug(
                "ai", "KV reuse: no reusable prefix (\(rendered.count) tokens rendered, \(common) start the prompt)")
            return nil
        }
        let fresh = context.model.newCache(parameters: parameters)
        guard fresh.allSatisfy(Self.copyable) else {
            unsupported = true
            let types = Set(fresh.map { String(describing: type(of: $0)) }).sorted().joined(separator: ", ")
            AppLog.debug("ai", "KV reuse: cache layers (\(types)) cannot be copied, no reuse for this model")
            return nil
        }
        let size = try size ?? Self.snapshotSize(prompt: prompt, context: context, parameters: parameters)
        self.size = size
        let estimate = size.fixed + size.perToken * boundary
        guard estimate <= Self.snapshotBudget else {
            if !loggedOverBudget {
                loggedOverBudget = true
                AppLog.debug(
                    "ai",
                    "KV reuse: a prefix of \(boundary) tokens needs about \(estimate) bytes"
                        + " (budget \(Self.snapshotBudget)), no reuse")
            }
            return nil
        }
        let clock = ContinuousClock()
        let prefillStart = clock.now
        try Self.prefill(
            prompt.text.tokens[..<boundary], model: context.model, cache: fresh, step: parameters.prefillStepSize)
        let seconds = (clock.now - prefillStart) / .seconds(1)
        let bytes = Self.bytes(fresh)
        (tokens, cache) = (snapshot, fresh)
        start = PromptPrefix.reusableLength(snapshot: tokens, prompt: promptTokens)
        AppLog.debug(
            "ai",
            "KV reuse: prefix of \(start) of \(promptTokens.count) prompt tokens saved (\(bytes) bytes,"
                + " \(estimate) estimated, \(String(format: "%.2f", seconds)) s)")
        return (start, cache.map { $0.copy() }, (bytes, seconds))
    }

    /// The messages up to the end of the first part marked `cache`, that part's message cut after it; nil when no part
    /// is marked.
    static func stablePrefix(_ messages: [LLMMessage]) -> [LLMMessage]? {
        guard let index = messages.firstIndex(where: { $0.parts.contains(where: \.cache) }),
              let part = messages[index].parts.firstIndex(where: \.cache) else { return nil }
        var last = messages[index]
        last.parts = Array(last.parts[...part])
        return Array(messages[..<index]) + [last]
    }

    /// Cache types whose `copy()` is a full, independent copy (checked against mlx-swift-lm 3.31.4): the layers of
    /// plain and hybrid (Qwen 3.5) models. `BaseKVCache.copy()` traps, so an unknown type is never copied.
    private static func copyable(_ cache: any KVCache) -> Bool {
        let type = ObjectIdentifier(Swift.type(of: cache))
        return type == ObjectIdentifier(KVCacheSimple.self) || type == ObjectIdentifier(MambaCache.self)
            || type == ObjectIdentifier(ArraysCache.self)
    }

    /// What a snapshot keeps in memory: every array of its layers' state.
    private static func bytes(_ cache: [any KVCache]) -> Int {
        cache.flatMap(\.state).reduce(0) { $0 + $1.nbytes }
    }

    /// The bytes of a snapshot of n tokens are `fixed + perToken * n`, measured on a throwaway cache fed the prompt's
    /// first token: a `KVCacheSimple` layer keeps exactly `offset` tokens in its state (per token), the state of the
    /// other copyable layers (`MambaCache`, `ArraysCache`) does not grow with the prompt (fixed).
    private static func snapshotSize(
        prompt: LMInput, context: ModelContext, parameters: GenerateParameters
    ) throws -> (fixed: Int, perToken: Int) {
        let probe = context.model.newCache(parameters: parameters)
        try prefill(prompt.text.tokens[..<1], model: context.model, cache: probe, step: parameters.prefillStepSize)
        let simple = ObjectIdentifier(KVCacheSimple.self)
        let perToken = bytes(probe.filter { ObjectIdentifier(type(of: $0)) == simple })
        return (bytes(probe) - perToken, perToken)
    }

    /// Feeds all of `tokens` into `cache`, `step` at a time (the logits are never computed: only the cache is
    /// evaluated); throws `CancellationError` between steps once the task is cancelled.
    private static func prefill(_ tokens: MLXArray, model: any LanguageModel, cache: [any KVCache], step: Int) throws {
        var start = 0
        while start < tokens.size {
            try Task.checkCancellation()
            let end = min(start + step, tokens.size)
            _ = model(LMInput.Text(tokens: tokens[start ..< end])[text: .newAxis], cache: cache, state: nil)
            asyncEval(cache)
            start = end
        }
        eval(cache)
    }
}

/// What one `generate` call did (DEBUG `--measure-chat`).
public struct MLXCallStats: Sendable {
    public var promptTokens: Int
    /// Prompt tokens taken from the prefix snapshot instead of being fed (0 = no reuse).
    public var reusedTokens: Int
    /// Tokens generated, the stop token left out.
    public var generatedTokens: Int
    /// From the first token until generation stopped (`GenerateCompletionInfo.generateTime`).
    public var generationSeconds: Double
    /// The call that built the prefix snapshot: the bytes of its arrays and the time of its prefill.
    public var snapshotBytes: Int?
    public var snapshotSeconds: Double?
}

/// The `MLXCallStats` of every `generate` call of an `MLXProvider`, in call order.
public final class MLXStatsRecorder: Sendable {
    private let calls = Mutex<[MLXCallStats]>([])

    public init() {}

    public var all: [MLXCallStats] { calls.withLock { $0 } }

    func record(_ stats: MLXCallStats) {
        calls.withLock { $0.append(stats) }
    }
}

/// Loads `tokenizer.json` + `tokenizer_config.json` (and `chat_template.jinja`) from the model folder with
/// swift-transformers; no network access.
struct TransformersTokenizerLoader: MLXLMCommon.TokenizerLoader {
    func load(from directory: URL) async throws -> any MLXLMCommon.Tokenizer {
        TokenizerBridge(try await Tokenizers.AutoTokenizer.from(modelFolder: directory))
    }
}

/// swift-transformers' tokenizer seen as an MLXLMCommon one (same mapping as mlx-swift-lm's
/// `#adaptHuggingFaceTokenizer` macro, which would pull in the MLXHuggingFace hub integration).
private struct TokenizerBridge: MLXLMCommon.Tokenizer {
    let upstream: any Tokenizers.Tokenizer

    init(_ upstream: any Tokenizers.Tokenizer) {
        self.upstream = upstream
    }

    func encode(text: String, addSpecialTokens: Bool) -> [Int] {
        upstream.encode(text: text, addSpecialTokens: addSpecialTokens)
    }

    func decode(tokenIds: [Int], skipSpecialTokens: Bool) -> String {
        upstream.decode(tokens: tokenIds, skipSpecialTokens: skipSpecialTokens)
    }

    func convertTokenToId(_ token: String) -> Int? {
        upstream.convertTokenToId(token)
    }

    func convertIdToToken(_ id: Int) -> String? {
        upstream.convertIdToToken(id)
    }

    var bosToken: String? { upstream.bosToken }
    var eosToken: String? { upstream.eosToken }
    var unknownToken: String? { upstream.unknownToken }

    func applyChatTemplate(
        messages: [[String: any Sendable]], tools: [[String: any Sendable]]?, additionalContext: [String: any Sendable]?
    ) throws -> [Int] {
        do {
            return try upstream.applyChatTemplate(messages: messages, tools: tools, additionalContext: additionalContext)
        } catch Tokenizers.TokenizerError.missingChatTemplate {
            throw MLXLMCommon.TokenizerError.missingChatTemplate
        }
    }
}
