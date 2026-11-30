import EchoCore
import Foundation
import Testing

/// Guards the `echodiar://` routes (security: any web page can open such a URL, so only these exact forms route and an
/// id is a UUID or nothing). Windows `AppUrlTests` uses the same URLs and expectations.
struct AppURLTests {
    @Test(arguments: [
        ("echodiar://record/start", AppURL.startRecording),
        ("echodiar://record/stop", AppURL.stopRecording),
        ("echodiar://record/toggle", AppURL.toggleRecording),
        // The scheme is case-insensitive.
        ("ECHODIAR://record/start", AppURL.startRecording),
        ("echodiar://open?id=6f1c2b3a-0000-4000-8000-000000000001",
         AppURL.open(UUID(uuidString: "6f1c2b3a-0000-4000-8000-000000000001")!)),
        ("echodiar://open?id=6F1C2B3A-0000-4000-8000-000000000001",
         AppURL.open(UUID(uuidString: "6f1c2b3a-0000-4000-8000-000000000001")!)),
        // Windows protocol activation hands the app an empty path as "/".
        ("echodiar://open/?id=6f1c2b3a-0000-4000-8000-000000000001",
         AppURL.open(UUID(uuidString: "6f1c2b3a-0000-4000-8000-000000000001")!)),
    ])
    func validRoutes(url: String, expected: AppURL) throws {
        #expect(AppURL(url: try #require(URL(string: url))) == expected)
    }

    @Test(arguments: [
        "echodiar://Record/start", "echodiar:record/start", "echodiar://record/start/x", "echodiar://record/start/",
        "echodiar://record", "echodiar://record/pause", "echodiar://record/start?x=1", "echodiar://open",
        "echodiar://open?id=../x", "echodiar://open?id=6f1c2b3a",
        "echodiar://record/toggle/", "echodiar://open//?id=6f1c2b3a-0000-4000-8000-000000000001",
        "echodiar://open/x?id=6f1c2b3a-0000-4000-8000-000000000001",
        "echodiar://open?id=6f1c2b3a-0000-4000-8000-000000000001&id=6f1c2b3a-0000-4000-8000-000000000002",
        "echodiar://open?id=6f1c2b3a-0000-4000-8000-000000000001&x=1", "https://record/start", "echodiar://",
    ])
    func otherURLsAreNil(url: String) throws {
        #expect(AppURL(url: try #require(URL(string: url))) == nil)
    }
}
