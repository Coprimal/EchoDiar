import AppKit
import EchoCore

// MARK: - Offline mode

extension AppModel {
    /// Applies the Offline mode setting process-wide (`NetworkPolicy.offline`); called at launch before the updater
    /// starts and on every settings change. `turnedOn` (off → on): running model downloads pause
    /// (`ModelStore.interrupt`: their partial files stay, so downloading again resumes, unlike a user Cancel) and
    /// Sparkle's update dialog is closed (`Updater.stopForOffline`). An open cloud realtime stream stops itself at its
    /// next send step (`RealtimeLiveStream`): its channels end as "offline" and the live text falls back as after any
    /// stopped stream, while the recording goes on.
    func applyOfflineMode(turnedOn: Bool) {
        NetworkPolicy.offline = settings.offlineMode
        guard turnedOn else { return }
        for id in downloads.keys { modelStore.interrupt(id) }
        (NSApp.delegate as? AppDelegate)?.updater.stopForOffline()
    }

    /// `config.isAvailable(hasKey:)`, and while Offline mode is on only for a provider on this Mac
    /// (`ProviderConfig.worksOffline`): cloud and CLI providers then drop out as with a missing key, so the defaults
    /// fall back the same way and come back once it is off. Reads the setting, so views follow a change.
    func isProviderUsable(_ config: ProviderConfig) -> Bool {
        config.isAvailable(hasKey: hasSavedKey(config.id)) && (!settings.offlineMode || config.worksOffline)
    }
}
