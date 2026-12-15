using System.Globalization;

namespace EchoDiar.Linux.Core.Hotkeys;

/// <summary>
/// How long the GlobalShortcuts portal can stay silent while a shortcut is still held, from the user's keyboard settings
/// (<c>org.gnome.desktop.peripherals.keyboard</c>, as <c>gsettings get</c> prints them). GNOME sends <c>Activated</c> at
/// the press, again after <c>delay</c>, then every <c>repeat-interval</c>. Milliseconds.
/// </summary>
public static class KeyRepeat
{
    /// <summary>The longest repeat delay GNOME's settings offer.</summary>
    public const long MaxDelay = 2000;

    /// <summary>For a repeat that comes late (the portal's repeats measured up to 8 ms late; more under load).</summary>
    public const long Margin = 250;

    /// <summary>With key repeat off nothing tells a held key from a released one: a short time, for the keys to go up.</summary>
    public const long NoRepeatWait = 400;

    /// <summary>When the settings can't be read: longer than any delay GNOME offers.</summary>
    public const long UnknownWait = MaxDelay + Margin;

    /// <summary>
    /// The silence after a shortcut's last <c>Activated</c> that means its keys are up. Null or unreadable values give
    /// <see cref="UnknownWait"/>.
    /// </summary>
    public static long ReleaseWait(string? repeat, string? delay, string? interval)
    {
        if (repeat?.Trim() == "false") return NoRepeatWait;
        if (repeat?.Trim() != "true" || Milliseconds(delay) is not { } first || Milliseconds(interval) is not { } next)
            return UnknownWait;
        return Math.Max(first, next) + Margin;
    }

    /// <summary><c>uint32 500</c> (or <c>500</c>) up to a minute; null for anything else.</summary>
    private static long? Milliseconds(string? printed)
    {
        var text = printed?.Trim() ?? "";
        if (text.StartsWith("uint32 ", StringComparison.Ordinal)) text = text["uint32 ".Length..];
        return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= 60_000 ? value : null;
    }
}
