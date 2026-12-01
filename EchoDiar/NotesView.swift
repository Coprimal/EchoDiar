import AppKit
import EchoCore
import SwiftUI

/// The open conversation's Notes tab in the AI panel (its Notes card in Panel mode, `NotesSplit`): the user's own notes
/// (`notes.md`), which the next summary takes into account. Until the file is read off the main thread, a placeholder
/// of the same shape stands in for the editor, so nothing typed can replace notes not read yet; only text typed after
/// that is saved (`AppModel.editNotes`), about 1 s after typing stops and at once when the tab (the card), the
/// conversation or the panel goes away, always into this conversation's folder. A `notes.md` that exists but cannot be
/// read is never edited: a message replaces the editor. `AIPanelView` keys it by the conversation's id, so another
/// conversation gets a new view.
struct NotesView: View {
    let conversation: Conversation
    let model: AppModel
    /// On its own card; false in the Notes card of Panel mode, which is the input surface itself (`NotesSplit`).
    var framed = true
    @State private var text = ""
    /// `notes.md` has been read; until then the editor is not shown.
    @State private var loaded = false
    /// `notes.md` exists but could not be read.
    @State private var unreadable = false

    var body: some View {
        let folder = conversation.folder
        Group {
            if unreadable {
                Text("These notes can’t be read, so they can’t be edited.")
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .padding()
                    .modifier(NotesSurface(framed: framed))
            } else if loaded {
                NotesEditor(text: Binding(get: { text }, set: { new in
                    guard loaded, new != text else { return }
                    text = new
                    model.editNotes(new, in: folder)
                }), framed: framed)
            } else {
                DetailLoadingPane(framed: false)
                    .modifier(NotesSurface(framed: framed))
            }
        }
        .task {
            let notes = await model.loadNotes(from: folder)
            guard !Task.isCancelled else { return }
            if let notes { text = notes } else { unreadable = true }
            loaded = true
        }
        .onDisappear { model.flushNotes(in: folder) }
    }
}

/// The notes editor of the conversation's Notes tab and the recording's: plain text on the input surface, with a hint
/// while it is empty. The text keeps `inset` from the edges inside the scroll view (`NotesTextView`), so the scroll bar
/// stays on its right edge.
struct NotesEditor: View {
    @Binding var text: String
    /// On its own card; false in the Notes card of Panel mode, which is the input surface itself (`NotesSplit`).
    var framed = true

    var body: some View {
        let inset: CGFloat = framed ? 8 : 14
        // The scroll bar clear of the card's rounded corners.
        NotesTextView(text: $text, inset: inset, scrollerInset: framed ? 6 : 10)
            .overlay(alignment: .topLeading) {
                if text.isEmpty {
                    // Lined up with the editor's first line (its text sits 5 pt in from its edge).
                    Text("Your notes. The next summary takes them into account.")
                        .foregroundStyle(.tertiary)
                        .padding(.leading, inset + 5)
                        .padding(.top, inset)
                        .allowsHitTesting(false)
                }
            }
            .modifier(NotesSurface(framed: framed))
    }
}

/// The notes' Markdown, styled as it is typed (`NotesMarkdownTextView`), in a scroll view, `inset` from its edges
/// inside it (SwiftUI's `TextEditor` has no such inset on macOS: padding it moves its scroll bar in too). Typing writes
/// `text`; a new `text` from outside replaces what shows.
private struct NotesTextView: NSViewRepresentable {
    @Binding var text: String
    let inset: CGFloat
    /// The scroll bar's distance from the top and bottom edges.
    let scrollerInset: CGFloat

    func makeNSView(context: Context) -> NSScrollView {
        // TextKit 1, which the live preview's styling and hidden markers need.
        let storage = NSTextStorage()
        let layoutManager = NSLayoutManager()
        storage.addLayoutManager(layoutManager)
        let container = NSTextContainer(containerSize: NSSize(width: 0, height: CGFloat.greatestFiniteMagnitude))
        container.widthTracksTextView = true
        layoutManager.addTextContainer(container)
        let textView = NotesMarkdownTextView(frame: .zero, textContainer: container)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.autoresizingMask = [.width]
        textView.minSize = .zero
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        let scrollView = NSScrollView()
        scrollView.hasVerticalScroller = true
        scrollView.drawsBackground = false
        scrollView.autohidesScrollers = true
        scrollView.documentView = textView
        textView.isRichText = false
        textView.usesFontPanel = false
        textView.usesRuler = false
        textView.allowsUndo = true
        // What is typed is what `notes.md` holds: no smart quotes or dashes, replacements, corrections, detected links
        // or images (spell checking only underlines).
        textView.isAutomaticQuoteSubstitutionEnabled = false
        textView.isAutomaticDashSubstitutionEnabled = false
        textView.isAutomaticTextReplacementEnabled = false
        textView.isAutomaticSpellingCorrectionEnabled = false
        textView.isAutomaticLinkDetectionEnabled = false
        textView.isAutomaticDataDetectionEnabled = false
        textView.importsGraphics = false
        textView.allowsImageEditing = false
        textView.drawsBackground = false
        textView.font = .preferredFont(forTextStyle: .body)
        textView.textColor = .labelColor
        textView.delegate = context.coordinator
        return scrollView
    }

    func updateNSView(_ scrollView: NSScrollView, context: Context) {
        context.coordinator.text = $text
        scrollView.scrollerInsets = NSEdgeInsets(top: scrollerInset, left: 0, bottom: scrollerInset, right: 0)
        guard let textView = scrollView.documentView as? NSTextView else { return }
        textView.textContainerInset = NSSize(width: inset, height: inset)
        if textView.string != text { textView.string = text }
    }

    func makeCoordinator() -> Coordinator { Coordinator(text: $text) }

    final class Coordinator: NSObject, NSTextViewDelegate {
        var text: Binding<String>

        init(text: Binding<String>) { self.text = text }

        func textDidChange(_ notification: Notification) {
            guard let textView = notification.object as? NSTextView else { return }
            text.wrappedValue = textView.string
        }

        /// Links open only with ⌘-click (`NotesMarkdownTextView`), never through the text system.
        func textView(_ textView: NSTextView, clickedOnLink link: Any, at charIndex: Int) -> Bool { true }
    }
}

/// The solid card the notes are written on, and their placeholder while they load; only the size when not `framed`.
private struct NotesSurface: ViewModifier {
    let framed: Bool

    func body(content: Content) -> some View {
        let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)
        content
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(shape.fill(framed ? Palette.inputSurface : .clear))
            .overlay(shape.strokeBorder(framed ? Palette.surfaceBorder : .clear, lineWidth: 1).allowsHitTesting(false))
    }
}

/// Notes position Panel: the AI panel's card (the recording's side panel) with the Notes card below it, or right of it
/// with `AppSettings.stackedPanes`, the gap between them dragging to resize them (`AppSettings.notesPanelFraction`,
/// the same split on every page). Always the same split, the Notes card zero-length while hidden, so showing or hiding
/// it never builds `main` anew (the chat's scroll and question stay); `notes` is built only while shown, so a hidden
/// editor never takes the focus. The Notes card holds only the editor, edge to edge on the input surface.
struct NotesSplit<Main: View, Notes: View>: View {
    let model: AppModel
    let shown: Bool
    /// `main`'s, so the two cards match.
    let cornerRadius: CGFloat
    @ViewBuilder let main: Main
    @ViewBuilder let notes: Notes
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let vertical = !model.settings.stackedPanes
        let range = AppSettings.notesPanelFractionRange
        // Right of it, the card keeps the outer split's minimum for the AI panel, which its narrowest header fits. The
        // drag stops at the range the setting keeps, so the split never jumps when it ends.
        PaneSplit(vertical: vertical, firstMinimum: vertical ? 160 : 300, secondMinimum: vertical ? 120 : 200,
                  hidesSecond: !shown, initialFraction: model.settings.notesPanelFraction,
                  onResized: { model.setNotesPanelFraction($0) },
                  fractionRange: CGFloat(range.lowerBound)...CGFloat(range.upperBound)) {
            main
        } second: {
            if shown {
                notes
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .modifier(GlassCard(cornerRadius: cornerRadius, fill: Palette.inputSurface))
            }
        }
        .animation(reduceMotion ? nil : Motion.standard, value: shown)
    }
}

/// The AI panel header's Notes button in Panel mode, right after the tabs: shows or hides the Notes card; in the accent
/// color while it shows, as the header's search button.
struct NotesPanelButton: View {
    let model: AppModel
    let height: CGFloat

    var body: some View {
        let shown = model.settings.notesPanelShown
        Button { model.setNotesPanelShown(!shown) } label: {
            Label("Notes", systemImage: "note.text")
                .labelStyle(.iconOnly)
                .foregroundStyle(shown ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.primary))
        }
        .buttonStyle(BottomBarButtonStyle(height: height, horizontalPadding: 0))
        .help("Notes")
        .accessibilityAddTraits(shown ? .isSelected : [])
    }
}
