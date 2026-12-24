import EchoCore
import Foundation
import Synchronization

/// Summaries and questions about one conversation (docs/research/llm-providers.md F). Each job streams its answer,
/// saves it in the conversation folder when it completes (a new summary version + `hasSummary`, or two more
/// `chat.json` messages) and saves nothing when cancelled or failed. `stop(_:)` ends a job early (`stop()` every job)
/// and saves the answer streamed until then (a summary marked stopped); nothing when no text was streamed yet.
/// `cancel(_:)` ends a job saving nothing, even after a stop, and waits for it. A
/// job's `jobID` must be unique among the running jobs. A title job names an archived chat and saves nothing. A
/// catch-up appends to the recording's `catchups.json` and never runs on an in-app model. In-app models
/// (`LocalLLMProvider`: Foundation Models, MLX) run the whole job inside `ModelLoadGate` (owner `.llm`), loaded once
/// and unloaded before the gate is released; except the questions of `ask` on a model that `keepsWarm`, which a
/// `WarmModel` keeps loaded (holding the gate) between the questions of one conversation.
public actor AIService {
    public enum Update: Equatable, Sendable {
        /// What a long job is doing ("Reading part 2 of 5…"), before the answer starts.
        case status(String)
        /// The next piece of the answer.
        case text(String)
    }

    static let waitingStatus = "Waiting for live captions or transcription to finish…"
    static let loadingStatus = "Loading the model…"

    /// Where the answers of a job come from: a provider's stream, or an in-app model loaded for the whole job.
    enum Backend: Sendable {
        case remote(any LLMProvider)
        case local(any LocalLLMGenerator)
    }

    /// The text streamed by a job until it was cancelled; empty for a step that streams nothing (map and merge).
    struct Interrupted: Error {
        let text: String
    }

    /// The tasks of the running jobs by job id, and those `stop()` or `stop(_:)` ended.
    final class Jobs: Sendable {
        let running = Mutex<[UUID: Task<Void, Never>]>([:])
        let stopped = Mutex<Set<UUID>>([])
    }

    private let gate: ModelLoadGate
    private nonisolated let jobs = Jobs()
    /// The in-app chat model kept loaded between the questions of one conversation.
    private nonisolated let warm = WarmModels()
    /// The custom vocabulary whose spelling line ends the system message of every summary, question and catch-up.
    private nonisolated let vocabulary = Mutex(Vocabulary([]))

    public init(gate: ModelLoadGate) {
        self.gate = gate
    }

    /// The custom vocabulary terms (the setting, cleaned by `Vocabulary`); jobs started afterwards spell them.
    public nonisolated func setSpellingTerms(_ terms: [String]) {
        let vocabulary = Vocabulary(terms)
        self.vocabulary.withLock { $0 = vocabulary }
    }

    /// How long a chat model kept warm between questions stays loaded without a question (the "free unused models
    /// after" setting); holders started afterwards use it.
    public nonisolated func setModelIdleMinutes(_ minutes: Int) {
        warm.setIdle(.seconds(minutes * 60))
    }

    /// Unloads the chat model kept warm between questions, once no question uses it (app quit).
    public nonisolated func releaseWarmModel() {
        warm.quit()
    }

    /// Unloads the chat model kept warm for `conversation`, if any, once no question uses it (conversation deleted).
    public nonisolated func releaseWarmModel(conversation: UUID) {
        warm.quit(conversation: conversation)
    }

    /// Ends every running job, saving what each has streamed; their streams then finish without an error.
    public nonisolated func stop() {
        let tasks = jobs.running.withLock { $0 }
        jobs.stopped.withLock { $0.formUnion(tasks.keys) }
        for task in tasks.values { task.cancel() }
    }

    /// Ends the running job `jobID` as `stop()` does, the others keep running; nothing when it is not running.
    public nonisolated func stop(_ jobID: UUID) {
        // Marked under the running lock: a job that ends meanwhile cannot leave its id in `stopped`.
        let task = jobs.running.withLock { running -> Task<Void, Never>? in
            guard let task = running[jobID] else { return nil }
            jobs.stopped.withLock { _ = $0.insert(jobID) }
            return task
        }
        task?.cancel()
    }

    /// Cancels the running job `jobID` without saving anything, also after `stop(_:)`, and returns once its task has
    /// ended (a write it had already started is then done); at once when it is not running.
    public nonisolated func cancel(_ jobID: UUID) async {
        // Out of `running` too, so a `stop(_:)` meanwhile cannot mark it stopped again.
        let task = jobs.running.withLock { running -> Task<Void, Never>? in
            guard let task = running.removeValue(forKey: jobID) else { return nil }
            jobs.stopped.withLock { _ = $0.remove(jobID) }
            return task
        }
        task?.cancel()
        await task?.value
    }

    /// Streams a new summary: one pass when the transcript fits, else map over the chunks and reduce the notes until
    /// one group is left; only the last reduce is streamed. `language` is the summary-language setting; `length`
    /// applies to the single pass and the last reduce. `template` gives the summary's structure (nil = General); its
    /// id is saved with the summary, as is `providerID`. The conversation's `notes.md`, cut to fit
    /// (`TranscriptChunker.cappedUserNotes`), goes with the single pass and every reduce. `systemPrompt`, the user's
    /// custom summary prompt (nil = built-in), is the whole system message of the single pass and the last reduce (no
    /// spelling line); the summary is then saved with `SummaryTemplate.customPromptID`.
    public nonisolated func summarize(
        conversation: Conversation, transcript: Transcript, provider: any LLMProvider, providerID: String,
        model: String, language: String, length: AnswerLength = .full, template: SummaryTemplate? = nil,
        jobID: UUID = UUID(), systemPrompt: String? = nil
    ) -> AsyncThrowingStream<Update, Error> {
        let vocabulary = vocabulary.withLock { $0 }
        return job(id: jobID, provider: provider, model: model) { backend, yield, isStopped in
            let summary: String
            var cut = false
            let userNotes = Conversation.readNotes(from: conversation.folder)
            do {
                summary = try await Self.summary(
                    conversation: conversation, transcript: transcript, provider: provider, backend: backend,
                    model: model, language: language, length: length, vocabulary: vocabulary, template: template,
                    userNotes: userNotes, systemPrompt: systemPrompt, yield: yield)
            } catch let interrupted as Interrupted where isStopped() && !interrupted.text.isEmpty {
                (summary, cut) = (interrupted.text, true)
            }
            if Task.isCancelled && !isStopped() { throw CancellationError() }
            try conversation.writeSummary(
                summary, provider: providerID, model: model, stopped: cut,
                template: systemPrompt == nil ? (template ?? .general).id : SummaryTemplate.customPromptID)
        }
    }

    /// Streams the answer to `question`, sent with the transcript (or its BM25 excerpts on small contexts), the saved
    /// `summary` and the last `historyLimit` messages of `history` (0 or less = all of them); then appends the
    /// question and the answer to `chat.json`. `providerID` is saved with the answer. `language` is the
    /// response-language setting (`"auto"` = the question's language; with `followsTranscript`, for a chip, the
    /// transcript's, as for a summary); `length`, how long the answer is. `systemPrompt`, the user's custom chat
    /// prompt (nil = built-in), is the whole system message (no spelling line).
    public nonisolated func ask(
        question: String, conversation: Conversation, transcript: Transcript, summary: String?,
        history: [ChatLog.Message], historyLimit: Int, provider: any LLMProvider, providerID: String, model: String,
        language: String, length: AnswerLength = .full, followsTranscript: Bool = false, jobID: UUID = UUID(),
        systemPrompt: String? = nil
    ) -> AsyncThrowingStream<Update, Error> {
        let asked = Date()
        let vocabulary = vocabulary.withLock { $0 }
        let warmKey = WarmModel.Key(conversation: conversation.id, providerID: providerID, model: model)
        return job(id: jobID, provider: provider, model: model, warmKey: warmKey) { [self] backend, yield, isStopped in
            let turns = Self.turns(history, limit: historyLimit)
            let language = (followsTranscript
                ? OutputLanguage.resolve(setting: language, transcript: transcript)
                : OutputLanguage.answer(setting: language))
                .map { Self.writable($0, provider: provider, localeHint: true) }
            let context = await provider.contextWindow(model: model)
            let excerpts = TranscriptChunker.questionExcerpts(
                conversation: conversation, transcript: transcript, question: question, summary: summary,
                contextWindow: Self.planningContext(context, vocabulary), history: turns, language: language,
                length: length, systemPrompt: systemPrompt)
            let messages = Self.spelled(PromptBuilder.questionMessages(
                conversation: conversation, transcript: transcript, excerpts: excerpts, summary: summary,
                question: question, history: turns, language: language, length: length, systemPrompt: systemPrompt),
                vocabulary, unless: systemPrompt)
            let answer: String
            do {
                answer = try await Self.answer(messages, backend: backend, model: model, context: context, yield: yield)
            } catch let interrupted as Interrupted where isStopped() && !interrupted.text.isEmpty {
                answer = interrupted.text
            }
            if Task.isCancelled && !isStopped() { throw CancellationError() }
            try await appendChat([
                ChatLog.Message(role: .user, text: question, timestamp: asked),
                ChatLog.Message(role: .assistant, text: answer, provider: providerID, model: model),
            ], folder: conversation.folder)
        }
    }

    /// Streams the answer to a question across the library, sent with the numbered `sources` and the last
    /// `historyLimit` messages of `history` (0 or less = all of them); then appends the question and the answer, with
    /// its `references`, to `folder`'s `chat.json`. `providerID`, `language`, `length` and `systemPrompt` as in `ask`.
    public nonisolated func askLibrary(
        question: String, sources: [PromptBuilder.LibrarySource], references: [ChatLog.Reference],
        history: [ChatLog.Message], historyLimit: Int, provider: any LLMProvider, providerID: String, model: String,
        language: String, length: AnswerLength = .full, folder: URL, jobID: UUID = UUID(), systemPrompt: String? = nil
    ) -> AsyncThrowingStream<Update, Error> {
        let asked = Date()
        let vocabulary = vocabulary.withLock { $0 }
        return job(id: jobID, provider: provider, model: model) { [self] backend, yield, isStopped in
            let messages = Self.spelled(PromptBuilder.libraryQuestionMessages(
                question: question, sources: sources, history: Self.turns(history, limit: historyLimit),
                language: Self.answerLanguage(setting: language, provider: provider), length: length,
                systemPrompt: systemPrompt), vocabulary, unless: systemPrompt)
            let context = await provider.contextWindow(model: model)
            let answer: String
            do {
                answer = try await Self.answer(messages, backend: backend, model: model, context: context, yield: yield)
            } catch let interrupted as Interrupted where isStopped() && !interrupted.text.isEmpty {
                answer = interrupted.text
            }
            if Task.isCancelled && !isStopped() { throw CancellationError() }
            // The global chat's folder does not exist before its first question.
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try await appendChat([
                ChatLog.Message(role: .user, text: question, timestamp: asked),
                ChatLog.Message(
                    role: .assistant, text: answer, provider: providerID, model: model, references: references),
            ], folder: folder)
        }
    }

    /// Streams a catch-up while recording: `messages` (`PromptBuilder.catchUpMessages` of `plan`), then appends a
    /// `CatchUp` covering `plan` to `folder`'s `catchups.json`, also when stopped with some text (`stopped`).
    /// `providerID` is saved with it and `elapsed` (seconds of recording when it was asked for) too; its id is `jobID`,
    /// so the card shown while it streams keeps its state once saved. Fails at once with an in-app model
    /// (`LocalLLMProvider`): the live transcriber holds the model gate for the whole recording. `spellingLine` false
    /// sends `messages` as they are (their system message is the user's custom prompt).
    public nonisolated func catchUp(
        plan: CatchUpPlan, messages: [LLMMessage], provider: any LLMProvider, providerID: String, model: String,
        elapsed: TimeInterval, folder: URL, jobID: UUID = UUID(), spellingLine: Bool = true
    ) -> AsyncThrowingStream<Update, Error> {
        guard !(provider is any LocalLLMProvider) else {
            return AsyncThrowingStream {
                $0.finish(throwing: LLMError.provider("A catch-up needs a provider outside the app."))
            }
        }
        let asked = Date()
        let messages = spellingLine ? PromptBuilder.withSpellingLine(messages, vocabulary.withLock { $0 }) : messages
        return job(id: jobID, provider: provider, model: model) { [self] backend, yield, isStopped in
            let context = await provider.contextWindow(model: model)
            let text: String
            var cut = false
            do {
                text = try await Self.answer(messages, backend: backend, model: model, context: context, yield: yield)
            } catch let interrupted as Interrupted where isStopped() && !interrupted.text.isEmpty {
                (text, cut) = (interrupted.text, true)
            }
            if Task.isCancelled && !isStopped() { throw CancellationError() }
            try await appendCatchUp(CatchUp(
                id: jobID, createdAt: asked, elapsed: elapsed, throughLineID: plan.throughLineID,
                throughTime: plan.throughTime, fullPass: plan.fullPass && !plan.omitted, text: text,
                provider: providerID, model: model, stopped: cut), folder: folder)
        }
    }

    /// Streams the answer to a question asked while recording: `messages` (`PromptBuilder.liveQuestionMessages`), then
    /// appends `question` and the answer, both marked `live`, to `folder`'s `chat.json`, also when stopped with some
    /// text. `providerID` is saved with the answer. Fails at once with an in-app model (`LocalLLMProvider`), as
    /// `catchUp` does. `spellingLine` as in `catchUp`.
    public nonisolated func askLive(
        question: String, messages: [LLMMessage], provider: any LLMProvider, providerID: String, model: String,
        folder: URL, jobID: UUID = UUID(), spellingLine: Bool = true
    ) -> AsyncThrowingStream<Update, Error> {
        guard !(provider is any LocalLLMProvider) else {
            return AsyncThrowingStream {
                $0.finish(throwing: LLMError.provider("A catch-up needs a provider outside the app."))
            }
        }
        let asked = Date()
        let messages = spellingLine ? PromptBuilder.withSpellingLine(messages, vocabulary.withLock { $0 }) : messages
        return job(id: jobID, provider: provider, model: model) { [self] backend, yield, isStopped in
            let context = await provider.contextWindow(model: model)
            let answer: String
            do {
                answer = try await Self.answer(messages, backend: backend, model: model, context: context, yield: yield)
            } catch let interrupted as Interrupted where isStopped() && !interrupted.text.isEmpty {
                answer = interrupted.text
            }
            if Task.isCancelled && !isStopped() { throw CancellationError() }
            try await appendChat([
                ChatLog.Message(role: .user, text: question, timestamp: asked, live: true),
                ChatLog.Message(role: .assistant, text: answer, provider: providerID, model: model, live: true),
            ], folder: folder)
        }
    }

    private static func turns(_ history: [ChatLog.Message], limit: Int) -> [LLMMessage] {
        PromptBuilder.historyTurns(history, limit: limit)
    }

    /// `messages` with `vocabulary`'s spelling line, unchanged when `systemPrompt` (the user's own) replaced their
    /// system message.
    private static func spelled(
        _ messages: [LLMMessage], _ vocabulary: Vocabulary, unless systemPrompt: String?
    ) -> [LLMMessage] {
        systemPrompt == nil ? PromptBuilder.withSpellingLine(messages, vocabulary) : messages
    }

    /// The response-language `setting`, English when Foundation Models cannot write it; no locale hint.
    private static func answerLanguage(setting: String, provider: any LLMProvider) -> OutputLanguage? {
        OutputLanguage.answer(setting: setting).map { writable($0, provider: provider, localeHint: false) }
    }

    /// `language` as `provider` can write it: with Foundation Models, English (`englishFallback`) when it cannot
    /// write `language`'s code, else with `localeHint` the code as the locale hint. Unchanged for other providers and
    /// for `.transcript` (no code to check).
    private static func writable(
        _ language: OutputLanguage, provider: any LLMProvider, localeHint: Bool
    ) -> OutputLanguage {
        guard #available(macOS 26, *), let foundation = provider as? AppleFoundationModelProvider,
              let code = language.code else { return language }
        guard foundation.supports(language: code) else { return language.englishFallback() }
        var language = language
        if localeHint { language.localeHint = code }
        return language
    }

    /// A short title for `chat`, from its questions: one `.text` update with the whole cleaned title (none when the
    /// model gave nothing usable), no text streamed before it; an in-app model's job sends its status lines first.
    public nonisolated func title(
        chat: [ChatLog.Message], provider: any LLMProvider, model: String, jobID: UUID = UUID()
    ) -> AsyncThrowingStream<Update, Error> {
        job(id: jobID, provider: provider, model: model) { backend, yield, _ in
            let context = await provider.contextWindow(model: model)
            let answer = try await Self.answer(
                PromptBuilder.titleMessages(chat: chat), backend: backend, model: model, context: context)
            let title = Self.titleLine(answer)
            if !title.isEmpty { yield(.text(title)) }
        }
    }

    /// A short title for a conversation, from its `summary`, in the summary-language setting `language` (`"auto"` =
    /// the summary's language): one `.text` update with the whole cleaned title (none when the model gave nothing
    /// usable), no text streamed before it.
    public nonisolated func conversationTitle(
        summary: String, provider: any LLMProvider, model: String, language: String, jobID: UUID = UUID()
    ) -> AsyncThrowingStream<Update, Error> {
        job(id: jobID, provider: provider, model: model) { backend, yield, _ in
            let language = Self.answerLanguage(setting: language, provider: provider)
            let context = await provider.contextWindow(model: model)
            let answer = try await Self.answer(
                PromptBuilder.conversationTitleMessages(summary: summary, language: language), backend: backend,
                model: model, context: context)
            let title = Self.titleLine(answer)
            if !title.isEmpty { yield(.text(title)) }
        }
    }

    /// The first non-empty line of a title answer, without surrounding quotes or Markdown marks; at most 60 characters.
    static func titleLine(_ answer: String) -> String {
        let marks = CharacterSet(charactersIn: "*#\"'“”‘’").union(.whitespacesAndNewlines)
        let line = answer.split(whereSeparator: \.isNewline).lazy
            .map { $0.trimmingCharacters(in: marks) }.first { !$0.isEmpty } ?? ""
        return String(line.prefix(60)).trimmingCharacters(in: .whitespaces)
    }

    // MARK: Organize

    /// The transcript block of an organize prompt whose excerpt is empty.
    static let emptyTranscriptBlock = "<transcript>\n\n</transcript>"

    /// Names, tags and/or files a meeting in one call (`PromptBuilder.organizeMessages`, sized to `model`'s context
    /// window): nothing is streamed, the whole answer goes through `parseOrganizeAnswer`; nil when it gave nothing
    /// usable. The model is not called when no part is left (`tagSlots` 0 or less drops the tags) or the transcript
    /// excerpt would be empty (a tiny context window). `existingTags` (most used first) and `folders` (paths joined
    /// with " / ") as `organizeMessages` takes them; `language`, the summary-language setting (`"auto"` = the
    /// transcript's language). Without `createsTags`, only existing tags are asked for and taken. Runs as job `jobID`,
    /// an in-app model inside the gate, as `conversationTitle` does.
    public nonisolated func organize(
        transcript: Transcript, conversation: Conversation, parts: OrganizePart, tagSlots: Int,
        existingTags: [(name: String, description: String)], folders: [(path: String, description: String)],
        provider: any LLMProvider, model: String, language: String, jobID: UUID = UUID(), createsTags: Bool = true
    ) async throws -> OrganizeAnswer? {
        var parts = parts
        if tagSlots <= 0 { parts.remove(.tags) }
        guard !parts.isEmpty else { return nil }
        // Built before the job, so an in-app model is not loaded for a prompt that is never sent.
        let context = await provider.contextWindow(model: model)
        let messages = PromptBuilder.organizeMessages(
            transcript: transcript, conversation: conversation, parts: parts, tagSlots: tagSlots,
            existingTags: existingTags, folders: folders,
            language: Self.answerLanguage(setting: language, provider: provider), contextWindow: context,
            createsTags: createsTags)
        guard let user = messages.last?.content, !user.contains(Self.emptyTranscriptBlock) else { return nil }
        var answer = ""
        for try await update in job(id: jobID, provider: provider, model: model, { backend, yield, _ in
            yield(.text(try await Self.answer(messages, backend: backend, model: model, context: context)))
        }) {
            if case .text(let text) = update { answer += text }
        }
        // The stream just ends when the caller is cancelled; an empty answer would read as nothing usable.
        try Task.checkCancellation()
        return Self.parseOrganizeAnswer(
            answer, parts: parts, tagSlots: tagSlots, existingTagNames: existingTags.map { $0.name },
            folderPaths: folders.map { $0.path }, createsTags: createsTags)
    }

    /// Trimmed from the start of an organize answer line: Markdown marks, quotes, bullets and whitespace.
    private static let organizeLeadingMarks = CharacterSet(charactersIn: "*#_`\"'“”‘’-•+>")
        .union(.whitespacesAndNewlines)
    /// Trimmed from both ends of a label or a value: Markdown emphasis, quotes and whitespace (not `#`: `C#` stays).
    private static let organizeMarks = CharacterSet(charactersIn: "*_`\"'“”‘’").union(.whitespacesAndNewlines)

    /// The parts of an organize answer that are requested in `parts` and usable; nil when none is. Lines are read by
    /// their English label (`Title:`, `Tags:`, `New tag:`, `Folder:`, any case, Markdown marks, quotes and bullets
    /// around it ignored). Angle brackets around a value are removed as in `unbracketed`. Title: `titleLine` without
    /// angle brackets around it, control characters as spaces; the answer format's placeholder is no title. Tags: the
    /// `Tags:` names (split on `;` and `,`), then those of `New tag: name — description` lines (else ` - `, else `:`)
    /// with a description, normalized (`LibraryTags.normalizedName`), an existing tag's name in its existing spelling,
    /// no repeats; a name that is not an existing one as written loses its angle brackets (`cleanTagName`) and is
    /// matched again; the placeholders `<name>`, `name` and `none` are dropped (the last two unless a tag has that
    /// name). A name neither existing nor described is dropped, then the list is cut to `tagSlots`. A part of the
    /// `Tags:` line that is no such name is split again on `；`, `，` and `、`, unless it contains ` — `. Without
    /// `createsTags`, only existing tags are taken: `New tag:` lines are ignored, `None` is no tag even when one has
    /// that name, and the `Tags:` names are split on `;`, then a part that is no existing tag on `；`, and one that is
    /// still none loses what follows its first ` — ` (a copied description) and is split on `,`, `，` and `、`.
    /// `newTagDescriptions`: the descriptions of the kept new names, without angle brackets around them, on one line,
    /// at most `LibraryTags.maxDescriptionLength` characters. Folder: the path of `folderPaths` that matches ignoring
    /// case and the spaces around "/", as written, else without angle brackets around it; nil for `None` or an unknown
    /// path. Without any label, the first line that is not empty once cleaned (marks, quotes, a bullet and a leading
    /// label of 1-3 words ending in ":" or "：" removed) is the title, and nothing else is taken.
    static func parseOrganizeAnswer(
        _ answer: String, parts: OrganizePart, tagSlots: Int, existingTagNames: [String], folderPaths: [String],
        createsTags: Bool = true
    ) -> OrganizeAnswer? {
        let lines = answer.split(whereSeparator: \.isNewline).map(String.init)
        let labeled = lines.compactMap(organizeLabel)
        var title: String?
        var tagNames: [String] = []
        var newTags: [(name: String, description: String)] = []
        var folderValue: String?
        if labeled.isEmpty, parts.contains(.title) {
            title = lines.lazy.compactMap(unlabeledTitle).first
        }
        for (label, value) in labeled {
            switch label {
            case "title":
                if parts.contains(.title), title == nil { title = organizeTitle(value) }
            case "tags":
                if parts.contains(.tags) {
                    tagNames += value.split { $0 == ";" || ($0 == "," && createsTags) }.map(String.init)
                }
            case "new tag":
                if parts.contains(.tags), createsTags, let tag = newTag(value) { newTags.append(tag) }
            case "folder":
                if parts.contains(.folder), folderValue == nil { folderValue = value }
            default:
                break
            }
        }
        let (tags, descriptions) = organizeTags(
            tagNames, newTags: newTags, tagSlots: tagSlots, existingTagNames: existingTagNames,
            createsTags: createsTags)
        let folder = folderValue.flatMap { folderPath($0, in: folderPaths) }
        guard title != nil || !tags.isEmpty || folder != nil else { return nil }
        return OrganizeAnswer(title: title, tags: tags, newTagDescriptions: descriptions, folderPath: folder)
    }

    /// The label (lowercased, single spaces) and the value of a labeled organize answer line; nil for any other line.
    private static func organizeLabel(_ line: String) -> (label: String, value: String)? {
        let text = String(String.UnicodeScalarView(line.unicodeScalars.drop { organizeLeadingMarks.contains($0) }))
        guard let colon = text.firstIndex(of: ":") else { return nil }
        let label = text[..<colon].trimmingCharacters(in: organizeMarks).lowercased()
            .split(whereSeparator: \.isWhitespace).joined(separator: " ")
        guard ["title", "tags", "new tag", "folder"].contains(label) else { return nil }
        return (label, text[text.index(after: colon)...].trimmingCharacters(in: organizeMarks))
    }

    /// `text` without marks at either end, nor the angle brackets a model copies from the answer format: a pair around
    /// the whole text, or one left alone when the value was split (`<Hiring`). Others stay (`List<T>`). Not done by
    /// `organizeLabel`: a tag or folder stored with brackets still matches as written.
    private static func unbracketed(_ text: some StringProtocol) -> String {
        var text = text.trimmingCharacters(in: organizeMarks)
        while true {
            let inner = text.dropFirst().dropLast()
            let unclosed = text.count { $0 == "<" } - text.count { $0 == ">" }
            // `<A> and <B>`: the first bracket closes before the last one opens, so they are not a pair.
            let apart = inner.first { $0 == "<" || $0 == ">" } == ">" && inner.contains("<")
            if unclosed == 0, text.hasPrefix("<"), text.hasSuffix(">"), !apart {
                text = inner.trimmingCharacters(in: organizeMarks)
            } else if unclosed > 0, text.hasPrefix("<") {
                text = text.dropFirst().trimmingCharacters(in: organizeMarks)
            } else if unclosed < 0, text.hasSuffix(">") {
                text = text.dropLast().trimmingCharacters(in: organizeMarks)
            } else {
                return text
            }
        }
    }

    /// `titleLine` of the `unbracketed` value, with control characters as spaces (`PromptBuilder.listText`); nil when
    /// nothing is left or it is the answer format's placeholder.
    private static func organizeTitle(_ value: String) -> String? {
        let text = unbracketed(value.trimmingCharacters(in: organizeMarks.union(CharacterSet(charactersIn: "#"))))
        let title = PromptBuilder.listText(titleLine(text))
        return title.isEmpty || sameName(title, "at most 6 words, no date") ? nil : title
    }

    /// The title of an answer line without labels: marks, quotes and a bullet removed, then a leading label of 1-3
    /// words ending in ":" or "：" (`Tiêu đề:`, `标题：`); nil when nothing is left.
    private static func unlabeledTitle(_ line: String) -> String? {
        var text = String(String.UnicodeScalarView(line.unicodeScalars.drop { organizeLeadingMarks.contains($0) }))
        if let colon = text.firstIndex(where: { $0 == ":" || $0 == "：" }) {
            let head = text[..<colon].trimmingCharacters(in: organizeMarks)
            if (1...3).contains(head.split(whereSeparator: \.isWhitespace).count) {
                text = String(text[text.index(after: colon)...])
            }
        }
        return organizeTitle(text)
    }

    /// The name and the description of a `New tag:` value; nil without a separator or a description (the answer
    /// format's placeholder is none).
    private static func newTag(_ value: String) -> (name: String, description: String)? {
        guard let separator = value.range(of: " — ") ?? value.range(of: " - ") ?? value.range(of: ":") else {
            return nil
        }
        let description = PromptBuilder.listText(String(
            PromptBuilder.listText(unbracketed(value[separator.upperBound...]))
                .prefix(LibraryTags.maxDescriptionLength)))
        guard !description.isEmpty, !sameName(description, "one-line description") else { return nil }
        return (String(value[..<separator.lowerBound]), description)
    }

    /// A tag name `unbracketed` and normalized; nil when nothing is left. Repeated until
    /// nothing changes: normalizing can uncover more of them (`#<Hiring>`).
    private static func cleanTagName(_ name: String) -> String? {
        var name = name
        while let cleaned = LibraryTags.normalizedName(unbracketed(name)) {
            if cleaned == name { return cleaned }
            name = cleaned
        }
        return nil
    }

    /// The tags of an organize answer and the descriptions of the new ones (see `parseOrganizeAnswer`).
    private static func organizeTags(
        _ names: [String], newTags: [(name: String, description: String)], tagSlots: Int, existingTagNames: [String],
        createsTags: Bool = true
    ) -> (tags: [String], descriptions: [String: String]) {
        func existing(_ name: String) -> String? { existingTagNames.first { sameName($0, name) } }
        func resolved(_ raw: String) -> String? {
            guard let written = LibraryTags.normalizedName(raw.trimmingCharacters(in: organizeMarks)),
                !sameName(written, "<name>")
            else { return nil }
            let clean = cleanTagName(raw)
            // The answer format's `None`, before a tag of that name.
            if !createsTags, let clean, sameName(clean, "none") { return nil }
            if let match = existing(written) { return match }
            guard let name = clean, !sameName(name, "name"), !sameName(name, "none") else { return nil }
            return existing(name)
                ?? existingTagNames.first { cleanTagName($0).map { sameName($0, name) } ?? false }
                ?? name
        }
        let newNames = newTags.compactMap { resolved($0.name) }
        // `normalizedName` drops commas, so `AI, Research` would be the tag `AI Research`.
        func known(_ raw: String) -> Bool {
            guard !raw.contains(","), let name = resolved(raw) else { return false }
            return existing(name) != nil || newNames.contains { sameName($0, name) }
        }
        func split(_ raw: String, _ marks: String) -> [String] {
            known(raw) ? [raw] : raw.split { marks.contains($0) }.map(String.init)
        }
        // The whole piece goes first at every step: a tag name may contain the full-width marks.
        func pieces(_ raw: String) -> [String] {
            if createsTags { return raw.contains(" — ") ? [raw] : split(raw, "；，、") }
            return split(raw, "；").flatMap { piece in
                guard !known(piece), let dash = piece.range(of: " — ") else { return split(piece, ",，、") }
                return split(String(piece[..<dash.lowerBound]), ",，、")
            }
        }
        var tags: [String] = []
        var descriptions: [String: String] = [:]
        func add(_ raw: String, description: String?) {
            guard let name = resolved(raw) else { return }
            var spelling = name
            if let found = tags.first(where: { sameName($0, name) }) { spelling = found } else { tags.append(name) }
            if let description, existing(name) == nil, descriptions[spelling] == nil {
                descriptions[spelling] = description
            }
        }
        for name in names.flatMap(pieces) { add(name, description: nil) }
        for tag in newTags { add(tag.name, description: tag.description) }
        tags = tags.filter { existing($0) != nil || descriptions[$0] != nil }
        tags = tagSlots > 0 ? Array(tags.prefix(tagSlots)) : []
        return (tags, descriptions.filter { tags.contains($0.key) })
    }

    /// The path of `folderPaths` that matches `value` ignoring case and the spaces around "/", as written, else without
    /// angle brackets around it; nil for `None`.
    private static func folderPath(_ value: String, in folderPaths: [String]) -> String? {
        func key(_ path: String) -> String {
            path.split(separator: "/", omittingEmptySubsequences: false)
                .map { $0.trimmingCharacters(in: .whitespaces) }.joined(separator: "/")
        }
        for value in [value, unbracketed(value)] {
            guard !sameName(value, "none") else { return nil }
            if let path = folderPaths.first(where: { sameName(key($0), key(value)) }) { return path }
        }
        return nil
    }

    /// Tag and folder names compare ignoring case, as `LibraryTags` does.
    private static func sameName(_ a: String, _ b: String) -> Bool {
        a.caseInsensitiveCompare(b) == .orderedSame
    }

    /// Serialized here so two answers finishing together cannot drop each other's messages.
    private func appendChat(_ messages: [ChatLog.Message], folder: URL) throws {
        var log = ChatLog.read(from: folder)
        log.messages += messages
        try log.write(to: folder)
    }

    /// Serialized here so two catch-ups finishing together cannot drop each other; an unreadable file is not replaced.
    private func appendCatchUp(_ catchUp: CatchUp, folder: URL) throws {
        var log = try CatchUpLog.load(from: folder)
        log.append(catchUp)
        try log.save(to: folder)
    }

    /// Runs `work` as job `id` in a task that the stream's end cancels, and `stop()` or `stop(id)` too (`work`'s
    /// `isStopped` then says so and the stream finishes without an error). An in-app model is loaded inside the gate
    /// for the whole job and unloaded before the gate is released, also on error and cancellation; with `warmKey`, a
    /// model that `keepsWarm` is lent by `warm` instead and stays loaded after the job.
    private nonisolated func job(
        id: UUID, provider: any LLMProvider, model: String, warmKey: WarmModel.Key? = nil,
        _ work: @escaping @Sendable (Backend, @escaping @Sendable (Update) -> Void, @escaping @Sendable () -> Bool)
            async throws -> Void
    ) -> AsyncThrowingStream<Update, Error> {
        let (gate, jobs, warm) = (gate, jobs, warm)
        let isStopped: @Sendable () -> Bool = { jobs.stopped.withLock { $0.contains(id) } }
        return AsyncThrowingStream { continuation in
            // Registered under the lock: the task's own removal waits for it, also when the job ends at once.
            let task = jobs.running.withLock { running in
                let task = Task(priority: .utility) {
                    defer {
                        jobs.running.withLock { $0[id] = nil }
                        jobs.stopped.withLock { _ = $0.remove(id) }
                    }
                    do {
                        let yield: @Sendable (Update) -> Void = { continuation.yield($0) }
                        if let local = provider as? any LocalLLMProvider, local.keepsWarm, let warmKey {
                            let lease = try await warm.lend(
                                warmKey, provider: local, gate: gate,
                                waiting: { yield(.status(Self.waitingStatus)) },
                                loading: { yield(.status(Self.loadingStatus)) })
                            defer { lease.holder.giveBack() }
                            try await work(.local(lease.generator), yield, isStopped)
                        } else if let local = provider as? any LocalLLMProvider {
                            // A recording transcriber holds the gate for the whole recording; a transcription for its run.
                            yield(.status(Self.waitingStatus))
                            try await gate.withExclusiveModel(owner: .llm) {
                                yield(.status(Self.loadingStatus))
                                try await local.withLoadedModel(model: model) {
                                    try await work(.local($0), yield, isStopped)
                                }
                            }
                        } else {
                            try await work(.remote(provider), yield, isStopped)
                        }
                        continuation.finish()
                    } catch where isStopped() {
                        continuation.finish()
                    } catch {
                        continuation.finish(throwing: error)
                    }
                }
                running[id] = task
                return task
            }
            continuation.onTermination = { _ in task.cancel() }
        }
    }

    // MARK: Summary

    private static func summary(
        conversation: Conversation, transcript: Transcript, provider: any LLMProvider, backend: Backend, model: String,
        language setting: String, length: AnswerLength, vocabulary: Vocabulary, template: SummaryTemplate?,
        userNotes: String, systemPrompt: String?,
        yield: @escaping @Sendable (Update) -> Void
    ) async throws -> String {
        guard !transcript.segments.isEmpty else { throw LLMError.provider("The transcript is empty.") }
        let language = writable(
            OutputLanguage.resolve(setting: setting, transcript: transcript), provider: provider, localeHint: true)
        let context = await provider.contextWindow(model: model)
        let planning = planningContext(context, vocabulary)
        let userNotes = TranscriptChunker.cappedUserNotes(userNotes, contextWindow: planning)
        let plan = TranscriptChunker.summaryPlan(
            conversation: conversation, transcript: transcript, language: language, length: length, template: template,
            userNotes: userNotes, contextWindow: planning, systemPrompt: systemPrompt)
        guard case .mapReduce(let chunks) = plan else {
            let messages = spelled(PromptBuilder.summaryMessages(
                conversation: conversation, transcript: transcript, language: language, length: length,
                template: template, userNotes: userNotes, systemPrompt: systemPrompt), vocabulary, unless: systemPrompt)
            return try await answer(messages, backend: backend, model: model, context: context, yield: yield)
        }
        var notes: [String] = []
        for (index, chunk) in chunks.enumerated() {
            yield(.status("Reading part \(index + 1) of \(chunks.count)…"))
            let messages = PromptBuilder.withSpellingLine(PromptBuilder.mapMessages(
                conversation: conversation, transcript: transcript, chunk: chunk, part: index + 1, count: chunks.count,
                previousSummary: notes.last.map(summaryLine), language: language), vocabulary)
            notes.append(try await answer(messages, backend: backend, model: model, context: context))
        }
        while true {
            let groups = TranscriptChunker.reduceGroups(
                notes: notes, conversation: conversation, transcript: transcript, language: language, length: length,
                template: template, userNotes: userNotes, contextWindow: planning, systemPrompt: systemPrompt)
            if groups.count <= 1 {
                yield(.status("Writing the summary…"))
                let messages = spelled(PromptBuilder.reduceMessages(
                    conversation: conversation, transcript: transcript, notes: groups.first ?? [], language: language,
                    length: length, template: template, userNotes: userNotes, systemPrompt: systemPrompt), vocabulary,
                    unless: systemPrompt)
                return try await answer(messages, backend: backend, model: model, context: context, yield: yield)
            }
            var merged: [String] = []
            for (index, group) in groups.enumerated() {
                yield(.status("Merging notes \(index + 1) of \(groups.count)…"))
                // With a custom prompt, the rounds before the last stay built-in, General (length is `.full` here).
                let messages = PromptBuilder.withSpellingLine(PromptBuilder.reduceMessages(
                    conversation: conversation, transcript: transcript, notes: group, language: language,
                    template: systemPrompt == nil ? template : nil, userNotes: userNotes), vocabulary)
                merged.append(try await answer(messages, backend: backend, model: model, context: context))
            }
            notes = merged
        }
    }

    /// The context window `TranscriptChunker` plans with: `context` less the tokens of `vocabulary`'s spelling line,
    /// which `PromptBuilder.withSpellingLine` adds to the prompts it sizes.
    private static func planningContext(_ context: Int, _ vocabulary: Vocabulary) -> Int {
        let line = vocabulary.spellingLine
        return line.isEmpty ? context : context - TranscriptChunker.estimateTokens("\n" + line)
    }

    /// The map note's "Summary:" line (the next chunk's context), the text after it when the line has nothing else
    /// (`**Summary:**`), else the note's start; at most 800 UTF-8 bytes, the room `TranscriptChunker` keeps for it.
    static func summaryLine(_ note: String) -> String {
        let marks = CharacterSet(charactersIn: "*# ").union(.whitespacesAndNewlines)
        var text = note.trimmingCharacters(in: marks)
        if let label = note.range(of: "summary:", options: .caseInsensitive) {
            let rest = note[label.upperBound...]
            let line = rest.prefix { $0 != "\n" }.trimmingCharacters(in: marks)
            let after = rest.trimmingCharacters(in: marks)
            if !line.isEmpty {
                text = line
            } else if !after.isEmpty {
                text = after
            }
        }
        var cut = ""
        var bytes = 0
        for character in text {
            bytes += character.utf8.count
            guard bytes <= TranscriptChunker.previousSummaryAllowance.utf8.count else { break }
            cut.append(character)
        }
        return cut
    }

    // MARK: Streaming

    /// The whole answer to `messages`, passing each piece to `yield` when set. Throws `Interrupted` when the job was
    /// cancelled (a cancelled stream or generation just ends), with the text so far when it was streamed, and an
    /// error for an empty answer. An in-app model's returned text is the answer, even when its streamed pieces
    /// missed some.
    private static func answer(
        _ messages: [LLMMessage], backend: Backend, model: String, context: Int,
        yield: (@Sendable (Update) -> Void)? = nil
    ) async throws -> String {
        let maxTokens = maxTokens(context: context)
        var text = ""
        switch backend {
        case .local(let generator):
            text = try await generator.generate(messages: messages, maxTokens: maxTokens) { yield?(.text($0)) }
        case .remote(let provider):
            do {
                for try await piece in provider.stream(messages: messages, model: model, maxTokens: maxTokens) {
                    text += piece
                    yield?(.text(piece))
                }
            } catch where Task.isCancelled {}
        }
        let answer = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if Task.isCancelled { throw Interrupted(text: yield == nil ? "" : answer) }
        guard !answer.isEmpty else { throw LLMError.provider("The model returned an empty answer.") }
        return answer
    }

    /// The 20% of the context `TranscriptChunker` keeps for the answer, from 512 to 8192 tokens.
    static func maxTokens(context: Int) -> Int {
        min(max(Int(Double(context) * TranscriptChunker.answerReserve), 512), 8_192)
    }
}

/// What an organize answer gave (`AIService.parseOrganizeAnswer`): a cleaned title, the tag names (existing tags in
/// their existing spelling, new ones as written), the descriptions of the new ones, and a path of the caller's folders.
public struct OrganizeAnswer: Equatable, Sendable {
    public var title: String?
    public var tags: [String]
    /// The description of each tag in `tags` that is not an existing tag, keyed by its name in `tags`.
    public var newTagDescriptions: [String: String]
    public var folderPath: String?

    public init(title: String?, tags: [String], newTagDescriptions: [String: String], folderPath: String?) {
        self.title = title
        self.tags = tags
        self.newTagDescriptions = newTagDescriptions
        self.folderPath = folderPath
    }
}

/// `[mm:ss]` and `[h:mm:ss]` transcript citations in model answers (minutes may pass 59, as `PromptBuilder.timestamp`
/// writes them).
public enum TranscriptCitation {
    static var pattern: Regex<(Substring, Substring, Substring, Substring?)> {
        /\[(\d{1,3}):(\d{2})(?::(\d{2}))?\](?!\()/
    }

    /// Seconds into the recording of `"[01:05]"`, `"[1:02:03]"` or `"[75:30]"`; nil when it is not a citation.
    public static func seconds(_ citation: String) -> Double? {
        citation.wholeMatch(of: pattern).flatMap(seconds)
    }

    /// `text` with every citation turned into a Markdown link to `<scheme>:<seconds>`; citations already followed by
    /// a link target are left alone.
    public static func linked(_ text: String, scheme: String) -> String {
        text.replacing(pattern) { match in
            guard let seconds = seconds(match) else { return String(match.output.0) }
            return "\(match.output.0)(\(scheme):\(Int(seconds)))"
        }
    }

    private static func seconds(_ match: Regex<(Substring, Substring, Substring, Substring?)>.Match) -> Double? {
        let (_, first, second, third) = match.output
        guard let a = Int(first), let b = Int(second) else { return nil }
        if let third {
            guard let c = Int(third), b < 60, c < 60 else { return nil }
            return Double(a * 3_600 + b * 60 + c)
        }
        guard b < 60 else { return nil }
        return Double(a * 60 + b)
    }
}

/// `[n mm:ss]`, `[n h:mm:ss]` (also `[n, mm:ss]`) and `[n]` source citations in library-chat answers, `n` being a
/// `ChatLog.Reference` number.
public enum LibraryCitation {
    public static let scheme = "echodiar-ref"

    /// An existing Markdown link (kept whole), or a citation not followed by a link target.
    static var pattern: Regex<(Substring, Substring?, Substring?, Substring?)> {
        /(\[(?:[^\[\]\n]|\[[^\[\]\n]*\])*\]\([^)\s]*\))|\[(\d{1,3})(?:,? +(\d{1,3}:\d{2}(?::\d{2})?))?\](?!\()/
    }

    /// `text` with every citation of a known source turned into a Markdown link to `echodiar-ref:<uuid>:<seconds>`
    /// (`echodiar-ref:<uuid>` for `[n]`), as `TranscriptCitation.linked` does; citations of an unknown source and
    /// text inside Markdown links are left alone.
    public static func linked(_ text: String, references: [ChatLog.Reference]) -> String {
        text.replacing(pattern) { match in
            let (whole, link, number, time) = match.output
            guard link == nil, let number, let n = Int(number),
                  let reference = references.first(where: { $0.number == n }) else { return String(whole) }
            var target = "\(scheme):\(reference.conversationID.uuidString)"
            if let time {
                guard let seconds = TranscriptCitation.seconds("[\(time)]") else { return String(whole) }
                target += ":\(Int(seconds))"
            }
            return "\(whole)(\(target))"
        }
    }

    /// The conversation and the moment (nil for a summary citation) of an `echodiar-ref:<uuid>[:<seconds>]` link; nil
    /// when it is not one, or its seconds are not within 0...86 400.
    public static func parse(_ url: URL) -> (id: UUID, seconds: Double?)? {
        guard url.scheme?.lowercased() == scheme else { return nil }
        let parts = url.absoluteString.dropFirst(scheme.count + 1).split(separator: ":", omittingEmptySubsequences: false)
        guard (1...2).contains(parts.count), let id = UUID(uuidString: String(parts[0])) else { return nil }
        guard parts.count == 2 else { return (id, nil) }
        guard let seconds = Double(parts[1]), seconds.isFinite, (0...86_400).contains(seconds) else { return nil }
        return (id, seconds)
    }
}
