using EchoDiar.Core.Settings;
using Color = Windows.UI.Color;

// Linux twins of windows/src/EchoDiar.Platform/System (ILaunchAtLogin.cs is linked; ChildProcessJob, CredentialStore,
// LaunchAtLogin, PowerState, ProcessInfo, ShellFiles and SystemEvents are real, in their own files). Same public API;
// until each owner task lands, queries report "unavailable" (false, empty, null), user actions whose contract allows a
// failure fail with a "not available on Linux yet" message, and the rest are no-ops. Nothing here throws on the startup path.
// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

// LINUX-STUB: 8.3
/// <summary>Registers nothing: every shortcut reports <c>ERROR_NOT_SUPPORTED</c>, which the App shows as an error.</summary>
public sealed class GlobalHotKeys : IDisposable
{
    public const int ErrorAlreadyRegistered = 1409;

    private const int ErrorNotSupported = 50;

    public GlobalHotKeys(Action<string>? log = null)
    {
    }

    public event Action<int>? Pressed { add { } remove { } }

    public int Register(int id, WindowsHotKey key) => ErrorNotSupported;

    public void Unregister(int id)
    {
    }

    public void Dispose()
    {
    }

    /// <summary>"Ctrl+Alt+R" (modifiers in the order Ctrl, Alt, Shift, Win); keys other than letters, digits and
    /// function keys as "Key &lt;virtual key&gt;" (no keyboard layout names yet).</summary>
    public static string Describe(WindowsHotKey key)
    {
        var text = "";
        if ((key.Modifiers & WindowsHotKey.ModControl) != 0) text += "Ctrl+";
        if ((key.Modifiers & WindowsHotKey.ModAlt) != 0) text += "Alt+";
        if ((key.Modifiers & WindowsHotKey.ModShift) != 0) text += "Shift+";
        if ((key.Modifiers & WindowsHotKey.ModWin) != 0) text += "Win+";
        return text + (key.VirtualKey switch
        {
            >= 'A' and <= 'Z' or >= '0' and <= '9' => ((char)key.VirtualKey).ToString(),
            >= 0x70 and <= 0x87 => $"F{key.VirtualKey - 0x6F}", // VK_F1…VK_F24
            _ => $"Key {key.VirtualKey}",
        });
    }
}

public sealed record NotifyIconMenuItem(
    string? Text, Action? Click = null, bool Enabled = true, bool Checked = false, IReadOnlyList<NotifyIconMenuItem>? Submenu = null)
{
    public static NotifyIconMenuItem Separator { get; } = new((string?)null);
}

public enum NotifyIconGlyph
{
    Logo,
    Record,
    Pause,
    Processing,
}

// LINUX-STUB: 8.4
/// <summary>Shows no tray icon: no click, menu or session-end event comes.</summary>
public sealed class NotifyIcon : IDisposable
{
    public NotifyIcon(string iconPath, string tooltip, Action<string>? log = null)
    {
    }

    public event Action? Clicked { add { } remove { } }

    public event Action? SessionEnding { add { } remove { } }

    public Func<IReadOnlyList<NotifyIconMenuItem>>? MenuItems { get; set; }

    public void SetTooltip(string tooltip)
    {
    }

    public void SetGlyph(NotifyIconGlyph glyph, Color fill = default)
    {
    }

    public void Dispose()
    {
    }
}
