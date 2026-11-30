import AppKit
import EchoCore
import UniformTypeIdentifiers

/// The card's Export and Share actions: Markdown, PDF and SRT files of one conversation, or its Markdown shared
/// through the system picker. The save panel shows at once; the conversation's files are read, and Markdown and SRT
/// built and written, off the main thread. The PDF's HTML is built off the main thread, then imported and printed to
/// the file on the main thread (AppKit's HTML import and printing need it). Failures are logged and shown in an alert.
@MainActor
enum ConversationExporter {
    static func exportMarkdown(_ conversation: Conversation) {
        save(conversation, type: UTType(filenameExtension: "md") ?? .plainText, fileExtension: "md") { url in
            let content = try Content.read(conversation)
            try Data(content.markdown(conversation).utf8).write(to: url, options: .atomic)
        }
    }

    static func exportSRT(_ conversation: Conversation) {
        save(conversation, type: UTType(filenameExtension: "srt") ?? .plainText, fileExtension: "srt") { url in
            let content = try Content.read(conversation)
            try Data(ConversationExport.srt(segments: content.segments, name: content.name).utf8)
                .write(to: url, options: .atomic)
        }
    }

    static func exportPDF(_ conversation: Conversation) {
        chooseFile(conversation, type: .pdf, fileExtension: "pdf") { url in
            Task {
                do {
                    let html = try await Task.detached(priority: .userInitiated) {
                        let content = try Content.read(conversation)
                        return ConversationExport.html(
                            title: conversation.title, createdAt: conversation.createdAt, segments: content.segments,
                            name: content.name, summary: content.summary, checked: content.checked)
                    }.value
                    try printPDF(html: html, to: url)
                } catch {
                    fail(error, "PDF export")
                }
            }
        }
    }

    /// Writes the Markdown to a temporary file, then shows the sharing picker at the pointer in `anchor`, else in the
    /// key window's content view (a SwiftUI context menu gives no view to anchor to). The file is left to the
    /// system's temporary folder cleanup: a sharing service may read it after the picker closes.
    static func share(_ conversation: Conversation, from anchor: NSView? = nil) {
        // Where the pointer is now, at the click; it will have moved by the time the file is written.
        guard let view = anchor ?? NSApp.keyWindow?.contentView, let window = view.window else { return }
        let point = view.convert(window.mouseLocationOutsideOfEventStream, from: nil)
        let name = fileName(conversation, fileExtension: "md")
        Task {
            do {
                let url = try await Task.detached(priority: .userInitiated) {
                    let folder = FileManager.default.temporaryDirectory
                        .appendingPathComponent(UUID().uuidString, isDirectory: true)
                    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                    let url = folder.appendingPathComponent(name)
                    let content = try Content.read(conversation)
                    try Data(content.markdown(conversation).utf8).write(to: url, options: .atomic)
                    return url
                }.value
                NSSharingServicePicker(items: [url])
                    .show(relativeTo: NSRect(origin: point, size: NSSize(width: 1, height: 1)), of: view,
                          preferredEdge: .minY)
            } catch {
                fail(error, "share")
            }
        }
    }

    // MARK: - Content

    /// What the exports are made of: the transcript's segments and display names, and the newest summary with its
    /// checked task lines.
    private struct Content: Sendable {
        var segments: [Transcript.Segment] = []
        var transcript: Transcript?
        var summary: String?
        var checked: Set<Int>?

        /// Reads the conversation's files. Throws when it has a transcript that cannot be read, so an export never
        /// silently leaves it out; an unreadable checklist only loses the checks.
        nonisolated static func read(_ conversation: Conversation) throws -> Content {
            var content = Content()
            if conversation.hasTranscript {
                let transcript = try Transcript.read(from: conversation.folder)
                content.transcript = transcript
                content.segments = transcript.segments
            }
            if let newest = Conversation.readSummaryVersions(from: conversation.folder).last {
                content.summary = newest.text
                content.checked = (try? Checklist.read(from: conversation.folder))?
                    .checked(version: newest.number, markdown: newest.text)
            }
            return content
        }

        /// The speaker's display name, as the transcript shows it.
        nonisolated func name(_ speaker: String) -> String {
            transcript.map { TranscriptView.displayName(for: speaker, in: $0) } ?? TranscriptView.defaultName(for: speaker)
        }

        nonisolated func markdown(_ conversation: Conversation) -> String {
            ConversationExport.markdown(
                title: conversation.title, createdAt: conversation.createdAt, segments: segments, name: name,
                summary: summary, checked: checked)
        }
    }

    // MARK: - Files

    /// Asks for the file, then runs `write` off the main thread.
    private static func save(_ conversation: Conversation, type: UTType, fileExtension: String,
                             write: @escaping @Sendable (URL) throws -> Void) {
        chooseFile(conversation, type: type, fileExtension: fileExtension) { url in
            Task {
                do {
                    try await Task.detached(priority: .userInitiated) { try write(url) }.value
                } catch {
                    fail(error, "\(fileExtension) export")
                }
            }
        }
    }

    /// The save panel, as a sheet on the key window when there is one, with the conversation's title as the name.
    private static func chooseFile(_ conversation: Conversation, type: UTType, fileExtension: String,
                                   chosen: @escaping @MainActor (URL) -> Void) {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [type]
        panel.nameFieldStringValue = fileName(conversation, fileExtension: fileExtension)
        panel.canCreateDirectories = true
        let folder = conversation.folder
        let handler: (NSApplication.ModalResponse) -> Void = { response in
            guard response == .OK, let url = panel.url else { return }
            // Never over the conversation's own files: nothing is written inside its folder.
            let folderPath = folder.standardizedFileURL.resolvingSymlinksInPath().path + "/"
            guard !url.standardizedFileURL.resolvingSymlinksInPath().path.hasPrefix(folderPath) else {
                // On the next turn, once the panel's sheet has gone.
                Task { alert(String(localized: "Choose a place outside the conversation's folder.")) }
                return
            }
            chosen(url)
        }
        if let window = NSApp.keyWindow {
            panel.beginSheetModal(for: window, completionHandler: handler)
        } else {
            panel.begin(completionHandler: handler)
        }
    }

    /// The conversation's title, without the characters a file name cannot hold, plus the extension.
    private static func fileName(_ conversation: Conversation, fileExtension: String) -> String {
        let name = conversation.title.replacingOccurrences(of: "/", with: "-").replacingOccurrences(of: ":", with: "-")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return (name.isEmpty ? "Recording" : name) + "." + fileExtension
    }

    // MARK: - PDF

    private struct PrintFailed: Error {}

    /// Imports the escaped HTML (no script runs) and prints it to `url` as a PDF on the user's paper size, without
    /// the print or progress panel.
    private static func printPDF(html: String, to url: URL) throws {
        guard let text = NSAttributedString(
            html: Data(html.utf8),
            options: [.characterEncoding: String.Encoding.utf8.rawValue],
            documentAttributes: nil) else { throw PrintFailed() }
        let info = NSPrintInfo(dictionary: [:])
        info.paperSize = NSPrintInfo.shared.paperSize
        let margin: CGFloat = 54
        info.leftMargin = margin
        info.rightMargin = margin
        info.topMargin = margin
        info.bottomMargin = margin
        info.horizontalPagination = .fit
        info.verticalPagination = .automatic
        info.isVerticallyCentered = false
        info.isHorizontallyCentered = false
        info.jobDisposition = .save
        info.dictionary()[NSPrintInfo.AttributeKey.jobSavingURL] = url

        let width = info.paperSize.width - 2 * margin
        let view = NSTextView(frame: NSRect(x: 0, y: 0, width: width, height: 1))
        view.isVerticallyResizable = true
        view.isHorizontallyResizable = false
        view.textContainer?.widthTracksTextView = true
        view.textContainerInset = .zero
        view.textContainer?.lineFragmentPadding = 0
        // The CSS colors are for paper; the app's dark appearance must not paint the page.
        view.drawsBackground = false
        view.appearance = NSAppearance(named: .aqua)
        view.textStorage?.setAttributedString(text)
        view.sizeToFit()

        let operation = NSPrintOperation(view: view, printInfo: info)
        operation.showsPrintPanel = false
        operation.showsProgressPanel = false
        guard operation.run() else { throw PrintFailed() }
    }

    // MARK: - Errors

    private static func fail(_ error: Error, _ what: String) {
        NSLog("EchoDiar: conversation \(what) failed: \(error)")
        alert(String(localized: "Could not export the conversation."))
    }

    /// A sheet on the key window, else a modal alert.
    private static func alert(_ message: String) {
        let alert = NSAlert()
        alert.messageText = message
        alert.addButton(withTitle: String(localized: "OK"))
        if let window = NSApp.keyWindow {
            alert.beginSheetModal(for: window, completionHandler: nil)
        } else {
            _ = alert.runModal()
        }
    }
}
