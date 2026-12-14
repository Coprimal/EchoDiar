namespace EchoDiar.Linux.Core.Hotkeys;

/// <summary>
/// A shared Windows shortcut (a virtual-key code and a <c>MOD_*</c> mask, as <c>WindowsHotKey</c> stores it in
/// <c>settings.json</c>) as the GlobalShortcuts portal's <c>preferred_trigger</c>, and back. The trigger follows the XDG
/// shortcuts spec: the modifiers <c>CTRL</c>, <c>ALT</c>, <c>SHIFT</c>, <c>LOGO</c> in that order, then an xkb keysym
/// name, joined by <c>+</c> (<c>CTRL+ALT+r</c>); xdg-desktop-portal-gnome turns it into the GTK accelerator
/// <c>&lt;ctrl&gt;&lt;alt&gt;r</c>.
/// <para>
/// Only keys whose keysym does not depend on the keyboard layout are mapped: letters, digits, F1-F24, the editing and
/// navigation keys and the keypad. The punctuation (<c>VK_OEM_*</c>) keys are another character on each layout, so they
/// are unsupported (null) rather than bound to a key the user did not press.
/// </para>
/// </summary>
public static class PortalAccelerator
{
    private const uint ModAlt = 0x1;
    private const uint ModControl = 0x2;
    private const uint ModShift = 0x4;
    private const uint ModWin = 0x8;

    private static readonly (uint Modifier, string Name)[] Modifiers =
    [
        (ModControl, "CTRL"),
        (ModAlt, "ALT"),
        (ModShift, "SHIFT"),
        (ModWin, "LOGO"),
    ];

    private static readonly Dictionary<uint, string> NamedKeys = new()
    {
        [0x08] = "BackSpace",
        [0x09] = "Tab",
        [0x0D] = "Return",
        [0x13] = "Pause",
        [0x1B] = "Escape",
        [0x20] = "space",
        [0x21] = "Page_Up",
        [0x22] = "Page_Down",
        [0x23] = "End",
        [0x24] = "Home",
        [0x25] = "Left",
        [0x26] = "Up",
        [0x27] = "Right",
        [0x28] = "Down",
        [0x2C] = "Print",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
        [0x6A] = "KP_Multiply",
        [0x6B] = "KP_Add",
        [0x6D] = "KP_Subtract",
        [0x6E] = "KP_Decimal",
        [0x6F] = "KP_Divide",
        [0x91] = "Scroll_Lock",
    };

    private static readonly Dictionary<string, uint> KeysByName = BuildKeysByName();

    /// <summary>
    /// The trigger of <paramref name="virtualKey"/> with <paramref name="modifiers"/>; null when the key has no
    /// layout-independent keysym, or the mask has a bit other than <c>MOD_ALT</c>, <c>MOD_CONTROL</c>, <c>MOD_SHIFT</c>
    /// and <c>MOD_WIN</c>.
    /// </summary>
    public static string? ToTrigger(uint modifiers, uint virtualKey)
    {
        if ((modifiers & ~(ModAlt | ModControl | ModShift | ModWin)) != 0) return null;
        if (KeyName(virtualKey) is not { } key) return null;
        var text = "";
        foreach (var (modifier, name) in Modifiers)
        {
            if ((modifiers & modifier) != 0) text += name + "+";
        }
        return text + key;
    }

    /// <summary>
    /// Reads a trigger this class wrote. False for anything else: another modifier (<c>NUM</c>), a modifier twice, a
    /// keysym outside the mapped set (letters are lower case).
    /// </summary>
    public static bool TryParse(string trigger, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        var parts = trigger.Split('+');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var modifier = Array.FindIndex(Modifiers, m => m.Name == parts[i]);
            if (modifier < 0 || (modifiers & Modifiers[modifier].Modifier) != 0) return false;
            modifiers |= Modifiers[modifier].Modifier;
        }
        return KeysByName.TryGetValue(parts[^1], out virtualKey);
    }

    private static string? KeyName(uint virtualKey) => virtualKey switch
    {
        >= 'A' and <= 'Z' => ((char)(virtualKey - 'A' + 'a')).ToString(), // keysyms of the unshifted letters
        >= '0' and <= '9' => ((char)virtualKey).ToString(),
        >= 0x60 and <= 0x69 => $"KP_{virtualKey - 0x60}", // VK_NUMPAD0…VK_NUMPAD9
        >= 0x70 and <= 0x87 => $"F{virtualKey - 0x6F}", // VK_F1…VK_F24
        _ => NamedKeys.GetValueOrDefault(virtualKey),
    };

    private static Dictionary<string, uint> BuildKeysByName()
    {
        var keys = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (uint virtualKey = 1; virtualKey <= 254; virtualKey++)
        {
            if (KeyName(virtualKey) is { } name) keys[name] = virtualKey;
        }
        return keys;
    }
}
