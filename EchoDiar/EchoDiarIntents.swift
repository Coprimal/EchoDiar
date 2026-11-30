import AppIntents
import AppKit

// Shortcuts, Spotlight and Siri actions. Not gated by "URL commands can start and stop recording": only the local user
// runs them, as with the menu and the global shortcuts. They run in the app without bringing it forward
// (`openAppWhenRun` false); Start goes through Record's own path, which shows the main window on the recording page
// (or the screen source chooser with "Record the screen too"), as ⌘R and the URL command do. An intent that launches
// the app waits for `model.start()` (`AppDelegate.startedModel()`), and a start waits for launch recovery in
// `AppModel.startRecording`.

/// The app's model once it started; nil only when the delegate is not EchoDiar's (never in the app).
@MainActor
private func runningModel() async -> AppModel? {
    guard let delegate = NSApplication.shared.delegate as? AppDelegate else { return nil }
    return await delegate.startedModel()
}

/// Starts recording as Record does; nothing while a recording runs or starts.
struct StartRecordingIntent: AppIntent {
    static let title: LocalizedStringResource = "Start Recording"
    static let description = IntentDescription("Starts recording in EchoDiar, as Record does.")
    static let openAppWhenRun = false

    @MainActor
    func perform() async throws -> some IntentResult {
        guard let model = await runningModel() else { return .result() }
        // `toggleRecording` already does nothing while a recording starts.
        if !model.isRecording { model.toggleRecording() }
        return .result()
    }
}

/// Stops the recording; nothing while idle.
struct StopRecordingIntent: AppIntent {
    static let title: LocalizedStringResource = "Stop Recording"
    static let description = IntentDescription("Stops the recording in EchoDiar.")
    static let openAppWhenRun = false

    @MainActor
    func perform() async throws -> some IntentResult {
        await runningModel()?.stopRecording()
        return .result()
    }
}

/// A moment at the recording's current time, as the Mark moment button does; says so when nothing records.
struct MarkMomentIntent: AppIntent {
    static let title: LocalizedStringResource = "Mark moment"
    static let description = IntentDescription("Marks the current moment of the recording in EchoDiar.")
    static let openAppWhenRun = false

    @MainActor
    func perform() async throws -> some IntentResult & ProvidesDialog {
        guard let model = await runningModel(), model.markMomentIfRecording() else {
            return .result(dialog: "Nothing was marked: no recording is running.")
        }
        return .result(dialog: "Moment marked.")
    }
}

/// The three actions, ready in Shortcuts and Spotlight without setup. Each phrase names the app once.
struct EchoDiarShortcuts: AppShortcutsProvider {
    static var appShortcuts: [AppShortcut] {
        AppShortcut(
            intent: StartRecordingIntent(),
            phrases: ["Start recording in \(.applicationName)", "Start a \(.applicationName) recording"],
            shortTitle: "Start Recording", systemImageName: "record.circle")
        AppShortcut(
            intent: StopRecordingIntent(),
            phrases: ["Stop recording in \(.applicationName)", "Stop the \(.applicationName) recording"],
            shortTitle: "Stop Recording", systemImageName: "stop.circle")
        AppShortcut(
            intent: MarkMomentIntent(),
            phrases: ["Mark a moment in \(.applicationName)", "Mark this moment in \(.applicationName)"],
            shortTitle: "Mark moment", systemImageName: "bookmark")
    }
}
