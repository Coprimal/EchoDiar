using System.Text.Json.Serialization;

namespace EchoDiar.Core.Settings;

/// <summary>
/// The structure a summary is written in (Swift <c>SummaryTemplate</c>): a built-in template (General, One-on-one,
/// Standup, Interview, Sales call, Lecture), whose sections live with the prompt in EchoDiar.AI, or a user-made one,
/// whose <see cref="Instructions"/> the prompt follows. User templates are kept in <see cref="AppSettings.SummaryTemplates"/>
/// as <c>{"id", "name", "instructions"}</c> (the same JSON names as macOS); their ids are UUID strings, so they never
/// collide with a built-in id.
/// </summary>
public sealed record SummaryTemplate
{
    public const string GeneralID = "general";
    public const string OneOnOneID = "one-on-one";
    public const string StandupID = "standup";
    public const string InterviewID = "interview";
    public const string SalesCallID = "sales-call";
    public const string LectureID = "lecture";
    /// <summary>
    /// Saved with a summary written with the user's own summary prompt (<see cref="AppSettings.CustomPrompts"/>). Not a
    /// template: <see cref="Resolve"/> reads it as General.
    /// </summary>
    public const string CustomPromptID = "custom-prompt";

    /// <summary>
    /// The built-in templates, General first. Their English names are placeholders: the app shows localized names.
    /// Their instructions are empty: their sections are in the summary prompt.
    /// </summary>
    public static readonly IReadOnlyList<SummaryTemplate> BuiltIns =
    [
        new() { Id = GeneralID, Name = "General", Instructions = "" },
        new() { Id = OneOnOneID, Name = "One-on-one", Instructions = "" },
        new() { Id = StandupID, Name = "Standup", Instructions = "" },
        new() { Id = InterviewID, Name = "Interview", Instructions = "" },
        new() { Id = SalesCallID, Name = "Sales call", Instructions = "" },
        new() { Id = LectureID, Name = "Lecture", Instructions = "" },
    ];

    public static readonly SummaryTemplate General = BuiltIns[0];

    [JsonPropertyName("id")] public required string Id { get; set; }
    [JsonPropertyName("name")] public required string Name { get; set; }
    /// <summary>A user template's own instructions (sections and what goes in them); empty for a built-in.</summary>
    [JsonPropertyName("instructions")] public required string Instructions { get; set; }

    /// <summary>One of the built-in ids. Computed, never written.</summary>
    [JsonIgnore] public bool IsBuiltIn => BuiltIns.Any(t => t.Id == Id);

    /// <summary>
    /// The built-in or user template with <paramref name="id"/> (built-ins first); General for null or an unknown id (a
    /// deleted user template, or one made on the other OS).
    /// </summary>
    public static SummaryTemplate Resolve(string? id, IReadOnlyList<SummaryTemplate> userTemplates)
    {
        if (id is null) return General;
        return BuiltIns.FirstOrDefault(t => t.Id == id) ?? userTemplates.FirstOrDefault(t => t.Id == id) ?? General;
    }
}
