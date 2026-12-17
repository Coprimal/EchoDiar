import AppKit
import EchoCore
import SwiftUI

/// A stop of the "What's new" tour. Each text is one literal: a concatenation never reaches the string catalog.
@MainActor
struct WhatsNewStop {
    let target: SpotlightTarget
    let title: LocalizedStringResource
    let message: LocalizedStringResource
    /// Shows the page with the target: the stop's whole state, so it works coming from any other stop. It only
    /// navigates; `WhatsNewTour.prepare(_:)` does what every stop needs.
    let prepare: @MainActor (AppModel) -> Void

    /// In the tour's order.
    static let all: [WhatsNewStop] = [
        .init(target: .sidebarTabs, title: "Folders and smart folders",
              message: "Put your meetings in folders. A smart folder fills itself with the meetings that match its filter.",
              prepare: showSidebar),
        .init(target: .sidebarFilter, title: "Filter your meetings",
              message: "Show only the meetings with certain tags, from an app, in a folder or with a summary. Save a filter as a smart folder to keep it.",
              prepare: showSidebar),
        .init(target: .settingsRow("Organize model"), title: "Organize with AI",
              message: "AI can name your meetings, tag them and put them in folders. Pick a model here, then turn on what it should do.",
              prepare: { $0.openSettings(tab: .organize, subTab: "ai") }),
        .init(target: .settingsRow("Default folder"), title: "Default folder",
              message: "Pick a folder for new recordings and imported files. If AI puts your meetings in folders, it picks the folder instead.",
              prepare: { $0.openSettings(tab: .organize, subTab: "folders") }),
        .init(target: .settingsSearch, title: "Search settings",
              message: "Type what you are looking for, then click a result to jump to that setting.",
              // The field is beside every section: the one of the stop before.
              prepare: { $0.openSettings(tab: .organize, subTab: "folders") }),
        .init(target: .settingsRow("Run setup again"), title: "Guided setup",
              message: "The new setup helps you choose and download AI models and set your preferences. Run it again here at any time.",
              prepare: { $0.openSettings(tab: .general) }),
    ]

    /// The library's sidebar on its Folders tab, which has the filter button too.
    private static func showSidebar(_ model: AppModel) {
        model.route = .list
        model.setSidebarHidden(false)
        model.sidebarTab = .folders
    }
}

/// The "What's new" tour of the main window: one spotlight per stop, over the page it prepares.
@MainActor
final class WhatsNewTour {
    /// The tour waits for `startIfReady()`. Set at launch; one that started or was postponed is over until the next.
    var isPending = false
    /// False for the DEBUG `--show-whats-new`, which leaves the settings alone.
    var marksSeen = true
    private unowned let model: AppModel
    private let stops = WhatsNewStop.all
    /// Nil while no tour runs.
    private var cover: SpotlightCover?
    /// Where the window was when the tour started: the end of the tour brings it back.
    private var start: AppModel.Place?
    /// Where the tour itself went last: anywhere else, the user or the app left the stop.
    private var current: AppModel.Place?
    /// The stop on screen.
    private var index = 0
    /// Prepares the next stop and waits for its target; Back and Next do nothing meanwhile.
    private var move: Task<Void, Never>?
    private var probes: [SpotlightTarget: Probe] = [:]

    private struct Probe {
        weak var view: NSView?
    }

    /// A target is read every `readInterval` until `settledReads` reads in a row agree, for `settleLimit` at most.
    private static let readInterval = Duration.milliseconds(50)
    private static let settledReads = 3
    private static let settleLimit = Duration.seconds(2)

    init(model: AppModel) {
        self.model = model
    }

    /// A stop is on screen: the main window's keys are the tour's.
    var isShown: Bool { cover?.isHidden == false }

    /// Starts a pending tour once the main window is on screen with nothing in the way; called whenever that may have
    /// become true.
    func startIfReady() {
        guard isPending, model.allowsWhatsNew, !OnboardingWindow.shared.isOpen,
              let window = (NSApp.delegate as? AppDelegate)?.window, window.attachedSheet == nil else { return }
        isPending = false
        let actions = SpotlightActions(
            back: { [weak self] in self?.back() },
            next: { [weak self] in self?.next() },
            skip: { [weak self] in self?.finish() })
        cover = SpotlightCover(window: window, actions: actions) { [weak self] in self?.followTarget() }
        guard cover != nil else {
            AppLog.warning("app", "What's new: the main window has no frame view, not shown")
            return
        }
        start = model.place
        current = start
        watchPlace()
        go(to: Array(stops.indices)) {
            AppLog.warning("app", "What's new: no stop is on screen, not shown")
            self.endAndRestore()
        }
    }

    func next() {
        guard move == nil else { return }
        // After the last stop, or when none of the later ones is on screen, the tour is done.
        go(to: Array(stops.indices.dropFirst(index + 1)), otherwise: finish)
    }

    func back() {
        guard move == nil, index > 0 else { return }
        // Ends on the current stop, whose page the earlier ones replaced.
        go(to: stops.indices.prefix(index + 1).reversed().dropFirst() + [index], otherwise: endAndRestore)
    }

    /// Skip and Done: the tour is seen, and the window goes back to where it was.
    func finish() {
        let left = hasLeftStop
        end()
        guard !left, let start else { return }
        if marksSeen { model.updateSettings { $0.whatsNewSeen = WhatsNew.revision } }
        model.restore(start)
    }

    /// No stop settled: the tour ends unwritten, and the window leaves the page the last failed prepare opened, back to
    /// where it was, unless the user or the app took it elsewhere.
    private func endAndRestore() {
        let left = hasLeftStop
        end()
        guard !left, let start else { return }
        model.restore(start)
    }

    /// Interrupted: takes the cover away and leaves everything else as it is, unseen until the next launch. A tour that
    /// has not started stays pending.
    func end() {
        guard cover != nil else { return }
        move?.cancel()
        move = nil
        cover?.close()
        cover = nil
        model.settingsReveal = nil
    }

    /// The user asked for something else in the main window: no tour before the next launch.
    func postpone() {
        isPending = false
        end()
    }

    private var hasLeftStop: Bool { model.place != current }

    /// Ends the tour when the window goes anywhere the tour did not take it; re-armed after each change.
    private func watchPlace() {
        withObservationTracking {
            _ = model.place
        } onChange: { [weak self] in
            // onChange fires before the new value is stored; read it on the next turn.
            Task { @MainActor in
                guard let self, self.cover != nil else { return }
                if self.hasLeftStop { self.end() } else { self.watchPlace() }
            }
        }
    }

    /// Shows the first stop of `candidates` whose target settles; `otherwise` when there is none. The current stop stays
    /// on screen until then.
    private func go(to candidates: [Int], otherwise: @escaping () -> Void) {
        move = Task {
            for candidate in candidates {
                guard !Task.isCancelled else { return }
                guard !hasLeftStop else { return end() }
                prepare(stops[candidate])
                guard let frame = await settledFrame(of: stops[candidate].target) else { continue }
                move = nil
                index = candidate
                show(stops[candidate], at: frame)
                return
            }
            guard !Task.isCancelled else { return }
            move = nil
            otherwise()
        }
    }

    private func prepare(_ stop: WhatsNewStop) {
        // A query hides the sidebar's tabs, and the Settings sections.
        model.resetSearch()
        if case .settingsRow(let key) = stop.target { model.settingsReveal = key } else { model.settingsReveal = nil }
        stop.prepare(model)
        current = model.place
    }

    private func show(_ stop: WhatsNewStop, at frame: CGRect) {
        cover?.show(Spotlight(target: stop.target, frame: frame, title: stop.title, message: stop.message,
                              position: index + 1, count: stops.count))
    }

    // MARK: Targets

    /// A view joined the window as `target`. The last one wins: a page coming in mounts before the old one leaves.
    func register(_ view: NSView, as target: SpotlightTarget) {
        probes[target] = Probe(view: view)
    }

    private func frame(of target: SpotlightTarget) -> CGRect? {
        guard let cover, let view = probes[target]?.view else { return nil }
        return cover.frame(of: view)
    }

    /// The target's frame once its page stopped moving inside the window; nil when it does not in time. A probe's view
    /// moves at every display frame while the page or the sidebar slides in, but for a Settings row's: its form is at
    /// its final place from the start, so the search field beside it tells when the slide ended.
    private func settledFrame(of target: SpotlightTarget) async -> CGRect? {
        var watched = [target]
        if case .settingsRow = target { watched.append(.settingsSearch) }
        let deadline = ContinuousClock.now + Self.settleLimit
        var last: [CGRect?] = []
        var reads = 0
        while ContinuousClock.now < deadline {
            let frames = watched.map { frame(of: $0) }
            reads = frames == last ? reads + 1 : 1
            last = frames
            if let frame = frames[0], reads >= Self.settledReads { return frame }
            try? await Task.sleep(for: Self.readInterval)
            guard !Task.isCancelled else { return nil }
        }
        return nil
    }

    /// After a resize of the window.
    private func followTarget() {
        guard move == nil else { return }
        cover?.move(to: frame(of: stops[index].target))
    }
}
