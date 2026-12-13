import Foundation
import SwiftUI

/// The order of every language menu: Auto, the first-class content languages, the recent ones, then every other
/// language the engine supports. Plain data, so the AppKit menu bar menu uses it too.
enum LanguageOptions {
    static let auto = "auto"
    static let pinned = ["en", "fr", "vi"]
    static let maxRecent = 5
    /// The AI answer languages (summaries, catch-ups and chat), after Auto: the pinned ones, then the rest. Chinese is
    /// offered as Simplified and Traditional.
    static let aiLanguages = [
        "en", "fr", "vi", "es", "de", "it", "pt", "pt-BR", "nl", "sv", "da", "nb", "fi", "pl", "cs", "ro", "hu", "el",
        "tr", "ru", "uk", "ar", "he", "hi", "id", "ms", "th", "ja", "ko", "zh-Hans", "zh-Hant",
    ]

    /// Each code once; `selection` joins the recent group when no other group has it.
    static func groups(selection: String, recent: [String], supported: [String]) -> [[String]] {
        var seen = Set([auto] + pinned)
        var recent = recent.filter { seen.insert($0).inserted }
        let others = supported.filter { seen.insert($0).inserted }
        if !selection.isEmpty, !seen.contains(selection) { recent.append(selection) }
        return [[auto], pinned, recent, others].filter { !$0.isEmpty }
    }

    /// The name in the app's UI language, first letter capitalized ("français" is "Français"); the code itself when the
    /// system has no name for it. Not `Locale.current`: that follows the region format, not the UI language. A code
    /// with a script or region ("zh-Hans", "pt-BR") is named in full, so the two Chinese scripts differ.
    static func name(_ code: String) -> String {
        guard code != auto else { return String(localized: "Auto") }
        let locale = Locale(identifier: Bundle.main.preferredLocalizations.first ?? "en")
        let localized = code.contains("-") || code.contains("_")
            ? locale.localizedString(forIdentifier: code) : locale.localizedString(forLanguageCode: code)
        guard let name = localized else { return code }
        return name.prefix(1).capitalized(with: locale) + name.dropFirst()
    }

    /// Compact label ("VI", "ZH" for "zh-Hans"); "" is `LanguagePicker`'s "As recorded" tag. Lists keep `name`.
    static func shortCode(_ code: String) -> String {
        switch code {
        case auto: String(localized: "Auto")
        case "": String(localized: "As recorded")
        default: (Locale.Language(identifier: code).languageCode?.identifier ?? code).uppercased()
        }
    }
}

/// A language picker for menus (a submenu) and forms (a pop-up button), in `LanguageOptions` order.
/// `asRecorded` adds a first option with the tag "" for "keep the recording's language markers".
struct LanguagePicker: View {
    let title: LocalizedStringKey
    @Binding var selection: String
    let model: AppModel
    var engineID: String?
    var asRecorded = false

    var body: some View {
        Picker(title, selection: $selection) {
            if asRecorded {
                Section { Text("As recorded").tag("") }
            }
            let groups = LanguageOptions.groups(
                selection: selection, recent: model.settings.recentLanguages,
                supported: model.supportedLanguages(engineID: engineID))
            ForEach(groups, id: \.self) { group in
                Section {
                    ForEach(group, id: \.self) { Text(LanguageOptions.name($0)).tag($0) }
                }
            }
        }
    }
}
