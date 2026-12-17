import AppKit
import EchoCore
import SwiftUI
import UniformTypeIdentifiers

/// The Diagnostics page: the environment text (copyable), the logs export (one zip of the redacted logs, recent crash
/// reports and the system info), the logs folder and the GitHub issue form prefilled with the environment.
struct DiagnosticsSettingsView: View {
    let model: AppModel
    /// Collected off the main thread; nil until then. Kept while a settings change collects it again.
    @State private var info: DiagnosticReport.SystemInfo?
    @State private var exporting = false
    @State private var exportFailed = false

    var body: some View {
        Form {
            Section {
                if let info {
                    Text(verbatim: DiagnosticReport.systemInfoText(info))
                        .monospaced()
                        .textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                } else {
                    // Same shape as the text (one line per field and setting), so the row does not jump when it loads.
                    Text(verbatim: Self.placeholderText)
                        .monospaced()
                        .redacted(reason: .placeholder)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .accessibilityHidden(true)
                }
                HStack {
                    Spacer()
                    Button("Copy", systemImage: "square.on.square", action: copyInfo)
                        .disabled(info == nil)
                }
            } header: {
                Text("Environment")
                    .settingsAnchor("Environment", model: model)
            }
            Section {
                HStack {
                    Button(action: chooseExportFile) {
                        HStack(spacing: 6) {
                            if exporting { ProgressView().controlSize(.small) }
                            Text("Export logs…")
                        }
                    }
                    .disabled(exporting)
                    .settingsAnchor("Export logs…", model: model)
                    Button("Show logs folder", action: showLogsFolder)
                        .settingsAnchor("Show logs folder", model: model)
                    Button("Report an issue on GitHub", action: reportIssue)
                        .disabled(info == nil)
                        .settingsAnchor("Report an issue on GitHub", model: model)
                }
                Text("Logs stay on this computer. They never include your recordings, transcripts, titles or API keys. Look at the zip before you attach it to a public issue.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .scrollsToSettingsHighlight(model: model)
        // Again after a settings change: the pane stays alive, and the provider lines go into the issue link.
        .task(id: model.settings) {
            let settings = model.settings
            let collected = await Task.detached(priority: .userInitiated) {
                SystemInfoCollector.collect(settings: settings)
            }.value
            // A newer settings change (or leaving the pane) cancelled this one: its result is stale.
            guard !Task.isCancelled else { return }
            info = collected
        }
        .alert("Could not export the logs.", isPresented: $exportFailed) {
            Button("OK") {}
        }
    }

    /// The environment text's line count (fields, Universal slice and settings), not shown: drawn redacted.
    private static let placeholderText = Array(repeating: "Process architecture: arm64", count: 24).joined(separator: "\n")

    private func copyInfo() {
        guard let info else { return }
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.setString(DiagnosticReport.systemInfoText(info), forType: .string)
    }

    private func showLogsFolder() {
        let folder = SystemInfoCollector.logsDirectory
        // Written on the first log line, so it may not exist yet.
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        NSWorkspace.shared.open(folder)
    }

    private func reportIssue() {
        guard let info else { return }
        NSWorkspace.shared.open(DiagnosticReport.issueURL(summary: DiagnosticReport.environmentSummary(info)))
    }

    /// The save panel, as `ConversationExporter.chooseFile`: a sheet on the key window when there is one, in Downloads.
    private func chooseExportFile() {
        // Set before the panel: a second click cannot open a second one.
        guard !exporting else { return }
        exporting = true
        let version = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "?"
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.zip]
        panel.nameFieldStringValue = DiagnosticReport.fileName(version: version, now: Date())
        panel.canCreateDirectories = true
        panel.directoryURL = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
        let handler: (NSApplication.ModalResponse) -> Void = { response in
            guard response == .OK, let url = panel.url else {
                exporting = false
                return
            }
            export(to: url)
        }
        if let window = NSApp.keyWindow {
            panel.beginSheetModal(for: window, completionHandler: handler)
        } else {
            panel.begin(completionHandler: handler)
        }
    }

    /// Writes the zip off the main thread, then shows it in Finder. Never logs the destination.
    private func export(to destination: URL) {
        let settings = model.settings
        // Presets and custom providers: a preset can hold a key without a saved config.
        let providerIDs = model.providerConfigs.map(\.id)
        Task {
            do {
                try await Task.detached(priority: .userInitiated) {
                    try LogsExport.write(settings: settings, providerIDs: providerIDs, to: destination)
                }.value
                AppLog.info("export", "logs exported")
                NSWorkspace.shared.activateFileViewerSelecting([destination])
            } catch {
                AppLog.error("export", "could not export the logs: \(AppLog.describe(error))")
                exportFailed = true
            }
            exporting = false
        }
    }
}

/// The logs export, off the main thread: stage the redacted files in a temporary folder, zip it with `ditto`, delete
/// the folder.
private enum LogsExport {
    /// `ditto` exited with a failure.
    struct ZipFailed: LogSafeError {
        let status: Int32
        var logDescription: String { "ditto exited with status \(status)" }
    }

    static func write(settings: AppSettings, providerIDs: [String], to destination: URL) throws {
        // Every stored key once more, so the redactor knows it even if it was not read in this session.
        for id in providerIDs { _ = try? KeychainStore.apiKey(forProvider: id) }
        AppLog.flushSync()

        let fileManager = FileManager.default
        let root = fileManager.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        defer { try? fileManager.removeItem(at: root) }
        // `--keepParent` keeps this folder's name as the zip's top folder: the zip's own name.
        let staging = root.appendingPathComponent(destination.deletingPathExtension().lastPathComponent,
                                                  isDirectory: true)
        try DiagnosticReport.stage(
            logsDirectory: SystemInfoCollector.logsDirectory,
            crashReportsDirectory: fileManager.homeDirectoryForCurrentUser
                .appendingPathComponent("Library/Logs/DiagnosticReports", isDirectory: true),
            systemInfo: SystemInfoCollector.collect(settings: settings),
            into: staging,
            now: Date())

        let ditto = Process()
        ditto.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        // No `._` AppleDouble entries for the staged files' extended attributes.
        ditto.arguments = ["-c", "-k", "--norsrc", "--noextattr", "--keepParent", staging.path, destination.path]
        ditto.standardOutput = FileHandle.nullDevice
        ditto.standardError = FileHandle.nullDevice
        try ditto.run()
        ditto.waitUntilExit()
        guard ditto.terminationStatus == 0 else {
            // A partial zip: the replaced file, if any, is already gone.
            try? fileManager.removeItem(at: destination)
            throw ZipFailed(status: ditto.terminationStatus)
        }
    }
}
