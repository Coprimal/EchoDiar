import Foundation
import Synchronization

/// Offline mode: one process-wide switch plus a pure host check that every HTTP / WebSocket request point runs
/// before it connects. Offline, only loopback hosts pass (`localhost`, 127.0.0.0/8, `::1`), so local servers
/// such as Ollama keep working while nothing leaves the machine.
public enum NetworkPolicy {
    private static let state = Mutex(false)

    /// Whether Offline mode is on, process-wide. Request points read it; tests call `allows(_:offline:)` instead.
    public static var offline: Bool {
        get { state.withLock { $0 } }
        set { state.withLock { $0 = newValue } }
    }

    /// Whether a request to `url` may go out. Online, every URL may. Offline, only an exact loopback host may:
    /// `localhost`, a dotted-decimal IPv4 address in 127.0.0.0/8 or `::1`. Never a suffix or prefix match
    /// (`localhost.evil.com` is refused), and a URL without a host is refused.
    public static func allows(_ url: URL, offline: Bool) -> Bool {
        guard offline else { return true }
        guard var host = url.host?.lowercased(), !host.isEmpty else { return false }
        if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
        return host == "localhost" || host == "::1" || isLoopbackIPv4(host)
    }

    /// Exactly four decimal parts, each 0-255 without a sign or leading zero, the first 127. Stricter than the
    /// system resolver on purpose: shorthand (`127.1`) and octal-looking (`0127.0.0.1`) forms are refused.
    private static func isLoopbackIPv4(_ host: String) -> Bool {
        let parts = host.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 4 else { return false }
        for part in parts {
            guard (1...3).contains(part.count), part.allSatisfy({ $0.isASCII && $0.isNumber }),
                  part == "0" || part.first != "0", let value = Int(part), value <= 255
            else { return false }
        }
        return parts[0] == "127"
    }
}

public enum NetworkPolicyError: Error, LocalizedError {
    /// A request to `host` was refused because Offline mode is on. For egress without a URL (a CLI provider, a
    /// system asset download), `host` names what was refused instead.
    case offline(host: String)

    public var errorDescription: String? {
        switch self {
        case .offline(let host): "Offline mode is on: EchoDiar did not connect to \(host)."
        }
    }
}
