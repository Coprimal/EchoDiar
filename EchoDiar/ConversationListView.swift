import EchoCore
import SwiftUI

extension Notification.Name {
    /// ⌘⌫ or Del on the library page (posted by the app delegate's key monitor).
    static let deleteInSidebar = Notification.Name("EchoDiar.deleteInSidebar")
    /// ↑ or ↓ on the library page, `userInfo["delta"]` -1 or 1 (posted by the app delegate's key monitor).
    static let moveInSidebar = Notification.Name("EchoDiar.moveInSidebar")
}

/// The library as compact cards under pinned section headers (Today, Previous 3 days, …), in the library page's
/// sidebar, the recording's card above them while recording. Shows the sections it is given (one page of the
/// library), so callers can filter and page them. The open entry is selected and
/// scrolled into view. ⌘-click and ⇧-click select cards (not the recording's), from the open entry as in Mail, and the
/// selection bar shows at the top while any is selected. ⌘⌫ or Del deletes the selection, else the open conversation;
/// ↑/↓ open the previous or next entry. A refused organize action (`organizeNotice`) shows under the bar for a few
/// seconds. On the Folders tab (`folders` set) the folder rows and the expanded folders'
/// cards come first, then the unfiled meetings (`sections`) under "No Folder"; the selection and ↑/↓ follow that order.
struct ConversationListView: View {
    let model: AppModel
    let sections: [LibrarySection]
    var selectedID: UUID?
    /// The Folders tab's rows; nil on the Conversations tab.
    var folders: FolderTree?
    /// Expands or collapses a folder or smart folder row.
    var toggleFolder: (UUID) -> Void = { _ in }
    @State private var selection = ListSelection()
    /// A folder's name prompt or Delete confirmation.
    @State private var folderAction: FolderAction?
    /// A card's or the selection bar's "New Tag…" or "New Folder…".
    @State private var organizePrompt: OrganizePrompt?
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 8, pinnedViews: .sectionHeaders) {
                    if model.isRecording {
                        RecordingCard(model: model, selected: model.route == .recording)
                            .id(Self.recordingCardID)
                            .transition(cardTransition)
                    }
                    // Audio being imported, below the recording: they list as the newest once imported.
                    ForEach(model.audioImports.reversed()) { item in
                        AudioImportCard(item: item, model: model, selected: selection.isEmpty && item.id == selectedID)
                            .id(item.id)
                            .transition(cardTransition)
                    }
                    if let folders {
                        FoldersListView(model: model, tree: folders, card: card, toggle: toggleFolder,
                                        act: { folderAction = $0 })
                        if !sections.isEmpty {
                            FolderGroupHeader(title: "No Folder")
                                .modifier(ConversationDrop { model.moveConversations($0, toFolder: nil) })
                                .contextMenu { newFolderItem }
                        }
                    }
                    ForEach(sections) { section in
                        Section {
                            ForEach(section.conversations) { conversation in
                                card(conversation)
                                    .id(conversation.id)
                            }
                        } header: {
                            BucketHeader(bucket: section.bucket)
                        }
                    }
                }
                .padding(12)
                .background(OverlayScrollers())
                .animation(reduceMotion ? nil : Motion.standard, value: sections)
                .animation(reduceMotion ? nil : Motion.standard, value: model.isRecording)
                .animation(reduceMotion ? nil : Motion.standard, value: model.audioImports.map(\.id))
                .animation(reduceMotion ? nil : Motion.standard, value: folders)
            }
            // The empty area below the cards; the rows' and cards' own menus win over it.
            .contextMenu { if folders != nil { newFolderItem } }
            .modifier(FolderPrompts(model: model, action: $folderAction))
            .sheet(item: $organizePrompt) { OrganizeNameSheet(prompt: $0, model: model) }
            .safeAreaInset(edge: .top, spacing: 0) {
                VStack(spacing: 0) {
                    if !selection.isEmpty {
                        SelectionBar(conversations: selectedConversations, model: model,
                                     prompt: { organizePrompt = $0 }, onDelete: { part in
                            if DeleteMenuItems.delete(part, selectedConversations, model) { selection.clear() }
                        }, cancel: { selection.clear() })
                            // Slides down from under the header's line, and back up.
                            .transition(reduceMotion ? .opacity : .move(edge: .top))
                    }
                    if let notice = model.organizeNotice {
                        NoticeLine(text: notice).transition(.opacity)
                    }
                }
            }
            // The bar slides within the list, not over the sidebar's header.
            .clipped()
            .animation(reduceMotion ? nil : Motion.standard, value: selection.isEmpty)
            .animation(reduceMotion ? nil : Motion.standard, value: model.organizeNotice)
            // A notice goes after a few seconds; a new one starts its own time.
            .task(id: model.organizeNotice) {
                guard model.organizeNotice != nil, (try? await Task.sleep(for: .seconds(6))) != nil else { return }
                model.organizeNotice = nil
            }
            // Cards that left the list (search filter, deletion, a collapsed folder) are not selected. A new page is a
            // new list (`.id(page)` at the call site), so its selection starts empty.
            .onChange(of: order) { selection.prune(keeping: order) }
            // Esc cancels the selection instead of leaving the entry.
            .onChange(of: selection.isEmpty) { model.listSelectionActive = !selection.isEmpty }
            .onDisappear { model.listSelectionActive = false }
            // Centered when the sidebar appears; later only scrolled as far as needed, so a click on a visible
            // card does not move the list.
            .onAppear {
                guard let selectedID, let target = scrollID(selectedID) else { return }
                withAnimation(nil) { proxy.scrollTo(target, anchor: .center) }
            }
            // A plain click on another card opens it and ends the selection.
            .onChange(of: selectedID) {
                selection.clear()
                guard let selectedID, let target = scrollID(selectedID, onlyPlace: true) else { return }
                withAnimation(reduceMotion ? nil : Motion.standard) { proxy.scrollTo(target) }
            }
            // The recording's card, when ↑ opens it from below.
            .onChange(of: model.route) {
                guard model.route == .recording else { return }
                withAnimation(reduceMotion ? nil : Motion.standard) { proxy.scrollTo(Self.recordingCardID) }
            }
            .onReceive(NotificationCenter.default.publisher(for: .deleteInSidebar)) { _ in deleteFromKeyboard() }
            .onReceive(NotificationCenter.default.publisher(for: .moveInSidebar)) { note in
                guard let delta = note.userInfo?["delta"] as? Int else { return }
                move(by: delta)
            }
        }
    }

    private static let recordingCardID = "recordingCard"

    /// A meeting's card, selected and selecting as in Mail; in a folder and among the unfiled alike.
    private func card(_ conversation: Conversation) -> some View {
        ConversationCard(
            conversation: conversation, model: model,
            selected: selection.isEmpty
                ? conversation.id == selectedID : selection.ids.contains(conversation.id),
            select: { extend in
                // The sidebar's open entry is where the selection starts.
                if selection.isEmpty, let selectedID { selection.toggle(selectedID) }
                extend
                    ? selection.extend(to: conversation.id, in: order)
                    : selection.toggle(conversation.id)
            },
            prompt: { organizePrompt = $0 },
            dragIDs: {
                selection.ids.contains(conversation.id) ? selectedConversations.map(\.id) : [conversation.id]
            })
        .transition(cardTransition)
    }

    private var newFolderItem: some View {
        Button("New Folder…") { folderAction = .newFolder(parentID: nil) }
    }

    /// The meeting's first card: in an expanded folder (its own id there), else among the cards of `sections`. With
    /// `onlyPlace`, nil when it shows in several places, so a click on one of them does not scroll to another.
    private func scrollID(_ id: UUID, onlyPlace: Bool = false) -> AnyHashable? {
        let inSections = sections.contains { $0.conversations.contains { $0.id == id } }
        let places = (folders?.cardIDs(of: id) ?? []).map(AnyHashable.init) + (inSections ? [AnyHashable(id)] : [])
        guard !onlyPlace || places.count <= 1 else { return nil }
        return places.first ?? AnyHashable(id)
    }

    /// ⌘⌫ or Del: the selected cards, else the open conversation (the recording's card never). When the open
    /// conversation goes, the next card opens, the previous one for the last, else the list.
    private func deleteFromKeyboard() {
        var openID: UUID?
        if case .conversation(let id) = model.route { openID = id }
        if !selection.isEmpty {
            let targets = selectedConversations
            let deleting = Set(targets.filter { DeleteMenuItems.canDelete($0, model) }.map(\.id))
            // Before the delete, which goes back to the list at once. The next card opens only from there: not over a
            // page the route went to while the alert was up (a recording stopped, …), as on Windows.
            let next = openID.flatMap { deleting.contains($0) ? neighbour(of: $0, skipping: deleting) : nil }
            guard DeleteMenuItems.delete(.conversation, targets, model) else { return }
            selection.clear()
            if let next, model.route == .list { model.open(next, tab: model.detailTab) }
        } else if let openID, let conversation = model.conversations.first(where: { $0.id == openID }),
                  DeleteMenuItems.canDelete(conversation, model) {
            let next = neighbour(of: openID, skipping: [openID])
            guard DeleteMenuItems.delete(.conversation, conversation, model) else { return }
            if let next, model.route == .list { model.open(next, tab: model.detailTab) }
        } else if let openID, model.audioImport(openID) != nil {
            model.removeAudioImport(openID)
        }
    }

    /// The first card after `id` in list order that is not being deleted, else the nearest one before it.
    private func neighbour(of id: UUID, skipping deleting: Set<UUID>) -> UUID? {
        guard let index = order.firstIndex(of: id) else { return nil }
        return order[(index + 1)...].first { !deleting.contains($0) }
            ?? order[..<index].last { !deleting.contains($0) }
    }

    /// ↑/↓ with no card selected: the previous or next entry (the recording's card first while recording), opened as
    /// a click on its card opens it; the first or the last when none is open. Stops at the ends.
    private func move(by delta: Int) {
        guard selection.isEmpty else { return }
        let entries: [AppModel.Route] = (model.isRecording ? [.recording] : []) + order.map { .conversation($0) }
        let target = entries.firstIndex(of: model.route).map { $0 + delta } ?? (delta > 0 ? 0 : entries.count - 1)
        guard entries.indices.contains(target) else { return }
        switch entries[target] {
        case .conversation(let id): model.open(id, tab: model.detailTab)
        default: model.route = .recording
        }
    }

    /// The cards in list order: the expanded folders' (Folders tab), then the page's sections, so ↑/↓ and ⇧-click stay
    /// on the page. A meeting listed in several places counts once, where it shows first.
    private var listed: [Conversation] {
        var seen = Set<UUID>()
        return ((folders?.cards ?? []) + sections.flatMap(\.conversations)).filter { seen.insert($0.id).inserted }
    }

    /// The cards' ids in list order.
    private var order: [UUID] { listed.map(\.id) }

    /// The selected conversations in list order.
    private var selectedConversations: [Conversation] {
        listed.filter { selection.ids.contains($0.id) }
    }

    /// A small scale with a fade; only the fade with Reduce Motion.
    private var cardTransition: AnyTransition {
        reduceMotion ? .opacity : .scale(scale: 0.96).combined(with: .opacity)
    }
}

/// The selection's count, an Organize menu (`OrganizeMenuItems`), a Delete menu (the audio only, the video or the
/// conversations; `onDelete` gets which; each disabled when no selected conversation it applies to can be deleted now)
/// and Cancel (also Esc), across the top of the list under the header's line: a darker strip with a line under it, not
/// a card, so it does not read as an entry.
private struct SelectionBar: View {
    let conversations: [Conversation]
    let model: AppModel
    let prompt: (OrganizePrompt) -> Void
    let onDelete: (DeleteMenuItems.Part) -> Void
    let cancel: () -> Void

    /// Like the chat tab's bottom bar menus.
    private static let buttonHeight: CGFloat = 28

    var body: some View {
        let asks = !model.settings.deleteWithoutConfirmation
        let deletable = conversations.filter { DeleteMenuItems.canDelete($0, model) }
        let withAudio = deletable.contains(where: \.hasAudio)
        let withVideo = deletable.contains(where: \.hasVideo)
        HStack(spacing: 4) {
            Text("\(conversations.count) selected")
                .font(.subheadline)
                .lineLimit(1)
                .fixedSize()
            Spacer()
            barMenu(symbol: "tag", label: "Organize") {
                OrganizeMenuItems(conversations: conversations, model: model, prompt: prompt)
            }
            .help("Organize the selected conversations: AI, tags, folder")
            barMenu(symbol: "trash", label: "Delete") {
                Button(asks ? "Delete audio only…" : "Delete audio only") { onDelete(.audio) }
                    .disabled(!withAudio)
                Button(asks ? "Delete video…" : "Delete video") { onDelete(.video) }
                    .disabled(!withVideo)
                Button(asks ? "Delete conversations…" : "Delete conversations") { onDelete(.conversation) }
            }
            .disabled(deletable.isEmpty)
            .help("Delete the audio, the video or the selected conversations")
            Button(action: cancel) {
                Label("Cancel", systemImage: "xmark").labelStyle(.iconOnly)
            }
            .buttonStyle(BottomBarButtonStyle(height: Self.buttonHeight, horizontalPadding: 0))
            .keyboardShortcut(.cancelAction)
            .help("Cancel the selection (Esc)")
        }
        // The count in line with the cards' text (the list's 12 pt padding plus their 8 pt inset).
        .padding(.leading, 20)
        .padding(.trailing, 12)
        .padding(.vertical, 6)
        // Opaque, so cards scrolling under it do not show through; darker than the panel, so the buttons stand out.
        .background(Color.black.opacity(0.2))
        .background(Palette.surface)
        .overlay(alignment: .bottom) { Divider() }
    }

    /// A capsule with the symbol and a chevron, like the chat tab's bottom bar menus.
    private func barMenu<Items: View>(symbol: String, label: LocalizedStringKey,
                                      @ViewBuilder items: () -> Items) -> some View {
        Menu(content: items) {
            HStack(spacing: 4) {
                Image(systemName: symbol).accessibilityLabel(label)
                MenuChevron()
            }
        }
        .menuStyle(.button)
        .buttonStyle(BottomBarButtonStyle(height: Self.buttonHeight, horizontalPadding: 10))
        .menuIndicator(.hidden)
        .fixedSize()
    }
}

/// A refused organize action (`AppModel.organizeNotice`), as a strip like the selection bar's, under it.
private struct NoticeLine: View {
    let text: String

    var body: some View {
        Text(verbatim: text)
            .font(.caption)
            .foregroundStyle(.secondary)
            .lineLimit(2)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.leading, 20)
            .padding(.trailing, 12)
            .padding(.vertical, 6)
            .background(Color.black.opacity(0.2))
            .background(Palette.surface)
            .overlay(alignment: .bottom) { Divider() }
    }
}

/// "New Tag…" (a name and a description; the tag goes to the meetings) or "New Folder…" (a top-level folder the
/// meetings move to) of a card or the selection bar, with the texts of Settings › Organize. A name the library refuses
/// keeps the sheet open with the reason.
private struct OrganizeNameSheet: View {
    let prompt: OrganizePrompt
    let model: AppModel
    @State private var name = ""
    @State private var descriptionDraft = ""
    @State private var error: String?
    @State private var saving = false
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        let newTag = prompt.kind == .newTag
        let title: LocalizedStringKey = newTag ? "Add Tag" : "Add Folder"
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.title3.weight(.semibold))
            Text("Name")
            field(TextField("Name", text: $name))
            if newTag {
                Text("Description")
                Text("Used by AI to choose this tag.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                field(TextField("Description", text: $descriptionDraft, axis: .vertical).lineLimit(2...4))
            }
            if let error {
                Text(verbatim: error)
                    .font(.caption)
                    .foregroundStyle(.red)
            }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Save", action: save)
                    .keyboardShortcut(.defaultAction)
                    .disabled(saving || !valid)
            }
        }
        .padding(20)
        .frame(width: 420)
        .buttonBorderShape(.capsule)
        .onChange(of: name) { error = nil }
    }

    /// Not empty once stored.
    private var valid: Bool {
        prompt.kind == .newTag
            ? LibraryTags.normalizedName(name) != nil : LibraryFolders.normalizedName(name) != nil
    }

    private func save() {
        let name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        saving = true
        Task {
            error = prompt.kind == .newTag ? await addTag(name) : await addFolder(name)
            saving = false
            if error == nil { dismiss() }
        }
    }

    /// The error to show, nil when done. `createTag` gives an existing tag's id for its name, so that is refused first.
    private func addTag(_ name: String) async -> String? {
        if model.organize.tags.tag(named: name) != nil {
            return String(localized: "A tag with this name already exists.")
        }
        let description = descriptionDraft.trimmingCharacters(in: .whitespacesAndNewlines)
        // Nil: not saved (logged).
        guard let id = await model.createTag(name: name, description: description) else { return nil }
        await OrganizeMenuItems.assign(id, to: prompt.conversationIDs, model)
        return nil
    }

    /// The error to show, nil when done. A top-level folder fails only when one has the name.
    private func addFolder(_ name: String) async -> String? {
        guard let id = await model.createFolder(name: name) else {
            return String(localized: "A folder with this name already exists here.")
        }
        model.moveConversations(prompt.conversationIDs, toFolder: id)
        return nil
    }

    private func field(_ field: some View) -> some View {
        field
            .textFieldStyle(.plain)
            .labelsHidden()
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
    }
}

/// The section's title ("Today", "Previous 3 days", …) as muted text, leading, in line with the cards' content (their
/// 8 pt inset). On the sidebar's panel, so cards scrolling under the pinned header do not show through.
private struct BucketHeader: View {
    let bucket: LibraryBucket

    var body: some View {
        Text(title)
            .font(.caption.weight(.semibold))
            .foregroundStyle(.secondary)
            .accessibilityAddTraits(.isHeader)
            .padding(.leading, 8)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.vertical, 6)
            // The list's 12 pt padding, so the background reaches the column edges.
            .background(Palette.surface.padding(.horizontal, -12))
    }

    private var title: String {
        switch bucket {
        case .today: String(localized: "Today")
        case .previous3Days: String(localized: "Previous 3 days")
        case .last7Days: String(localized: "Last 7 days")
        case .last30Days: String(localized: "Last 30 days")
        case .older: String(localized: "Older")
        }
    }
}

/// Thin scrollers that show only while scrolling, as with a trackpad, even when a mouse makes macOS show the wide
/// always-visible ones: those look too heavy on the sidebar's panel. Placed in the scroll content, to reach its
/// `NSScrollView`; AppKit resets the style when the system preference changes, so it is set again then.
private struct OverlayScrollers: NSViewRepresentable {
    func makeNSView(context: Context) -> NSView { Bridge() }
    func updateNSView(_ view: NSView, context: Context) {}

    private final class Bridge: NSView {
        private var observer: NSObjectProtocol?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            apply()
            guard observer == nil else { return }
            observer = NotificationCenter.default.addObserver(
                forName: NSScroller.preferredScrollerStyleDidChangeNotification, object: nil, queue: .main
            ) { [weak self] _ in
                // After the scroll view's own handler, which sets the preferred style.
                DispatchQueue.main.async { self?.apply() }
            }
        }

        deinit {
            if let observer { NotificationCenter.default.removeObserver(observer) }
        }

        private func apply() {
            // The scroller keeps its own style once made: set both.
            enclosingScrollView?.scrollerStyle = .overlay
            enclosingScrollView?.verticalScroller?.scrollerStyle = .overlay
        }
    }
}
