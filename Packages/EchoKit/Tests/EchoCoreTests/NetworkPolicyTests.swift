import EchoCore
import Foundation
import Testing

/// Guards the Offline mode host check: offline, only loopback hosts pass, by exact match (never a suffix or prefix).
/// Calls only the pure function, never the process-wide switch, so it is safe beside parallel suites.
struct NetworkPolicyTests {
    @Test(arguments: [
        // Loopback is allowed offline.
        ("http://localhost:11434/api/chat", true, true),
        ("http://127.0.0.1:8080/v1", true, true),
        ("http://127.5.6.7", true, true),
        ("http://[::1]:11434/api/tags", true, true),
        // Any other host is refused offline, look-alikes included.
        ("https://huggingface.co/api/models", true, false),
        ("http://localhost.evil.com", true, false),
        ("http://127.0.0.1.evil.com", true, false),
        ("http://128.0.0.1", true, false),
        // A leading zero reads as octal to some resolvers (0127 = 87).
        ("http://0127.0.0.1", true, false),
        // No host at all is refused offline.
        ("file:///tmp/model.bin", true, false),
        // Online, everything is allowed.
        ("https://huggingface.co/api/models", false, true),
        ("http://localhost.evil.com", false, true),
        ("http://localhost:11434", false, true),
    ] as [(String, Bool, Bool)])
    func allows(url: String, offline: Bool, expected: Bool) throws {
        let url = try #require(URL(string: url))
        #expect(NetworkPolicy.allows(url, offline: offline) == expected)
    }
}
