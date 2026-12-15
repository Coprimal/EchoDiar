using EchoDiar.Linux.Core.Hotkeys;

namespace EchoDiar.Linux.Tests.Hotkeys;

// Guards how Linux writes a key in the app's texts (Settings › Shortcuts, tooltips, the shortcut errors): the names
// Windows gives on a US layout, so the in-app list never shows "Key 188" for Ctrl+, (QA 18.2).
public sealed class HotKeyNamesTests
{
    [Theory]
    [InlineData(0xBCu, ",")] // VK_OEM_COMMA: Ctrl+, opens Settings
    [InlineData(0xDBu, "[")] // VK_OEM_4
    public void NamesKeysAsWindowsDoesOnAUsLayout(uint virtualKey, string name) =>
        Assert.Equal(name, HotKeyNames.KeyName(virtualKey));

    [Fact]
    public void AnUnknownKeyKeepsItsCode() => Assert.Equal("Key 255", HotKeyNames.KeyName(0xFF));
}
