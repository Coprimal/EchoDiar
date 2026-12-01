import EchoCore
import SwiftUI

/// The marked moments of the conversation in `folder` (`bookmarks.json`) as a scrolling row of small capsules,
/// "mm:ss label", by time, each id once: a click calls `onSelect`; the context menu renames or deletes the moment,
/// shown at once, then written by the model. Read off the main thread when the folder changes and after each mark,
/// rename or delete (`AppModel.bookmarksRevision`). Nothing at all, `topPadding` and `bottomPadding` included, while
/// there is none (or no folder); `shown` tells the host which.
struct MomentsBar: View {
    let folder: URL?
    let model: AppModel
    /// The tooltip of a chip without a label.
    let help: LocalizedStringKey
    /// The space above the row, only while it shows.
    var topPadding: CGFloat = 0
    /// The space below the row, only while it shows: text scrolled up under the row stops this far below the chips.
    var bottomPadding: CGFloat = 0
    /// Set to whether the row shows.
    var shown: Binding<Bool>?
    let onSelect: (Bookmark) -> Void

    @State private var moments: [Bookmark] = []
    /// The moment whose rename popover is open, and its field.
    @State private var renamingMoment: UUID?
    @State private var momentLabelDraft = ""

    /// `load` runs again when either changes.
    private struct Input: Equatable {
        let folder: URL?
        let revision: Int
    }

    var body: some View {
        // Always there, so the task also runs while the row is empty.
        VStack(spacing: 0) {
            if !moments.isEmpty {
                bar.padding(.top, topPadding).padding(.bottom, bottomPadding)
            }
        }
        .task(id: Input(folder: folder, revision: model.bookmarksRevision)) { await load() }
        .onChange(of: moments.isEmpty, initial: true) { _, empty in shown?.wrappedValue = !empty }
    }

    private var bar: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 6) {
                Image(systemName: "bookmark")
                    .foregroundStyle(.secondary)
                    .accessibilityLabel("Moments")
                ForEach(moments) { moment in
                    momentChip(moment)
                }
            }
            .padding(.horizontal, 14)
        }
    }

    private func momentChip(_ moment: Bookmark) -> some View {
        Button { onSelect(moment) } label: {
            HStack(spacing: 5) {
                Text(TranscriptView.timestamp(max(0, moment.time))).monospacedDigit()
                if let label = moment.label {
                    Text(Self.chipLabel(label)).lineLimit(1)
                }
            }
        }
        .buttonStyle(BottomBarButtonStyle(height: MainView.headerControlHeight, horizontalPadding: 10))
        .fixedSize()
        .help(moment.label.map { Text(verbatim: $0) } ?? Text(help))
        .contextMenu {
            Button("Rename") {
                momentLabelDraft = moment.label ?? ""
                renamingMoment = moment.id
            }
            Button("Delete", role: .destructive) { deleteMoment(moment.id) }
        }
        .popover(isPresented: Binding(
            get: { renamingMoment == moment.id },
            set: { if !$0 { renamingMoment = nil } }
        )) {
            momentRenameForm(moment)
        }
    }

    /// The label field of a moment: Return saves (blank removes the label), Esc or a click elsewhere cancels.
    private func momentRenameForm(_ moment: Bookmark) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Label for the moment at \(TranscriptView.timestamp(max(0, moment.time)))")
                .font(.caption)
                .foregroundStyle(.secondary)
            TextField("Label", text: $momentLabelDraft)
                .onSubmit {
                    renameMoment(moment.id, to: momentLabelDraft)
                    renamingMoment = nil
                }
        }
        .padding(12)
        .frame(width: 220)
    }

    /// A long label cut on the chip, in full in its tooltip.
    private static func chipLabel(_ label: String) -> String {
        label.count > 40 ? String(label.prefix(39)) + "…" : label
    }

    /// Reads `bookmarks.json` off the main thread (`AppModel.loadMoments`); none without a folder.
    private func load() async {
        guard let folder else {
            moments = []
            return
        }
        let loaded = await model.loadMoments(from: folder)
        guard !Task.isCancelled else { return }
        moments = Self.uniqueMoments(loaded)
    }

    /// By time, each id once (the first kept): a hand-edited file may repeat one, which `ForEach` cannot. A time that
    /// is not finite is dropped and the others kept within 0...10,000,000 s, so formatting or seeking never traps.
    private static func uniqueMoments(_ moments: [Bookmark]) -> [Bookmark] {
        var seen = Set<UUID>()
        return moments
            .filter { $0.time.isFinite && seen.insert($0.id).inserted }
            .map { moment in
                var moment = moment
                moment.time = min(max(moment.time, 0), 10_000_000)
                return moment
            }
            .sorted { $0.time < $1.time }
    }

    /// Shown at once, then written by the model.
    private func renameMoment(_ id: UUID, to label: String) {
        let trimmed = label.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let folder, let index = moments.firstIndex(where: { $0.id == id }),
              moments[index].label != (trimmed.isEmpty ? nil : trimmed) else { return }
        moments[index].label = trimmed.isEmpty ? nil : trimmed
        model.renameMoment(id, label: trimmed, in: folder)
    }

    private func deleteMoment(_ id: UUID) {
        guard let folder else { return }
        moments.removeAll { $0.id == id }
        model.deleteMoment(id, in: folder)
    }
}
