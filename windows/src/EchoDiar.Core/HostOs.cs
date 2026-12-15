namespace EchoDiar.Core;

/// <summary>
/// The OS whose process names and rules a table follows (<see cref="MeetingApps.For"/>). Tests pass one explicitly, so
/// they pass on every OS; the app uses <see cref="HostOsInfo.Current"/>.
/// </summary>
public enum HostOs
{
    Windows,
    Linux,
}

/// <summary>The OS this process runs on.</summary>
public static class HostOsInfo
{
    /// <summary>Linux on Linux, else Windows (the Mac test runs keep the Windows rules).</summary>
    public static HostOs Current { get; } = OperatingSystem.IsLinux() ? HostOs.Linux : HostOs.Windows;
}
