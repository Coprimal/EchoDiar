@testable import EchoAI
import EchoCore
import Foundation
import Synchronization
import Testing

/// Guards the summary job: map-reduce sends status lines and streams only the final reduce, the result is saved as a
/// version, a cancelled job saves nothing (also after a stop, and `cancel` waits for it), a stopped job saves what it
/// streamed (stopping one job leaves the others running), and an in-app model is unloaded before the gate is released. Also guards how many earlier chat messages a
/// question sends, the catch-up job (appended to `catchups.json`, never on an in-app model) and the live question
/// (appended to `chat.json` marked `live`), and the chat model kept warm between the questions of one conversation.
struct AIServiceTests {
    /// Answers every request with `reply`, in two pieces, and reports a small context to force map-reduce.
    final class FakeProvider: LLMProvider {
        let reply: String
        let context: Int
        let calls = Mutex(0)
        let received = Mutex<[[LLMMessage]]>([])

        init(reply: String, context: Int) {
            self.reply = reply
            self.context = context
        }

        func stream(messages: [LLMMessage], model: String, maxTokens: Int) -> AsyncThrowingStream<String, Error> {
            calls.withLock { $0 += 1 }
            received.withLock { $0.append(messages) }
            let middle = reply.index(reply.startIndex, offsetBy: reply.count / 2)
            return AsyncThrowingStream { continuation in
                continuation.yield(String(reply[..<middle]))
                continuation.yield(String(reply[middle...]))
                continuation.finish()
            }
        }

        func listModels() async throws -> [String] { ["fake"] }
        func contextWindow(model: String) async -> Int { context }
    }

    /// Sends `piece` (when not empty), then waits until cancelled, as a slow answer does; or until `release()`, then
    /// sends `rest` and finishes.
    final class StallingProvider: LLMProvider {
        let piece: String
        let rest: String
        let context: Int
        let released = Mutex(false)

        init(piece: String, rest: String = "", context: Int = 128_000) {
            self.piece = piece
            self.rest = rest
            self.context = context
        }

        func release() { released.withLock { $0 = true } }

        func stream(messages: [LLMMessage], model: String, maxTokens: Int) -> AsyncThrowingStream<String, Error> {
            let (piece, rest) = (piece, rest)
            return AsyncThrowingStream { [self] continuation in
                let task = Task {
                    if !piece.isEmpty { continuation.yield(piece) }
                    while !Task.isCancelled {
                        if released.withLock({ $0 }) {
                            continuation.yield(rest)
                            continuation.finish()
                            return
                        }
                        try? await Task.sleep(for: .milliseconds(10))
                    }
                    continuation.finish(throwing: CancellationError())
                }
                continuation.onTermination = { _ in task.cancel() }
            }
        }

        func listModels() async throws -> [String] { ["fake"] }
        func contextWindow(model: String) async -> Int { context }
    }

    /// An in-app model whose generation sends one piece, then waits until cancelled and returns normally (as MLX
    /// does), `linger` after the cancellation; its unload takes a moment.
    final class FakeLocalProvider: LocalLLMProvider {
        let unloaded = Mutex(false)
        let linger: Duration

        init(linger: Duration = .zero) {
            self.linger = linger
        }

        struct Generator: LocalLLMGenerator {
            let linger: Duration

            func generate(
                messages: [LLMMessage], maxTokens: Int, onText: @escaping @Sendable (String) -> Void
            ) async throws -> String {
                onText("Partial")
                while !Task.isCancelled { try? await Task.sleep(for: .milliseconds(10)) }
                // Not cut short by the cancellation.
                await Task.detached { [linger] in try? await Task.sleep(for: linger) }.value
                return "Partial answer"
            }
        }

        func withLoadedModel<T: Sendable>(
            model: String, _ body: @Sendable (any LocalLLMGenerator) async throws -> T
        ) async throws -> T {
            do {
                let result = try await body(Generator(linger: linger))
                await unload()
                return result
            } catch {
                await unload()
                throw error
            }
        }

        /// Not cut short by the job's cancellation.
        private func unload() async {
            await Task.detached { try? await Task.sleep(for: .milliseconds(50)) }.value
            unloaded.withLock { $0 = true }
        }

        func listModels() async throws -> [String] { ["local"] }
        func contextWindow(model: String) async -> Int { 128_000 }
    }

    /// An in-app model `AIService` keeps warm between questions: counts its loads and says whether it is loaded.
    final class WarmLocalProvider: LocalLLMProvider {
        let loads = Mutex(0)
        let loaded = Mutex(false)

        var keepsWarm: Bool { true }

        struct Generator: LocalLLMGenerator {
            func generate(
                messages: [LLMMessage], maxTokens: Int, onText: @escaping @Sendable (String) -> Void
            ) async throws -> String {
                onText("Ship on Friday.")
                return "Ship on Friday."
            }
        }

        func withLoadedModel<T: Sendable>(
            model: String, _ body: @Sendable (any LocalLLMGenerator) async throws -> T
        ) async throws -> T {
            loads.withLock { $0 += 1 }
            loaded.withLock { $0 = true }
            defer { loaded.withLock { $0 = false } }
            return try await body(Generator())
        }

        func listModels() async throws -> [String] { ["local"] }
        func contextWindow(model: String) async -> Int { 128_000 }
    }

    private func transcript(turns: Int) -> Transcript {
        Transcript(segments: (0..<turns).map { index in
            Transcript.Segment(
                start: Double(index * 7), end: Double(index * 7 + 6), channel: index.isMultiple(of: 2) ? .mic : .system,
                speaker: index.isMultiple(of: 2) ? Transcript.Speaker.me : Transcript.Speaker.system(1),
                text: "Turn \(index): we went through item \(index) of the roadmap in detail.", language: "en")
        })
    }

    private func makeConversation() throws -> Conversation {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AIServiceTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let conversation = Conversation(
            id: UUID(), title: "Weekly sync", createdAt: Date(timeIntervalSince1970: 1_800_000_000), folder: folder)
        try conversation.write()
        return conversation
    }

    @Test
    func mapReduceStreamsOnlyTheFinalReduceAndSavesIt() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let reply = "Summary: the roadmap was reviewed item by item [00:07]."
        let provider = FakeProvider(reply: reply, context: 1_500)
        let service = AIService(gate: ModelLoadGate())

        var updates: [AIService.Update] = []
        for try await update in service.summarize(
            conversation: conversation, transcript: transcript(turns: 120), provider: provider, providerID: "fake",
            model: "fake", language: "en") {
            updates.append(update)
        }

        let firstText = try #require(updates.firstIndex { if case .text = $0 { true } else { false } })
        let statuses = updates[..<firstText]
        #expect(provider.calls.withLock { $0 } > 2)
        #expect(statuses.count == provider.calls.withLock { $0 })
        #expect(statuses.allSatisfy { if case .status = $0 { true } else { false } })
        #expect(statuses.last == .status("Writing the summary…"))
        #expect(updates[firstText...].allSatisfy { if case .text = $0 { true } else { false } })
        let streamed = updates[firstText...].map { update -> String in
            if case .text(let text) = update { text } else { "" }
        }.joined()
        #expect(streamed == reply)
        #expect(Conversation.readSummary(from: conversation.folder) == reply)
        #expect(try Conversation.read(from: conversation.folder).hasSummary)
        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.provider) == ["fake"])
        #expect(versions.map(\.stopped) == [false])
    }

    @Test
    func customSummaryPromptReplacesTheFinalReduceSystemMessageOnly() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        // Notes this long need intermediate reduces on this context.
        let reply = String(repeating: "Summary: the roadmap was reviewed item by item [00:07]. ", count: 30)
        let provider = FakeProvider(reply: reply, context: 1_500)
        let service = AIService(gate: ModelLoadGate())
        let vocabulary = Vocabulary(["Kubernetes"])
        service.setSpellingTerms(["Kubernetes"])
        let spelling = "\n" + vocabulary.spellingLine
        let custom = "My own prompt"
        let transcript = transcript(turns: 120)
        let general = PromptBuilder.withSpellingLine(PromptBuilder.reduceMessages(
            conversation: conversation, transcript: transcript, notes: [],
            language: OutputLanguage.resolve(setting: "en", transcript: transcript)), vocabulary)[0].content

        var updates: [AIService.Update] = []
        for try await update in service.summarize(
            conversation: conversation, transcript: transcript, provider: provider, providerID: "fake",
            model: "fake", language: "en", template: SummaryTemplate.builtIns[2], systemPrompt: custom) {
            updates.append(update)
        }

        let statuses = updates.compactMap { update -> String? in
            if case .status(let status) = update { status } else { nil }
        }
        let systems = provider.received.withLock { $0 }.map { $0.first { $0.role == .system }?.content ?? "" }
        #expect(statuses.count == systems.count)
        let maps = zip(statuses, systems).filter { $0.0.hasPrefix("Reading part") }.map(\.1)
        let merges = zip(statuses, systems).filter { $0.0.hasPrefix("Merging notes") }.map(\.1)
        #expect(maps.count > 1)
        #expect(maps.allSatisfy { $0.hasSuffix(spelling) })
        // The rounds before the last stay built-in: General, with the spelling line.
        #expect(!merges.isEmpty)
        #expect(merges.allSatisfy { $0 == general })
        #expect(statuses.last == "Writing the summary…")
        #expect(systems.last == custom)
        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.template) == [SummaryTemplate.customPromptID])
    }

    @Test
    func cancelledLocalJobSavesNothingAndUnloadsBeforeReleasingTheGate() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let provider = FakeLocalProvider()
        let gate = ModelLoadGate()
        let service = AIService(gate: gate)

        var updates: [AIService.Update] = []
        for try await update in service.summarize(
            conversation: conversation, transcript: transcript(turns: 3), provider: provider, providerID: "local",
            model: "local", language: "en") {
            updates.append(update)
            if case .text = update { break }
        }
        #expect(updates == [.status(AIService.waitingStatus), .status(AIService.loadingStatus), .text("Partial")])

        // Served once the cancelled job has left the gate.
        try await gate.withExclusiveModel(owner: .transcriptionJob) {
            #expect(provider.unloaded.withLock { $0 })
        }
        #expect(Conversation.readSummary(from: conversation.folder) == nil)
        #expect(try !Conversation.read(from: conversation.folder).hasSummary)
    }

    @Test(.timeLimit(.minutes(1)))
    func chatModelStaysWarmBetweenQuestionsAndLeavesForARecording() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let provider = WarmLocalProvider()
        let gate = ModelLoadGate()
        let service = AIService(gate: gate)
        let ask = { (question: String) async throws -> [AIService.Update] in
            var updates: [AIService.Update] = []
            for try await update in service.ask(
                question: question, conversation: conversation, transcript: self.transcript(turns: 3), summary: nil,
                history: ChatLog.read(from: conversation.folder).messages, historyLimit: 10, provider: provider,
                providerID: "local", model: "local", language: "en") {
                updates.append(update)
            }
            return updates
        }

        let waited = [AIService.Update.status(AIService.waitingStatus), .status(AIService.loadingStatus)]
        #expect(try await ask("What was decided?") == waited + [.text("Ship on Friday.")])
        // The next question of the same conversation goes straight to the loaded model.
        #expect(try await ask("When?") == [.text("Ship on Friday.")])
        #expect(provider.loads.withLock { $0 } == 1)
        #expect(provider.loaded.withLock { $0 })

        // A recording transcriber gets the gate once the warm model is unloaded.
        try await gate.withExclusiveModel(owner: .liveTranscript) {
            #expect(!provider.loaded.withLock { $0 })
        }
        // That holder has ended: the next question loads the model again.
        #expect(try await ask("Who ships?") == waited + [.text("Ship on Friday.")])
        #expect(provider.loads.withLock { $0 } == 2)
        #expect(ChatLog.read(from: conversation.folder).messages.count == 6)

        // A summary job (owner `.llm` too) makes the warm model leave as well, then loads its own.
        for try await _ in service.summarize(
            conversation: conversation, transcript: transcript(turns: 3), provider: provider, providerID: "local",
            model: "local", language: "en") {}
        #expect(provider.loads.withLock { $0 } == 3)
        #expect(!provider.loaded.withLock { $0 })
        #expect(Conversation.readSummary(from: conversation.folder) == "Ship on Friday.")
        service.releaseWarmModel()
    }

    @Test(.timeLimit(.minutes(1)))
    func questionCancelledWhileARecordingHoldsTheGateLoadsNothing() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let provider = WarmLocalProvider()
        let gate = ModelLoadGate()
        let service = AIService(gate: gate)
        let (held, holding) = AsyncStream<Void>.makeStream()
        let (release, releasing) = AsyncStream<Void>.makeStream()
        let recording = Task {
            try await gate.withExclusiveModel(owner: .liveTranscript) {
                holding.yield()
                for await _ in release {}
            }
        }
        for await _ in held { break }

        var updates: [AIService.Update] = []
        for try await update in service.ask(
            question: "What was decided?", conversation: conversation, transcript: transcript(turns: 3), summary: nil,
            history: [], historyLimit: 10, provider: provider, providerID: "local", model: "local", language: "en") {
            updates.append(update)
            // The stream's end cancels the question once its holder waits for the gate.
            while await !gate.isContended { await Task.yield() }
            break
        }
        #expect(updates == [.status(AIService.waitingStatus)])
        // The cancelled holder leaves the queue: nothing gets the gate after the recording.
        while await gate.isContended { await Task.yield() }

        releasing.finish()
        try await recording.value
        // Served once the cancelled holder has left the gate (or never took it).
        try await gate.withExclusiveModel(owner: .transcriptionJob) {
            #expect(provider.loads.withLock { $0 } == 0)
        }
        #expect(provider.loads.withLock { $0 } == 0)
        #expect(await !gate.isContended)
    }

    @Test
    func stoppedQuestionSavesTheStreamedPart() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let service = AIService(gate: ModelLoadGate())

        var streamed = ""
        for try await update in service.ask(
            question: "What was decided?", conversation: conversation, transcript: transcript(turns: 3), summary: nil,
            history: [], historyLimit: 10, provider: StallingProvider(piece: "Ship on Friday "), providerID: "fake",
            model: "fake", language: "en") {
            if case .text(let text) = update {
                streamed += text
                service.stop()
            }
        }

        #expect(streamed == "Ship on Friday ")
        let messages = ChatLog.read(from: conversation.folder).messages
        #expect(messages.map(\.role) == [.user, .assistant])
        #expect(messages.map(\.text) == ["What was decided?", "Ship on Friday"])
        #expect(messages.last?.provider == "fake")
    }

    @Test(arguments: [
        (3, ["History Q3", "History A3"]),
        (0, ["History Q1", "History A1", "History Q2", "History A2", "History Q3", "History A3"]),
    ])
    func questionSendsTheLastHistoryMessagesFromAUserTurn(limit: Int, expected: [String]) async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let provider = FakeProvider(reply: "Friday.", context: 128_000)
        let history = (1...3).flatMap { index in
            [ChatLog.Message(role: .user, text: "History Q\(index)"),
             ChatLog.Message(role: .assistant, text: "History A\(index)")]
        }

        for try await _ in AIService(gate: ModelLoadGate()).ask(
            question: "What was decided?", conversation: conversation, transcript: transcript(turns: 3), summary: nil,
            history: history, historyLimit: limit, provider: provider, providerID: "fake", model: "fake",
            language: "en") {}

        // Between the system message and the new question; the first question carries the meeting context.
        let sent = try #require(provider.received.withLock { $0.last })
        let window = Array(sent.dropFirst().dropLast())
        #expect(sent.last?.content == "Question: What was decided?")
        #expect(window.map(\.role) == expected.indices.map { $0.isMultiple(of: 2) ? .user : .assistant })
        #expect(window.first?.content.hasPrefix("Meeting: ") == true)
        #expect(window.first?.content.hasSuffix("</transcript>\n\nQuestion: \(expected[0])") == true)
        #expect(window.dropFirst().map(\.content) == expected.indices.dropFirst().map {
            ($0.isMultiple(of: 2) ? "Question: " : "") + expected[$0]
        })
    }

    /// On Auto, a chip (`followsTranscript`) answers in the transcript's language, like a summary; a typed question
    /// still answers in the question's language.
    @Test
    func chipOnAutoAnswersInTheTranscriptsLanguage() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let transcript = Transcript(segments: [
            Transcript.Segment(
                start: 0, end: 6, channel: .mic, speaker: Transcript.Speaker.me, text: "我们周五发布，预算是五千。",
                language: "zh"),
        ])
        var systems: [String] = []
        for followsTranscript in [true, false] {
            let provider = FakeProvider(reply: "周五发布。", context: 128_000)
            let answer = AIService(gate: ModelLoadGate()).ask(
                question: "Summarize the key points.", conversation: conversation, transcript: transcript,
                summary: nil, history: [], historyLimit: 0, provider: provider, providerID: "fake", model: "fake",
                language: "auto", followsTranscript: followsTranscript)
            for try await _ in answer {}
            systems.append(try #require(provider.received.withLock { $0.last?.first }).content)
        }

        #expect(systems[0].contains("Chinese, Simplified (简体中文)"))
        #expect(!systems[0].contains("Answer in the language of the question."))
        #expect(systems[1].contains("Answer in the language of the question."))
        #expect(!systems[1].contains("Chinese"))
    }

    @Test
    func libraryQuestionSendsTheNumberedSourcesAndSavesTheReferences() async throws {
        // Not created yet, as the global chat's folder on the first question.
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AIServiceTests-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        let provider = FakeProvider(reply: "Friday [1 00:07].", context: 128_000)
        let date = Date(timeIntervalSince1970: 1_800_000_000)
        let sources = [
            PromptBuilder.LibrarySource(number: 1, title: "Weekly sync", date: date, passages: ["Me [00:07]: Friday."]),
            PromptBuilder.LibrarySource(number: 2, title: "Retro", date: date, passages: ["The launch slipped."]),
        ]
        let references = [
            ChatLog.Reference(number: 1, conversationID: UUID(), title: "Weekly sync"),
            ChatLog.Reference(number: 2, conversationID: UUID(), title: "Retro"),
        ]

        for try await _ in AIService(gate: ModelLoadGate()).askLibrary(
            question: "When is the launch?", sources: sources, references: references,
            history: [ChatLog.Message(role: .user, text: "Hi"), ChatLog.Message(role: .assistant, text: "Hello")],
            historyLimit: 10, provider: provider, providerID: "fake", model: "fake", language: "en",
            folder: folder) {}

        let sent = try #require(provider.received.withLock { $0.last })
        #expect(sent.map(\.role) == [.system, .user, .assistant, .user])
        let user = try #require(sent.last).content
        #expect(user.hasPrefix("<sources>\n<source n=\"1\">\nConversation 1: Weekly sync, "))
        #expect(user.contains("<source n=\"2\">\nConversation 2: Retro, "))
        #expect(user.hasSuffix("Question: When is the launch?"))
        let messages = ChatLog.read(from: folder).messages
        #expect(messages.map(\.role) == [.user, .assistant])
        #expect(messages.map(\.text) == ["When is the launch?", "Friday [1 00:07]."])
        #expect(messages.map(\.references) == [nil, references])
        #expect(messages.last?.provider == "fake")
    }

    @Test
    func libraryCitationsLinkKnownSourcesOnly() throws {
        let id = UUID()
        let references = [ChatLog.Reference(number: 1, conversationID: id, title: "Weekly sync")]
        let text = "Friday [1 01:05], see [1] and [1, 1:02:03]; not [2 00:07] nor [1 00:07](https://x.org) or [ok [1]](https://y.org)."

        let linked = LibraryCitation.linked(text, references: references)

        #expect(linked == "Friday [1 01:05](echodiar-ref:\(id.uuidString):65), see [1](echodiar-ref:\(id.uuidString))"
            + " and [1, 1:02:03](echodiar-ref:\(id.uuidString):3723); not [2 00:07] nor [1 00:07](https://x.org)"
            + " or [ok [1]](https://y.org).")
        #expect(LibraryCitation.linked(linked, references: references) == linked)
        let url = try #require(URL(string: "echodiar-ref:\(id.uuidString):65"))
        #expect(LibraryCitation.parse(url)?.id == id)
        #expect(LibraryCitation.parse(url)?.seconds == 65)
        #expect(LibraryCitation.parse(try #require(URL(string: "echodiar-ref:\(id.uuidString)")))?.seconds == nil)
        #expect(LibraryCitation.parse(try #require(URL(string: "echodiar-ref:\(id.uuidString):90000"))) == nil)
        #expect(LibraryCitation.parse(try #require(URL(string: "echodiar-ref:not-a-uuid"))) == nil)
    }

    @Test
    func stoppedSummarySavesAStoppedVersion() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let service = AIService(gate: ModelLoadGate())

        for try await update in service.summarize(
            conversation: conversation, transcript: transcript(turns: 3), provider: StallingProvider(piece: "## Decisions"),
            providerID: "fake", model: "fake", language: "en") {
            if case .text = update { service.stop() }
        }

        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.text) == ["## Decisions"])
        #expect(versions.map(\.stopped) == [true])
        #expect(Conversation.readSummary(from: conversation.folder) == "## Decisions")
    }

    @Test
    func stoppingOneSummaryLeavesTheOtherRunning() async throws {
        let (first, second) = (try makeConversation(), try makeConversation())
        defer {
            try? FileManager.default.removeItem(at: first.folder)
            try? FileManager.default.removeItem(at: second.folder)
        }
        let service = AIService(gate: ModelLoadGate())
        let slow = StallingProvider(piece: "## Actions", rest: " ship on Friday")
        let (id1, id2) = (UUID(), UUID())
        var job1 = service.summarize(
            conversation: first, transcript: transcript(turns: 3), provider: StallingProvider(piece: "## Decisions"),
            providerID: "fake", model: "fake", language: "en", jobID: id1).makeAsyncIterator()
        var job2 = service.summarize(
            conversation: second, transcript: transcript(turns: 3), provider: slow, providerID: "fake", model: "fake",
            language: "en", jobID: id2).makeAsyncIterator()
        // Both jobs have streamed their first piece and are waiting.
        while let update = try await job1.next() { if case .text = update { break } }
        while let update = try await job2.next() { if case .text = update { break } }

        service.stop(id1)
        while try await job1.next() != nil {}
        slow.release()
        while try await job2.next() != nil {}

        let stopped = Conversation.readSummaryVersions(from: first.folder)
        #expect(stopped.map(\.text) == ["## Decisions"])
        #expect(stopped.map(\.stopped) == [true])
        let completed = Conversation.readSummaryVersions(from: second.folder)
        #expect(completed.map(\.text) == ["## Actions ship on Friday"])
        #expect(completed.map(\.stopped) == [false])
    }

    @Test
    func cancelAfterStopSavesNothingAndWaitsForTheJob() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let service = AIService(gate: ModelLoadGate())
        // Still generating when `cancel` comes, so the stop alone would save its text.
        let provider = FakeLocalProvider(linger: .milliseconds(100))
        let id = UUID()
        var job = service.summarize(
            conversation: conversation, transcript: transcript(turns: 3), provider: provider, providerID: "local",
            model: "local", language: "en", jobID: id).makeAsyncIterator()
        while let update = try await job.next() { if case .text = update { break } }

        service.stop(id)
        await service.cancel(id)

        // Unloaded after the job's body: `cancel` returned once the job had ended.
        #expect(provider.unloaded.withLock { $0 })
        #expect(Conversation.readSummaryVersions(from: conversation.folder).isEmpty)
        #expect(try !Conversation.read(from: conversation.folder).hasSummary)
    }

    @Test
    func stoppedLocalSummarySavesWhatTheModelReturned() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let service = AIService(gate: ModelLoadGate())

        for try await update in service.summarize(
            conversation: conversation, transcript: transcript(turns: 3), provider: FakeLocalProvider(),
            providerID: "local", model: "local", language: "en") {
            if case .text = update { service.stop() }
        }

        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.text) == ["Partial answer"])
        #expect(versions.map(\.stopped) == [true])
    }

    @Test
    func summaryStoppedBeforeItsTextSavesNothing() async throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        let service = AIService(gate: ModelLoadGate())

        var updates: [AIService.Update] = []
        for try await update in service.summarize(
            conversation: conversation, transcript: transcript(turns: 120),
            provider: StallingProvider(piece: "Notes", context: 1_500), providerID: "fake", model: "fake",
            language: "en") {
            updates.append(update)
            service.stop()
        }

        #expect(updates.count == 1)
        guard case .status(let status) = updates.first else { Issue.record("No status first"); return }
        #expect(status.hasPrefix("Reading part 1 of"))
        #expect(Conversation.readSummaryVersions(from: conversation.folder).isEmpty)
        #expect(try !Conversation.read(from: conversation.folder).hasSummary)
    }

    @Test
    func catchUpsAppendACompletedThenAStoppedEntry() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AIServiceTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let service = AIService(gate: ModelLoadGate())
        let messages = [LLMMessage(role: .user, content: "Catch me up.")]
        let provider = FakeProvider(reply: "So far: the roadmap.", context: 128_000)
        let first = CatchUpPlan(
            previous: nil, context: [], transcript: [], omitted: false, fullPass: true, throughLineID: 7,
            throughTime: 42.5)
        let second = CatchUpPlan(
            previous: "So far: the roadmap.", context: [], transcript: [], omitted: false, fullPass: false,
            throughLineID: 12, throughTime: 95)

        for try await _ in service.catchUp(
            plan: first, messages: messages, provider: provider, providerID: "cfg-1", model: "fake", elapsed: 60,
            folder: folder) {}
        for try await update in service.catchUp(
            plan: second, messages: messages, provider: StallingProvider(piece: "## Budget"), providerID: "cfg-2",
            model: "slow", elapsed: 120, folder: folder) {
            if case .text = update { service.stop() }
        }

        #expect(provider.received.withLock { $0 } == [messages])
        let catchUps = try CatchUpLog.load(from: folder).catchUps
        #expect(catchUps.map(\.stopped) == [false, true])
        #expect(catchUps.map(\.text) == ["So far: the roadmap.", "## Budget"])
        #expect(catchUps.map(\.throughLineID) == [7, 12])
        #expect(catchUps.map(\.throughTime) == [42.5, 95])
        #expect(catchUps.map(\.fullPass) == [true, false])
        #expect(catchUps.map(\.provider) == ["cfg-1", "cfg-2"])
        #expect(catchUps.map(\.model) == ["fake", "slow"])
        #expect(catchUps.map(\.elapsed) == [60, 120])
    }

    @Test
    func aFullPassCutToFitIsSavedAsNotFull() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AIServiceTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let service = AIService(gate: ModelLoadGate())
        let provider = FakeProvider(reply: "So far: the roadmap.", context: 128_000)

        for omitted in [true, false] {
            let plan = CatchUpPlan(
                previous: nil, context: [], transcript: [], omitted: omitted, fullPass: true, throughLineID: 7,
                throughTime: 42.5)
            for try await _ in service.catchUp(
                plan: plan, messages: [LLMMessage(role: .user, content: "Catch me up.")], provider: provider,
                providerID: "cfg-1", model: "fake", elapsed: 60, folder: folder) {}
        }

        // A cut full pass does not cover the start, so a live question still sends the catch-ups before it.
        #expect(try CatchUpLog.load(from: folder).catchUps.map(\.fullPass) == [false, true])
    }

    @Test
    func catchUpOnAnInAppModelFailsWithoutWaitingForTheGate() async throws {
        let gate = ModelLoadGate()
        let service = AIService(gate: gate)
        let plan = CatchUpPlan(
            previous: nil, context: [], transcript: [], omitted: false, fullPass: true, throughLineID: 7,
            throughTime: 42)
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AIServiceTests-\(UUID().uuidString)")

        // Held by the live transcriber for the whole recording: a job waiting for it would send its waiting status.
        let (updates, message) = try await gate.withExclusiveModel(owner: .liveTranscript) {
            var updates: [AIService.Update] = []
            do {
                for try await update in service.catchUp(
                    plan: plan, messages: [LLMMessage(role: .user, content: "Catch me up.")],
                    provider: FakeLocalProvider(), providerID: "local", model: "local", elapsed: 60, folder: folder) {
                    updates.append(update)
                    break
                }
                return (updates, nil as String?)
            } catch let error as LLMError {
                return (updates, error.errorDescription)
            }
        }

        #expect(updates.isEmpty)
        #expect(message == "A catch-up needs a provider outside the app.")
    }

    @Test
    func liveQuestionAppendsTheQuestionAndAnswerMarkedLive() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("AIServiceTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let service = AIService(gate: ModelLoadGate())
        let provider = FakeProvider(reply: "The budget is 2 M€ [01:05].", context: 128_000)
        let messages = [LLMMessage(role: .user, content: "Now: [02:00]\nQuestion: What budget?")]

        for try await _ in service.askLive(
            question: "What budget?", messages: messages, provider: provider, providerID: "cfg-1", model: "fake",
            folder: folder) {}

        #expect(provider.received.withLock { $0 } == [messages])
        let saved = ChatLog.read(from: folder).messages
        #expect(saved.map(\.role) == [.user, .assistant])
        #expect(saved.map(\.text) == ["What budget?", "The budget is 2 M€ [01:05]."])
        #expect(saved.map(\.live) == [true, true])
        #expect(saved.map(\.provider) == [nil, "cfg-1"])
        #expect(saved.map(\.model) == [nil, "fake"])
        #expect(saved[0].timestamp != nil)
    }

    @Test
    func summaryLineIsCutAtTheChunkerAllowance() {
        #expect(AIService.summaryLine("Notes\n**Summary:** We agreed on Friday.\n- detail") == "We agreed on Friday.")
        #expect(AIService.summaryLine("**Summary:**\nWe agreed on Friday.\n- detail") == "We agreed on Friday.\n- detail")
        let long = AIService.summaryLine("Summary: " + String(repeating: "é", count: 600))
        #expect(long.utf8.count <= 800 && long.utf8.count >= 798)
    }

    @Test
    func organizeAnswerTakesEveryLabelWithExistingSpellingsNewTagsAndAKnownFolder() {
        let answer = """
            **Title:** Q3 roadmap\u{7} review
            Tags: roadmap; Budget, Hiring
            New tag: Hiring — Interviews and\u{7} open roles
            - Folder: work/clients  /  acme
            """
        let parsed = AIService.parseOrganizeAnswer(
            answer, parts: [.title, .tags, .folder], tagSlots: 5, existingTagNames: ["Roadmap", "budget"],
            folderPaths: ["Work", "Work / Clients / Acme"])
        #expect(parsed == OrganizeAnswer(
            title: "Q3 roadmap review", tags: ["Roadmap", "budget", "Hiring"],
            newTagDescriptions: ["Hiring": "Interviews and open roles"], folderPath: "Work / Clients / Acme"))
    }

    @Test
    func organizeAnswerDropsANewTagWithoutADescription() {
        let parsed = AIService.parseOrganizeAnswer(
            "Title: Weekly sync\nTags: Roadmap; Zoom; Pricing\nNew tag: Pricing —   \nNew tag: Zoom",
            parts: [.title, .tags], tagSlots: 5, existingTagNames: ["Roadmap"], folderPaths: [])
        #expect(parsed == OrganizeAnswer(
            title: "Weekly sync", tags: ["Roadmap"], newTagDescriptions: [:], folderPath: nil))
    }

    /// Issue #12: a local model can copy the answer format's angle brackets and placeholders.
    @Test
    func organizeAnswerDropsPlaceholdersAndAngleBrackets() {
        let new = AIService.parseOrganizeAnswer(
            """
            Tags: <name>; <Hiring>; none
            New tag: <name> — Weekly topics
            New tag: <Hiring> — <Open roles>
            New tag: #<Budget> — Costs
            New tag: none — No tag fits
            """,
            parts: .tags, tagSlots: 5, existingTagNames: [], folderPaths: [])
        let existing = AIService.parseOrganizeAnswer(
            "Tags: Hiring; <Name>", parts: .tags, tagSlots: 5, existingTagNames: ["<name>", "<Hiring>"],
            folderPaths: [])
        let filed = AIService.parseOrganizeAnswer(
            "Title: <Weekly sync>\nFolder: <Work / Clients>", parts: [.title, .folder], tagSlots: 5,
            existingTagNames: [], folderPaths: ["Work / Clients"])
        #expect(new?.tags == ["Hiring", "Budget"])
        #expect(existing?.tags == ["<Hiring>"])
        #expect(new?.newTagDescriptions == ["Hiring": "Open roles", "Budget": "Costs"])
        #expect(existing?.newTagDescriptions == [:])
        #expect(filed?.title == "Weekly sync")
        #expect(filed?.folderPath == "Work / Clients")
    }

    /// Only brackets around a whole value, or left alone by a cut, are the answer format's.
    @Test
    func organizeAnswerKeepsAngleBracketsInsideNamesAndTitles() {
        let inside = AIService.parseOrganizeAnswer(
            "Title: Refactor Result<T>\nNew tag: <List<T> — Uses of <T>>\nNew tag: <Hiring — Open roles>",
            parts: [.title, .tags], tagSlots: 5, existingTagNames: [], folderPaths: [])
        #expect(inside == OrganizeAnswer(
            title: "Refactor Result<T>", tags: ["List<T>", "Hiring"],
            newTagDescriptions: ["List<T>": "Uses of <T>", "Hiring": "Open roles"], folderPath: nil))
        let titles = ["<at most 6 words, no date>\n<Weekly sync>", "Title: #<Weekly sync>"].map {
            AIService.parseOrganizeAnswer($0, parts: .title, tagSlots: 5, existingTagNames: [], folderPaths: [])?.title
        }
        #expect(titles == ["Weekly sync", "Weekly sync"])
    }

    /// Issue #12: a local model copies the list's descriptions and separates names with full-width marks, which a tag
    /// name may contain.
    @Test
    func organizeAnswerSplitsFullWidthMarksAndTakesOnlyExistingTagsWhenAsked() {
        let existing = ["周例会", "研发", "招聘", "招聘，面试", "none", "AI", "Research", "AI Research"]
        let closed = AIService.parseOrganizeAnswer(
            """
            Tags: 周例会 — 每周进度，招聘, 面试; 研发；Unknown; AI, Research; None — no tag fits
            New tag: 预算 — 年度预算
            """,
            parts: .tags, tagSlots: 5, existingTagNames: existing, folderPaths: [], createsTags: false)
        let open = AIService.parseOrganizeAnswer(
            "Tags: 招聘，面试; 研发；周例会", parts: .tags, tagSlots: 5, existingTagNames: existing, folderPaths: [],
            createsTags: true)
        #expect(closed?.tags == ["周例会", "研发", "AI", "Research"])
        #expect(closed?.newTagDescriptions == [:])
        #expect(open?.tags == ["招聘，面试", "研发", "周例会"])
    }

    @Test
    func malformedOrganizeAnswerKeepsOnlyWhatIsUsable() {
        let unlabeled = AIService.parseOrganizeAnswer(
            "**Tiêu đề:** Weekly Sync\n- roadmap; Zoom", parts: [.title, .tags, .folder], tagSlots: 5,
            existingTagNames: ["Roadmap"], folderPaths: ["Work"])
        #expect(unlabeled == OrganizeAnswer(title: "Weekly Sync", tags: [], newTagDescriptions: [:], folderPath: nil))
        let overfull = AIService.parseOrganizeAnswer(
            "Title: Planning\nTags: Roadmap; Budget; Hiring\nFolder: Personal", parts: [.title, .tags, .folder],
            tagSlots: 2, existingTagNames: ["Roadmap", "Budget", "Hiring"], folderPaths: ["Work"])
        #expect(overfull == OrganizeAnswer(
            title: "Planning", tags: ["Roadmap", "Budget"], newTagDescriptions: [:], folderPath: nil))
    }

    @Test(arguments: [
        ("e", "e\u{301}", "\u{301}"),
        ("Dev 👩", "Dev 👩\u{200D}💻", "\u{200D}💻"),
        ("Hel", "Hello", "lo"),
    ])
    func snapshotDeltaKeepsSplitGraphemeClusters(previous: String, snapshot: String, delta: String) {
        #expect(SnapshotDelta.delta(from: previous, to: snapshot) == delta)
        #expect(previous + delta == snapshot)
    }

    @Test
    func snapshotDeltaIgnoresRewrittenSnapshots() {
        #expect(SnapshotDelta.delta(from: "Hello", to: "Help") == nil)
        #expect(SnapshotDelta.delta(from: "Hello", to: "Hello") == nil)
    }
}
