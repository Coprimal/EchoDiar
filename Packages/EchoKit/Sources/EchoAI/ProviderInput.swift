import EchoCore
import Foundation

/// The checks Settings › AI Providers makes on what the user types in a provider's card: its base URL (this Mac or
/// not, the key sent in clear, the `/v1` hint) and its extra headers. As on Windows (`ProviderInput.cs`).
public enum ProviderInput {
    /// Header names (lowercased) that carry a key: refused in the extra headers, which are saved in settings.json
    /// (keys go to the Keychain through the API key field).
    static let keyHeaders: Set<String> = [
        "authorization", "proxy-authorization", "x-api-key", "api-key", "x-goog-api-key", "xi-api-key",
    ]

    /// Whether the key would go over plain http to another machine: `config` sends a key (`hasKey`: one is saved or
    /// being typed) and its base URL is `http://` to a host that is not this Mac.
    public static func sendsKeyInClear(_ config: ProviderConfig, hasKey: Bool) -> Bool {
        guard config.authStyle != .none, hasKey, let url = url(config.baseURL), url.scheme?.lowercased() == "http",
              url.host()?.isEmpty == false else { return false }
        return !isLoopback(baseURL: config.baseURL)
    }

    /// Whether `baseURL`'s host is this Mac: localhost, 127.0.0.0/8 or ::1. Anything else, a trailing dot or a short
    /// IPv4 form (127.1) included, counts as another machine (fail-safe: it warns).
    public static func isLoopback(baseURL: String) -> Bool {
        guard let host = url(baseURL)?.host()?.lowercased() else { return false }
        let bare = host.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        if bare == "localhost" || bare == "::1" { return true }
        let octets = bare.split(separator: ".", omittingEmptySubsequences: false)
        return octets.count == 4 && octets[0] == "127" && octets.allSatisfy { UInt8($0) != nil }
    }

    /// Whether a failure of `config` is worth the "ends with /v1" hint: an HTTP 404 from a local host or a custom
    /// endpoint whose base URL path does not end with `/v1`.
    public static func suggestsV1(_ config: ProviderConfig, _ error: any Error) -> Bool {
        guard case LLMError.httpStatus(404, _) = error, config.kind == .local || config.preset == nil,
              let url = url(config.baseURL) else { return false }
        // `path()` drops no trailing slash.
        var path = url.path().lowercased()
        while path.hasSuffix("/") { path.removeLast() }
        return !path.hasSuffix("/v1")
    }

    /// The extra headers typed one per line as `Name: value`: lines without a valid header name are skipped, and the
    /// names of lines that carry a key (`keyHeaders`) are returned in `refused` instead.
    public static func parseHeaders(_ text: String) -> (headers: [String: String], refused: [String]) {
        var headers: [String: String] = [:]
        var refused: [String] = []
        for line in text.split(whereSeparator: \.isNewline) {
            guard let colon = line.firstIndex(of: ":") else { continue }
            let name = line[..<colon].trimmingCharacters(in: .whitespaces)
            guard !name.isEmpty, name.utf8.allSatisfy({ $0 > 0x20 && $0 < 0x7F && !separators.contains($0) }) else {
                continue
            }
            let sameName = { (other: String) in other.caseInsensitiveCompare(name) == .orderedSame }
            if keyHeaders.contains(name.lowercased()) {
                if !refused.contains(where: sameName) { refused.append(name) }
                continue
            }
            let value = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            headers[headers.keys.first(where: sameName) ?? name] = value
        }
        return (headers, refused)
    }

    /// RFC 9110's delimiters, which no header name has.
    private static let separators = Set(#"()<>@,;:\"/[]?={}"#.utf8)

    private static func url(_ text: String) -> URL? {
        URL(string: text.trimmingCharacters(in: .whitespacesAndNewlines))
    }
}
