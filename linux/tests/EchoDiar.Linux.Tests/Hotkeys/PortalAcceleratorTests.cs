using EchoDiar.Linux.Core.Hotkeys;

namespace EchoDiar.Linux.Tests.Hotkeys;

// Guards the mapping between the shared Windows shortcut settings (a virtual key + a MOD_* mask in settings.json) and
// the GlobalShortcuts portal's preferred_trigger (XDG shortcuts spec: CTRL, ALT, SHIFT, LOGO, then an xkb keysym name),
// which xdg-desktop-portal-gnome turns into a GTK accelerator. A key with no layout-independent keysym is refused, so
// the app reports it instead of binding another key.
public sealed class PortalAcceleratorTests
{
    private const uint Alt = 0x1, Control = 0x2, Shift = 0x4, Win = 0x8;

    [Theory]
    [InlineData(Control | Alt, 0x52u, "CTRL+ALT+r")] // the default record shortcut
    [InlineData(Control | Shift, 0x35u, "CTRL+SHIFT+5")]
    [InlineData(Alt | Win, 0x78u, "ALT+LOGO+F9")]
    [InlineData(Control | Alt | Shift | Win, 0x22u, "CTRL+ALT+SHIFT+LOGO+Page_Down")]
    [InlineData(Control | Alt, 0x20u, "CTRL+ALT+space")]
    [InlineData(Control | Alt, 0x67u, "CTRL+ALT+KP_7")]
    public void RoundTripsThroughThePortalTrigger(uint modifiers, uint virtualKey, string trigger)
    {
        Assert.Equal(trigger, PortalAccelerator.ToTrigger(modifiers, virtualKey));
        Assert.True(PortalAccelerator.TryParse(trigger, out var parsedModifiers, out var parsedKey));
        Assert.Equal((modifiers, virtualKey), (parsedModifiers, parsedKey));
    }

    [Fact]
    public void ALayoutDependentKeyIsUnsupported() =>
        Assert.Null(PortalAccelerator.ToTrigger(Control | Alt, 0xBA)); // VK_OEM_1: ";" on a US layout, another key elsewhere
}
