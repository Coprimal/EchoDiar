using System.Diagnostics;
using EchoDiar.Core;
using EchoDiar.Core.Settings;
using Color = Windows.UI.Color;

// Linux twins of windows/src/EchoDiar.Platform/System (ILaunchAtLogin.cs is linked). Same public API; until each owner
// task lands, queries report "unavailable" (false, empty, null), user actions whose contract allows a failure fail
// with a "not available on Linux yet" message, and the rest are no-ops. Nothing here throws on the startup path.
// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

// LINUX-STUB: 4.1
/// <summary>Keeps no keys: reads find none, saves fail (the Providers page shows the message).</summary>
public sealed class CredentialStore : ISecretStore
{
    public const string TargetPrefix = "dinh.thi.EchoDiar.provider.";
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE (5*512), the Windows limit the App checks keys against.</summary>
    public const int MaxKeyBytes = 5 * 512;

    /// <summary>CRED_MAX_GENERIC_TARGET_NAME_LENGTH.</summary>
    private const int MaxTargetNameLength = 32767;

    /// <summary>The credential's target name; throws <see cref="ArgumentException"/> for an unsafe id.</summary>
    public static string TargetName(string providerId)
    {
        ArgumentNullException.ThrowIfNull(providerId);
        if (providerId.Length == 0 || TargetPrefix.Length + providerId.Length > MaxTargetNameLength)
            throw new ArgumentException("The provider id is empty or too long.", nameof(providerId));
        foreach (var c in providerId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                throw new ArgumentException("The provider id may only contain A-Z, a-z, 0-9, '.', '_' and '-'.", nameof(providerId));
        }
        return TargetPrefix + providerId;
    }

    public string? ApiKey(string providerId)
    {
        TargetName(providerId);
        return null;
    }

    public void SetApiKey(string providerId, string key)
    {
        TargetName(providerId);
        throw new PlatformNotSupportedException("API keys cannot be stored on Linux yet.");
    }

    public void DeleteApiKey(string providerId) => TargetName(providerId);
}

// LINUX-STUB: 4.1
/// <summary>Off, and cannot be turned on yet (every call may throw: Settings shows the message).</summary>
public sealed class LaunchAtLogin : ILaunchAtLogin
{
    public const string TaskId = "EchoDiarStartup";

    public Task<LaunchAtLoginState> GetStateAsync() => Task.FromResult(LaunchAtLoginState.Disabled);

    public Task<LaunchAtLoginState> RequestEnableAsync() =>
        Task.FromException<LaunchAtLoginState>(new PlatformNotSupportedException("Launch at login is not available on Linux yet."));

    public Task DisableAsync() => Task.CompletedTask;
}

// LINUX-STUB: 4.1
public sealed class ShellFiles : IFileTrash
{
    /// <summary>Fails, so the library keeps the file and its state: nothing is deleted without a trash.</summary>
    public void MoveToTrash(string path) => throw new IOException("Moving files to the trash is not available on Linux yet.");

    public static void Reveal(string path)
    {
    }
}

// LINUX-STUB: 4.2
public sealed class PowerState : IDisposable
{
    public PowerState()
    {
    }

    public bool IsEnergySaverOn => false;

    public event Action? Changed { add { } remove { } }

    public void Dispose()
    {
    }
}

// LINUX-STUB: 4.2
public sealed class SystemEvents : IDisposable
{
    public SystemEvents(Action<string>? log = null)
    {
    }

    public event Action<bool>? ScreenLocked { add { } remove { } }

    public event Action? SystemSleep { add { } remove { } }

    public event Action? SystemResumed { add { } remove { } }

    public void Dispose()
    {
    }

    /// <summary>Never reports an exit: completes only when <paramref name="cancellationToken"/> is cancelled
    /// (<see cref="OperationCanceledException"/>), as for a process that keeps running.</summary>
    public static Task WatchProcessExitAsync(int pid, DateTimeOffset startedBefore, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);
}

// LINUX-STUB: 4.2
public static class ProcessInfo
{
    /// <summary>False: no other EchoDiar process can be recording on Linux before capture exists (5.2), so launch
    /// recovery may take over every interrupted session.</summary>
    public static bool IsAlive(int pid, DateTimeOffset sessionStartedAt) => false;
}

// LINUX-STUB: 4.2
/// <summary>Assigns nothing: child processes are not killed with the app yet.</summary>
public sealed class ChildProcessJob : IDisposable
{
    private static readonly Lazy<ChildProcessJob> s_shared = new(() => new ChildProcessJob());

    private ChildProcessJob()
    {
    }

    public static ChildProcessJob Shared => s_shared.Value;

    public void Assign(Process process)
    {
    }

    public void Dispose()
    {
    }
}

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
