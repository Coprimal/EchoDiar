import EchoCore
import Foundation

/// Fits a transcript into a model's context window (docs/research/llm-providers.md F): single pass when it fits,
/// else map-reduce over chunks split on speaker turns; Q&A retrieval with BM25 on small windows.
public enum TranscriptChunker {
    public enum SummaryPlan: Equatable, Sendable {
        case singlePass
        /// Chunks in time order; consecutive chunks share ~10% of their turns.
        case mapReduce([[Transcript.Segment]])
    }

    /// Room kept for the answer.
    static let answerReserve = 0.2
    static let overlap = 0.1
    /// Room kept in each map prompt for the previous chunk's summary.
    static let previousSummaryAllowance = String(repeating: "x", count: 800)
    /// Share of the budget (`budget(contextWindow:instructionTokens: 0)`) the user's notes may take, so the single pass
    /// and every reduce keep room for the transcript or at least two map notes.
    static let userNotesShare = 0.25
    /// The line that ends notes cut to fit.
    static let userNotesMarker = "[Notes shortened to fit the model.]"

    /// Tokens of `text`, estimated as UTF-8 bytes / 4, rounded up. English averages ~4 bytes per token; accented
    /// French and Vietnamese letters take 2-3 bytes and also split into more tokens, so the estimate grows with
    /// them. No tokenizer is needed, and every provider gets the same estimate.
    public static func estimateTokens(_ text: String) -> Int {
        (text.utf8.count + 3) / 4
    }

    /// Tokens left for the transcript (or notes): context − instructions − 20% of the context for the answer.
    public static func budget(contextWindow: Int, instructionTokens: Int) -> Int {
        max(contextWindow - instructionTokens - Int(Double(contextWindow) * answerReserve), 0)
    }

    /// `notes` as they are when their tokens fit `userNotesShare` of the budget; else cut after their last whole line
    /// that fits (after the last whole Unicode scalar when no line break does) and ended with a `userNotesMarker`
    /// line, the whole within the cap whenever the marker fits in it. Byte for byte the same on Windows.
    public static func cappedUserNotes(_ notes: String, contextWindow: Int) -> String {
        let cap = Int(Double(budget(contextWindow: contextWindow, instructionTokens: 0)) * userNotesShare)
        guard estimateTokens(notes) > cap else { return notes }
        let room = max(cap * 4 - ("\n" + userNotesMarker).utf8.count, 0)
        var kept: [Unicode.Scalar] = []
        var bytes = 0
        var lineEnd = 0
        for scalar in notes.unicodeScalars {
            if scalar == "\n" { lineEnd = kept.count }
            bytes += UTF8.width(scalar)
            if bytes > room { break }
            kept.append(scalar)
        }
        if lineEnd > 0 { kept.removeSubrange(lineEnd...) }
        return String(String.UnicodeScalarView(kept)) + "\n" + userNotesMarker
    }

    // MARK: Summary

    /// `template` is the one the prompt uses (nil = General); `userNotes`, the user's own notes sent with the summary
    /// prompt (nil = none). Both are in the single pass and reduce prompts measured here, not in the map prompts.
    /// `systemPrompt`: the user's custom summary prompt (nil = built-in), measured in the single pass, not the maps.
    public static func summaryPlan(
        conversation: Conversation, transcript: Transcript, language: OutputLanguage, length: AnswerLength = .full,
        template: SummaryTemplate? = nil, userNotes: String? = nil, contextWindow: Int, systemPrompt: String? = nil
    ) -> SummaryPlan {
        let single = PromptBuilder.summaryMessages(
            conversation: conversation, transcript: transcript, language: language, length: length, template: template,
            userNotes: userNotes, systemPrompt: systemPrompt)
        if tokens(single) <= budget(contextWindow: contextWindow, instructionTokens: 0) { return .singlePass }
        let lines = lineTokens(transcript.segments, transcript: transcript)
        let map = PromptBuilder.mapMessages(
            conversation: conversation, transcript: transcript, chunk: [], part: 99, count: 99,
            previousSummary: previousSummaryAllowance, language: language)
        let chunkBudget = budget(contextWindow: contextWindow, instructionTokens: tokens(map))
        return .mapReduce(chunks(lines: lines, budget: chunkBudget).map { Array(transcript.segments[$0]) })
    }

    /// Consecutive groups of notes to reduce together, each fitting the budget when it can. A group holds at
    /// least two notes (one when only one is left), so each round shrinks the list; repeat until one group is left,
    /// whose reduce is the summary. `template` and `userNotes` as in `summaryPlan`. `systemPrompt`: the final reduce's
    /// custom prompt (nil = built-in); when set, the rounds are sized for the larger of it and the built-in General,
    /// `full` reduce the intermediate rounds use, since this call does not know which round is the last.
    public static func reduceGroups(
        notes: [String], conversation: Conversation, transcript: Transcript, language: OutputLanguage,
        length: AnswerLength = .full, template: SummaryTemplate? = nil, userNotes: String? = nil, contextWindow: Int,
        systemPrompt: String? = nil
    ) -> [[String]] {
        var instructionTokens = tokens(PromptBuilder.reduceMessages(
            conversation: conversation, transcript: transcript, notes: [], language: language,
            length: systemPrompt == nil ? length : .full, template: systemPrompt == nil ? template : nil,
            userNotes: userNotes))
        if let systemPrompt {
            instructionTokens = max(instructionTokens, tokens(PromptBuilder.reduceMessages(
                conversation: conversation, transcript: transcript, notes: [], language: language, userNotes: userNotes,
                systemPrompt: systemPrompt)))
        }
        let limit = budget(contextWindow: contextWindow, instructionTokens: instructionTokens)
        var groups: [[String]] = []
        var group: [String] = []
        var used = 0
        for note in notes {
            let cost = estimateTokens(note) + 3
            if group.count >= 2, used + cost > limit {
                groups.append(group)
                (group, used) = ([], 0)
            }
            group.append(note)
            used += cost
        }
        if !group.isEmpty { groups.append(group) }
        return groups
    }

    /// Index ranges of `lines` (token counts of consecutive turns), each within `budget` when possible: a turn is
    /// never split, so a turn larger than the budget is a chunk on its own. Each chunk after the first starts with
    /// the previous chunk's last turns, up to 10% of the budget (or its last turn when that is under 25%), and
    /// always adds at least one new turn.
    static func chunks(lines: [Int], budget: Int) -> [Range<Int>] {
        guard !lines.isEmpty else { return [] }
        let overlapLimit = Int(Double(budget) * overlap)
        var ranges: [Range<Int>] = []
        var start = 0
        while true {
            let covered = ranges.last?.upperBound ?? 0
            var end = start
            var used = 0
            while end < lines.count, end <= covered || used + lines[end] <= budget {
                used += lines[end]
                end += 1
            }
            ranges.append(start..<end)
            guard end < lines.count else { return ranges }
            var next = end
            var carried = 0
            while next - 1 > start, carried + lines[next - 1] <= overlapLimit {
                next -= 1
                carried += lines[next]
            }
            if next == end, end - 1 > start, lines[end - 1] <= budget / 4 { next = end - 1 }
            start = next
        }
    }

    // MARK: Q&A

    /// The transcript parts to send with a question: the whole transcript when it fits, else the BM25 top chunks
    /// that fit (next to the saved summary and the chat `history`), merged and in time order. `systemPrompt`: the
    /// user's custom chat prompt (nil = built-in), measured in place of the built-in instructions.
    public static func questionExcerpts(
        conversation: Conversation, transcript: Transcript, question: String, summary: String?, contextWindow: Int,
        history: [LLMMessage] = [], language: OutputLanguage? = nil, length: AnswerLength = .full,
        systemPrompt: String? = nil
    ) -> [[Transcript.Segment]] {
        var empty = transcript
        empty.segments = []
        let instructions = PromptBuilder.questionMessages(
            conversation: conversation, transcript: empty, excerpts: [], summary: summary, question: question,
            history: history, language: language, length: length, systemPrompt: systemPrompt)
        let limit = budget(contextWindow: contextWindow, instructionTokens: tokens(instructions))
        let lines = lineTokens(transcript.segments, transcript: transcript)
        if lines.reduce(0, +) <= limit { return [transcript.segments] }

        let ranges = chunks(lines: lines, budget: max(limit / 4, 1))
        let documents = ranges.map { range in
            transcript.segments[range].map(\.text).joined(separator: " ")
        }
        var picked = IndexSet()
        var used = 0
        for index in bm25Rank(query: question, documents: documents) {
            let cost = ranges[index].reduce(0) { $0 + lines[$1] }
            guard used + cost <= limit else { continue }
            picked.insert(integersIn: ranges[index])
            used += cost
        }
        return picked.rangeView.map { Array(transcript.segments[$0]) }
    }

    /// Indices of `documents`, best BM25 match for `query` first (k1 = 1.2, b = 0.75); ties keep document order.
    public static func bm25Rank(query: String, documents: [String]) -> [Int] {
        bm25Rank(queryTerms: terms(query), documents: documents.map(terms))
    }

    /// `bm25Rank(query:documents:)` over already tokenised (`terms`) query and documents.
    static func bm25Rank(queryTerms: [String], documents docs: [[String]]) -> [Int] {
        let averageLength = max(Double(docs.reduce(0) { $0 + $1.count }) / Double(max(docs.count, 1)), 1)
        var frequency: [String: Int] = [:]
        for doc in docs { for term in Set(doc) { frequency[term, default: 0] += 1 } }
        let queryTerms = Set(queryTerms)
        let count = Double(docs.count)
        let scores = docs.map { doc -> Double in
            var counts: [String: Int] = [:]
            for term in doc { counts[term, default: 0] += 1 }
            return queryTerms.reduce(0) { score, term in
                guard let tf = counts[term].map(Double.init), let df = frequency[term].map(Double.init) else { return score }
                let idf = log(1 + (count - df + 0.5) / (df + 0.5))
                return score + idf * tf * 2.2 / (tf + 1.2 * (0.25 + 0.75 * Double(doc.count) / averageLength))
            }
        }
        return scores.indices.sorted { (scores[$0], $1) > (scores[$1], $0) }
    }

    /// Lowercased NFC words split on anything that is not a letter, mark or digit. Diacritics are kept: Vietnamese
    /// tones tell words apart.
    static func terms(_ text: String) -> [String] {
        text.lowercased().precomposedStringWithCanonicalMapping
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .filter { !$0.isEmpty }
    }

    // MARK: Helpers

    private static func lineTokens(_ segments: [Transcript.Segment], transcript: Transcript) -> [Int] {
        segments.map { estimateTokens(PromptBuilder.line($0, transcript: transcript)) + 1 }
    }

    private static func tokens(_ messages: [LLMMessage]) -> Int {
        messages.reduce(0) { $0 + estimateTokens($1.content) }
    }
}
