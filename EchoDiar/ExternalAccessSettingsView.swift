import AppKit
import EchoCore
import SwiftUI

/// The External access page: the read-only MCP helper for AI apps (its toggle, what it means for privacy, the Claude
/// Desktop config) and the `echodiar://` URL commands (the recording toggle and the URL forms).
struct ExternalAccessSettingsView: View {
    let model: AppModel
    @State private var copied = false
    @State private var copiedReset: Task<Void, Never>?

    var body: some View {
        Form {
            Section {
                Toggle(isOn: model.setting(\.mcpServerEnabled)) {
                    Text("Allow AI apps to read your library (MCP)")
                    Text("An AI app you connect can list, search and read your transcripts, summaries and notes. Read only: it can never record, change or delete anything.")
                }
                .settingsAnchor("Allow AI apps to read your library (MCP)", model: model)
                Text("What a connected AI app reads may be sent to that app's own AI provider. Transcripts hold other people's words: tell the people you record.")
                    .foregroundStyle(.secondary)
                LabeledContent {
                    Button(copied ? "Copied" : "Copy config for Claude Desktop",
                           systemImage: copied ? "checkmark" : "square.on.square", action: copyConfig)
                } label: {
                    Text("Claude Desktop")
                    Text("Add it to Claude Desktop's config file, then restart Claude Desktop.")
                }
            } header: {
                SectionHeader(title: "AI apps",
                              description: "Off by default. AI apps reach EchoDiar through its MCP server.")
            }
            Section {
                Toggle(isOn: model.setting(\.urlRecordingCommandsEnabled)) {
                    Text("URL commands can start and stop recording")
                    Text("Any app or web page can open these links, so they are off by default.")
                }
                .settingsAnchor("URL commands can start and stop recording", model: model)
                urlRow("Start recording", url: "echodiar://record/start")
                urlRow("Stop recording", url: "echodiar://record/stop")
                urlRow("Start or stop recording", url: "echodiar://record/toggle")
            } header: {
                SectionHeader(
                    title: "URL commands",
                    description: "Scripts and other apps can open echodiar:// links. The recording links work only while this is on.")
            }
            Section {
                LabeledContent {
                    urlText("echodiar://open?id=<conversation id>")
                } label: {
                    Text("Open a conversation")
                    Text("Always works, even with URL commands off.")
                }
            }
        }
        .formStyle(.grouped)
        .scrollsToSettingsHighlight(model: model)
        .onDisappear { copiedReset?.cancel() }
    }

    private func urlRow(_ title: LocalizedStringKey, url: String) -> some View {
        LabeledContent { urlText(url) } label: { Text(title) }
    }

    /// The URL as written, selectable to copy; never localized.
    private func urlText(_ url: String) -> some View {
        Text(verbatim: url)
            .monospaced()
            .textSelection(.enabled)
    }

    /// `{"mcpServers":{"echodiar":{"command":"<this app>/Contents/Helpers/echodiar-mcp"}}}`, pretty-printed, copied
    /// to this Mac's clipboard only and marked transient (nspasteboard.org) as Copy as prompt does; "Copied" for 2 s.
    private func copyConfig() {
        let helper = Bundle.main.bundleURL.appending(path: "Contents/Helpers/echodiar-mcp").path(percentEncoded: false)
        let config = ["mcpServers": ["echodiar": ["command": helper]]]
        guard let data = try? JSONSerialization.data(
                  withJSONObject: config, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]),
              let text = String(data: data, encoding: .utf8) else { return }
        let pasteboard = NSPasteboard.general
        let transient = NSPasteboard.PasteboardType("org.nspasteboard.TransientType")
        pasteboard.prepareForNewContents(with: .currentHostOnly)
        pasteboard.addTypes([.string, transient], owner: nil)
        pasteboard.setString(text, forType: .string)
        pasteboard.setString("", forType: transient)
        copied = true
        copiedReset?.cancel()
        copiedReset = Task {
            try? await Task.sleep(for: .seconds(2))
            guard !Task.isCancelled else { return }
            copied = false
        }
    }
}
