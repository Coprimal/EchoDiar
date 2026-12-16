import EchoCore
import SwiftUI

/// The library sidebar header's filter button, before its search button: opens `LibraryFilterPopover` on the session
/// filter; filled while a filter is set. Each instance has its own popover state, so the one that leaves the header
/// (the search field expanding or collapsing) takes its popover with it.
struct LibraryFilterButton: View {
    let model: AppModel
    @Binding var filter: LibraryFilter
    @State private var shown = false

    var body: some View {
        Button { shown.toggle() } label: {
            Label("Filter conversations",
                  systemImage: filter.isEmpty ? "line.3.horizontal.decrease.circle"
                      : "line.3.horizontal.decrease.circle.fill")
                .labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(height: MainView.headerHeight, horizontalPadding: 0))
        .help("Filter conversations")
        .popover(isPresented: $shown, arrowEdge: .bottom) {
            LibraryFilterPopover(model: model, filter: $filter)
        }
        .onDisappear { shown = false }
    }
}

/// The library's filter: tags (any of), source apps (any of), the folder and "Only with a summary", every set condition
/// required. `.library` edits the session filter as it goes, with Clear and Save as Smart Folder… (the filter, not the
/// search text). `.editSmartFolder` edits a copy of that smart folder's filter (the binding is not used), saved only by
/// Save Changes.
struct LibraryFilterPopover: View {
    enum Mode: Equatable {
        case library
        case editSmartFolder(UUID)
    }

    let model: AppModel
    @Binding var filter: LibraryFilter
    var mode = Mode.library
    /// The copy `.editSmartFolder` edits.
    @State private var draft: LibraryFilter
    /// Save as Smart Folder… asks for the name here, in place of the buttons.
    @State private var naming = false
    @State private var name = ""
    @State private var saving = false
    /// The name field takes the keys as it shows, or they reach the window (Space plays the audio).
    @FocusState private var nameFocused: Bool
    @Environment(\.dismiss) private var dismiss

    init(model: AppModel, filter: Binding<LibraryFilter>, mode: Mode = .library) {
        self.model = model
        _filter = filter
        self.mode = mode
        var draft = filter.wrappedValue
        if case .editSmartFolder(let id) = mode,
           let smart = model.organize.folders.smartFolders.first(where: { $0.id == id }) {
            draft = smart.filter
        }
        _draft = State(initialValue: draft)
    }

    /// What the controls change: the session filter, or the smart folder's copy.
    private var edited: Binding<LibraryFilter> {
        mode == .library ? $filter : $draft
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            let tags = model.organize.tags.tags
                .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
            if !tags.isEmpty {
                section("Tags") {
                    scrolling {
                        ForEach(tags) { tag in
                            Toggle(isOn: tagBinding(tag.id)) { TagBadge(tag: tag) }
                        }
                    }
                }
            }
            let apps = sourceApps
            if !apps.isEmpty {
                section("Source apps") {
                    scrolling {
                        ForEach(apps, id: \.self) { app in
                            Toggle(app, isOn: appBinding(app))
                        }
                    }
                }
            }
            section("Folder") {
                Picker("Folder", selection: edited.folder) {
                    Text("Any").tag(FolderCondition?.none)
                    Text("No Folder").tag(FolderCondition?.some(.unfiled))
                    ForEach(folderPaths, id: \.id) { folder in
                        Text(verbatim: folder.path).tag(FolderCondition?.some(.folder(folder.id)))
                    }
                }
                .labelsHidden()
            }
            Toggle("Only with a summary", isOn: Binding(
                get: { edited.wrappedValue.hasSummary == true },
                // Off is no condition, not "without a summary".
                set: { edited.wrappedValue.hasSummary = $0 ? true : nil }))
            Divider()
            buttons
        }
        .toggleStyle(.checkbox)
        .padding(14)
        .frame(width: 280)
    }

    @ViewBuilder private var buttons: some View {
        if naming {
            VStack(alignment: .leading, spacing: 8) {
                TextField("Smart folder name", text: $name)
                    .focused($nameFocused)
                    .task {
                        try? await Task.sleep(for: .milliseconds(50))
                        if !Task.isCancelled { nameFocused = true }
                    }
                    .onSubmit(saveSmartFolder)
                HStack {
                    Spacer()
                    Button("Cancel") { naming = false }
                    Button("Save", action: saveSmartFolder)
                        .keyboardShortcut(.defaultAction)
                        .disabled(saving || LibraryFolders.normalizedName(name) == nil)
                }
            }
        } else {
            HStack {
                Button("Clear") { edited.wrappedValue = LibraryFilter() }
                    .disabled(edited.wrappedValue.isEmpty)
                Spacer()
                switch mode {
                case .library:
                    Button("Save as Smart Folder…") {
                        name = ""
                        naming = true
                    }
                    .disabled(filter.isEmpty)
                case .editSmartFolder(let id):
                    Button("Cancel") { dismiss() }
                    Button("Save Changes") {
                        model.updateSmartFolder(id, filter: draft)
                        dismiss()
                    }
                    .keyboardShortcut(.defaultAction)
                }
            }
        }
    }

    /// The popover stays open, with the name, when the folder could not be saved.
    private func saveSmartFolder() {
        guard !saving, LibraryFolders.normalizedName(name) != nil else { return }
        saving = true
        let filter = filter
        Task {
            let saved = await model.saveSmartFolder(name: name, filter: filter) != nil
            saving = false
            if saved { dismiss() }
        }
    }

    private func section(_ title: LocalizedStringKey, @ViewBuilder content: () -> some View) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title).font(.caption).foregroundStyle(.secondary)
            content()
        }
    }

    /// A long list scrolls; a short one is as tall as its rows.
    private func scrolling(@ViewBuilder content: () -> some View) -> some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 6) { content() }
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .scrollBounceBehavior(.basedOnSize)
        .frame(maxHeight: 150)
        .fixedSize(horizontal: false, vertical: true)
    }

    /// The library's source apps, ignoring case, with the filter's own (an app whose meetings are gone can still be
    /// unticked), by name.
    private var sourceApps: [String] {
        var seen = Set<String>()
        var apps: [String] = []
        for app in edited.wrappedValue.sourceApps + model.conversations.compactMap(\.sourceAppName)
        where !app.isEmpty && seen.insert(app.lowercased()).inserted {
            apps.append(app)
        }
        return apps.sorted { $0.localizedStandardCompare($1) == .orderedAscending }
    }

    /// Every folder's path ("Work / Clients"), by path.
    private var folderPaths: [(id: UUID, path: String)] {
        let folders = model.organize.folders
        return folders.folders
            .compactMap { folder in folders.path(of: folder.id).map { (id: folder.id, path: $0) } }
            .sorted { $0.path.localizedStandardCompare($1.path) == .orderedAscending }
    }

    private func tagBinding(_ id: UUID) -> Binding<Bool> {
        Binding(
            get: { edited.wrappedValue.tagIDs.contains(id) },
            set: { on in
                edited.wrappedValue.tagIDs.removeAll { $0 == id }
                if on { edited.wrappedValue.tagIDs.append(id) }
            })
    }

    private func appBinding(_ app: String) -> Binding<Bool> {
        Binding(
            get: { edited.wrappedValue.sourceApps.contains { $0.caseInsensitiveCompare(app) == .orderedSame } },
            set: { on in
                edited.wrappedValue.sourceApps.removeAll { $0.caseInsensitiveCompare(app) == .orderedSame }
                if on { edited.wrappedValue.sourceApps.append(app) }
            })
    }
}
