import EchoCore
import SwiftUI

/// The tag colors: each `LibraryTags.palette` key has a fill and a text color, light and dark. The same hex values as
/// Windows/Linux (`TagColors.cs`, plan README "Tag palette"). An unknown key draws secondary text on a neutral fill.
enum TagColors {
    /// Light fill, light text, dark fill, dark text, as 0xRRGGBB.
    private static let table: [String: (UInt32, UInt32, UInt32, UInt32)] = [
        "red": (0xFDE2E1, 0xB42318, 0x5C2523, 0xFFB4AB),
        "blue": (0xDCE8FD, 0x1D4ED8, 0x1F3A66, 0xA8C7FA),
        "green": (0xDCF5E3, 0x15803D, 0x1E4A2E, 0x9BE3B0),
        "orange": (0xFEE9D6, 0xC2410C, 0x5E3417, 0xFFC08A),
        "purple": (0xEDE3FD, 0x7E22CE, 0x43295F, 0xD8B9FF),
        "teal": (0xD5F3F1, 0x0F766E, 0x154743, 0x8FE3DA),
        "pink": (0xFCE3F1, 0xBE185D, 0x5A2341, 0xFFB0D5),
        "yellow": (0xFDF3C7, 0xA16207, 0x514415, 0xF5D776),
        "brown": (0xF0E6DC, 0x7C4A21, 0x4A3424, 0xE3C2A2),
        "slate": (0xE4E8EE, 0x475569, 0x3A4250, 0xC5CEDB),
    ]

    static func fill(for key: String, scheme: ColorScheme) -> Color {
        guard let entry = table[key] else { return Color.secondary.opacity(0.15) }
        return rgb(scheme == .dark ? entry.2 : entry.0)
    }

    static func text(for key: String, scheme: ColorScheme) -> Color {
        guard let entry = table[key] else { return .secondary }
        return rgb(scheme == .dark ? entry.3 : entry.1)
    }

    /// The color a menu shows for a key: its text color.
    static func swatch(for key: String, scheme: ColorScheme) -> Color {
        text(for: key, scheme: scheme)
    }

    private static func rgb(_ hex: UInt32) -> Color {
        Color(
            red: Double((hex >> 16) & 0xFF) / 255, green: Double((hex >> 8) & 0xFF) / 255,
            blue: Double(hex & 0xFF) / 255)
    }
}

/// A tag's name in a small capsule of its color.
struct TagBadge: View {
    let tag: LibraryTag
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        Text(tag.name)
            .font(.caption2)
            .lineLimit(1)
            .truncationMode(.tail)
            .foregroundStyle(TagColors.text(for: tag.color, scheme: colorScheme))
            .padding(.horizontal, 6)
            .padding(.vertical, 1)
            .background(TagColors.fill(for: tag.color, scheme: colorScheme), in: Capsule())
    }
}
