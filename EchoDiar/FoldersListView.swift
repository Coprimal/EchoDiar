import EchoCore
import SwiftUI

/// The Folders tab's folder rows, from the library's folders and the meetings the list shows (searched and filtered,
/// newest first): the folder tree (siblings by name) with each expanded folder's subfolders, then its own meetings,
/// then the smart folders (by name) with each expanded one's matching meetings. While a search or filter is active,
/// the rows without a matching meeting are left out.
struct FolderTree: Equatable {
    enum Item: Identifiable, Equatable {
        case folder(LibraryFolder, depth: Int, count: Int, expanded: Bool)
        case smartFolder(SmartFolder, count: Int, expanded: Bool)
        /// A meeting in the expanded folder or smart folder `placeID`; `depth` is that folder's.
        case card(Conversation, placeID: UUID, depth: Int)

        /// A meeting listed in several places has one card per place.
        var id: String {
            switch self {
            case .folder(let folder, _, _, _): folder.id.uuidString
            case .smartFolder(let smart, _, _): smart.id.uuidString
            case .card(let conversation, let placeID, _): "\(placeID.uuidString)/\(conversation.id.uuidString)"
            }
        }
    }

    let items: [Item]
    /// No folder and no smart folder at all, and nothing searched or filtered: the "No folders yet." box shows.
    let showsEmptyBox: Bool
    /// Searched or filtered and no row has a match: the section is left out.
    let hidden: Bool

    init(organize: Organize, list: [Conversation], filtering: Bool, expanded: Set<UUID>) {
        let folders = organize.folders
        let listIDs = Set(list.map(\.id))
        var ownFolder: [UUID: UUID] = [:]
        for folder in folders.folders {
            for id in folder.conversationIDs where ownFolder[id] == nil { ownFolder[id] = folder.id }
        }
        var own: [UUID: [Conversation]] = [:]
        for conversation in list {
            if let folderID = ownFolder[conversation.id] { own[folderID, default: []].append(conversation) }
        }
        // A folder whose parent is unknown (a hand-edited file) is listed at the top level, as in Settings.
        let ids = Set(folders.folders.map(\.id))
        let children = Dictionary(grouping: folders.folders) { $0.parentID.flatMap { ids.contains($0) ? $0 : nil } }
        var items: [Item] = []
        var seen = Set<UUID>()
        func visit(_ parentID: UUID?, depth: Int) {
            let siblings = (children[parentID] ?? []).sorted {
                $0.name.localizedStandardCompare($1.name) == .orderedAscending
            }
            for folder in siblings where seen.insert(folder.id).inserted {
                let count = folders.conversationIDs(in: folder.id, among: listIDs).count
                if filtering && count == 0 { continue }
                let isExpanded = expanded.contains(folder.id)
                items.append(.folder(folder, depth: depth, count: count, expanded: isExpanded))
                guard isExpanded else { continue }
                visit(folder.id, depth: depth + 1)
                items += (own[folder.id] ?? []).map { .card($0, placeID: folder.id, depth: depth) }
            }
        }
        visit(nil, depth: 1)
        let smartFolders = folders.smartFolders.sorted {
            $0.name.localizedStandardCompare($1.name) == .orderedAscending
        }
        for smart in smartFolders {
            let matches = list.filter { smart.filter.matches($0, in: organize) }
            if filtering && matches.isEmpty { continue }
            let isExpanded = expanded.contains(smart.id)
            items.append(.smartFolder(smart, count: matches.count, expanded: isExpanded))
            if isExpanded { items += matches.map { .card($0, placeID: smart.id, depth: 1) } }
        }
        self.items = items
        showsEmptyBox = !filtering && folders.folders.isEmpty && folders.smartFolders.isEmpty
        hidden = filtering && items.isEmpty
    }

    /// The expanded rows' meetings in list order (a meeting once per place).
    var cards: [Conversation] {
        items.compactMap { item -> Conversation? in
            if case .card(let conversation, _, _) = item { conversation } else { nil }
        }
    }

    /// The scroll ids of the meeting's cards here, in list order.
    func cardIDs(of conversationID: UUID) -> [String] {
        items.filter { item in
            if case .card(let conversation, _, _) = item { conversation.id == conversationID } else { false }
        }.map(\.id)
    }
}

/// What a folder row's menu or a "New Folder…" item asks for: a name, or a Delete confirmation. Shown by
/// `FolderPrompts`, on the list, not on a lazily built row.
enum FolderAction: Equatable {
    case newFolder(parentID: UUID?)
    case renameFolder(UUID)
    case renameSmartFolder(UUID)
    case deleteFolder(UUID, String)
    case deleteSmartFolder(UUID, String)
}

/// A tree level's indent, in line with the parent row's name.
private let folderIndent: CGFloat = 14

/// The Folders tab's leading slot in `ConversationListView`: the "Folders" header (with New Folder once a folder exists),
/// the "No folders yet." box, then the rows of `tree`. A click on a row expands or collapses it at once (`toggle`); the
/// cards come from `card`, so they select as the list's own. Rows, not a stack, so the list builds them lazily.
struct FoldersListView<Card: View>: View {
    let model: AppModel
    let tree: FolderTree
    let card: (Conversation) -> Card
    let toggle: (UUID) -> Void
    let act: (FolderAction) -> Void

    var body: some View {
        if !tree.hidden {
            header
            if tree.showsEmptyBox { emptyBox }
            ForEach(tree.items) { item in
                switch item {
                case .folder(let folder, let depth, let count, let expanded):
                    FolderTreeRow(icon: "folder", name: folder.name, count: count, depth: depth, expanded: expanded) {
                        toggle(folder.id)
                    } menu: {
                        folderMenu(folder, depth: depth)
                    }
                    .modifier(ConversationDrop { model.moveConversations($0, toFolder: folder.id) })
                case .smartFolder(let smart, let count, let expanded):
                    SmartFolderRow(model: model, smart: smart, count: count, expanded: expanded,
                                   toggle: { toggle(smart.id) }, act: act)
                case .card(let conversation, _, let depth):
                    card(conversation)
                        .padding(.leading, CGFloat(depth) * folderIndent)
                        .id(item.id)
                }
            }
        }
    }

    private var header: some View {
        HStack {
            FolderGroupHeader(title: "Folders")
            if !tree.showsEmptyBox {
                Button { act(.newFolder(parentID: nil)) } label: {
                    Label("New Folder", systemImage: "folder.badge.plus").labelStyle(.iconOnly)
                }
                .buttonStyle(BottomBarButtonStyle(height: 24, horizontalPadding: 0))
                .help("New Folder")
            }
        }
    }

    private var emptyBox: some View {
        VStack(spacing: 8) {
            Text("No folders yet.").foregroundStyle(.secondary)
            Button("Create one") { act(.newFolder(parentID: nil)) }
                .controlSize(.small)
                .buttonBorderShape(.capsule)
        }
        .frame(maxWidth: .infinity)
        .padding(16)
        .background(RoundedRectangle(cornerRadius: 12)
            .strokeBorder(style: StrokeStyle(lineWidth: 1, dash: [5, 4]))
            .foregroundStyle(.secondary))
    }

    @ViewBuilder private func folderMenu(_ folder: LibraryFolder, depth: Int) -> some View {
        Button("New Subfolder…") { act(.newFolder(parentID: folder.id)) }
            .disabled(depth >= LibraryFolders.maxDepth)
        Button("Rename…") { act(.renameFolder(folder.id)) }
        Menu("Move to") {
            let folders = model.organize.folders
            let targets = Self.moveTargets(of: folder, in: folders)
            if targets.topLevel { Button("Top Level") { move(folder.id, under: nil) } }
            if targets.topLevel && !targets.folders.isEmpty { Divider() }
            ForEach(targets.folders, id: \.id) { target in
                Button(target.path) { move(folder.id, under: target.id) }
            }
        }
        Divider()
        Button("Delete…", role: .destructive) { act(.deleteFolder(folder.id, folder.name)) }
    }

    /// Where the folder can move, as in Settings › Organize: "Top Level" when it is not there yet, and the folders
    /// `move` accepts, by path, without its current parent.
    private static func moveTargets(of folder: LibraryFolder, in folders: LibraryFolders)
        -> (topLevel: Bool, folders: [(id: UUID, path: String)]) {
        func allowed(_ parentID: UUID?) -> Bool {
            var copy = folders
            return copy.move(folder.id, under: parentID)
        }
        let targets = folders.folders
            .filter { $0.id != folder.parentID && allowed($0.id) }
            .compactMap { target in folders.path(of: target.id).map { (id: target.id, path: $0) } }
            .sorted { $0.path.localizedStandardCompare($1.path) == .orderedAscending }
        return (folder.parentID != nil && allowed(nil), targets)
    }

    private func move(_ id: UUID, under parentID: UUID?) {
        Task { await model.moveFolder(id, under: parentID) }
    }
}

/// A smart folder's row; Edit Filter… opens the filter popover on its copy of the smart folder's filter.
private struct SmartFolderRow: View {
    let model: AppModel
    let smart: SmartFolder
    let count: Int
    let expanded: Bool
    let toggle: () -> Void
    let act: (FolderAction) -> Void
    @State private var editingFilter = false

    var body: some View {
        FolderTreeRow(icon: "folder.badge.gearshape", name: smart.name, count: count, depth: 1, expanded: expanded,
                      toggle: toggle) {
            Button("Edit Filter…") { editingFilter = true }
            Button("Rename…") { act(.renameSmartFolder(smart.id)) }
            Divider()
            Button("Delete…", role: .destructive) { act(.deleteSmartFolder(smart.id, smart.name)) }
        }
        .popover(isPresented: $editingFilter, arrowEdge: .trailing) {
            LibraryFilterPopover(model: model, filter: .constant(LibraryFilter()), mode: .editSmartFolder(smart.id))
        }
    }
}

/// Disclosure, icon, name and meeting count; the whole row expands or collapses it.
private struct FolderTreeRow<MenuItems: View>: View {
    let icon: String
    let name: String
    let count: Int
    let depth: Int
    let expanded: Bool
    let toggle: () -> Void
    @ViewBuilder let menu: () -> MenuItems
    @State private var hovering = false

    var body: some View {
        Button(action: toggle) {
            HStack(spacing: 6) {
                Image(systemName: expanded ? "chevron.down" : "chevron.right")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.secondary)
                    .frame(width: 14)
                Image(systemName: icon).foregroundStyle(.secondary)
                Text(verbatim: name).lineLimit(1)
                Spacer(minLength: 8)
                Text(verbatim: "\(count)")
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .padding(.leading, CGFloat(depth - 1) * folderIndent)
            .background(RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(hovering ? Color.primary.opacity(0.06) : .clear))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .contextMenu(menuItems: menu)
        .accessibilityHint(expanded ? Text("Collapse") : Text("Expand"))
    }
}

/// Takes dragged cards (`ConversationIDs`) and hands their meetings to `move`, highlighted while a drag is over it.
/// A folder row and the "No Folder" header; not a smart folder row.
struct ConversationDrop: ViewModifier {
    let move: ([UUID]) -> Void
    @State private var targeted = false

    func body(content: Content) -> some View {
        content
            .background(RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(targeted ? Color.accentColor.opacity(0.18) : .clear))
            .dropDestination(for: ConversationIDs.self) { items, _ in
                let ids = items.flatMap(\.ids)
                guard !ids.isEmpty else { return false }
                move(ids)
                return true
            } isTargeted: { targeted = $0 }
    }
}

/// "Folders" and "No Folder" over their parts of the Folders tab, a step above the date headers.
struct FolderGroupHeader: View {
    let title: LocalizedStringKey

    var body: some View {
        Text(title)
            .font(.subheadline.weight(.semibold))
            .foregroundStyle(.secondary)
            .accessibilityAddTraits(.isHeader)
            .padding(.leading, 8)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.vertical, 6)
    }
}

/// The name sheet and the Delete confirmation of a `FolderAction`, with the texts of Settings › Organize.
struct FolderPrompts: ViewModifier {
    let model: AppModel
    @Binding var action: FolderAction?

    func body(content: Content) -> some View {
        content
            .sheet(isPresented: presented(naming: true)) {
                if let action {
                    FolderNameSheet(title: promptTitle(action), name: currentName(action)) { name in
                        await save(action, name: name)
                    }
                }
            }
            .alert(deletionTitle, isPresented: presented(naming: false), presenting: action) { action in
                Button("Delete", role: .destructive) { delete(action) }
                Button("Cancel", role: .cancel) {}
            }
    }

    private var isNaming: Bool {
        switch action {
        case .newFolder, .renameFolder, .renameSmartFolder: true
        default: false
        }
    }

    private func presented(naming: Bool) -> Binding<Bool> {
        Binding(get: { action != nil && isNaming == naming }, set: { if !$0 { action = nil } })
    }

    private func promptTitle(_ action: FolderAction) -> LocalizedStringKey {
        switch action {
        case .newFolder(let parentID): parentID == nil ? "Add Folder" : "Add Subfolder"
        case .renameSmartFolder: "Rename Smart Folder"
        default: "Rename Folder"
        }
    }

    private func currentName(_ action: FolderAction) -> String {
        let folders = model.organize.folders
        switch action {
        case .renameFolder(let id): return folders.folders.first { $0.id == id }?.name ?? ""
        case .renameSmartFolder(let id): return folders.smartFolders.first { $0.id == id }?.name ?? ""
        default: return ""
        }
    }

    private var deletionTitle: Text {
        switch action {
        case .deleteFolder(_, let name):
            Text(String(localized: "Delete the folder \"\(name)\"? Only the folder is deleted: its meetings stay in your library, with no folder. Its subfolders move up one level."))
        case .deleteSmartFolder(_, let name):
            Text(String(localized: "Delete the smart folder \"\(name)\"? Its meetings stay in your library."))
        default:
            Text(verbatim: "")
        }
    }

    /// False when the library refused the name (a sibling has it).
    private func save(_ action: FolderAction, name: String) async -> Bool {
        switch action {
        case .newFolder(let parentID): return await model.createFolder(name: name, parentID: parentID) != nil
        case .renameFolder(let id): return await model.renameFolder(id, to: name)
        case .renameSmartFolder(let id):
            // Smart folder names may repeat: only a blank one is refused, which Save does not allow.
            await model.renameSmartFolder(id, to: name)
            return true
        default: return true
        }
    }

    private func delete(_ action: FolderAction) {
        switch action {
        case .deleteFolder(let id, _): model.deleteFolder(id)
        case .deleteSmartFolder(let id, _): model.deleteSmartFolder(id)
        default: break
        }
    }
}

/// A folder's name on a solid input, as the Settings editor; Save is off while the name is blank once stored. A name
/// the library refuses keeps the sheet open with the reason.
private struct FolderNameSheet: View {
    let title: LocalizedStringKey
    let save: @MainActor (String) async -> Bool
    @State private var name: String
    @State private var error: String?
    @State private var saving = false
    @Environment(\.dismiss) private var dismiss

    init(title: LocalizedStringKey, name: String, save: @escaping @MainActor (String) async -> Bool) {
        self.title = title
        self.save = save
        _name = State(initialValue: name)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.title3.weight(.semibold))
            Text("Name")
            TextField("Name", text: $name)
                .textFieldStyle(.plain)
                .labelsHidden()
                .padding(.horizontal, 8)
                .padding(.vertical, 6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            if let error {
                Text(verbatim: error)
                    .font(.caption)
                    .foregroundStyle(.red)
            }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Save") {
                    saving = true
                    Task {
                        let saved = await save(name.trimmingCharacters(in: .whitespacesAndNewlines))
                        saving = false
                        if saved {
                            dismiss()
                        } else {
                            error = String(localized: "A folder with this name already exists here.")
                        }
                    }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(saving || LibraryFolders.normalizedName(name) == nil)
            }
        }
        .padding(20)
        .frame(width: 420)
        .buttonBorderShape(.capsule)
        .onChange(of: name) { error = nil }
    }
}
