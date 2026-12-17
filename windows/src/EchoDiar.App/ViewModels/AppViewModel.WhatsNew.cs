using EchoDiar.Core.Settings;

namespace EchoDiar.App.ViewModels;

/// <summary>
/// Where the main window is, as far as the "What's new" tour moves it (macOS <c>AppModel.Place</c>): the route, the page
/// Settings goes back to, the sidebar's tab and hidden state, the Settings section and every section's inner tab.
/// </summary>
internal sealed record WhatsNewPlace(
    Route Route,
    Route SettingsReturnRoute,
    SidebarTab SidebarTab,
    bool SidebarHidden,
    string SettingsSection,
    IReadOnlyDictionary<string, string> SettingsSubTabs)
{
    /// <summary>The inner tabs by content: a copy taken at another moment is the same place.</summary>
    public bool Equals(WhatsNewPlace? other) =>
        other is not null && Route == other.Route && SettingsReturnRoute == other.SettingsReturnRoute
        && SidebarTab == other.SidebarTab && SidebarHidden == other.SidebarHidden && SettingsSection == other.SettingsSection
        && SettingsSubTabs.Count == other.SettingsSubTabs.Count
        && SettingsSubTabs.All(t => other.SettingsSubTabs.TryGetValue(t.Key, out var tab) && tab == t.Value);

    public override int GetHashCode() => HashCode.Combine(Route, SettingsReturnRoute, SidebarTab, SidebarHidden, SettingsSection);
}

/// <summary>
/// The "What's new" tour's state in the model (macOS <c>WhatsNewTour.isPending</c>, <c>marksSeen</c>,
/// <c>AppModel.place</c>, <c>restore</c>, <c>allowsWhatsNew</c>); the main window runs the tour.
/// </summary>
public sealed partial class AppViewModel
{
    /// <summary>
    /// The tour waits for the main window to start it. Set at launch from the settings as loaded; a tour that started is
    /// over until the next launch.
    /// </summary>
    internal bool WhatsNewPending { get; set; }

    /// <summary>The settings were loaded and <see cref="WhatsNewPending"/> set from them (the window may be shown before).</summary>
    internal bool WhatsNewDecided { get; private set; }

    /// <summary>False for the DEBUG <c>--show-whats-new</c>, which leaves the settings alone.</summary>
    internal bool WhatsNewMarksSeen { get; private set; } = true;

    /// <summary>The setup window is open; set by the App.</summary>
    internal Func<bool> SetupWindowOpen { get; set; } = () => false;

    /// <summary>Postponed in this session: the settings, once loaded, no longer make it pending.</summary>
    private bool _whatsNewPostponed;

    /// <summary>
    /// A shown tour must end, unwritten and with nothing restored (the main window closed to the tray, a URL, a global
    /// shortcut): the main window ends it. Raised on the UI thread.
    /// </summary>
    internal event Action? WhatsNewInterrupted;

    /// <summary>The window went away (macOS <c>windowWillClose</c>): a shown tour ends; a pending one stays pending.</summary>
    private void InterruptWhatsNew() => WhatsNewInterrupted?.Invoke();

    /// <summary>
    /// The user asked for something else (macOS <c>postpone()</c>: an <c>echodiar://</c> URL, a global shortcut, Ctrl+F):
    /// no tour before the next launch, and a shown one ends unwritten.
    /// </summary>
    internal void PostponeWhatsNew()
    {
        _whatsNewPostponed = true;
        WhatsNewPending = false;
        WhatsNewInterrupted?.Invoke();
    }

    /// <summary>
    /// At launch, on the settings as loaded, before the setup can complete them: a setup finished in this session is a
    /// fresh install, not an update. The DEBUG harnesses never get here (they exit before the window is made).
    /// </summary>
    private void PrepareWhatsNew()
    {
        WhatsNewPending = !_whatsNewPostponed && WhatsNew.ShouldShow(Settings);
#if DEBUG
        if (Environment.GetCommandLineArgs().Contains("--show-whats-new"))
        {
            // Whatever the settings say.
            WhatsNewPending = !_whatsNewPostponed;
            WhatsNewMarksSeen = false;
        }
#endif
        WhatsNewDecided = true;
    }

    /// <summary>
    /// Nothing is under way that the tour would cover or that opens another page by itself once done (macOS
    /// <c>allowsWhatsNew</c>); the window checks its own state (shown, no dialog) on top.
    /// </summary>
    internal bool AllowsWhatsNew =>
        !_closing && _libraryLoaded && MainWindowOpen() && !SetupWindowOpen() && !IsRecording && !IsStarting
        && AudioImports.Count == 0 && PendingCloudRuns.Count == 0;

    internal WhatsNewPlace CurrentPlace =>
        new(Route, _settingsReturnRoute, SidebarTab, SidebarHidden, SettingsSection, new Dictionary<string, string>(_settingsSubTabs));

    /// <summary>
    /// Back to <paramref name="place"/> at once, or to the list when its conversation is gone (macOS <c>restore</c>).
    /// Settings has no slide out here: its section and tabs are put back right after the route.
    /// </summary>
    internal void RestorePlace(WhatsNewPlace place)
    {
        if (_closing) return;
        Route = place.Route.Kind == RouteKind.Settings ? Route.Settings : ReturnRoute(place.Route);
        _settingsReturnRoute = place.SettingsReturnRoute;
        SidebarTab = place.SidebarTab;
        SidebarHidden = place.SidebarHidden;
        _settingsSubTabs.Clear();
        foreach (var (section, subTab) in place.SettingsSubTabs) _settingsSubTabs[section] = subTab;
        if (SettingsSection == place.SettingsSection) OnPropertyChanged(nameof(SettingsSubTab));
        else SettingsSection = place.SettingsSection;
    }

    /// <summary>Skip and Done: the tour is seen, saved like every settings change (not by the DEBUG flag).</summary>
    internal void MarkWhatsNewSeen()
    {
        if (WhatsNewMarksSeen) ApplySettings(Settings with { WhatsNewSeen = WhatsNew.Revision });
    }
}
