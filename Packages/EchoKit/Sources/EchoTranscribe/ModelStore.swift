import CryptoKit
import EchoCore
import FluidAudio
import Foundation
import os

public struct ModelDownloadProgress: Sendable {
    public var completedBytes: Int64
    public var totalBytes: Int64
    /// Repo path of the file being fetched.
    public var file: String

    public var fraction: Double {
        totalBytes > 0 ? min(1, Double(completedBytes) / Double(totalBytes)) : 0
    }
}

public enum ModelStoreError: Error, LocalizedError {
    case unknownModel(String)
    case notDownloadable(String)
    case unsupportedLayout(String)
    case allowlistMissesRequired(String, [String])
    case unsafePath(String)
    case listingFailed(String)
    case noFiles(String)
    case missingTokenizerFile(String)
    case httpStatus(Int, String)
    case sizeMismatch(String)
    case checksumMismatch(String)
    case insufficientSpace(needed: Int64, available: Int64)
    /// A file kept stalling or failing on the network for all its tries; the partial download is kept.
    case stalled(String)
    /// `ModelStore.interrupt` stopped the download (e.g. Offline mode turned on); the partial download is kept.
    case interrupted(String)
    /// The entry is already downloading through this store.
    case alreadyDownloading(String)

    public var errorDescription: String? {
        switch self {
        case .unknownModel(let id): "\(id) is not in the model catalog."
        case .notDownloadable(let id): "\(id) is a system model and cannot be downloaded."
        case .unsupportedLayout(let id): "\(id) has no known folder layout."
        case .allowlistMissesRequired(let id, let names):
            "The file list of \(id) misses files FluidAudio requires: \(names.joined(separator: ", "))."
        case .unsafePath(let path): "Refusing unsafe model path \(path)."
        case .listingFailed(let detail): "Could not list the model files (\(detail))."
        case .noFiles(let id): "No files to download for \(id)."
        case .missingTokenizerFile(let name): "The tokenizer repo has no \(name)."
        case .httpStatus(let code, let path): "HTTP \(code) while downloading \(path)."
        case .sizeMismatch(let path): "Size mismatch for \(path)."
        case .checksumMismatch(let path): "SHA-256 mismatch for \(path)."
        case .insufficientSpace(let needed, let available):
            "Not enough disk space: \(needed / 1_048_576) MiB needed, \(available / 1_048_576) MiB available."
        case .stalled(let path):
            "The download of \(path) kept stopping. Download again to continue where it stopped."
        case .interrupted:
            "Download paused. Download again to continue where it stopped."
        case .alreadyDownloading(let id): "\(id) is already downloading."
        }
    }
}

/// Opt-in downloads of catalog models into `Models/<id>/`, in the folder layout each loader expects.
/// Only catalog repos at their pinned revisions are fetched; nothing else in the app downloads models.
public final class ModelStore: Sendable {
    public static var defaultRoot: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("EchoDiar", isDirectory: true)
            .appendingPathComponent("Models", isDirectory: true)
    }

    public let root: URL
    /// Runs after a successful download at `.utility` QoS (e.g. a CoreML compile); nil = no prewarm.
    private let prewarm: (@Sendable (String) async -> Void)?
    private let session = URLSession(configuration: .ephemeral)
    /// Running downloads by catalog id; true once `interrupt` asked it to stop.
    private let running = OSAllocatedUnfairLock<[String: Bool]>(initialState: [:])

    public init(root: URL = ModelStore.defaultRoot, prewarm: (@Sendable (String) async -> Void)? = nil) {
        // FluidAudio must never download on its own; ModelStore is the only downloader.
        ModelHub.offlineMode = true
        self.root = root
        self.prewarm = prewarm
    }

    // MARK: - Layout

    /// The folder each loader expects; nil for system entries and unknown ids.
    public func folder(for entryID: String) -> URL? {
        guard let entry = ModelCatalog.entry(id: entryID), entry.repo != nil else { return nil }
        let base = root.appendingPathComponent(entry.id, isDirectory: true)
        switch entry.runtime {
        case .whisperKit, .speechSwift, .mlx:
            return base
        case .fluidAudio:
            guard let repo = fluidRepo(entry) else { return nil }
            switch repo {
            case .diarizer, .nemotron3Diarization: return base
            default: return base.appendingPathComponent(repo.folderName, isDirectory: true)
            }
        case .appleSpeech, .foundationModels:
            return nil
        }
    }

    /// Where repo files land under `Models/<id>/`: `base` components are prepended after `strip` is removed.
    private struct Layout {
        var base: [String]
        var strip: [String]
    }

    private func layout(_ entry: ModelEntry) -> Layout? {
        let subfolder = entry.subfolder.flatMap(components) ?? []
        switch entry.runtime {
        case .whisperKit, .speechSwift, .mlx:
            return Layout(base: [], strip: subfolder)
        case .fluidAudio:
            guard let repo = fluidRepo(entry) else { return nil }
            // Nemotron 3 diarization keeps the HF layout (`split/` + root `.bin` assets); the others go under
            // `Repo.folderName`.
            if repo == .nemotron3Diarization { return Layout(base: [], strip: []) }
            return Layout(base: components(repo.folderName) ?? [], strip: subfolder)
        case .appleSpeech, .foundationModels:
            return nil
        }
    }

    private func fluidRepo(_ entry: ModelEntry) -> Repo? {
        guard entry.runtime == .fluidAudio, let repo = entry.repo else { return nil }
        return Repo(rawValue: repo)
    }

    /// Path components relative to `Models/<id>/` for a repo path, or nil when it is outside the layout.
    private func destination(_ repoPath: [String], _ layout: Layout) -> [String]? {
        guard repoPath.starts(with: layout.strip) else { return nil }
        let relative = Array(repoPath.dropFirst(layout.strip.count))
        return relative.isEmpty && layout.base.isEmpty ? nil : layout.base + relative
    }

    /// Whole-component path split; nil for empty, `.`, `..` or trailing-dot/space components (Windows would rewrite
    /// those; refused here too for parity) or absolute paths.
    private func components(_ path: String) -> [String]? {
        guard !path.isEmpty, !path.hasPrefix("/") else { return nil }
        let parts = path.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        guard parts.allSatisfy({
            !$0.isEmpty && $0 != "." && $0 != ".." && !$0.contains("\0") && !$0.hasSuffix(".") && !$0.hasSuffix(" ")
        }) else { return nil }
        return parts
    }

    /// `base/components`, or nil when it resolves outside `base` or crosses a symlink.
    private func safeURL(_ parts: [String], in base: URL) -> URL? {
        let url = parts.reduce(base) { $0.appendingPathComponent($1) }
        let basePath = base.standardizedFileURL.path
        guard url.standardizedFileURL.path.hasPrefix(basePath + "/") else { return nil }
        var check = url.deletingLastPathComponent()
        while check.standardizedFileURL.path.hasPrefix(basePath + "/") {
            if (try? check.resourceValues(forKeys: [.isSymbolicLinkKey]))?.isSymbolicLink == true { return nil }
            check = check.deletingLastPathComponent()
        }
        return url
    }

    private func allowlist(_ entry: ModelEntry) -> [[String]] {
        if let files = entry.files { return files.compactMap(components) }
        return entry.subfolder.flatMap(components).map { [$0] } ?? []
    }

    private func isAllowed(_ path: [String], _ allowlist: [[String]]) -> Bool {
        allowlist.isEmpty || allowlist.contains { path.starts(with: $0) }
    }

    /// Repo paths FluidAudio's loader needs, from its public names (`getRequiredModelNames` is internal).
    private func fluidRequired(_ entry: ModelEntry) -> [String]? {
        guard let repo = fluidRepo(entry) else { return nil }
        switch repo {
        case .diarizer:
            return Array(ModelNames.OfflineDiarizer.requiredModels)
        case .parakeetV3:
            return Array(ModelNames.ASR.requiredModelsV3(precision: .int8)) + [ModelNames.ASR.vocabularyFile]
        case .parakeetUltra:
            return Array(ModelNames.ASR.requiredModelsV3()) + [ModelNames.ASR.vocabularyFile]
        case .nemotron3Diarization:
            // Not `ModelNames.Nemotron3.requiredAssets`: only split-graph presets need the projection.
            guard let config = SpeakerDiarizer.nemotronConfig(for: entry.id) else { return nil }
            let projection = config.splitGraph ? [ModelNames.Nemotron3.preEncodeProjectionFile] : []
            return [config.modelFileName, ModelNames.Nemotron3.silenceEmbeddingFile] + projection
        default:
            return nil
        }
    }

    private func checkFluidCoverage(_ entry: ModelEntry) throws {
        guard let required = fluidRequired(entry) else { throw ModelStoreError.unsupportedLayout(entry.id) }
        let allowed = allowlist(entry)
        let missing = required.filter { name in
            guard let parts = components(name) else { return true }
            return !(entry.files != nil && isAllowed(parts, allowed))
        }
        guard missing.isEmpty else { throw ModelStoreError.allowlistMissesRequired(entry.id, missing.sorted()) }
    }

    // MARK: - Installed state

    /// All allowlisted files are in place (plus `tokenizer.json` for WhisperKit and FluidAudio's required names).
    public func isInstalled(_ entryID: String) -> Bool {
        guard let entry = ModelCatalog.entry(id: entryID), entry.repo != nil, let entryLayout = layout(entry) else {
            return false
        }
        let base = root.appendingPathComponent(entry.id, isDirectory: true)
        var required: [[String]] = []
        if entry.files != nil {
            required += allowlist(entry)
        } else if entry.runtime == .whisperKit {
            required += [["AudioEncoder.mlmodelc"], ["MelSpectrogram.mlmodelc"], ["TextDecoder.mlmodelc"]]
                .map { (entry.subfolder.flatMap(components) ?? []) + $0 }
        }
        required += (fluidRequired(entry) ?? []).compactMap(components)
        var paths = required.compactMap { destination($0, entryLayout) }
        if entry.runtime == .whisperKit { paths.append(["tokenizer.json"]) }
        guard !paths.isEmpty else { return false }
        return paths.allSatisfy { parts in
            guard let url = safeURL(parts, in: base) else { return false }
            return FileManager.default.fileExists(atPath: url.path)
        }
    }

    /// Bytes on disk under `Models/<id>/`.
    public func installedSize(_ entryID: String) -> Int64 {
        guard ModelCatalog.entry(id: entryID) != nil else { return 0 }
        return Self.size(of: root.appendingPathComponent(entryID, isDirectory: true))
    }

    /// Bytes of all installed models (partial downloads excluded).
    public func totalSize() -> Int64 {
        let folders = (try? FileManager.default.contentsOfDirectory(
            at: root, includingPropertiesForKeys: nil, options: [.skipsHiddenFiles])) ?? []
        return folders.reduce(0) { $0 + Self.size(of: $1) }
    }

    private static func size(of folder: URL) -> Int64 {
        let keys: [URLResourceKey] = [.isRegularFileKey, .fileSizeKey]
        guard let enumerator = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: keys) else {
            return 0
        }
        var total: Int64 = 0
        for case let url as URL in enumerator {
            guard let values = try? url.resourceValues(forKeys: Set(keys)), values.isRegularFile == true else { continue }
            total += Int64(values.fileSize ?? 0)
        }
        return total
    }

    // MARK: - Delete

    /// Removes `Models/<id>/` and any partial download.
    public func delete(_ entryID: String) throws {
        guard ModelCatalog.entry(id: entryID) != nil else { throw ModelStoreError.unknownModel(entryID) }
        let fm = FileManager.default
        for url in [root.appendingPathComponent(entryID, isDirectory: true), partialFolder(entryID)]
        where fm.fileExists(atPath: url.path) {
            try fm.removeItem(at: url)
        }
    }

    public func partialFolder(_ entryID: String) -> URL {
        root.appendingPathComponent(".partial-\(entryID)", isDirectory: true)
    }

    /// Stops a running download of `entryID` for a network-type reason (e.g. Offline mode turned on): it throws
    /// `ModelStoreError.interrupted` and keeps its partial download, so the next `download` resumes. A user Cancel
    /// cancels the download's task instead, which removes the partial. Does nothing when `entryID` is not downloading.
    public func interrupt(_ entryID: String) {
        running.withLock { if $0[entryID] != nil { $0[entryID] = true } }
    }

    private func isInterrupted(_ entryID: String) -> Bool {
        running.withLock { $0[entryID] == true }
    }

    private func checkInterrupt(_ entryID: String) throws {
        if isInterrupted(entryID) { throw ModelStoreError.interrupted(entryID) }
    }

    // MARK: - Download

    private struct RemoteFile: Sendable {
        var repo: String
        var revision: String
        var path: String
        var destination: [String]
        var size: Int64
        var sha256: String?
    }

    private struct TreeEntry: Decodable {
        struct LFS: Decodable { var oid: String }
        var type: String
        var path: String
        var size: Int64?
        var lfs: LFS?
    }

    /// Downloads a catalog entry at its pinned revision into `.partial-<id>`, verifies it, then moves it to
    /// `Models/<id>/`. The partial folder survives a failure, an `interrupt` and an app quit, so the next download
    /// resumes it (its `.revision` marker must match the pinned revisions, otherwise it starts fresh); cancelling the
    /// task (a user Cancel) removes it and throws `CancellationError`.
    public func download(
        _ entryID: String, progress: @escaping @Sendable (ModelDownloadProgress) -> Void = { _ in }
    ) async throws {
        guard let entry = ModelCatalog.entry(id: entryID) else { throw ModelStoreError.unknownModel(entryID) }
        guard let repo = entry.repo, let revision = entry.revision else {
            throw ModelStoreError.notDownloadable(entryID)
        }
        guard let entryLayout = layout(entry) else { throw ModelStoreError.unsupportedLayout(entryID) }
        if entry.runtime == .fluidAudio { try checkFluidCoverage(entry) }

        let fm = FileManager.default
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        let partial = partialFolder(entryID)
        let staging = partial.appendingPathComponent(entryID, isDirectory: true)
        let marker = partial.appendingPathComponent(".revision")
        let pin = revision + "\n" + (entry.tokenizerRevision ?? "")
        // A second download of the same entry would share its `.partial-<id>` folder.
        let started = running.withLock { state in
            guard state[entryID] == nil else { return false }
            state[entryID] = false
            return true
        }
        guard started else { throw ModelStoreError.alreadyDownloading(entryID) }
        defer { running.withLock { $0[entryID] = nil } }
        do {
            // Files of another pinned revision are never resumed.
            if (try? String(contentsOf: marker, encoding: .utf8)) != pin { try? fm.removeItem(at: partial) }
            try fm.createDirectory(at: staging, withIntermediateDirectories: true)
            try Data(pin.utf8).write(to: marker, options: .atomic)
            let allowed = allowlist(entry)
            var files = try await list(repo: repo, revision: revision, path: entry.subfolder).compactMap { item in
                try remoteFile(item, repo: repo, revision: revision, allowlist: allowed, layout: entryLayout)
            }
            if let tokenizerRepo = entry.tokenizerRepo, let tokenizerRevision = entry.tokenizerRevision {
                files += try await tokenizerFiles(repo: tokenizerRepo, revision: tokenizerRevision)
            }
            guard !files.isEmpty else { throw ModelStoreError.noFiles(entryID) }
            // A listed file named like another one's download in progress would be resumed from it.
            if let named = files.first(where: { $0.destination.last?.lowercased().hasSuffix(".part") == true }) {
                throw ModelStoreError.unsafePath(named.path)
            }
            let total = files.reduce(0) { $0 + $1.size }
            // Bytes already downloaded need no new space.
            try checkSpace(needed: max(0, total + total / 10 - Self.size(of: partial)))

            var done: Int64 = 0
            for file in files {
                try Task.checkCancellation()
                try checkInterrupt(entryID)
                guard let url = safeURL(file.destination, in: staging) else {
                    throw ModelStoreError.unsafePath(file.path)
                }
                progress(ModelDownloadProgress(completedBytes: done, totalBytes: total, file: file.path))
                let before = done
                try await fetch(file, entryID: entryID, to: url) { bytes in
                    progress(ModelDownloadProgress(completedBytes: before + bytes, totalBytes: total, file: file.path))
                }
                done += file.size
            }
            progress(ModelDownloadProgress(completedBytes: done, totalBytes: total, file: ""))

            if fluidRepo(entry) == .diarizer {
                let marker = staging.appendingPathComponent(Repo.diarizer.folderName, isDirectory: true)
                    .appendingPathComponent(".fluidaudio-revision")
                try Data(revision.utf8).write(to: marker, options: .atomic)
            }
            try Task.checkCancellation()
            let final = root.appendingPathComponent(entryID, isDirectory: true)
            if fm.fileExists(atPath: final.path) { try fm.removeItem(at: final) }
            try fm.moveItem(at: staging, to: final)
            try? fm.removeItem(at: partial)
        } catch {
            // Only a user Cancel discards the partial; any other failure or stop keeps it for the next download.
            if error is CancellationError || Task.isCancelled {
                try? fm.removeItem(at: partial)
                throw CancellationError()
            }
            throw error
        }
        if let prewarm {
            await Task.detached(priority: .utility) { await prewarm(entryID) }.value
        }
    }

    private func remoteFile(
        _ item: TreeEntry, repo: String, revision: String, allowlist: [[String]], layout: Layout
    ) throws -> RemoteFile? {
        guard item.type == "file" else { return nil }
        guard let parts = components(item.path) else { throw ModelStoreError.unsafePath(item.path) }
        guard isAllowed(parts, allowlist) else { return nil }
        guard let target = destination(parts, layout) else { throw ModelStoreError.unsafePath(item.path) }
        return RemoteFile(
            repo: repo, revision: revision, path: item.path, destination: target,
            size: item.size ?? 0, sha256: item.lfs?.oid.lowercased())
    }

    /// `tokenizer.json` and `tokenizer_config.json` from the tokenizer repo, into the entry root.
    private func tokenizerFiles(repo: String, revision: String) async throws -> [RemoteFile] {
        let items = try await list(repo: repo, revision: revision, path: nil)
        return try ["tokenizer.json", "tokenizer_config.json"].map { name in
            guard let item = items.first(where: { $0.type == "file" && $0.path == name }) else {
                throw ModelStoreError.missingTokenizerFile(name)
            }
            return RemoteFile(
                repo: repo, revision: revision, path: name, destination: [name],
                size: item.size ?? 0, sha256: item.lfs?.oid.lowercased())
        }
    }

    private func list(repo: String, revision: String, path: String?) async throws -> [TreeEntry] {
        var urlString = "https://huggingface.co/api/models/\(repo)/tree/\(revision)"
        if let path { urlString += "/" + encoded(path) }
        var next = URL(string: urlString + "?recursive=1")
        var items: [TreeEntry] = []
        while let url = next {
            try Self.checkPolicy(url)
            let redirects = RedirectGuard()
            let (data, response) = try await session.data(from: url, delegate: redirects)
            if let host = redirects.refusedHost { throw NetworkPolicyError.offline(host: host) }
            guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
                throw ModelStoreError.listingFailed("HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0) for \(repo)")
            }
            items += try JSONDecoder().decode([TreeEntry].self, from: data)
            next = Self.nextPage(http.value(forHTTPHeaderField: "Link"))
        }
        return items
    }

    /// Throws `NetworkPolicyError.offline` when Offline mode refuses `url`'s host; called before every request.
    private static func checkPolicy(_ url: URL) throws {
        guard !NetworkPolicy.allows(url, offline: NetworkPolicy.offline) else { return }
        throw NetworkPolicyError.offline(host: url.host ?? url.absoluteString)
    }

    /// The `rel="next"` URL of an HF `Link` header (paginated tree listings).
    private static func nextPage(_ link: String?) -> URL? {
        guard let link else { return nil }
        for part in link.split(separator: ",") where part.contains("rel=\"next\"") {
            guard let start = part.firstIndex(of: "<"), let end = part.firstIndex(of: ">"), start < end else { continue }
            let url = URL(string: String(part[part.index(after: start)..<end]))
            return url?.host == "huggingface.co" ? url : nil
        }
        return nil
    }

    private func encoded(_ path: String) -> String {
        path.split(separator: "/").map {
            String($0).addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(["/"])) ?? String($0)
        }.joined(separator: "/")
    }

    private func checkSpace(needed: Int64) throws {
        let values = try root.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey])
        guard let available = values.volumeAvailableCapacityForImportantUsage else { return }
        guard available >= needed else { throw ModelStoreError.insufficientSpace(needed: needed, available: available) }
    }

    // MARK: - Resumable fetch

    /// A try with no new byte for this long is restarted.
    private static let stallTimeout: Duration = .seconds(45)
    /// Requests per file before it fails (stalls and network errors count; a full re-download after a bad checksum
    /// starts the count again).
    private static let maxTries = 5

    /// What a response to a ranged request means for a file whose `.part` holds `partialBytes` of `expected` bytes.
    enum ResumeStep: Equatable, Sendable {
        /// 206: the body continues the `.part`.
        case append
        /// 200: the body is the whole file; the `.part` starts again from zero.
        case restart
        /// 416 on a `.part` of the expected size: nothing is left to fetch, the file goes to verification.
        case complete
        /// Anything else: no byte of the body is written.
        case fail
    }

    /// Pure resume decision, taken before any byte of the body is written.
    static func resumeStep(status: Int, partialBytes: Int64, expected: Int64) -> ResumeStep {
        switch status {
        case 206 where partialBytes < expected: .append
        case 200: .restart
        case 416 where partialBytes == expected: .complete
        default: .fail
        }
    }

    /// Stops of one try that the next try can recover from.
    fileprivate enum RetryableStop: Error {
        case stalled, rangeMismatch, short
    }

    /// One file into `<name>.part` next to `destination`, resumed with `Range: bytes=<n>-` (n = the `.part` size),
    /// verified, then renamed to `destination`; a file already under its final name is skipped once it passes `verify`
    /// again (the staging folder outlives a run). Every try
    /// starts from the canonical `resolve/<revision>` URL (HF redirects to signed CDN URLs that expire) and goes
    /// through `checkPolicy`. A try with no new byte for `stallTimeout` is restarted and a network error retried, at
    /// most `maxTries` tries; a size or SHA-256 mismatch deletes the `.part` and allows one full re-download.
    private func fetch(
        _ file: RemoteFile, entryID: String, to destination: URL, onBytes: @escaping @Sendable (Int64) -> Void
    ) async throws {
        let fm = FileManager.default
        if Self.fileSize(destination) == file.size {
            // A mismatch deletes the file, which is then downloaded again.
            do {
                try verify(file, at: destination)
                return
            } catch ModelStoreError.sizeMismatch(_), ModelStoreError.checksumMismatch(_) {}
        }
        if fm.fileExists(atPath: destination.path) { try fm.removeItem(at: destination) }
        guard let url = URL(string: "https://huggingface.co/\(file.repo)/resolve/\(file.revision)/\(encoded(file.path))") else {
            throw ModelStoreError.unsafePath(file.path)
        }
        try fm.createDirectory(at: destination.deletingLastPathComponent(), withIntermediateDirectories: true)
        let part = destination.appendingPathExtension("part")
        var failures = 0
        var mayRedownload = true
        while true {
            try Task.checkCancellation()
            try checkInterrupt(entryID)
            try Self.checkPolicy(url)
            var present = Self.fileSize(part) ?? 0
            if present > file.size {
                try fm.removeItem(at: part)
                present = 0
            }
            do {
                try await transfer(url, to: part, from: present, file: file, entryID: entryID, onBytes: onBytes)
                if (Self.fileSize(part) ?? 0) < file.size { throw RetryableStop.short }
            } catch where Self.isRetryable(error) {
                failures += 1
                guard failures < Self.maxTries else {
                    throw error is RetryableStop ? ModelStoreError.stalled(file.path) : error
                }
                // In 250 ms steps, so an `interrupt` stops the wait at once.
                for _ in 0..<(8 * failures) {
                    try await Task.sleep(for: .milliseconds(250))
                    try checkInterrupt(entryID)
                }
                continue
            } catch ModelStoreError.sizeMismatch(_) where mayRedownload {
                // A body past the listed size (its `.part` is deleted).
                mayRedownload = false
                failures = 0
                continue
            }
            do {
                try verify(file, at: part)
            } catch ModelStoreError.sizeMismatch(_) where mayRedownload {
                mayRedownload = false
                failures = 0
                continue
            } catch ModelStoreError.checksumMismatch(_) where mayRedownload {
                mayRedownload = false
                failures = 0
                continue
            }
            try fm.moveItem(at: part, to: destination)
            return
        }
    }

    /// One request into `part`, chunks written by `PartWriter`; the 250 ms poller reports bytes and stops the request
    /// after `stallTimeout` without a new byte or once `interrupt` asked for it.
    private func transfer(
        _ url: URL, to part: URL, from offset: Int64, file: RemoteFile, entryID: String,
        onBytes: @escaping @Sendable (Int64) -> Void
    ) async throws {
        var request = URLRequest(url: url)
        // Offsets count bytes of the file itself, never of a compressed body.
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        if offset > 0 { request.setValue("bytes=\(offset)-", forHTTPHeaderField: "Range") }
        let writer = PartWriter(part: part, offset: offset, expected: file.size, path: file.path)
        onBytes(offset)
        let poller = Task { [running] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(250))
                onBytes(writer.bytesInPart)
                if running.withLock({ $0[entryID] == true }) {
                    writer.stop(.interrupted(entryID))
                } else if writer.idle > Self.stallTimeout {
                    writer.stop(.stalled)
                }
            }
        }
        defer { poller.cancel() }
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, any Error>) in
                writer.start(session.dataTask(with: request), continuation: continuation)
                if Task.isCancelled { writer.stop(.cancelled) }
            }
        } onCancel: {
            writer.stop(.cancelled)
        }
    }

    /// Stalls, cut connections and server errors; a refusal (4xx, offline, a cancel) is not retried.
    private static func isRetryable(_ error: any Error) -> Bool {
        if error is RetryableStop { return true }
        if case ModelStoreError.httpStatus(let code, _) = error { return code >= 500 || code == 408 || code == 429 }
        guard let code = (error as? URLError)?.code else { return false }
        let transient: Set<URLError.Code> = [
            .timedOut, .networkConnectionLost, .notConnectedToInternet, .cannotConnectToHost, .cannotFindHost,
            .dnsLookupFailed, .secureConnectionFailed,
        ]
        return transient.contains(code)
    }

    /// Size on disk, read fresh (no cached resource values); nil when there is no file.
    private static func fileSize(_ url: URL) -> Int64? {
        (try? FileManager.default.attributesOfItem(atPath: url.path)[.size] as? NSNumber)?.int64Value
    }

    /// Size always; SHA-256 when the tree listing gives an LFS oid. A mismatching file is deleted.
    private func verify(_ file: RemoteFile, at url: URL) throws {
        let size = Self.fileSize(url) ?? -1
        guard size == file.size else {
            try? FileManager.default.removeItem(at: url)
            throw ModelStoreError.sizeMismatch(file.path)
        }
        guard let expected = file.sha256 else { return }
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        var hasher = SHA256()
        while let chunk = try handle.read(upToCount: 8 << 20), !chunk.isEmpty {
            hasher.update(data: chunk)
        }
        let digest = hasher.finalize().map { String(format: "%02x", $0) }.joined()
        guard digest == expected else {
            try? FileManager.default.removeItem(at: url)
            throw ModelStoreError.checksumMismatch(file.path)
        }
    }
}

/// Refuses a redirect whose target Offline mode refuses (`NetworkPolicy`); the request then ends on the redirect
/// response and `refusedHost` names the target.
private final class RedirectGuard: NSObject, URLSessionTaskDelegate, Sendable {
    private let refused = OSAllocatedUnfairLock<String?>(initialState: nil)

    var refusedHost: String? { refused.withLock { $0 } }

    /// Only https redirect targets are followed; any other ends the request on the redirect response (an HTTP error).
    static func isHTTPS(_ request: URLRequest) -> Bool {
        request.url?.scheme?.lowercased() == "https"
    }

    /// The host of `request` when Offline mode refuses it; nil when it may go out.
    static func refusal(_ request: URLRequest) -> String? {
        guard let url = request.url else { return "" }
        return NetworkPolicy.allows(url, offline: NetworkPolicy.offline) ? nil : url.host ?? url.absoluteString
    }

    func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void
    ) {
        guard Self.isHTTPS(request) else { return completionHandler(nil) }
        guard let host = Self.refusal(request) else { return completionHandler(request) }
        refused.withLock { $0 = host }
        completionHandler(nil)
    }
}

/// The delegate of one ranged request into a `.part` file. `ModelStore.resumeStep` decides from the response, before
/// any byte is written, whether the body appends, restarts the file or is dropped; each chunk is written as it
/// arrives. The continuation resumes once, when the task completes, after the file handle is closed.
private final class PartWriter: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    enum Stop {
        case stalled
        case interrupted(String)
        case cancelled
        case refusedRedirect(String)
        case rangeMismatch
        /// The body went past the listed size; the `.part` is deleted.
        case tooLong
        case writeFailed(any Error)
    }

    private let part: URL
    private let offset: Int64
    private let expected: Int64
    private let path: String
    /// Guards every property below; delegate callbacks come in order on the session's queue.
    private let lock = NSLock()
    private var task: URLSessionDataTask?
    private var continuation: CheckedContinuation<Void, any Error>?
    private var handle: FileHandle?
    private var step: ModelStore.ResumeStep?
    private var status = 0
    private var base: Int64
    private var written: Int64 = 0
    private var lastByte = ContinuousClock.now
    private var stopReason: Stop?

    init(part: URL, offset: Int64, expected: Int64, path: String) {
        self.part = part
        self.offset = offset
        self.expected = expected
        self.path = path
        base = offset
    }

    /// Bytes of the file in the `.part` so far.
    var bytesInPart: Int64 { lock.withLock { base + written } }

    /// Time since the request started or last wrote a byte.
    var idle: Duration { lock.withLock { ContinuousClock.now - lastByte } }

    func start(_ task: URLSessionDataTask, continuation: CheckedContinuation<Void, any Error>) {
        task.delegate = self
        let stopped = lock.withLock {
            self.task = task
            self.continuation = continuation
            lastByte = .now
            return stopReason != nil
        }
        task.resume()
        if stopped { task.cancel() }
    }

    /// Ends the request for `reason` (the first reason wins).
    func stop(_ reason: Stop) {
        let task = lock.withLock {
            if stopReason == nil { stopReason = reason }
            return self.task
        }
        task?.cancel()
    }

    func urlSession(
        _ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
        completionHandler: @escaping @Sendable (URLSession.ResponseDisposition) -> Void
    ) {
        let http = response as? HTTPURLResponse
        let status = http?.statusCode ?? 0
        var step = ModelStore.resumeStep(status: status, partialBytes: offset, expected: expected)
        var opened: FileHandle?
        var failure: Stop?
        if step == .append, Self.rangeStart(http) != offset {
            // The body would land at the wrong offset: drop it, and the next try starts from zero.
            try? FileManager.default.removeItem(at: part)
            failure = .rangeMismatch
            step = .fail
        } else if step == .append || step == .restart {
            do {
                let fm = FileManager.default
                if step == .restart || !fm.fileExists(atPath: part.path) {
                    guard fm.createFile(atPath: part.path, contents: nil) else { throw CocoaError(.fileWriteUnknown) }
                }
                let handle = try FileHandle(forWritingTo: part)
                try handle.seekToEnd()
                opened = handle
            } catch {
                failure = .writeFailed(error)
                step = .fail
            }
        }
        lock.withLock {
            self.step = step
            self.status = status
            handle = opened
            if step == .restart { base = 0 }
            lastByte = .now
            if let failure, stopReason == nil { stopReason = failure }
        }
        completionHandler(opened != nil ? .allow : .cancel)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        let failed = lock.withLock { () -> Bool in
            guard let handle, stopReason == nil else { return false }
            if base + written + Int64(data.count) > expected {
                stopReason = .tooLong
                try? handle.close()
                self.handle = nil
                try? FileManager.default.removeItem(at: part)
                return true
            }
            do {
                try handle.write(contentsOf: data)
                written += Int64(data.count)
                lastByte = .now
                return false
            } catch {
                stopReason = .writeFailed(error)
                return true
            }
        }
        if failed { dataTask.cancel() }
    }

    func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void
    ) {
        guard RedirectGuard.isHTTPS(request) else { return completionHandler(nil) }
        guard let host = RedirectGuard.refusal(request) else { return completionHandler(request) }
        lock.withLock { if stopReason == nil { stopReason = .refusedRedirect(host) } }
        completionHandler(nil)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: (any Error)?) {
        let (continuation, result) = lock.withLock { () -> (CheckedContinuation<Void, any Error>?, Result<Void, any Error>) in
            try? handle?.close()
            handle = nil
            defer { self.continuation = nil }
            return (self.continuation, outcome(error))
        }
        continuation?.resume(with: result)
    }

    /// Called under `lock`.
    private func outcome(_ error: (any Error)?) -> Result<Void, any Error> {
        switch stopReason {
        case .stalled: return .failure(ModelStore.RetryableStop.stalled)
        case .rangeMismatch: return .failure(ModelStore.RetryableStop.rangeMismatch)
        case .tooLong: return .failure(ModelStoreError.sizeMismatch(path))
        case .interrupted(let id): return .failure(ModelStoreError.interrupted(id))
        case .cancelled: return .failure(CancellationError())
        case .refusedRedirect(let host): return .failure(NetworkPolicyError.offline(host: host))
        case .writeFailed(let error): return .failure(error)
        case nil: break
        }
        switch step {
        case .complete: return .success(())
        case .fail:
            // A 416 on a `.part` of another size: the next download starts the file again.
            if status == 416 { try? FileManager.default.removeItem(at: part) }
            return .failure(ModelStoreError.httpStatus(status, path))
        default:
            if let error { return .failure(error) }
            return .success(())
        }
    }

    /// The first byte of a 206 body (`Content-Range: bytes <start>-<end>/<total>`).
    private static func rangeStart(_ http: HTTPURLResponse?) -> Int64? {
        guard let value = http?.value(forHTTPHeaderField: "Content-Range"), value.hasPrefix("bytes ") else { return nil }
        return Int64(value.dropFirst(6).prefix { $0 != "-" })
    }
}
