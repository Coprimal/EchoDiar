import Foundation

/// A route of the `echodiar://` URL scheme. Any web page or app can open such a URL, so only these exact forms route
/// (the Windows twin `AppUrl.cs` follows the same rules):
/// - `echodiar://record/start`, `echodiar://record/stop`, `echodiar://record/toggle`: no query, no fragment.
/// - `echodiar://open?id=<uuid>`: exactly one query item, `id`, holding a UUID in its 36-character form (any case);
///   no path, or the path `/` alone (`echodiar://open/?id=<uuid>`: Windows protocol activation canonicalizes an empty
///   path to `/`, so both apps take that form too), no fragment.
///
/// The scheme is matched case-insensitively (RFC 3986); the host and path are compared exactly, as written
/// (percent-encoded, case-sensitive). No user, password or port. Anything else is nil. Whether a recording route
/// may act is the caller's decision (`AppSettings.urlRecordingCommandsEnabled`).
public enum AppURL: Equatable, Sendable {
    case startRecording, stopRecording, toggleRecording
    case open(UUID)

    public init?(url: URL) {
        guard let components = URLComponents(url: url, resolvingAgainstBaseURL: false),
              components.scheme?.lowercased() == "echodiar", components.percentEncodedUser == nil,
              components.percentEncodedPassword == nil, components.port == nil,
              components.percentEncodedFragment == nil else { return nil }
        switch (components.percentEncodedHost, components.percentEncodedPath) {
        case ("record", let path):
            guard components.percentEncodedQuery == nil else { return nil }
            switch path {
            case "/start": self = .startRecording
            case "/stop": self = .stopRecording
            case "/toggle": self = .toggleRecording
            default: return nil
            }
        case ("open", ""), ("open", "/"):
            guard let items = components.percentEncodedQueryItems, items.count == 1, items[0].name == "id",
                  let value = items[0].value, value.utf8.count == 36,
                  let id = UUID(uuidString: value) else { return nil }
            self = .open(id)
        default:
            return nil
        }
    }
}
