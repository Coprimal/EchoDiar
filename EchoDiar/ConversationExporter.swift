import AppKit
import EchoCore
import UniformTypeIdentifiers

/// The card's Export and Share actions: Markdown, PDF and SRT files of one conversation, or its Markdown shared
/// through the system picker. Only the Markdown (export and Share) has the user's notes and moments; PDF and SRT do
/// not. The save panel shows at once; the conversation's files are read, and Markdown and SRT built and written, off
/// the main thread. The PDF's HTML is built off the main thread, then imported and printed to the file on the main
/// thread (AppKit's HTML import and printing need it). Failures are logged and shown in an alert.
@MainActor
enum ConversationExporter {
    static func exportMarkdown(_ conversation: Conversation) {
        save(conversation, type: UTType(filenameExtension: "md") ?? .plainText, fileExtension: "md") { url in
            let content = try Content.read(conversation, notesAndMoments: true)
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

    /// Writes the Markdown to a file in its own folder under `shareRoot`, then shows the sharing picker at the pointer
    /// in `anchor`, else in the key window's content view (a SwiftUI context menu gives no view to anchor to). A
    /// sharing service may read the file after the picker closes, so it stays until the next Share, which first
    /// deletes every older share folder; it is deleted at once only when writing it failed.
    static func share(_ conversation: Conversation, from anchor: NSView? = nil) {
        // Where the pointer is now, at the click; it will have moved by the time the file is written.
        guard let view = anchor ?? NSApp.keyWindow?.contentView, let window = view.window else { return }
        let point = view.convert(window.mouseLocationOutsideOfEventStream, from: nil)
        let name = fileName(conversation, fileExtension: "md")
        Task {
            do {
                let url = try await Task.detached(priority: .userInitiated) {
                    deleteShares()
                    let folder = shareRoot.appendingPathComponent(UUID().uuidString, isDirectory: true)
                    do {
                        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                        let url = folder.appendingPathComponent(name)
                        let content = try Content.read(conversation, notesAndMoments: true)
                        try Data(content.markdown(conversation).utf8).write(to: url, options: .atomic)
                        return url
                    } catch {
                        try? FileManager.default.removeItem(at: folder)
                        throw error
                    }
                }.value
                NSSharingServicePicker(items: [url])
                    .show(relativeTo: NSRect(origin: point, size: NSSize(width: 1, height: 1)), of: view,
                          preferredEdge: .minY)
            } catch {
                fail(error, "share")
            }
        }
    }

    /// The app's own folder in the temporary folder: one subfolder per Share.
    private nonisolated static var shareRoot: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("EchoDiar-share", isDirectory: true)
    }

    /// Deletes every earlier Share's folder (best effort: a failure only logs).
    private nonisolated static func deleteShares() {
        let folders: [URL]
        do {
            folders = try FileManager.default.contentsOfDirectory(at: shareRoot, includingPropertiesForKeys: nil)
        } catch CocoaError.fileReadNoSuchFile {
            return
        } catch {
            AppLog.warning("export", "could not list the share folders: \(AppLog.describe(error))")
            return
        }
        for folder in folders {
            do {
                try FileManager.default.removeItem(at: folder)
            } catch {
                AppLog.warning("export", "could not delete a share folder: \(AppLog.describe(error))")
            }
        }
    }

    // MARK: - Content

    /// What the exports are made of: the transcript's segments and display names, the newest summary with its
    /// checked task lines, and, for the Markdown only, the user's notes and moments.
    private struct Content: Sendable {
        var segments: [Transcript.Segment] = []
        var transcript: Transcript?
        var summary: String?
        var checked: Set<Int>?
        var notes = ""
        var bookmarks: [Bookmark] = []

        /// Reads the conversation's files, its notes and moments too when `notesAndMoments` (private text: only the
        /// Markdown export and Share have them). Throws when it has a transcript that cannot be read, so an export
        /// never silently leaves it out; an unreadable checklist only loses the checks, unreadable notes or moments
        /// leave their section out.
        nonisolated static func read(_ conversation: Conversation, notesAndMoments: Bool = false) throws -> Content {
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
            if notesAndMoments {
                content.notes = Conversation.readNotes(from: conversation.folder)
                content.bookmarks = Conversation.readBookmarks(from: conversation.folder)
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
                summary: summary, checked: checked, notes: notes, bookmarks: bookmarks)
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
        guard let text = NSMutableAttributedString(
            html: Data(html.utf8),
            options: [.characterEncoding: String.Encoding.utf8.rawValue],
            documentAttributes: nil) else { throw PrintFailed() }
        removeTaskMarkers(text)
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
        // TextKit 1: the import writes each list marker into the text ("\t•\t") and also sets the paragraphs'
        // `textLists`, which a TextKit 2 view draws a second time. The storage owns this chain, not the view.
        let storage = NSTextStorage(attributedString: text)
        let layoutManager = NSLayoutManager()
        storage.addLayoutManager(layoutManager)
        let container = NSTextContainer(size: NSSize(width: width, height: .greatestFiniteMagnitude))
        container.widthTracksTextView = true
        container.lineFragmentPadding = 0
        layoutManager.addTextContainer(container)
        let view = NSTextView(frame: NSRect(x: 0, y: 0, width: width, height: 1), textContainer: container)
        view.isVerticallyResizable = true
        view.isHorizontallyResizable = false
        view.maxSize = NSSize(width: width, height: .greatestFiniteMagnitude)
        view.textContainerInset = .zero
        // The CSS colors are for paper; the app's dark appearance must not paint the page.
        view.drawsBackground = false
        view.appearance = NSAppearance(named: .aqua)
        layoutManager.ensureLayout(for: container)
        view.sizeToFit()

        let operation = NSPrintOperation(view: view, printInfo: info)
        operation.showsPrintPanel = false
        operation.showsProgressPanel = false
        let printed = withExtendedLifetime(storage) { operation.run() }
        guard printed else { throw PrintFailed() }
    }

    /// A task item ("☐ text", "☑ text") imported with the list's marker before it ("\t•\t☐ text"): the import
    /// ignores the CSS `list-style: none`. The marker goes and the box takes its place at the paragraph's tab stops
    /// ("\t☐ \ttext"), so the box sits where the bullets' markers do and the text, wrapped lines too, at their indent.
    private static func removeTaskMarkers(_ text: NSMutableAttributedString) {
        let string = text.string
        var edits: [(marker: NSRange, space: NSRange)] = []
        (string as NSString).enumerateSubstrings(
            in: NSRange(location: 0, length: text.length), options: .byParagraphs
        ) { _, range, _, _ in
            guard range.length > 0,
                  let style = text.attribute(.paragraphStyle, at: range.location, effectiveRange: nil)
                    as? NSParagraphStyle, !style.textLists.isEmpty,
                  let paragraph = Range(range, in: string),
                  let match = string[paragraph].prefixMatch(of: #/\t?([^\t]+\t)[☐☑]( )/#) else { return }
            edits.append((NSRange(match.output.1.startIndex..<match.output.1.endIndex, in: string),
                          NSRange(match.output.2.startIndex..<match.output.2.endIndex, in: string)))
        }
        // From the end, so the ranges still to edit do not move.
        for edit in edits.reversed() {
            text.replaceCharacters(in: edit.space, with: " \t")
            text.deleteCharacters(in: edit.marker)
        }
    }

    // MARK: - Errors

    private static func fail(_ error: Error, _ what: String) {
        AppLog.error("export", "conversation \(what) failed: \(AppLog.describe(error))")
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
