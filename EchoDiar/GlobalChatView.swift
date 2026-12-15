import AppKit
import EchoAI
import EchoCore
import SwiftUI

/// The chat across the library, the library sidebar's Chat tab (`AppModel.globalChatOpen`): questions answered from
/// the indexed conversations, each answer with its numbered sources under it. `[n mm:ss]` / `[n]` citations and the
/// sources open the conversation at that moment or its summary, the chat staying beside it in the sidebar. The
/// messages, then a bar with the menus, "Start a fresh chat" and History in one row, and the question; in the 360 pt
/// sidebar the model name truncates. With RAG off, an intro and the way to Settings › AI Settings › Library chat.
struct GlobalChatView: View {
    let model: AppModel
    /// The messages, the bar and the intro in cards of their own, padded like `TranscriptView`'s panes so the view
    /// fills its slot as it is; false inside a panel that draws the card (the sidebar's well, under its Conversations
    /// | Chat header), as `LiveChatView` in the recording's side panel. The History panel keeps its raised card.
    var framed = true
    @State private var chat: [ChatLog.Message] = []
    /// The open chat's title, when it was resumed from the history with one.
    @State private var chatTitle: String?
    @State private var question = ""
    @FocusState private var questionFocused: Bool
    @State private var toast: LocalizedStringKey?
    /// Hides the toast 2 s after it shows; replaced by each new toast.
    @State private var toastTask: Task<Void, Never>?
    /// A web link from model output, opened only once its destination is confirmed.
    @State private var pendingLink: URL?
    /// The library chat's earlier chats, newest first.
    @State private var archives: [ChatArchive.Entry] = []
    /// The History panel is open.
    @State private var showingHistory = false
    /// The History panel's search field is shown; hidden (the query cleared) whenever the panel closes.
    @State private var searchingHistory = false
    @State private var historyQuery = ""
    @State private var historySearchFocus = false
    /// Each earlier chat's messages, by id, read while the search field shows.
    @State private var archiveTexts: [UUID: String] = [:]
    /// The alert confirming that every earlier chat is deleted is open.
    @State private var confirmingClear = false
    /// The earlier chat under the pointer, which shows its Remove button.
    @State private var hoveredEntry: UUID?
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private static let chatEnd = "chatEnd"
    /// The height of a one-line question field.
    private static let inputHeight = BottomBarButtonStyle.height
    /// The menu row, above the question: a bit smaller.
    private static let chatMenuHeight = MainView.headerControlHeight
    /// The model badge and the round Copy under an answer.
    private static let answerFooterHeight: CGFloat = 22

    var body: some View {
        VStack(spacing: 10) {
            if model.settings.ragEnabled {
                chatPane
                errorText
                bottomBar
            } else {
                intro
            }
        }
        .padding(framed ? 12 : 0)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .overlay(alignment: .bottom) { toastView }
        .environment(\.openURL, OpenURLAction(handler: openLink))
        .modifier(WebLinkConfirmation(link: $pendingLink))
        .task { model.refreshInstalledModels() }
        // Opening the Chat tab (or turning RAG on) puts the cursor in the question.
        .task(id: model.settings.ragEnabled) {
            guard model.settings.ragEnabled else { return }
            try? await Task.sleep(for: .milliseconds(50))
            if !Task.isCancelled { questionFocused = true }
        }
        // An answer saved, Start fresh, Resume and a new title.
        .task(id: LoadKey(jobsEnded: model.aiJobEnds[nil] ?? 0, changes: model.chatHistoryChanges)) { await loadChat() }
        .onChange(of: showingHistory) { _, shown in
            if !shown { setHistorySearch(false) }
        }
    }

    private struct LoadKey: Equatable {
        let jobsEnded: Int
        let changes: Int
    }

    // MARK: - RAG off

    /// What the chat does, and the way to turn it on.
    private var intro: some View {
        VStack(spacing: 12) {
            Image(systemName: "sparkles")
                .font(.system(size: 28))
                .foregroundStyle(.secondary)
            Text("Ask across conversations").font(.headline)
            Text("Ask a question about all your conversations: the answer comes from the passages that match it, with links to the moments it cites.")
                .foregroundStyle(.secondary)
            Text("It needs an index of your transcripts, built on this Mac by default.")
                .font(.callout)
                .foregroundStyle(.secondary)
            // The path as text: too long for a button in the sidebar.
            Text("Turn on in Settings › AI Settings › Library chat")
                .font(.callout)
                .foregroundStyle(.secondary)
            Button("Open Settings") { model.openSettings(tab: .aiSettings, subTab: "library") }
                .buttonStyle(BottomBarButtonStyle(prominent: true))
                .padding(.top, 4)
        }
        .multilineTextAlignment(.center)
        .fixedSize(horizontal: false, vertical: true)
        .frame(maxWidth: 360)
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .modifier(FramedCard(framed: framed, cornerRadius: 20))
    }

    // MARK: - Chat

    /// The messages, or a hint with example questions while there are none.
    private var chatPane: some View {
        Group {
            if chat.isEmpty && libraryJob == nil {
                emptyHint
            } else {
                messages
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modifier(FramedCard(framed: framed, cornerRadius: 20))
        .overlay(alignment: .trailing) {
            if showingHistory {
                historyPanel
                    .transition(reduceMotion ? .opacity : .move(edge: .trailing).combined(with: .opacity))
            }
        }
    }

    private var emptyHint: some View {
        VStack(spacing: 10) {
            Text("Ask a question about all your conversations below.")
            VStack(spacing: 4) {
                Text("For example:")
                exampleButton(String(localized: "What did we decide about the launch date?"))
                exampleButton(String(localized: "Who mentioned the budget, and when?"))
                exampleButton(String(localized: "What are my open action items?"))
            }
            .font(.callout)
        }
        .foregroundStyle(.secondary)
        .multilineTextAlignment(.center)
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    /// An example question of the empty hint, in the hint's italic secondary text: a click asks it at once.
    private func exampleButton(_ text: String) -> some View {
        Button { ask(text) } label: {
            Text(text).italic()
        }
        .buttonStyle(ExampleQuestionStyle())
        .disabled(!canAsk)
    }

    private var messages: some View {
        ScrollViewReader { proxy in
            ScrollView {
                VStack(alignment: .leading, spacing: 20) {
                    ForEach(Array(chat.enumerated()), id: \.offset) { _, message in
                        messageView(message.role, text: message.text, model: message.model,
                                    references: message.references ?? [])
                    }
                    if let job = libraryJob, case .question(let asked) = job.payload.kind {
                        messageView(.user, text: asked, model: nil, references: [])
                        if let text = model.aiJobText[nil] {
                            // The sources are saved with the answer: its citations link once it is saved.
                            messageView(.assistant, text: text, model: currentModel, references: [],
                                        isStreaming: true)
                        } else {
                            HStack(spacing: 6) {
                                ProgressView().controlSize(.small)
                                if let status = jobStatus {
                                    Text(status).foregroundStyle(.secondary)
                                }
                            }
                        }
                    }
                    Color.clear.frame(height: 1).id(Self.chatEnd)
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 16)
            }
            .onAppear { proxy.scrollTo(Self.chatEnd, anchor: .bottom) }
            .onChange(of: chat.count) { _, _ in proxy.scrollTo(Self.chatEnd, anchor: .bottom) }
            .onChange(of: model.aiJobText[nil]?.count) { _, _ in proxy.scrollTo(Self.chatEnd, anchor: .bottom) }
        }
    }

    /// `references` is never nil here: an answer without sources keeps its `[n]` and `[mm:ss]` as plain text.
    @ViewBuilder private func messageView(
        _ role: ChatLog.Message.Role, text: String, model: String?, references: [ChatLog.Reference],
        isStreaming: Bool = false
    ) -> some View {
        if role == .user {
            Text(text)
                .textSelection(.enabled)
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .background(Palette.hoverFill, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .frame(maxWidth: .infinity, alignment: .trailing)
        } else {
            VStack(alignment: .leading, spacing: 6) {
                MarkdownText(text: text, references: references)
                if !references.isEmpty { sources(references) }
                HStack(spacing: 6) {
                    if let model, !model.isEmpty {
                        Text(model)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .padding(.horizontal, 8)
                            .frame(height: Self.answerFooterHeight)
                            .background(Capsule().fill(Palette.inputSurface))
                    }
                    if !isStreaming {
                        Button { copyAnswer(text) } label: {
                            Label("Copy", systemImage: "square.on.square").labelStyle(.iconOnly).font(.caption2)
                        }
                        .buttonStyle(BottomBarButtonStyle(height: Self.answerFooterHeight, horizontalPadding: 0))
                        .help("Copy the answer")
                    }
                }
            }
        }
    }

    /// The answer's sources, "n · title · date": a click opens the conversation's summary; a deleted one is dimmed.
    private func sources(_ references: [ChatLog.Reference]) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            Text("Sources")
                .font(.caption)
                .foregroundStyle(.secondary)
                .padding(.horizontal, 8)
                .padding(.bottom, 2)
            ForEach(references, id: \.number) { reference in sourceRow(reference) }
        }
    }

    private func sourceRow(_ reference: ChatLog.Reference) -> some View {
        let conversation = model.conversations.first { $0.id == reference.conversationID }
        return Button {
            withAnimation(Motion.standard) { model.openReference(id: reference.conversationID, seconds: nil) }
        } label: {
            HStack(spacing: 0) {
                // Titles may come from a model: plain text, never Markdown.
                Text(verbatim: "\(reference.number) · \(conversation?.title ?? reference.title)")
                    .lineLimit(1)
                    .truncationMode(.tail)
                if let date = conversation?.createdAt {
                    Text(verbatim: " · \(date.formatted(date: .abbreviated, time: .omitted))")
                        .foregroundStyle(.secondary)
                        .fixedSize()
                }
                Spacer(minLength: 0)
            }
            .font(.caption)
            .padding(.horizontal, 8)
            .padding(.vertical, 4)
        }
        .buttonStyle(HistoryRowStyle())
        .disabled(conversation == nil)
        .help(conversation == nil ? "This conversation was deleted" : "Open this conversation")
    }

    // MARK: - History

    /// The open chat, then the earlier ones, newest first: a click makes one the open chat (the open one goes to the
    /// history), not while an answer streams.
    private var historyPanel: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text("History").font(.headline)
                Spacer(minLength: 0)
                Button { setHistorySearch(!searchingHistory) } label: {
                    Label("Search chats", systemImage: "magnifyingglass").labelStyle(.iconOnly)
                        .foregroundStyle(searchingHistory ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.primary))
                }
                .buttonStyle(RowIconButtonStyle())
                .help("Search chats")
                .padding(.trailing, 6)
                Button { confirmingClear = true } label: {
                    Label("Delete all earlier chats", systemImage: "trash").labelStyle(.iconOnly)
                }
                .buttonStyle(RowIconButtonStyle())
                .disabled(archives.isEmpty || libraryJob != nil)
                .help("Delete all earlier chats")
                .padding(.trailing, 6)
                Button(action: closeHistory) {
                    Label("Close", systemImage: "xmark").labelStyle(.iconOnly)
                }
                .buttonStyle(RowIconButtonStyle())
                .keyboardShortcut(.cancelAction)
                .help("Close the history")
            }
            .padding(.horizontal, 14)
            .padding(.top, 12)
            if searchingHistory {
                ChatHistorySearchField(query: $historyQuery, focusRequest: $historySearchFocus) {
                    setHistorySearch(false)
                }
                .padding(.horizontal, 10)
                .padding(.top, 6)
                .transition(.move(edge: .top).combined(with: .opacity))
            }
            ScrollView {
                let query = searchingHistory ? historyQuery : ""
                let current = currentChatText(query)
                // Typos only when no chat matches without them (`SearchText.filter`).
                let typos = !ChatArchive.matches(title: chatTitle ?? "", text: current, query: query)
                    && !archives.contains { ChatArchive.matches(title: $0.title, text: archiveTexts[$0.id], query: query) }
                let shown = archives.filter {
                    ChatArchive.matches(title: $0.title, text: archiveTexts[$0.id], query: query, typos: typos)
                }
                let currentShown = ChatArchive.matches(title: chatTitle ?? "", text: current, query: query, typos: typos)
                VStack(spacing: 2) {
                    if currentShown { currentChatRow }
                    ForEach(shown) { entry in historyRow(entry) }
                    let noMatch = shown.isEmpty && !currentShown
                    if noMatch || archives.isEmpty {
                        // Inset as the header's title and the rows' text.
                        (noMatch ? Text("No matching chats") : Text("No earlier chats"))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .padding(.horizontal, 8)
                            .padding(.top, 8)
                    }
                }
                .padding(6)
            }
            .disabled(libraryJob != nil)
        }
        // At most the Chat tab's width: the 360 pt sidebar leaves it less.
        .frame(maxWidth: 260)
        .frame(maxHeight: .infinity, alignment: .top)
        .modifier(GlassCard(cornerRadius: 14, raised: true))
        .padding(8)
        // The earlier chats' messages, read off the main thread when the field shows and when the chats change.
        .task(id: searchingHistory ? archives : nil) { await loadArchiveTexts() }
        .alert("Delete all earlier chats?", isPresented: $confirmingClear) {
            Button("Delete", role: .destructive) { model.clearLibraryChats() }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("The open chat stays. This can't be undone.")
        }
    }

    /// The open chat, first and highlighted: its title, else its first question; "New chat" while it is empty.
    private var currentChatRow: some View {
        VStack(alignment: .leading, spacing: 2) {
            // The title may come from a model: plain text, never Markdown.
            Text(chatTitle ?? chat.first { $0.role == .user }?.text ?? String(localized: "New chat")).lineLimit(2)
            (chat.isEmpty ? Text("Current") : Text("Current · \(chat.count) messages"))
                .font(.caption)
                .foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.hoverFill))
    }

    private func historyRow(_ entry: ChatArchive.Entry) -> some View {
        Button {
            model.resumeLibraryChat(entry)
            closeHistory()
        } label: {
            VStack(alignment: .leading, spacing: 2) {
                // The title may come from a model: plain text, never Markdown.
                Text(entry.title).lineLimit(2)
                Text("\(entry.archivedAt.formatted(date: .abbreviated, time: .shortened)) · \(entry.messageCount) messages")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.leading, 8)
            // Room for the Remove button.
            .padding(.trailing, 28)
            .padding(.vertical, 6)
        }
        .buttonStyle(HistoryRowStyle(hovered: hoveredEntry == entry.id))
        .overlay(alignment: .trailing) {
            if hoveredEntry == entry.id {
                Button { model.deleteLibraryChat(entry) } label: {
                    Label("Remove", systemImage: "trash").labelStyle(.iconOnly).font(.caption)
                }
                .buttonStyle(RowIconButtonStyle())
                .help("Remove this chat")
                .padding(.trailing, 10)
                .transition(.opacity)
            }
        }
        .onHover { hovering in
            withAnimation(Motion.hover) {
                if hovering {
                    hoveredEntry = entry.id
                } else if hoveredEntry == entry.id {
                    hoveredEntry = nil
                }
            }
        }
    }

    private func closeHistory() {
        withAnimation(Motion.standard) { showingHistory = false }
    }

    /// The open chat's messages on one string for the search; nil (not joined) while the query is blank.
    private func currentChatText(_ query: String) -> String? {
        query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            ? nil : chat.map(\.text).joined(separator: "\n")
    }

    /// Shows the History search field, focused, or hides it, clearing the query and the messages read for it.
    private func setHistorySearch(_ shown: Bool) {
        withAnimation(reduceMotion ? nil : Motion.standard) { searchingHistory = shown }
        if shown {
            historySearchFocus = true
        } else {
            historyQuery = ""
            archiveTexts = [:]
        }
    }

    private func loadArchiveTexts() async {
        guard searchingHistory else { return }
        let folder = model.globalChatFolder
        let texts = await Task.detached(priority: .userInitiated) { ChatArchive.searchTexts(in: folder) }.value
        guard !Task.isCancelled else { return }
        archiveTexts = texts
    }

    @ViewBuilder private var errorText: some View {
        if let error = model.aiError, error.conversationID == nil {
            Text(error.message)
                .font(.callout)
                .foregroundStyle(.red)
                .lineLimit(4)
                .frame(maxWidth: .infinity, alignment: .leading)
                // Unframed, no outer padding keeps it off the well's edge: inset like the bar's content.
                .padding(.horizontal, framed ? 0 : 14)
        }
    }

    // MARK: - Bottom bar

    /// The index's progress, the menus, "Start a fresh chat" and History (one row), the question with Send, then the
    /// missing-model warning.
    private var bottomBar: some View {
        VStack(alignment: .leading, spacing: 8) {
            indexingLine
            // One row at any width: only the model menu shrinks (its name truncates), the rest keep their size.
            HStack(spacing: 8) {
                AIModelMenu(model: model, purpose: .chat, height: Self.chatMenuHeight)
                AILanguageMenu(model: model, height: Self.chatMenuHeight)
                    .fixedSize()
                chatButtons
                    .fixedSize()
                Spacer(minLength: 0)
            }
            questionRow
            AISetupHints(model: model, purpose: .chat)
                .font(.caption)
                .foregroundStyle(.secondary)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
        .modifier(FramedCard(framed: framed, cornerRadius: 20))
    }

    @ViewBuilder private var chatButtons: some View {
        freshChatButton
        Button {
            withAnimation(Motion.standard) { showingHistory.toggle() }
        } label: {
            Label("History", systemImage: "clock.arrow.circlepath").labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(height: Self.chatMenuHeight, horizontalPadding: 0))
        .help("Earlier chats across conversations")
    }

    /// The question (1 to 6 lines; Return sends, Shift+Return starts a new line) and Send (Stop while answering), at
    /// the bottom of the field: centered with it while it has one line.
    private var questionRow: some View {
        HStack(alignment: .bottom, spacing: 8) {
            TextField("Ask anything…", text: $question, axis: .vertical)
                .textFieldStyle(.plain)
                .focused($questionFocused)
                .lineLimit(1...6)
                .onSubmit(ask)
                .onKeyPress(.return, phases: .down) { press in
                    guard press.modifiers.contains(.shift) else { return .ignored }
                    NSApp.sendAction(#selector(NSResponder.insertNewlineIgnoringFieldEditor(_:)), to: nil, from: nil)
                    return .handled
                }
                // The field takes the focus when the Chat tab opens, so the window's Esc (Back: a conversation or the
                // recording goes to the list, nothing on the list) never gets the key: an empty field passes it on.
                // The tab stays open either way. With a question typed, Esc stays the field's own.
                .onKeyPress(.escape) {
                    guard question.isEmpty, !showingHistory else { return .ignored }
                    model.goBack()
                    return .handled
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 7)
                .frame(maxWidth: .infinity, minHeight: Self.inputHeight, alignment: .leading)
                .background(RoundedRectangle(cornerRadius: Self.inputHeight / 2, style: .continuous)
                    .fill(Palette.inputSurface))
            if libraryJob != nil {
                Button { model.stopAIJob(nil) } label: {
                    Label("Stop", systemImage: "stop.fill").labelStyle(.iconOnly)
                }
                .buttonStyle(BottomBarButtonStyle(prominent: true, horizontalPadding: 0))
                .help("Stop the answer")
            } else {
                Button("Send", action: ask)
                    .buttonStyle(BottomBarButtonStyle(prominent: true))
                    .disabled(!canAsk || question.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
    }

    /// Archives the chat so the next question starts without history; not while it is empty or an answer streams.
    private var freshChatButton: some View {
        Button { model.startFreshLibraryChat() } label: {
            Label("Start a fresh chat", systemImage: "plus.bubble").labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(height: Self.chatMenuHeight, horizontalPadding: 0))
        .help("Start a fresh chat")
        .disabled(chat.isEmpty || libraryJob != nil)
    }

    /// While the index is built or still empty: how far it is, or why it waits. Asking stays allowed (the answer uses
    /// what is indexed so far).
    @ViewBuilder private var indexingLine: some View {
        let status = model.ragStatus
        // A missing embedder or confirmation stops the pass before it counts the conversations (`total` stays 0).
        let waiting = status.indexed == 0 && (status.message != nil || status.needsConsent || status.total > 0)
        if (status.running && status.indexed < status.total) || (!status.running && waiting) {
            HStack(spacing: 6) {
                if status.running {
                    ProgressView().controlSize(.small)
                    Text(status.paused ? "Indexing paused at \(status.indexed) of \(status.total)"
                         : "Indexing \(status.indexed) of \(status.total)…")
                        .lineLimit(1)
                } else {
                    Label(status.needsConsent ? String(localized: "Confirm the embedding provider in Settings › AI Settings › Library chat.")
                          : status.message ?? String(localized: "Your conversations are not indexed yet."),
                          systemImage: "exclamationmark.triangle")
                        .lineLimit(2)
                    Spacer(minLength: 0)
                    Button("Settings") { model.openSettings(tab: .aiSettings, subTab: "library") }
                        .modifier(CapsuleButton())
                }
            }
            .font(.caption)
            .foregroundStyle(.secondary)
        }
    }

    @ViewBuilder private var toastView: some View {
        if let toast {
            Text(toast)
                .padding(.horizontal, 14)
                .padding(.vertical, 8)
                .modifier(GlassCard(cornerRadius: 14))
                .padding(.bottom, 110)
                .transition(reduceMotion ? .opacity : .offset(y: 8).combined(with: .opacity))
        }
    }

    // MARK: - State

    /// The chat provider's picked model ("" = a CLI's own default).
    private var currentModel: String? {
        model.currentAIProvider(for: .chat).map { model.aiModel(for: $0, purpose: .chat) }
    }

    /// The library question running now (the nil key).
    private var libraryJob: AppModel.AIJobs.Entry? {
        model.aiJobs.entry(for: nil)
    }

    /// What the library question does before its first text: "Queued" behind another in-app job, else its status.
    private var jobStatus: String? {
        model.aiJobs.isQueued(nil) ? String(localized: "Queued") : model.aiJobStatus[nil]
    }

    /// As `askLibrary`'s guard: one library question at a time; the conversations' jobs do not block it.
    private var canAsk: Bool {
        model.aiJobs.entry(for: nil) == nil && model.settings.ragEnabled && model.currentAIProvider(for: .chat) != nil
    }

    private func loadChat() async {
        let folder = model.globalChatFolder
        let (log, entries) = await Task.detached(priority: .utility) {
            (ChatLog.read(from: folder), ChatArchive.entries(in: folder))
        }.value
        guard !Task.isCancelled else { return }
        (chat, chatTitle, archives) = (log.messages, log.title, entries)
    }

    private func ask() {
        let text = question.trimmingCharacters(in: .whitespacesAndNewlines)
        guard canAsk, !text.isEmpty else { return }
        model.askLibrary(text)
        question = ""
    }

    /// Asks `text` (an example question) as `ask` does; the typed question stays as it is.
    private func ask(_ text: String) {
        guard canAsk else { return }
        model.askLibrary(text)
    }

    /// Shows `text` for 2 s; a newer toast replaces it and gets its own 2 s.
    private func showToast(_ text: LocalizedStringKey) {
        toastTask?.cancel()
        withAnimation(.snappy(duration: 0.2)) { toast = text }
        toastTask = Task {
            try? await Task.sleep(for: .seconds(2))
            guard !Task.isCancelled else { return }
            withAnimation(.snappy(duration: 0.2)) { toast = nil }
        }
    }

    private func copyAnswer(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
        showToast("Copied")
    }

    /// Source citations open their conversation (at the cited moment, or its summary) when it is still in the
    /// library; web links open in the browser once the alert showing their destination is confirmed (the link text is
    /// model output); anything else is dropped.
    private func openLink(_ url: URL) -> OpenURLAction.Result {
        if url.scheme?.lowercased() == LibraryCitation.scheme {
            guard let target = LibraryCitation.parse(url),
                  model.conversations.contains(where: { $0.id == target.id }) else { return .discarded }
            withAnimation(Motion.standard) { model.openReference(id: target.id, seconds: target.seconds) }
            return .handled
        }
        guard ["http", "https"].contains(url.scheme?.lowercased() ?? "") else { return .discarded }
        pendingLink = url
        return .handled
    }
}

/// An example question of the Global Chat's empty hint: plain text in the hint's color, brighter with a pointing hand
/// on hover, dimmed when disabled.
private struct ExampleQuestionStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        Highlight(configuration: configuration)
    }

    private struct Highlight: View {
        let configuration: ButtonStyleConfiguration
        @State private var hovered = false
        @Environment(\.isEnabled) private var isEnabled

        var body: some View {
            configuration.label
                .foregroundStyle(hovered && isEnabled ? AnyShapeStyle(.primary) : AnyShapeStyle(.secondary))
                .opacity(configuration.isPressed ? 0.6 : isEnabled ? 1 : 0.45)
                .contentShape(Rectangle())
                .animation(Motion.hover, value: hovered)
                .onHover { hovered = $0 }
                .pointerStyle(isEnabled ? .link : nil)
        }
    }
}
