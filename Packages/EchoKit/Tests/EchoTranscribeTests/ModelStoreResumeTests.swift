@testable import EchoTranscribe
import Testing

/// Guards the resume contract of a model download, decided from the response before any byte of the body is written
/// to the `.part`: 206 continues the file only while bytes are missing (an empty `.part` too, as the writer still
/// checks the `Content-Range` start), 200 is the whole file and starts it again, 416 on a full `.part` sends it to
/// verification. Anything else writes nothing: a 206 on a `.part` already at or past the expected size, a 416 that
/// does not match it, a redirect that reached the delegate, a client or a server error.
struct ModelStoreResumeTests {
    private static let expected: Int64 = 1_000

    @Test(arguments: [
        (206, Int64(1), ModelStore.ResumeStep.append),
        (206, Int64(500), .append),
        (206, Int64(999), .append),
        (206, Int64(0), .append),
        (206, Int64(1_000), .fail),
        (206, Int64(1_500), .fail),
        (200, Int64(0), .restart),
        (200, Int64(500), .restart),
        (200, Int64(1_000), .restart),
        (416, Int64(1_000), .complete),
        (416, Int64(0), .fail),
        (416, Int64(999), .fail),
        (416, Int64(1_001), .fail),
        (204, Int64(500), .fail),
        (302, Int64(500), .fail),
        (404, Int64(0), .fail),
        (404, Int64(500), .fail),
        (500, Int64(500), .fail),
        (503, Int64(0), .fail),
    ])
    func decision(status: Int, partialBytes: Int64, step: ModelStore.ResumeStep) {
        #expect(ModelStore.resumeStep(status: status, partialBytes: partialBytes, expected: Self.expected) == step)
    }
}
