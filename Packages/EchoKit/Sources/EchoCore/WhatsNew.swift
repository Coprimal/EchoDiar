import Foundation

/// The "What's new" tour of the main window, shown once to people who updated.
public enum WhatsNew {
    /// The current set of stops. Raise it by 1 in a release that has new stops, and only then: it is independent of the
    /// app version, so a patch release never replays the tour.
    public static let revision = 1

    /// `settings` as loaded at launch: a setup finished later in the same session is a fresh install, not an update.
    public static func shouldShow(_ settings: AppSettings) -> Bool {
        settings.onboardingCompleted && settings.whatsNewSeen < revision
    }
}
