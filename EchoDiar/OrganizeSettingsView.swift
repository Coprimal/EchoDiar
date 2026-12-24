import AppKit
import EchoCore
import SwiftUI

/// Settings › Organize, in inner tabs: the Organize model and what it does after a transcription (AI), the tag manager
/// (Tags), and the folder tree with the smart folders (Folders). The lists follow `model.organize`; every change goes
/// through the AppModel+Organize actions, off the main thread.
struct OrganizeSettingsView: View {
    let model: AppModel

    /// Ids in `SettingsTab.organize.subTabs`; picked in the toolbar.
    private enum Tab: String {
        case ai, tags, folders
    }

    /// What the name and description sheet edits.
    private struct Edit: Identifiable {
        enum Kind {
            case addTag, renameTag(UUID), tagDescription(UUID)
            case addFolder(parentID: UUID?), renameFolder(UUID), folderDescription(UUID)
            case renameSmartFolder(UUID)
        }

        let id = UUID()
        let kind: Kind
    }

    /// What waits for its Delete confirmation, with its name; or for its Merge one, which deletes the first tag.
    private enum Deletion {
        case tag(UUID, String), folder(UUID, String), smartFolder(UUID, String)
        case mergeTag(UUID, String, into: UUID, String)
    }

    private var tab: Tab { model.settingsSubTab(.organize).flatMap(Tab.init) ?? .ai }
    /// The name and description sheet; nil = no sheet.
    @State private var editing: Edit?
    @State private var deleting: Deletion?
    /// Folders whose subfolders are hidden.
    @State private var collapsed: Set<UUID> = []
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        Form {
            switch tab {
            case .ai:
                modelSection
                afterTranscriptionSection
            case .tags:
                tagsSection
            case .folders:
                foldersSection
                smartFoldersSection
            }
        }
        .formStyle(.grouped)
        .scrollsToSettingsHighlight(model: model)
        // On the Form, not a row: a lazily built row may not exist when its menu item is clicked.
        .sheet(item: $editing) { edit in editor(edit) }
        .alert(
            deletionTitle,
            isPresented: Binding(get: { deleting != nil }, set: { if !$0 { deleting = nil } }),
            presenting: deleting
        ) { deletion in
            if case .mergeTag = deletion {
                Button("Merge", role: .destructive) { delete(deletion) }
            } else {
                Button("Delete", role: .destructive) { delete(deletion) }
            }
            Button("Cancel", role: .cancel) {}
        }
    }

    // MARK: - AI

    private var modelSection: some View {
        Section {
            AIModelPicker(
                model: model, purpose: .organize, title: "Organize model",
                caption: "Used to name, tag and file meetings. With None, meetings are not organized with AI.")
                .settingsAnchor("Organize model", model: model)
            AIProvidersLinkRow(model: model, caption: "Add or change the providers whose models are listed here.")
            if let note = model.organizeProvider?.leavesMacNote {
                Label(note, systemImage: "info.circle")
                    .foregroundStyle(.secondary)
            }
        } header: {
            SectionHeader(
                title: "Organize with AI",
                description: "Names meetings, tags them and puts them in a folder, with your tags and folders.")
        }
    }

    private var afterTranscriptionSection: some View {
        let noModel = model.organizeProvider == nil
        return Section {
            Toggle("Name meetings after transcription", isOn: model.setting(\.organizeNamesMeetings))
                .disabled(noModel)
                .settingsAnchor("Name meetings after transcription", model: model)
            Toggle("Add the date to the title", isOn: model.setting(\.organizeTitleDate))
                .padding(.leading, TitleChevronDisclosureStyle.indent)
                .disabled(noModel || !model.settings.organizeNamesMeetings)
                .settingsAnchor("Add the date to the title", model: model)
            Toggle("Tag meetings after transcription", isOn: model.setting(\.organizeTagsMeetings))
                .disabled(noModel)
                .settingsAnchor("Tag meetings after transcription", model: model)
            if model.settings.organizeTagsMeetings, noTagsToPick { noTagsToPickHint }
            Toggle("Put meetings in a folder after transcription", isOn: model.setting(\.organizeFilesMeetings))
                .disabled(noModel)
                .settingsAnchor("Put meetings in a folder after transcription", model: model)
            if noModel {
                Text("Choose a model to organize meetings with AI.")
                    .foregroundStyle(.secondary)
            }
        } header: {
            SectionHeader(
                title: "After transcription",
                description: "Only what a meeting still lacks: a title you did not give it, tags, a folder.")
        }
    }

    // MARK: - Tags

    /// The AI may not create tags and there is none to pick, so it tags nothing.
    private var noTagsToPick: Bool { !model.settings.organizeCreatesTags && model.organize.tags.tags.isEmpty }

    private var noTagsToPickHint: some View {
        Text("No tags yet. Add a tag, or let AI create new tags.").foregroundStyle(.secondary)
    }

    private var tagsSection: some View {
        let tags = model.organize.tags.tags.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        let members = Set(model.conversations.map(\.id))
        return Section {
            Toggle(isOn: model.setting(\.organizeCreatesTags)) {
                Text("Let AI create new tags")
                Text("When off, the AI only picks from the tags below.")
            }
            .settingsAnchor("Let AI create new tags", model: model)
            if noTagsToPick {
                noTagsToPickHint
            } else if tags.isEmpty {
                Text("No tags yet.").foregroundStyle(.secondary)
            }
            ForEach(tags) { tag in
                LabeledContent {
                    HStack {
                        Text("\(model.organize.tags.count(of: tag.id, among: members)) meetings")
                            .foregroundStyle(.secondary)
                        colorPicker(tag)
                        Menu {
                            Button("Rename…") { editing = Edit(kind: .renameTag(tag.id)) }
                            Button("Edit Description…") { editing = Edit(kind: .tagDescription(tag.id)) }
                            Menu("Merge Into") {
                                ForEach(tags.filter { $0.id != tag.id }) { target in
                                    Button(target.name) {
                                        deleting = .mergeTag(tag.id, tag.name, into: target.id, target.name)
                                    }
                                }
                            }
                            .disabled(tags.count < 2)
                            Divider()
                            Button("Delete…", role: .destructive) { deleting = .tag(tag.id, tag.name) }
                        } label: {
                            moreLabel
                        }
                        .modifier(MoreMenu())
                    }
                } label: {
                    TagBadge(tag: tag)
                    if !tag.description.isEmpty {
                        Text(verbatim: tag.description).lineLimit(2)
                    }
                }
            }
            Button("Add Tag…") { editing = Edit(kind: .addTag) }
                .controlSize(.small)
        } header: {
            SectionHeader(
                title: "Tags",
                description: "A meeting has up to 5 tags. The AI reads each tag's description to choose them.")
                .settingsAnchor("Tags", model: model)
        }
    }

    /// The tag's color, one of the 10 palette swatches.
    private func colorPicker(_ tag: LibraryTag) -> some View {
        Picker("Color", selection: Binding(get: { tag.color }, set: { model.setTagColor(tag.id, to: $0) })) {
            // A key from a newer build is kept as is, and listed so the picker shows it.
            let keys = LibraryTags.palette.contains(tag.color) ? LibraryTags.palette : LibraryTags.palette + [tag.color]
            ForEach(keys, id: \.self) { key in
                Image(nsImage: swatch(key))
                    .accessibilityLabel(Text(verbatim: key))
                    .tag(key)
            }
        }
        .labelsHidden()
        .fixedSize()
        .help("Color")
    }

    /// A filled circle of the key's color, not a template image, so the menu keeps its color.
    private func swatch(_ key: String) -> NSImage {
        let color = NSColor(TagColors.swatch(for: key, scheme: colorScheme))
        let image = NSImage(size: NSSize(width: 12, height: 12), flipped: false) { rect in
            color.setFill()
            NSBezierPath(ovalIn: rect.insetBy(dx: 1, dy: 1)).fill()
            return true
        }
        image.isTemplate = false
        return image
    }

    // MARK: - Folders

    private var foldersSection: some View {
        let folders = model.organize.folders
        let rows = visibleFolders(folders)
        return Section {
            defaultFolderPicker(folders)
            if rows.isEmpty {
                Text("No folders yet.").foregroundStyle(.secondary)
            }
            ForEach(rows, id: \.folder.id) { row in
                folderRow(row.folder, depth: row.depth, hasChildren: row.hasChildren, in: folders)
            }
            Button("Add Folder…") { editing = Edit(kind: .addFolder(parentID: nil)) }
                .controlSize(.small)
        } header: {
            SectionHeader(
                title: "Folders",
                description: "Up to 3 levels. A meeting is in one folder at most.")
                .settingsAnchor("Folders", model: model)
        }
    }

    /// The folder new meetings go into: None, then every folder by path. A stored id that is no longer a folder shows
    /// None. Still editable while the AI files meetings, which `LibraryFolders.folderForNewMeeting` then ignores.
    private func defaultFolderPicker(_ folders: LibraryFolders) -> some View {
        let options = folders.folders
            .compactMap { folder in folders.path(of: folder.id).map { (id: folder.id, path: $0) } }
            .sorted { $0.path.localizedStandardCompare($1.path) == .orderedAscending }
        let selection = Binding<UUID?>(
            get: { model.settings.defaultFolderID.flatMap { id in options.contains { $0.id == id } ? id : nil } },
            set: { value in model.updateSettings { $0.defaultFolderID = value } })
        return Picker(selection: selection) {
            Text("None").tag(UUID?.none)
            ForEach(options, id: \.id) { Text(verbatim: $0.path).tag(UUID?.some($0.id)) }
        } label: {
            Text("Default folder")
            if model.settings.organizeFilesMeetings {
                Text("The AI picks the folder while \"Put meetings in a folder after transcription\" is on.")
            } else {
                Text("New recordings and imported files go into this folder.")
            }
        }
        .settingsAnchor("Default folder", model: model)
    }

    private func folderRow(_ folder: LibraryFolder, depth: Int, hasChildren: Bool, in folders: LibraryFolders)
        -> some View {
        LabeledContent {
            Menu {
                Button("Add Subfolder…") { editing = Edit(kind: .addFolder(parentID: folder.id)) }
                    .disabled(depth >= LibraryFolders.maxDepth)
                Button("Rename…") { editing = Edit(kind: .renameFolder(folder.id)) }
                Button("Edit Description…") { editing = Edit(kind: .folderDescription(folder.id)) }
                Menu("Move to") {
                    let targets = moveTargets(of: folder, in: folders)
                    if targets.topLevel { Button("Top Level") { move(folder.id, under: nil) } }
                    if targets.topLevel && !targets.folders.isEmpty { Divider() }
                    ForEach(targets.folders, id: \.id) { target in
                        Button(target.path) { move(folder.id, under: target.id) }
                    }
                }
                Divider()
                Button("Delete…", role: .destructive) { deleting = .folder(folder.id, folder.name) }
            } label: {
                moreLabel
            }
            .modifier(MoreMenu())
        } label: {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                if hasChildren {
                    Button {
                        if collapsed.contains(folder.id) { collapsed.remove(folder.id) } else { collapsed.insert(folder.id) }
                    } label: {
                        Image(systemName: collapsed.contains(folder.id) ? "chevron.right" : "chevron.down")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(.secondary)
                            .frame(width: 14)
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(collapsed.contains(folder.id) ? "Expand" : "Collapse")
                } else {
                    Color.clear.frame(width: 14, height: 1)
                }
                Image(systemName: "folder").foregroundStyle(.secondary)
                VStack(alignment: .leading, spacing: 2) {
                    Text(verbatim: folder.name).lineLimit(1)
                    if !folder.description.isEmpty {
                        Text(verbatim: folder.description)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(2)
                    }
                }
            }
            .padding(.leading, CGFloat(depth - 1) * TitleChevronDisclosureStyle.indent)
        }
    }

    /// The folders depth-first, siblings by name, without the subfolders of collapsed ones. A folder whose parent is
    /// unknown (a hand-edited file) is listed at the top level, as `depth(of:)` counts it.
    private func visibleFolders(_ folders: LibraryFolders) -> [(folder: LibraryFolder, depth: Int, hasChildren: Bool)] {
        let ids = Set(folders.folders.map(\.id))
        let children = Dictionary(grouping: folders.folders) { $0.parentID.flatMap { ids.contains($0) ? $0 : nil } }
        var rows: [(folder: LibraryFolder, depth: Int, hasChildren: Bool)] = []
        var seen = Set<UUID>()
        func visit(_ parentID: UUID?, depth: Int) {
            let siblings = (children[parentID] ?? []).sorted {
                $0.name.localizedStandardCompare($1.name) == .orderedAscending
            }
            for folder in siblings where seen.insert(folder.id).inserted {
                let hasChildren = !(children[folder.id] ?? []).isEmpty
                rows.append((folder, depth, hasChildren))
                if !collapsed.contains(folder.id) { visit(folder.id, depth: depth + 1) }
            }
        }
        visit(nil, depth: 1)
        return rows
    }

    /// Where the folder can move: "Top Level" when it is not there yet, and the folders `move` accepts (not itself or
    /// a subfolder, not too deep, no name clash), by path, without its current parent.
    private func moveTargets(of folder: LibraryFolder, in folders: LibraryFolders)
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

    private var smartFoldersSection: some View {
        let smartFolders = model.organize.folders.smartFolders.sorted {
            $0.name.localizedStandardCompare($1.name) == .orderedAscending
        }
        return Section {
            if smartFolders.isEmpty {
                Text("No smart folders yet. Save a filter as a smart folder from the filter button.")
                    .foregroundStyle(.secondary)
            }
            ForEach(smartFolders) { smart in
                LabeledContent {
                    Menu {
                        Button("Rename…") { editing = Edit(kind: .renameSmartFolder(smart.id)) }
                        Divider()
                        Button("Delete…", role: .destructive) { deleting = .smartFolder(smart.id, smart.name) }
                    } label: {
                        moreLabel
                    }
                    .modifier(MoreMenu())
                } label: {
                    Label {
                        Text(verbatim: smart.name).lineLimit(1)
                    } icon: {
                        Image(systemName: "folder.badge.gearshape").foregroundStyle(.secondary)
                    }
                }
            }
        } header: {
            SectionHeader(title: "Smart folders", description: "Saved filters. Their meetings stay where they are.")
                .settingsAnchor("Smart folders", model: model)
        }
    }

    // MARK: - Editing

    private var moreLabel: some View {
        Image(systemName: "ellipsis")
            .accessibilityLabel("More")
    }

    /// The sheet for `edit`, its texts filled from the current tag or folder.
    private func editor(_ edit: Edit) -> OrganizeTextEditor {
        let tags = model.organize.tags
        let folders = model.organize.folders
        func tag(_ id: UUID) -> LibraryTag? { tags.tags.first { $0.id == id } }
        func folder(_ id: UUID) -> LibraryFolder? { folders.folders.first { $0.id == id } }
        let duplicateFolder = String(localized: "A folder with this name already exists here.")
        switch edit.kind {
        case .addTag:
            return OrganizeTextEditor(title: "Add Tag", name: "", description: "",
                                      descriptionCaption: "Used by AI to choose this tag.",
                                      nameIsValid: Self.validTagName) { name, description in
                if model.organize.tags.tag(named: name) != nil { return Self.duplicateTag }
                await model.createTag(name: name, description: description)
                return nil
            }
        case .renameTag(let id):
            return OrganizeTextEditor(
                title: "Rename Tag", name: tag(id)?.name ?? "", nameIsValid: Self.validTagName
            ) { name, _ in
                if let other = model.organize.tags.tag(named: name), other.id != id { return Self.duplicateTag }
                await model.renameTag(id, to: name)
                return nil
            }
        case .tagDescription(let id):
            return OrganizeTextEditor(title: "Edit Description", description: tag(id)?.description ?? "",
                                      descriptionCaption: "Used by AI to choose this tag.") { _, description in
                model.setTagDescription(id, to: description)
                return nil
            }
        case .addFolder(let parentID):
            return OrganizeTextEditor(
                title: parentID == nil ? "Add Folder" : "Add Subfolder", name: "", nameIsValid: Self.validFolderName
            ) { name, _ in
                await model.createFolder(name: name, parentID: parentID) == nil ? duplicateFolder : nil
            }
        case .renameFolder(let id):
            return OrganizeTextEditor(
                title: "Rename Folder", name: folder(id)?.name ?? "", nameIsValid: Self.validFolderName
            ) { name, _ in
                await model.renameFolder(id, to: name) ? nil : duplicateFolder
            }
        case .folderDescription(let id):
            return OrganizeTextEditor(title: "Edit Description", description: folder(id)?.description ?? "",
                                      descriptionCaption: "Used by AI to choose this folder.") { _, description in
                model.setFolderDescription(id, to: description)
                return nil
            }
        case .renameSmartFolder(let id):
            let name = folders.smartFolders.first { $0.id == id }?.name ?? ""
            return OrganizeTextEditor(
                title: "Rename Smart Folder", name: name, nameIsValid: Self.validFolderName
            ) { name, _ in
                await model.renameSmartFolder(id, to: name)
                return nil
            }
        }
    }

    static var duplicateTag: String { String(localized: "A tag with this name already exists.") }

    /// Not empty once stored ("#" or "," alone is).
    static func validTagName(_ name: String) -> Bool { LibraryTags.normalizedName(name) != nil }

    /// Not empty once stored ("/" alone is); for smart folders too.
    static func validFolderName(_ name: String) -> Bool { LibraryFolders.normalizedName(name) != nil }

    private var deletionTitle: String {
        switch deleting {
        case .tag(_, let name):
            String(localized: "Delete the tag \"\(name)\"? It is removed from its meetings; the meetings stay in your library.")
        case .folder(_, let name):
            String(localized: "Delete the folder \"\(name)\"? Only the folder is deleted: its meetings stay in your library, with no folder. Its subfolders move up one level.")
        case .smartFolder(_, let name):
            String(localized: "Delete the smart folder \"\(name)\"? Its meetings stay in your library.")
        case .mergeTag(_, let name, _, let target):
            String(localized: "Merge the tag \"\(name)\" into \"\(target)\"? Its meetings and smart folders move to the other tag, and this tag is deleted. This cannot be undone.")
        case nil:
            ""
        }
    }

    private func delete(_ deletion: Deletion) {
        switch deletion {
        case .tag(let id, _): model.deleteTag(id)
        case .folder(let id, _): model.deleteFolder(id)
        case .smartFolder(let id, _): model.deleteSmartFolder(id)
        case .mergeTag(let id, _, let target, _): model.mergeTag(id, into: target)
        }
    }
}

/// A row's "…" menu: the symbol alone, no menu indicator.
private struct MoreMenu: ViewModifier {
    func body(content: Content) -> some View {
        content
            .menuIndicator(.hidden)
            .fixedSize()
            .help("More")
    }
}

/// A name and/or a description on solid inputs, as the template editor; Save is off while the name is not valid. `save`
/// gets the trimmed texts and returns the error to show (the sheet stays open), nil when done.
struct OrganizeTextEditor: View {
    let title: LocalizedStringKey
    /// Nil: no name field.
    let name: String?
    /// Nil: no description field.
    let description: String?
    let descriptionCaption: LocalizedStringKey?
    /// Save is off while it is false for the trimmed name.
    let nameIsValid: (String) -> Bool
    let save: @MainActor (String, String) async -> String?

    @State private var nameDraft: String
    @State private var descriptionDraft: String
    @State private var error: String?
    @State private var saving = false
    @Environment(\.dismiss) private var dismiss

    init(title: LocalizedStringKey, name: String? = nil, description: String? = nil,
         descriptionCaption: LocalizedStringKey? = nil, nameIsValid: @escaping (String) -> Bool = { _ in true },
         save: @escaping @MainActor (String, String) async -> String?) {
        self.title = title
        self.name = name
        self.description = description
        self.descriptionCaption = descriptionCaption
        self.nameIsValid = nameIsValid
        self.save = save
        _nameDraft = State(initialValue: name ?? "")
        _descriptionDraft = State(initialValue: description ?? "")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.title3.weight(.semibold))
            if name != nil {
                Text("Name")
                field(TextField("Name", text: $nameDraft))
            }
            if description != nil {
                Text("Description")
                if let descriptionCaption {
                    Text(descriptionCaption)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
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
                Button("Save") {
                    saving = true
                    Task {
                        error = await save(trimmed(nameDraft), trimmed(descriptionDraft))
                        saving = false
                        if error == nil { dismiss() }
                    }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(saving || (name != nil && !nameIsValid(trimmed(nameDraft))))
            }
        }
        .padding(20)
        .frame(width: 420)
        .buttonBorderShape(.capsule)
        .onChange(of: nameDraft) { error = nil }
    }

    private func field(_ field: some View) -> some View {
        field
            .textFieldStyle(.plain)
            .labelsHidden()
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
    }

    private func trimmed(_ text: String) -> String {
        text.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}
