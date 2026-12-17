import AppKit
import EchoAudio
import EchoCore
import SwiftUI

/// AppKit entry point: no SwiftUI `App`, so SwiftUI is only loaded inside the windows.
@main
@MainActor
enum EchoDiarApp {
    // NSApplication.delegate is weak; keep the delegate alive for the app lifetime.
    private static let delegate = AppDelegate()

    static func main() {
        let app = NSApplication.shared
        app.delegate = delegate
        app.run()
    }
}

/// Owns the app state for the app lifetime. Under XCTest it sets nothing up.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuItemValidation {
    let model = AppModel()
    let updater = Updater()

    private var statusItem: StatusItemController?
    private(set) var window: NSWindow?
    private let sizer = MainWindowSizer()
    /// Esc and Space of the main window.
    private var keyMonitor: Any?
    private var sigtermSource: DispatchSourceSignal?
    /// Crash recovery of interrupted sessions; capture must not start before it finishes.
    private(set) var recovery: Task<[RecoveredResult], Never>?
    /// `model.start()` ran: `echodiar://` URLs go to the model at once.
    private var modelStarted = false
    /// `echodiar://` URLs that arrived before `model.start()` (a launch by a URL), handled in order after it. Dropped
    /// when the app does not start the model (XCTest, a harness, another EchoDiar already running).
    private var pendingURLs: [AppURL] = []
    /// App Intents waiting for `model.start()` (`startedModel()`), resumed at the same point as `pendingURLs`.
    private var startWaiters: [CheckedContinuation<Void, Never>] = []

    private var isTesting: Bool { ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil }

    func applicationDidFinishLaunching(_ notification: Notification) {
        // Tooltips after 0.25 s instead of the system's 1.5 s.
        UserDefaults.standard.register(defaults: ["NSInitialToolTipDelay": 250])
        guard !isTesting else { return }
        // The language this run uses, kept before Settings can change it, so General can tell a relaunch is pending.
        _ = AppLanguage.atLaunch
        #if DEBUG
        if CaptureProbe.isRequested {
            CaptureProbe.run()
            return
        }
        // The `--measure`, `--measure-screen` and `--measure-chat` harnesses never write the real library and never
        // check for updates.
        let measuring = ProcessInfo.processInfo.arguments.contains {
            $0 == "--measure" || $0 == "--measure-screen" || $0 == "--measure-chat"
        }
        #else
        let measuring = false
        #endif
        // A login-item launch (or a scripted `--background` start) stays in the menu bar.
        let event = NSAppleEventManager.shared().currentAppleEvent
        let loginLaunch = event?.eventID == AEEventID(kAEOpenApplication)
            && event?.paramDescriptor(forKeyword: AEKeyword(keyAEPropData))?.enumCodeValue == OSType(keyAELaunchedAsLogInItem)
        let background = loginLaunch || ProcessInfo.processInfo.arguments.contains("--background")
        // One EchoDiar at a time, any build (they share the library and settings, and each would show its own pill
        // prompts), as on Windows; a DEBUG harness launch still runs beside an open app. Only an older one counts, so
        // of two launched at once one stays. Before recovery, which would take the running one's session.
        let launched = NSRunningApplication.current.launchDate ?? .distantFuture
        if !ProcessInfo.processInfo.arguments.contains(where: AppModel.harnessArguments.contains),
           let running = NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")
               .first(where: {
                   $0.processIdentifier != getpid() && !$0.isTerminated && ($0.launchDate ?? .distantPast) < launched
               }) {
            quit(handingOffTo: running, showWindow: !background)
            return
        }
        // Harness launches never write or rotate the user's `Logs/`; the rest of the launch still runs.
        let harness = ProcessInfo.processInfo.arguments.contains {
            $0.hasPrefix("--measure") || AppModel.harnessArguments.contains($0)
        }
        if !harness { startLogging() }
        if !measuring { recovery = Task.detached(priority: .background) { SessionRecovery.recover() } }
        // Dark only.
        NSApp.appearance = NSAppearance(named: .darkAqua)
        NSApp.mainMenu = makeMainMenu()
        installKeyMonitor()
        statusItem = StatusItemController(
            onOpenMain: { [weak self] in self?.showMainWindow() },
            onOpenSettings: { [weak self] in self?.showSettings() },
            onToggleRecording: {},  // Recording arrives in Phase 3.
            onAbout: { [weak self] in self?.showAbout() },
            updater: updater)
        observeIndicatorState()
        // SIGTERM (`killall`, logout) goes through terminate, so applicationWillTerminate runs.
        signal(SIGTERM, SIG_IGN)
        let source = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
        source.setEventHandler { MainActor.assumeIsolated { NSApp.terminate(nil) } }
        source.resume()
        sigtermSource = source
        if !background { showMainWindow() }
        // Before `start`: the end prompt's notification buttons reach the model through it.
        model.endPromptNotifier.install(model: model)
        model.start()
        if !harness { logHeader() }
        modelStarted = true
        for url in pendingURLs { model.handle(url) }
        pendingURLs = []
        for waiter in startWaiters { waiter.resume() }
        startWaiters = []
        // After `model.start()`, which applies Offline mode (`NetworkPolicy.offline`) first: the first check sees it.
        if !measuring { updater.start() }
    }

    /// The `echodiar://` scheme (Info.plist). Anything `AppURL` does not route is ignored; nothing is ever opened.
    func application(_ application: NSApplication, open urls: [URL]) {
        for url in urls {
            guard let route = AppURL(url: url) else {
                // Not the URL: it is any web page's text.
                AppLog.info("app", "ignored a URL with no route")
                continue
            }
            if modelStarted { model.handle(route) } else { pendingURLs.append(route) }
        }
    }

    /// `Logs/app.log` and the session marker, with uncaught Objective-C exceptions written before the app dies (Swift
    /// traps leave the marker and an `.ips`). A marker left by the previous run (a crash, a force quit, a power cut)
    /// gives a warning naming the EchoDiar crash reports written since it started.
    private func startLogging() {
        AppLog.configure(logsDirectory: SystemInfoCollector.logsDirectory)
        NSSetUncaughtExceptionHandler { exception in
            let reason = String(Redactor.shared.redact(exception.reason ?? "").prefix(300))
            AppLog.errorSync("app", "uncaught exception \(exception.name.rawValue): \(reason)")
            for frame in exception.callStackSymbols { AppLog.errorSync("app", "  \(frame)") }
            AppLog.flushSync()
        }
        guard let previous = AppLog.beginSession() else { return }
        let started = previous.startedAt.formatted(.iso8601)
        AppLog.warning("app", "the previous session ended unexpectedly (started \(started))")
        let folder = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Logs/DiagnosticReports", isDirectory: true)
        let files = (try? FileManager.default.contentsOfDirectory(
            at: folder, includingPropertiesForKeys: [.contentModificationDateKey])) ?? []
        let reports = files.filter { url in
            let name = url.lastPathComponent
            let modified = try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
            return name.hasPrefix("EchoDiar") && name.hasSuffix(".ips")
                && (modified ?? .distantPast) > previous.startedAt
        }
        for report in reports { AppLog.warning("app", "crash report \(report.lastPathComponent)") }
    }

    /// After `model.start()` and the provider literals: the launch header shows this Mac and the real settings, one
    /// line per field.
    private func logHeader() {
        let info = SystemInfoCollector.collect(settings: model.settings)
        AppLog.info("app", "launch")
        for line in DiagnosticReport.systemInfoText(info).split(separator: "\n") { AppLog.info("app", String(line)) }
    }

    /// The model once `model.start()` ran (at once after it), for App Intents: an intent that launched the app acts at
    /// the same point as a pending URL, after the settings load and with launch recovery known to the model. Never
    /// returns when the app does not start the model (XCTest, a harness, another EchoDiar already running).
    func startedModel() async -> AppModel {
        if !modelStarted { await withCheckedContinuation { startWaiters.append($0) } }
        return model
    }

    /// Another EchoDiar runs: opens it again, which shows its main window (`applicationShouldHandleReopen`) unless this
    /// launch was in the background, then exits before anything here started.
    private func quit(handingOffTo running: NSRunningApplication, showWindow: Bool) {
        AppLog.info("app", "already running (pid \(running.processIdentifier)), quitting")
        AppLog.flushSync()
        guard showWindow, let url = running.bundleURL else { exit(0) }
        NSWorkspace.shared.openApplication(at: url, configuration: NSWorkspace.OpenConfiguration()) { _, error in
            if let error {
                AppLog.errorSync("app", "could not bring the running instance forward: \(AppLog.describe(error))")
            }
            exit(0)
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showMainWindow()
        return true
    }

    /// Mirrors `model.indicatorState` and the menu bar setting on the menu bar item; re-armed after each change.
    private func observeIndicatorState() {
        withObservationTracking {
            statusItem?.state = model.indicatorState
            statusItem?.info = model.settings.menuBarRecordingInfo
        } onChange: { [weak self] in
            // onChange fires before the new value is stored; read it on the next turn.
            Task { @MainActor in self?.observeIndicatorState() }
        }
    }

    func showMainWindow() {
        if window == nil {
            let hosting = NSHostingController(rootView: MainView(model: model, updater: updater) { [weak self] in
                self?.importAudio()
            })
            // The sizer owns the window's size and bounds, not the SwiftUI content.
            hosting.sizingOptions = []
            // The SwiftUI toolbar (Back, Record, Settings, Search) becomes the window's toolbar, in the traffic-light row.
            hosting.sceneBridgingOptions = [.toolbars]
            let window = NSWindow(contentViewController: hosting)
            window.title = "EchoDiar"
            window.titleVisibility = .hidden
            window.toolbarStyle = .unified
            // One background for the toolbar and the content, without a line between them.
            window.titlebarAppearsTransparent = true
            window.titlebarSeparatorStyle = .none
            // Full size content: the translucent background runs under the toolbar too.
            window.styleMask = [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView]
            window.isReleasedWhenClosed = false
            sizer.place(window)
            window.delegate = self
            self.window = window
        }
        bringToFront(window)
    }

    /// The Settings page of the main window.
    @objc func showSettings() {
        model.openSettings()
    }

    /// Shows the Dock icon and activates the app on the next turn (the `.regular` switch from LSUIElement is
    /// not effective before), then fronts `window`. On macOS 14+ a plain `activate()` is denied on a fresh launch
    /// from LSUIElement; the `ignoringOtherApps:` form is still honored.
    private func bringToFront(_ window: NSWindow?) {
        NSApp.setActivationPolicy(.regular)
        Task { @MainActor in
            NSApp.activate(ignoringOtherApps: true)
            window?.makeKeyAndOrderFront(nil)
            window?.orderFrontRegardless()
        }
    }

    func windowWillClose(_ notification: Notification) {
        guard let closing = notification.object as? NSWindow, closing === window else { return }
        // The next window opens without the search field focused.
        model.searchPresented = false
        model.settingsSearchPresented = false
        model.mainWindowVisible = false
        model.whatsNewTour.end()
        // The screen source chooser opens only from a shown window: a request it did not take is not kept.
        model.screenRecording.chooserRequest = nil
        // Release the window and its SwiftUI hierarchy after it finishes closing; it is recreated on the next open.
        Task { @MainActor [weak self] in
            self?.window = nil
            // Each open starts on the list; set once the window is gone, so the closing window keeps its page.
            self?.model.route = .list
            let otherWindowOpen = NSApp.windows.contains {
                $0 !== closing && $0.isVisible && $0.styleMask.contains(.titled)
            }
            if !otherWindowOpen { NSApp.setActivationPolicy(.accessory) }
        }
    }

    func windowWillResize(_ sender: NSWindow, to frameSize: NSSize) -> NSSize {
        sender === window ? sizer.clamp(frameSize, of: sender) : frameSize
    }

    func windowDidEndLiveResize(_ notification: Notification) {
        if let window = notification.object as? NSWindow { sizer.save(window) }
    }

    func windowDidMove(_ notification: Notification) {
        if let window = notification.object as? NSWindow { sizer.save(window) }
    }

    func windowDidChangeOcclusionState(_ notification: Notification) {
        guard let window = notification.object as? NSWindow else { return }
        model.mainWindowVisible = window.occlusionState.contains(.visible)
        model.whatsNewTour.startIfReady()
    }

    func windowWillMiniaturize(_ notification: Notification) { model.whatsNewTour.end() }

    func applicationWillHide(_ notification: Notification) { model.whatsNewTour.end() }

    /// After each event: what a pending tour waited for (a recording, a sheet, the setup window) may have ended.
    func windowDidUpdate(_ notification: Notification) { model.whatsNewTour.startIfReady() }

    @objc func showAbout() {
        if window == nil {
            // No main window: drop the Dock icon again once the user leaves the app.
            NotificationCenter.default.addObserver(self, selector: #selector(resignedActiveAfterAbout),
                                                   name: NSApplication.didResignActiveNotification, object: nil)
        }
        bringToFront(nil)
        let logo = AboutInfo.logo
        // Queued after bringToFront's activation. Version and copyright come from the Info.plist.
        Task { @MainActor in
            NSApp.orderFrontStandardAboutPanel(options: [.applicationIcon: logo as Any, .credits: Self.aboutCredits])
        }
    }

    @objc private func resignedActiveAfterAbout() {
        NotificationCenter.default.removeObserver(self, name: NSApplication.didResignActiveNotification, object: nil)
        if window == nil { NSApp.setActivationPolicy(.accessory) }
    }

    /// "Licensed under AGPL-3.0" and the GitHub link, centered under the version.
    private static var aboutCredits: NSAttributedString {
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        let attributes: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize), .paragraphStyle: paragraph,
            .foregroundColor: NSColor.secondaryLabelColor,
        ]
        let credits = NSMutableAttributedString(
            string: String(localized: "Licensed under AGPL-3.0") + "\n", attributes: attributes)
        var link = attributes
        link[.link] = AboutInfo.repository
        credits.append(NSAttributedString(string: "github.com/Coprimal/EchoDiar", attributes: link))
        return credits
    }

    // MARK: - Main menu actions (the menu owns ⌘R, ⇧⌘P, ⇧⌘I, ⌘1, ⌘2, ⌘I, ⌘[, ⌘B and ⌘F, so they work from every window)
    // The route is set before the window is shown, so a new window opens on that page.

    @objc private func toggleRecording() { model.toggleRecording() }

    @objc private func togglePause() { model.togglePause() }

    @objc private func showRecordingPage() {
        model.route = .recording
        showMainWindow()
    }

    @objc private func showLibrary() {
        model.route = .list
        model.globalChatOpen = false
        showMainWindow()
    }

    /// The Chat tab of the open conversation's AI panel, with the cursor in its question.
    @objc private func openChat() {
        guard !notesTookKeyEquivalent() else { return }
        model.requestChat()
        showMainWindow()
    }

    @objc private func copyAsPrompt() { model.requestCopyPrompt() }

    /// mp3, m4a, wav or aiff files to import, several at once; on the main window as a sheet when it shows. The
    /// placeholders are selected before the window is shown, so a new window opens on the first.
    @objc private func importAudio() {
        model.whatsNewTour.postpone()
        let panel = NSOpenPanel()
        panel.allowedContentTypes = AudioImport.fileTypes
        panel.allowsMultipleSelection = true
        panel.canChooseDirectories = false
        let handler: (NSApplication.ModalResponse) -> Void = { [weak self] response in
            guard response == .OK, let self else { return }
            model.importAudio(panel.urls)
            showMainWindow()
        }
        if let window, window.isVisible {
            panel.beginSheetModal(for: window, completionHandler: handler)
        } else {
            panel.begin(completionHandler: handler)
        }
    }

    @objc private func goBack() { model.goBack() }

    @objc private func checkForUpdates() { updater.checkForUpdates() }

    @objc private func toggleSidebar() {
        guard !notesTookKeyEquivalent() else { return }
        model.toggleSidebar()
    }

    /// ⌘I and ⌘B typed in the notes editor format its text: a menu that sees the key before the editor hands it over.
    private func notesTookKeyEquivalent() -> Bool {
        guard let event = NSApp.currentEvent, event.type == .keyDown,
              let notes = NSApp.keyWindow?.firstResponder as? NotesMarkdownTextView else { return false }
        return notes.performKeyEquivalent(with: event)
    }

    /// Focuses the sidebar search of the current page (conversations, or settings on the Settings page).
    @objc private func showSearch() {
        showMainWindow()
        model.showSearch()
    }

    /// Titles follow the recording; page items are enabled where they apply.
    func validateMenuItem(_ item: NSMenuItem) -> Bool {
        switch item.action {
        case #selector(toggleRecording):
            item.title = model.isRecording ? String(localized: "Stop Recording") : String(localized: "Start Recording")
            return !model.isStarting
        case #selector(togglePause):
            item.title = model.snapshot.state == .paused
                ? String(localized: "Resume Recording") : String(localized: "Pause Recording")
            return model.isRecording
        case #selector(showRecordingPage):
            return model.isRecording
        case #selector(openChat):
            if case .conversation = model.route { return true }
            return false
        case #selector(copyAsPrompt):
            return model.canCopyPrompt
        case #selector(goBack):
            return model.route != .list
        case #selector(toggleSidebar):
            item.title = model.sidebarHidden ? String(localized: "Show Sidebar") : String(localized: "Hide Sidebar")
            switch model.route {
            case .list, .conversation, .recording: return true
            case .settings, .calendar: return false
            }
        case #selector(checkForUpdates):
            // Disabled while the updater is off (no SUPublicEDKey yet), and while recording: an update relaunches.
            item.title = updater.menuTitle
            return updater.canCheck && !model.isRecording && !model.isStarting
        default:
            return true
        }
    }

    // MARK: - Esc, Space and the sidebar keys

    /// One local monitor for the main window: Esc goes back (not on the list, whichever sidebar tab shows), Space
    /// plays or pauses the open transcript, and on the library page (not with the library chat) ⌘⌫ or Del deletes the
    /// selected cards, else the open conversation, and ↑/↓ open the previous or next card. Keys pass through with
    /// other modifiers (⌘, ⌥ or ⌃ for Esc and Space), in other windows, while the Shortcuts tab records a shortcut and
    /// while a text field or text view is edited (search, title, speaker name, chat); ↑/↓ also with text selected in
    /// the transcript or live captions, on the playback slider and while cards are selected. While the "What's new" tour
    /// shows, the keys are its own (`handleTourKey`).
    private func installKeyMonitor() {
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            let handled = MainActor.assumeIsolated { self?.handleKey(event) ?? false }
            return handled ? nil : event
        }
    }

    private func handleKey(_ event: NSEvent) -> Bool {
        guard let window, event.window === window else { return false }
        if model.whatsNewTour.isShown { return handleTourKey(event) }
        guard !model.isCapturingHotKey else { return false }
        // Arrows and forward Delete also carry `.function` (and arrows `.numericPad`): only these four count.
        let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
        switch event.keyCode {
        case 51 where modifiers == .command, 117 where modifiers.isEmpty:  // kVK_Delete with ⌘, kVK_ForwardDelete
            return handleSidebarKey(event, in: window, move: nil)
        case 126 where modifiers.isEmpty, 125 where modifiers.isEmpty:  // kVK_UpArrow, kVK_DownArrow
            return handleSidebarKey(event, in: window, move: event.keyCode == 126 ? -1 : 1)
        default:
            break
        }
        guard event.modifierFlags.intersection([.command, .option, .control]).isEmpty else { return false }
        if let text = window.firstResponder as? NSTextView, text.isEditable { return false }
        switch event.keyCode {
        case 53 where model.route != .list && !model.listSelectionActive:  // kVK_Escape
            model.goBack()
            return true
        case 49:  // kVK_Space
            // The transcript is always beside the AI panel; the guard above lets Space through to a text field.
            guard case .conversation = model.route else { return false }
            NotificationCenter.default.post(name: .togglePlayback, object: nil)
            return true
        default:
            return false
        }
    }

    /// ← is Back, → and Return are Next, Esc is Skip, each once per press. The other keys stop here, so that none acts on
    /// the content under the tour, but for the window and app commands every app has.
    private func handleTourKey(_ event: NSEvent) -> Bool {
        guard !Self.isStandardCommand(event) else { return false }
        guard event.modifierFlags.isDisjoint(with: [.command, .option, .shift]), !event.isARepeat else { return true }
        switch event.keyCode {
        case 123: model.whatsNewTour.back()  // kVK_LeftArrow
        case 124, 36, 76: model.whatsNewTour.next()  // kVK_RightArrow, kVK_Return, kVK_ANSI_KeypadEnter
        case 53: model.whatsNewTour.finish()  // kVK_Escape
        default: break
        }
        return true
    }

    /// ⌘Q, ⌘H, ⌘M, ⌘W and ⌘` (also with ⌥ or ⇧), 🌐F (full screen), and anything with ⌃: full screen, window tiling and
    /// the system's own shortcuts; EchoDiar has none with ⌃.
    private static func isStandardCommand(_ event: NSEvent) -> Bool {
        if event.modifierFlags.contains(.control) { return true }
        let keys = event.modifierFlags.contains(.command) ? ["q", "h", "m", "w", "`"]
            : event.modifierFlags.contains(.function) ? ["f"] : []
        // Both: with ⌘, some keyboard layouts type other letters.
        return [event.characters, event.charactersIgnoringModifiers].contains { keys.contains($0?.lowercased() ?? "") }
    }

    /// ⌘⌫ or Del (`move` nil) and ↑/↓ (`move` -1 or 1) for the library's sidebar, which acts on them
    /// (`ConversationListView`). A held ⌘⌫ or Del deletes one: its repeats are dropped, so they never delete the card
    /// that opens next nor ask again. The delete is posted after the monitor returns, so its alert does not run inside it.
    private func handleSidebarKey(_ event: NSEvent, in window: NSWindow, move delta: Int?) -> Bool {
        let responder = window.firstResponder
        if let text = responder as? NSTextView {
            if text.isEditable { return false }
            // A click on a timestamp focuses the read-only transcript: the arrows only stay with it for a selection.
            if delta != nil && text.selectedRange().length > 0 { return false }
        }
        if delta != nil && responder is NSSlider { return false }
        switch model.route {
        case .list, .conversation, .recording: break
        case .settings, .calendar: return false
        }
        guard !model.globalChatOpen else { return false }
        // A hidden sidebar unmounts the list that acts on these keys: they go to the responder under them.
        guard !model.sidebarHidden else { return false }
        guard let delta else {
            if !event.isARepeat {
                DispatchQueue.main.async { NotificationCenter.default.post(name: .deleteInSidebar, object: nil) }
            }
            return true
        }
        guard !model.listSelectionActive else { return false }
        NotificationCenter.default.post(name: .moveInSidebar, object: nil, userInfo: ["delta": delta])
        return true
    }

    /// App menu (About, Check for Updates, Settings, Hide, Quit), File (recording, audio import), Edit, View (pages, back, search) and Window menus.
    private func makeMainMenu() -> NSMenu {
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: String(localized: "About EchoDiar"), action: #selector(showAbout), keyEquivalent: "")
            .target = self
        appMenu.addItem(withTitle: String(localized: "Check for Updates…"), action: #selector(checkForUpdates),
                        keyEquivalent: "").target = self
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: String(localized: "Settings…"), action: #selector(showSettings), keyEquivalent: ",")
            .target = self
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: String(localized: "Hide EchoDiar"), action: #selector(NSApplication.hide(_:)),
                        keyEquivalent: "h")
        appMenu.addItem(withTitle: String(localized: "Quit EchoDiar"), action: #selector(NSApplication.terminate(_:)),
                        keyEquivalent: "q")
        let fileMenu = NSMenu(title: String(localized: "File", comment: "Main menu"))
        fileMenu.addItem(withTitle: String(localized: "Start Recording"), action: #selector(toggleRecording),
                         keyEquivalent: "r").target = self
        fileMenu.addItem(withTitle: String(localized: "Pause Recording"), action: #selector(togglePause),
                         keyEquivalent: "P").target = self
        fileMenu.addItem(.separator())
        fileMenu.addItem(withTitle: String(localized: "Import Audio…"), action: #selector(importAudio),
                         keyEquivalent: "I").target = self
        let editMenu = NSMenu(title: String(localized: "Edit", comment: "Main menu"))
        // To the first responder's undo manager: ⌘Z and ⇧⌘Z reach a text view only through these items.
        editMenu.addItem(withTitle: String(localized: "Undo"), action: Selector(("undo:")), keyEquivalent: "z")
        editMenu.addItem(withTitle: String(localized: "Redo"), action: Selector(("redo:")), keyEquivalent: "Z")
        editMenu.addItem(.separator())
        editMenu.addItem(withTitle: String(localized: "Cut"), action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: String(localized: "Copy"), action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: String(localized: "Copy as prompt"), action: #selector(copyAsPrompt),
                         keyEquivalent: "C").target = self
        editMenu.addItem(withTitle: String(localized: "Paste"), action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: String(localized: "Select All"), action: #selector(NSText.selectAll(_:)),
                         keyEquivalent: "a")
        let viewMenu = NSMenu(title: String(localized: "View", comment: "Main menu"))
        viewMenu.addItem(withTitle: String(localized: "Recording"), action: #selector(showRecordingPage),
                         keyEquivalent: "1").target = self
        viewMenu.addItem(withTitle: String(localized: "Recordings", comment: "View menu: the library page"),
                         action: #selector(showLibrary), keyEquivalent: "2").target = self
        viewMenu.addItem(withTitle: String(localized: "Chat"), action: #selector(openChat), keyEquivalent: "i").target = self
        viewMenu.addItem(withTitle: String(localized: "Back"), action: #selector(goBack), keyEquivalent: "[").target = self
        let sidebarItem = viewMenu.addItem(withTitle: String(localized: "Hide Sidebar"),
                                           action: #selector(toggleSidebar), keyEquivalent: "b")
        sidebarItem.target = self
        viewMenu.addItem(withTitle: String(localized: "Search"), action: #selector(showSearch), keyEquivalent: "f")
            .target = self
        let windowMenu = NSMenu(title: String(localized: "Window", comment: "Main menu"))
        windowMenu.addItem(withTitle: String(localized: "Close"), action: #selector(NSWindow.performClose(_:)),
                           keyEquivalent: "w")
        windowMenu.addItem(withTitle: String(localized: "Minimize"), action: #selector(NSWindow.performMiniaturize(_:)),
                           keyEquivalent: "m")
        NSApp.windowsMenu = windowMenu
        let mainMenu = NSMenu()
        for submenu in [appMenu, fileMenu, editMenu, viewMenu, windowMenu] {
            let item = NSMenuItem()
            item.submenu = submenu
            mainMenu.addItem(item)
        }
        return mainMenu
    }
}
