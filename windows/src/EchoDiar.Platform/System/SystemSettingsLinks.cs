using Windows.System;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// The Windows Settings pages the app links to (<c>ms-settings:</c> URIs). Each call starts
/// <see cref="Launcher.LaunchUriAsync(Uri)"/> and returns at once; the launch result is not awaited.
/// </summary>
public static class SystemSettingsLinks
{
    /// <summary>Privacy &amp; security › Microphone.</summary>
    public static void OpenMicrophonePrivacy() => Open("ms-settings:privacy-microphone");

    /// <summary>Privacy &amp; security › Calendar.</summary>
    public static void OpenCalendarPrivacy() => Open("ms-settings:privacy-calendar");

    /// <summary>System › Notifications.</summary>
    public static void OpenNotifications() => Open("ms-settings:notifications");

    /// <summary>Apps › Startup.</summary>
    public static void OpenStartupApps() => Open("ms-settings:startupapps");

    private static void Open(string uri) => _ = Launcher.LaunchUriAsync(new Uri(uri));
}
