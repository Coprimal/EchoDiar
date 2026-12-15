namespace EchoDiar.Linux.Core.Hotkeys;

/// <summary>
/// The key part of how the Linux <c>GlobalHotKeys.Describe</c> writes a shortcut: the names Windows' GetKeyNameText
/// gives on a US layout ("R", "F9", "Space", "Num 7", ","). The punctuation (<c>VK_OEM_*</c>) keys are named too: the
/// app's own shortcuts use them (Ctrl+, opens Settings), even though <see cref="PortalAccelerator"/> can't bind them
/// globally. Any other key is "Key &lt;virtual key&gt;".
/// </summary>
public static class HotKeyNames
{
    private static readonly Dictionary<uint, string> Names = new()
    {
        [0x08] = "Backspace",
        [0x09] = "Tab",
        [0x0D] = "Enter",
        [0x13] = "Pause",
        [0x1B] = "Esc",
        [0x20] = "Space",
        [0x21] = "Page Up",
        [0x22] = "Page Down",
        [0x23] = "End",
        [0x24] = "Home",
        [0x25] = "Left",
        [0x26] = "Up",
        [0x27] = "Right",
        [0x28] = "Down",
        [0x2C] = "Prnt Scrn",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
        [0x6A] = "Num *",
        [0x6B] = "Num +",
        [0x6D] = "Num -",
        [0x6E] = "Num Del",
        [0x6F] = "Num /",
        [0x91] = "Scroll Lock",
        [0xBA] = ";", // VK_OEM_1
        [0xBB] = "=", // VK_OEM_PLUS
        [0xBC] = ",", // VK_OEM_COMMA
        [0xBD] = "-", // VK_OEM_MINUS
        [0xBE] = ".", // VK_OEM_PERIOD
        [0xBF] = "/", // VK_OEM_2
        [0xC0] = "`", // VK_OEM_3
        [0xDB] = "[", // VK_OEM_4
        [0xDC] = "\\", // VK_OEM_5
        [0xDD] = "]", // VK_OEM_6
        [0xDE] = "'", // VK_OEM_7
        [0xE2] = "\\", // VK_OEM_102
    };

    /// <summary>The name of <paramref name="virtualKey"/>, without modifiers.</summary>
    public static string KeyName(uint virtualKey) => virtualKey switch
    {
        >= 'A' and <= 'Z' or >= '0' and <= '9' => ((char)virtualKey).ToString(),
        >= 0x60 and <= 0x69 => $"Num {virtualKey - 0x60}", // VK_NUMPAD0…VK_NUMPAD9
        >= 0x70 and <= 0x87 => $"F{virtualKey - 0x6F}", // VK_F1…VK_F24
        _ => Names.GetValueOrDefault(virtualKey, $"Key {virtualKey}"),
    };
}
