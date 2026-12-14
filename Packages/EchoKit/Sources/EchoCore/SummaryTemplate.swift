import Foundation

/// The structure a summary is written in: a built-in template (General, One-on-one, Standup, Interview, Sales call,
/// Lecture), whose sections live with the prompt in EchoAI, or a user-made one, whose `instructions` the prompt
/// follows. User templates are kept in `AppSettings.summaryTemplates` as `{"id", "name", "instructions"}` (the Windows
/// twin uses the same JSON names); their ids are UUID strings, so they never collide with a built-in id.
public struct SummaryTemplate: Codable, Hashable, Sendable, Identifiable {
    public static let generalID = "general"
    public static let oneOnOneID = "one-on-one"
    public static let standupID = "standup"
    public static let interviewID = "interview"
    public static let salesCallID = "sales-call"
    public static let lectureID = "lecture"
    /// Saved with a summary written with the user's own summary prompt (`AppSettings.customPrompts.summary`). Not a
    /// template: `resolve` reads it as General.
    public static let customPromptID = "custom-prompt"

    /// The built-in templates, General first. Their English `name`s are placeholders: the app shows localized names.
    /// Their `instructions` are empty: their sections are in the summary prompt.
    public static let builtIns = [
        SummaryTemplate(id: generalID, name: "General", instructions: ""),
        SummaryTemplate(id: oneOnOneID, name: "One-on-one", instructions: ""),
        SummaryTemplate(id: standupID, name: "Standup", instructions: ""),
        SummaryTemplate(id: interviewID, name: "Interview", instructions: ""),
        SummaryTemplate(id: salesCallID, name: "Sales call", instructions: ""),
        SummaryTemplate(id: lectureID, name: "Lecture", instructions: ""),
    ]

    public static let general = builtIns[0]

    public var id: String
    public var name: String
    /// A user template's own instructions (sections and what goes in them); empty for a built-in.
    public var instructions: String

    /// `id`: a new UUID string by default (a new user template).
    public init(id: String = UUID().uuidString, name: String, instructions: String) {
        self.id = id
        self.name = name
        self.instructions = instructions
    }

    /// One of the built-in ids. Computed, never encoded.
    public var isBuiltIn: Bool { Self.builtIns.contains { $0.id == id } }

    /// The built-in or user template with `id` (built-ins first); General for nil or an unknown id (a deleted user
    /// template, or one made on the other OS).
    public static func resolve(id: String?, userTemplates: [SummaryTemplate]) -> SummaryTemplate {
        guard let id else { return general }
        return builtIns.first { $0.id == id } ?? userTemplates.first { $0.id == id } ?? general
    }
}
