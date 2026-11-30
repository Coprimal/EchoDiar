import EchoCore
import Foundation
import Speech

/// The one place Apple Speech downloads language assets, for both the batch and the live path. Offline mode refuses
/// a download; assets already installed need none, so they keep working offline.
@available(macOS 26, *)
enum AppleSpeechAssets {
    /// What `NetworkPolicyError.offline` names when a download is refused.
    static let offlineLabel = "Apple speech assets"

    /// Installs the assets `transcriber` needs when they are missing; returns at once when they are installed. The
    /// locale must be reserved first (the status reads `.supported` until then). `preparing` runs just before a
    /// download starts and `progress` gets its 0...1. Offline, a needed download throws `NetworkPolicyError.offline`.
    static func installIfMissing(
        for transcriber: SpeechTranscriber, preparing: () -> Void = {},
        progress: @escaping @Sendable (Double) -> Void = { _ in }
    ) async throws {
        guard let request = try await AssetInventory.assetInstallationRequest(supporting: [transcriber]) else { return }
        if NetworkPolicy.offline { throw NetworkPolicyError.offline(host: offlineLabel) }
        preparing()
        let observation = request.progress.observe(\.fractionCompleted) { value, _ in progress(value.fractionCompleted) }
        defer { observation.invalidate() }
        try await request.downloadAndInstall()
    }
}
