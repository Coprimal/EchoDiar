using System.Text.RegularExpressions;

namespace EchoDiar.Linux.Core.Diagnostics;

/// <summary>
/// What the diagnostic report (<c>system-info.txt</c>, the launch header, the issue link) says of a Linux system, from the
/// text of its files and its environment; the app's SystemInfoCollector reads those. Null when the text doesn't say.
/// </summary>
public static partial class LinuxSystem
{
    /// <summary>The distro of <c>/etc/os-release</c>: <c>PRETTY_NAME</c>, else <c>NAME</c> (<c>Ubuntu 26.04 LTS</c>).</summary>
    public static string? Distro(string osRelease) => Value(osRelease, "PRETTY_NAME", '=') ?? Value(osRelease, "NAME", '=');

    /// <summary>
    /// The desktop and the session type: <c>ubuntu:GNOME, wayland</c>. Without <c>XDG_SESSION_TYPE</c> (a start outside
    /// the session) the display variables tell the type; <c>unknown</c> for what nothing tells.
    /// </summary>
    /// <param name="variable">Reads an environment variable.</param>
    public static string Session(Func<string, string?> variable)
    {
        string? Read(string name) => variable(name) is { Length: > 0 } value ? value : null;
        var type = Read("XDG_SESSION_TYPE")
            ?? (Read("WAYLAND_DISPLAY") is not null ? "wayland" : Read("DISPLAY") is not null ? "x11" : "unknown");
        return $"{Read("XDG_CURRENT_DESKTOP") ?? "unknown"}, {type}";
    }

    /// <summary>The processor of <c>/proc/cpuinfo</c>: its model name; on arm64, which gives none, its implementer and part
    /// numbers.</summary>
    public static string? Cpu(string cpuInfo) =>
        Value(cpuInfo, "model name", ':')
        ?? (Value(cpuInfo, "CPU implementer", ':') is { } implementer
            ? $"implementer {implementer}, part {Value(cpuInfo, "CPU part", ':') ?? "unknown"}"
            : null);

    /// <summary>The graphics card of a <c>/sys/class/drm/card*/device/uevent</c>: its driver, and its PCI id when it has
    /// one (<c>i915 8086:9A49</c>).</summary>
    public static string? Gpu(string uevent) =>
        Value(uevent, "DRIVER", '=') is { } driver
            ? Value(uevent, "PCI_ID", '=') is { } id ? $"{driver} {id}" : driver
            : null;

    /// <summary>A <c>/sys/class/drm</c> name is a card (<c>card0</c>), not one of its connectors (<c>card0-HDMI-A-1</c>).</summary>
    public static bool IsCard(string name) => CardName().IsMatch(name);

    /// <summary>The value of the first line <c>&lt;name&gt; &lt;separator&gt; &lt;value&gt;</c>, without quotes around it;
    /// null when there is none or it is empty.</summary>
    private static string? Value(string text, string name, char separator)
    {
        foreach (var line in text.Split('\n'))
        {
            var at = line.IndexOf(separator);
            if (at < 0 || line[..at].Trim() != name) continue;
            var value = line[(at + 1)..].Trim().Trim('"', '\'');
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    [GeneratedRegex(@"^card[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex CardName();
}
