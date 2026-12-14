using System.Text;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// An XDG autostart entry, <c>$XDG_CONFIG_HOME/autostart/dinh.thi.EchoDiar.desktop</c> (<c>~/.config</c> when unset):
/// on while the file exists. Its <c>Exec</c> starts <c>$APPIMAGE</c> for an AppImage, else <c>/usr/bin/echodiar</c>
/// when the .deb is installed, else the running binary, with <see cref="AtLoginArgument"/> so the app starts in the tray
/// only (Windows <c>ExtendedActivationKind.StartupTask</c>). No one asks the user; every call may throw an
/// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>, and Settings shows the message.
/// </summary>
public sealed class LaunchAtLogin : ILaunchAtLogin
{
    /// <summary>The Windows manifest's <c>uap5:StartupTask TaskId</c> (kept for the shared API).</summary>
    public const string TaskId = "EchoDiarStartup";

    /// <summary>The app id (spikes/decisions.md 1.4), the autostart file's name.</summary>
    private const string AppId = "dinh.thi.EchoDiar";

    private const string DebBinary = "/usr/bin/echodiar";

    /// <summary>The argument the autostart entry starts the app with (the AppInstance shim reads it).</summary>
    public const string AtLoginArgument = "--at-login";

    public Task<LaunchAtLoginState> GetStateAsync() => Task.Run(() =>
        File.Exists(EntryPath()) ? LaunchAtLoginState.Enabled : LaunchAtLoginState.Disabled);

    public Task<LaunchAtLoginState> RequestEnableAsync() => Task.Run(() =>
    {
        var path = EntryPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Entry(Executable()), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
        return LaunchAtLoginState.Enabled;
    });

    public Task DisableAsync() => Task.Run(() => File.Delete(EntryPath())); // No file is not an error.

    /// <summary>
    /// At startup: when launch at login is on but the entry is not the one <see cref="RequestEnableAsync"/> would write
    /// now (the AppImage moved, or an entry from before <see cref="AtLoginArgument"/>), writes it again. Blocking file
    /// work; may throw as the other calls.
    /// </summary>
    public static void RewriteIfStale()
    {
        var path = EntryPath();
        if (!File.Exists(path)) return;
        var entry = Entry(Executable());
        if (File.ReadAllText(path) == entry) return;
        var temp = path + ".tmp";
        File.WriteAllText(temp, entry, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The autostart file; <c>$XDG_CONFIG_HOME</c> counts only when it is an absolute path (XDG Base Directory).</summary>
    private static string EntryPath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) || !Path.IsPathRooted(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart", AppId + ".desktop");
    }

    private static string Executable()
    {
        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        if (!string.IsNullOrEmpty(appImage)) return appImage;
        if (File.Exists(DebBinary)) return DebBinary;
        return Environment.ProcessPath ?? throw new IOException("The path of the EchoDiar binary is unknown.");
    }

    private static string Entry(string executable) => $"""
        [Desktop Entry]
        Type=Application
        Name=EchoDiar
        Exec={QuoteExec(executable)} {AtLoginArgument}
        Icon={AppId}
        Terminal=false
        X-GNOME-Autostart-enabled=true

        """;

    /// <summary>
    /// One <c>Exec</c> argument per the Desktop Entry spec: in double quotes, with <c>"</c>, <c>`</c>, <c>$</c> and
    /// <c>\</c> backslash-escaped; then the string-value escape (every <c>\</c> doubled, applied before the quoting rule
    /// when read) and <c>%</c> as <c>%%</c> (not a field code). Control characters cannot be written: they throw.
    /// </summary>
    public static string QuoteExec(string argument)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in argument)
        {
            if (char.IsControl(c)) throw new IOException("The path of the EchoDiar binary has a control character.");
            switch (c)
            {
                case '"' or '`' or '$':
                    quoted.Append(@"\\").Append(c); // \" quoted, then the backslash escaped
                    break;
                case '\\':
                    quoted.Append(@"\\\\"); // \\ quoted, then both backslashes escaped
                    break;
                case '%':
                    quoted.Append("%%");
                    break;
                default:
                    quoted.Append(c);
                    break;
            }
        }
        return quoted.Append('"').ToString();
    }
}
