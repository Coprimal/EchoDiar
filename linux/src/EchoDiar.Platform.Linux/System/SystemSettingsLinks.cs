using System.Diagnostics;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// The GNOME Settings panels that stand in for the Windows Settings pages the app links to, opened with
/// <c>gnome-control-center &lt;panel&gt;</c> (panel names of GNOME Settings 50). Each call returns at once: the program
/// starts on the thread pool, from <c>PATH</c>, with an argument list and no shell; when it is missing or fails to start,
/// that is only logged.
/// </summary>
public static class SystemSettingsLinks
{
    private const string Program = "gnome-control-center";

    /// <summary>
    /// Sound (the input device and its volume). GNOME Settings has no microphone permission page since GNOME 47, and the
    /// Apps panel's Microphone switch covers sandboxed apps only.
    /// </summary>
    public static void OpenMicrophonePrivacy() => Open("sound");

    /// <summary>
    /// Online Accounts, where calendars are added. GNOME Settings has no calendar permission page: the app reads the
    /// calendars of evolution-data-server.
    /// </summary>
    public static void OpenCalendarPrivacy() => Open("online-accounts");

    /// <summary>Notifications.</summary>
    public static void OpenNotifications() => Open("notifications");

    /// <summary>
    /// Apps. GNOME Settings has no startup apps page (launch at login is an XDG autostart entry), so this is the closest.
    /// </summary>
    public static void OpenStartupApps() => Open("applications");

    private static void Open(string panel) => _ = Task.Run(() =>
    {
        try
        {
            // No redirected output and no wait: the process is the Settings window (or hands the panel to the running one).
            var info = new ProcessStartInfo(Program) { UseShellExecute = false };
            info.ArgumentList.Add(panel);
            using var process = Process.Start(info);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: could not open the {panel} panel of GNOME Settings: {e.Message}");
        }
    });
}
