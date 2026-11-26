import EchoAI
import Testing

/// Guards KV-snapshot reuse: a snapshot is restored only when the new prompt starts with exactly its tokens and has
/// more to feed. A wrong reuse answers from another context.
struct PromptPrefixTests {
    /// system 1-3, transcript 10-14 (the cached context part, end of the snapshot).
    private static let snapshot = [1, 2, 3, 10, 11, 12, 13, 14]
    private static let question = [20, 21, 22]

    @Test(arguments: [
        ("same context part", snapshot + question, snapshot.count),
        ("different system message", [9, 2, 3, 10, 11, 12, 13, 14] + question, 0),
        ("different transcript", [1, 2, 3, 10, 11, 99, 13, 14] + question, 0),
        ("nothing new to feed", snapshot, 0),
        ("prompt shorter than snapshot", Array(snapshot.prefix(5)), 0),
    ])
    func reusesOnlyAnExactStrictPrefix(_ name: String, prompt: [Int], expected: Int) {
        #expect(PromptPrefix.reusableLength(snapshot: Self.snapshot, prompt: prompt) == expected, "\(name)")
    }

    @Test
    func emptySnapshotIsNoReuse() {
        #expect(PromptPrefix.reusableLength(snapshot: [], prompt: Self.question) == 0)
    }
}
