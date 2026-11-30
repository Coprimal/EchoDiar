import EchoCore
import SwiftUI

/// The open conversation's Notes tab in the AI panel: the user's own notes (`notes.md`), which the next summary takes
/// into account. Until the file is read off the main thread, a placeholder of the same shape stands in for the editor,
/// so nothing typed can replace notes not read yet; only text typed after that is saved (`AppModel.editNotes`), about
/// 1 s after typing stops and at once when the tab, the conversation or the panel goes away, always into this
/// conversation's folder. A `notes.md` that exists but cannot be read is never edited: a message replaces the editor.
/// `AIPanelView` keys it by the conversation's id, so another conversation gets a new view.
struct NotesView: View {
    let conversation: Conversation
    let model: AppModel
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
                    .modifier(NotesSurface())
            } else if loaded {
                NotesEditor(text: Binding(get: { text }, set: { new in
                    guard loaded, new != text else { return }
                    text = new
                    model.editNotes(new, in: folder)
                }))
            } else {
                DetailLoadingPane(framed: false)
                    .modifier(NotesSurface())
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
/// while it is empty.
struct NotesEditor: View {
    @Binding var text: String

    var body: some View {
        TextEditor(text: $text)
            .font(.body)
            .scrollContentBackground(.hidden)
            .padding(8)
            .overlay(alignment: .topLeading) {
                if text.isEmpty {
                    // Lined up with the editor's first line (its text sits 5 pt in from its edge).
                    Text("Your notes. The next summary takes them into account.")
                        .foregroundStyle(.tertiary)
                        .padding(.leading, 13)
                        .padding(.top, 8)
                        .allowsHitTesting(false)
                }
            }
            .modifier(NotesSurface())
    }
}

/// The solid card the notes are written on, and their placeholder while they load.
private struct NotesSurface: ViewModifier {
    func body(content: Content) -> some View {
        let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)
        content
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(shape.fill(Palette.inputSurface))
            .overlay(shape.strokeBorder(Palette.surfaceBorder, lineWidth: 1).allowsHitTesting(false))
    }
}
