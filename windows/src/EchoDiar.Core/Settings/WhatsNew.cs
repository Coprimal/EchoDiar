namespace EchoDiar.Core.Settings;

/// <summary>The "What's new" tour of the main window, shown once to people who updated (macOS <c>WhatsNew</c>).</summary>
public static class WhatsNew
{
    /// <summary>
    /// The current set of stops. Raise it by 1 in a release that has new stops, and only then: it is independent of the
    /// app version, so a patch release never replays the tour.
    /// </summary>
    public const int Revision = 1;

    /// <summary>
    /// <paramref name="settings"/> as loaded at launch: a setup finished later in the same session is a fresh install,
    /// not an update.
    /// </summary>
    public static bool ShouldShow(AppSettings settings) =>
        settings.OnboardingCompleted && settings.WhatsNewSeen < Revision;
}
