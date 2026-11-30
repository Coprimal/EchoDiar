/// When a saved KV-cache snapshot can be reused for a new prompt. The snapshot holds the model state after the
/// tokens of the prompt up to the stable boundary (end of the cached context part of
/// `PromptBuilder.questionMessages`); hybrid caches cannot be trimmed, so reuse is all of the snapshot or nothing.
public enum PromptPrefix {
    /// `snapshot.count` when `prompt` starts with exactly `snapshot` and has tokens left to feed, else 0 (no reuse).
    public static func reusableLength(snapshot: [Int], prompt: [Int]) -> Int {
        guard !snapshot.isEmpty, prompt.count > snapshot.count, prompt.starts(with: snapshot) else { return 0 }
        return snapshot.count
    }
}
