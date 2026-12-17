using System.ComponentModel;
using System.Diagnostics;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.App.Views;
using EchoDiar.Core.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace EchoDiar.App;

/// <summary>
/// The "What's new" tour of the main window (macOS <c>WhatsNewTour</c>): one spotlight per stop
/// (<see cref="WhatsNewOverlay"/>, over both rows of <c>RootGrid</c>), over the page the stop prepares. It starts once
/// the window is shown and its chrome was put back (the 1.5 s backstop), with nothing in the way; Skip and Done mark it
/// seen and bring the window back to where it was; navigation the tour did not make, or a recording starting, ends it
/// unwritten, with no restore and no restart in this session.
/// </summary>
public sealed partial class MainWindow
{
    private enum WhatsNewTarget { SidebarTabs, SidebarFilter, SettingsRow, SettingsSearch }

    /// <summary>
    /// A stop: its target (<paramref name="Row"/>: a Settings row's localized title), its text, and the page with the
    /// target, its whole state so it works coming from any other stop. Prepare only navigates.
    /// </summary>
    private sealed record WhatsNewStop(
        WhatsNewTarget Target, string Title, string Message, Action<AppViewModel> Prepare, string? Row = null);

    /// <summary>A target is read every 50 ms until 3 reads in a row agree, for 2 s at most; then the stop is skipped.</summary>
    private static readonly TimeSpan WhatsNewReadInterval = TimeSpan.FromMilliseconds(50);
    private const int WhatsNewSettledReads = 3;
    private static readonly TimeSpan WhatsNewSettleLimit = TimeSpan.FromSeconds(2);

    /// <summary>A Settings row still out of view this many reads after it was brought into view is scrolled to directly.</summary>
    private const int WhatsNewScrollFallbackReads = 6;

    /// <summary>While pending, the start is tried again this often (a dialog, the setup, a recording or the library in the way).</summary>
    private static readonly TimeSpan WhatsNewRetryInterval = TimeSpan.FromMilliseconds(500);

    private DispatcherQueueTimer? _whatsNewRetryTimer;

    /// <summary>Null while no tour runs; collapsed until its first stop shows.</summary>
    private WhatsNewOverlay? _whatsNewOverlay;

    private IReadOnlyList<WhatsNewStop> _whatsNewStops = [];

    /// <summary>Where the window was when the tour started: Skip and Done bring it back.</summary>
    private WhatsNewPlace? _whatsNewStart;

    /// <summary>Where the tour itself went last: anywhere else, the user or the app left the stop.</summary>
    private WhatsNewPlace? _whatsNewCurrent;

    /// <summary>The stop on screen.</summary>
    private int _whatsNewIndex;

    /// <summary>Prepares the next stop and waits for its target; Back and Next do nothing meanwhile.</summary>
    private CancellationTokenSource? _whatsNewMove;

    /// <summary>What had the keyboard focus when the tour started: it gets it back at the end, if still in the window.</summary>
    private Control? _whatsNewPreviousFocus;

    /// <summary>How long after the window lost the focus it is checked for a minimize (see <see cref="OnWhatsNewActivated"/>).</summary>
    private static readonly TimeSpan WhatsNewMinimizeCheckDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>Checks once, after the window lost the focus, whether it was minimized.</summary>
    private DispatcherQueueTimer? _whatsNewMinimizeCheck;

    /// <summary>A stop is on screen: the window's keys are the tour's (macOS <c>isShown</c>).</summary>
    private bool WhatsNewShown => _whatsNewOverlay is { Visibility: Visibility.Visible };

    /// <summary>In the tour's order; read when it starts, in the app's language.</summary>
    private static IReadOnlyList<WhatsNewStop> WhatsNewStops() =>
    [
        new(WhatsNewTarget.SidebarTabs, Loc.T("Folders and smart folders"),
            Loc.T("Put your meetings in folders. A smart folder fills itself with the meetings that match its filter."),
            ShowWhatsNewSidebar),
        new(WhatsNewTarget.SidebarFilter, Loc.T("Filter your meetings"),
            Loc.T("Show only the meetings with certain tags, from an app, in a folder or with a summary. Save a filter as a smart folder to keep it."),
            ShowWhatsNewSidebar),
        new(WhatsNewTarget.SettingsRow, Loc.T("Organize with AI"),
            Loc.T("AI can name your meetings, tag them and put them in folders. Pick a model here, then turn on what it should do."),
            model => model.OpenSettings(SettingsSearch.Organize, OrganizeSettingsPage.AITab), Loc.T("Organize model")),
        new(WhatsNewTarget.SettingsRow, Loc.T("Default folder"),
            Loc.T("Pick a folder for new recordings and imported files. If AI puts your meetings in folders, it picks the folder instead."),
            model => model.OpenSettings(SettingsSearch.Organize, OrganizeSettingsPage.FoldersTab), Loc.T("Default folder")),
        // The box is beside every section: the one of the stop before.
        new(WhatsNewTarget.SettingsSearch, Loc.T("Search settings"),
            Loc.T("Type what you are looking for, then click a result to jump to that setting."),
            model => model.OpenSettings(SettingsSearch.Organize, OrganizeSettingsPage.FoldersTab)),
        new(WhatsNewTarget.SettingsRow, Loc.T("Guided setup"),
            Loc.T("The new setup helps you choose and download AI models and set your preferences. Run it again here at any time."),
            model => model.OpenSettings(SettingsSearch.General), Loc.T("Run setup again")),
    ];

    /// <summary>The library's sidebar on its Folders tab, which has the filter button too.</summary>
    private static void ShowWhatsNewSidebar(AppViewModel model)
    {
        model.ShowLibrary();
        model.SetSidebarHidden(false);
        model.SidebarTab = SidebarTab.Folders;
    }

    // Start

    /// <summary>
    /// After the backstop re-attach: starts a pending tour now, or as soon as nothing is in the way (tried again every
    /// 500 ms while it is pending, or while the settings that decide it are still loading).
    /// </summary>
    private void WatchWhatsNew()
    {
        if (_closing || WhatsNewOff || _whatsNewRetryTimer is not null || TryStartWhatsNew()) return;
        _whatsNewRetryTimer = DispatcherQueue.CreateTimer();
        _whatsNewRetryTimer.Interval = WhatsNewRetryInterval;
        _whatsNewRetryTimer.IsRepeating = true;
        _whatsNewRetryTimer.Tick += (timer, _) =>
        {
            if (_closing || WhatsNewOff || TryStartWhatsNew()) timer.Stop();
        };
        _whatsNewRetryTimer.Start();
    }

    /// <summary>Nothing to start in this session: decided not pending, or started already.</summary>
    private bool WhatsNewOff => _model.WhatsNewDecided && !_model.WhatsNewPending;

    /// <summary>
    /// The window is shown (not minimized, its chrome not waiting to be put back), the model allows it (library listed,
    /// no setup, recording or import), and no dialog, menu or flyout is open nor a shortcut being recorded.
    /// </summary>
    private bool CanStartWhatsNew()
    {
        var minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        return _model.AllowsWhatsNew && AppWindow.IsVisible && !minimized && !_reattachQueued && RootGrid.XamlRoot is not null
            && !_model.IsCapturingHotKey && !PopupOpen();
    }

    private bool TryStartWhatsNew()
    {
        if (_closing || !_model.WhatsNewPending || _whatsNewOverlay is not null || !CanStartWhatsNew()) return false;
        _model.WhatsNewPending = false;
        _whatsNewStops = WhatsNewStops();
        var overlay = new WhatsNewOverlay { Visibility = Visibility.Collapsed };
        // Over the header (title bar and toolbar) and the body.
        Grid.SetRowSpan(overlay, 2);
        overlay.BackRequested += WhatsNewBack;
        overlay.NextRequested += WhatsNewNext;
        overlay.SkipRequested += FinishWhatsNew;
        overlay.FocusLeft += OnWhatsNewFocusLeft;
        RootGrid.Children.Add(overlay);
        _whatsNewOverlay = overlay;
        _whatsNewStart = _whatsNewCurrent = _model.CurrentPlace;
        _whatsNewIndex = 0;
        _whatsNewPreviousFocus = FocusManager.GetFocusedElement(RootGrid.XamlRoot) as Control;
        _model.PropertyChanged += OnWhatsNewModelChanged;
        _model.WhatsNewInterrupted += EndWhatsNew;
        // "Run setup again" from anywhere but the covered page.
        _model.OnboardingRequested += EndWhatsNew;
        RootGrid.SizeChanged += OnWhatsNewRootSizeChanged;
        AppWindow.Changed += OnWhatsNewAppWindowChanged;
        VisibilityChanged += OnWhatsNewVisibilityChanged;
        Activated += OnWhatsNewActivated;
        StartupTrace.Write("what's new: started");
        GoToWhatsNewStop(Enumerable.Range(0, _whatsNewStops.Count).ToList(), () =>
        {
            AppLog.Warning("app", "What's new: no stop is on screen, not shown");
            EndWhatsNewAndRestore();
        });
        return true;
    }

    /// <summary>No stop is on screen: the tour ends unseen, and the window goes back to where it was unless something else moved it.</summary>
    private void EndWhatsNewAndRestore()
    {
        var left = HasLeftWhatsNewStop;
        var start = _whatsNewStart;
        EndWhatsNew();
        if (!left && start is not null) _model.RestorePlace(start);
    }

    // Buttons

    private void WhatsNewNext()
    {
        if (_whatsNewOverlay is null || _whatsNewMove is not null) return;
        // After the last stop, or when none of the later ones is on screen, the tour is done.
        var later = Enumerable.Range(_whatsNewIndex + 1, _whatsNewStops.Count - _whatsNewIndex - 1).ToList();
        GoToWhatsNewStop(later, FinishWhatsNew);
    }

    private void WhatsNewBack()
    {
        if (_whatsNewOverlay is null || _whatsNewMove is not null || _whatsNewIndex == 0) return;
        // Ends on the current stop, whose page the earlier ones replaced.
        var earlier = Enumerable.Range(0, _whatsNewIndex).Reverse().Append(_whatsNewIndex).ToList();
        GoToWhatsNewStop(earlier, EndWhatsNewAndRestore);
    }

    /// <summary>Skip and Done: the tour is seen, and the window goes back to where it was.</summary>
    private void FinishWhatsNew()
    {
        if (_whatsNewOverlay is not { } overlay) return;
        var left = HasLeftWhatsNewStop;
        var start = _whatsNewStart;
        // The focus goes back once the window is back where it was: its element may be on that page.
        var previousFocus = overlay.HasFocus ? _whatsNewPreviousFocus : null;
        _whatsNewPreviousFocus = null;
        EndWhatsNew();
        if (left || start is null) return;
        _model.MarkWhatsNewSeen();
        _model.RestorePlace(start);
        if (previousFocus is null) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closing && previousFocus is { XamlRoot: not null, IsLoaded: true } && ShownInRoot(previousFocus))
            {
                previousFocus.Focus(FocusState.Programmatic);
            }
        });
    }

    /// <summary>
    /// Interrupted (or done): takes the overlay away and leaves everything else as it is, unseen until the next launch.
    /// </summary>
    private void EndWhatsNew()
    {
        if (_whatsNewOverlay is not { } overlay) return;
        _whatsNewMove?.Cancel();
        _whatsNewMove = null;
        _model.PropertyChanged -= OnWhatsNewModelChanged;
        _model.WhatsNewInterrupted -= EndWhatsNew;
        _model.OnboardingRequested -= EndWhatsNew;
        RootGrid.SizeChanged -= OnWhatsNewRootSizeChanged;
        AppWindow.Changed -= OnWhatsNewAppWindowChanged;
        VisibilityChanged -= OnWhatsNewVisibilityChanged;
        Activated -= OnWhatsNewActivated;
        _whatsNewMinimizeCheck?.Stop();
        _whatsNewMinimizeCheck = null;
        overlay.BackRequested -= WhatsNewBack;
        overlay.NextRequested -= WhatsNewNext;
        overlay.SkipRequested -= FinishWhatsNew;
        overlay.FocusLeft -= OnWhatsNewFocusLeft;
        _whatsNewOverlay = null;
        _whatsNewStart = _whatsNewCurrent = null;
        var previousFocus = _whatsNewPreviousFocus;
        _whatsNewPreviousFocus = null;
        // A closed window fails every call: its tree goes with it.
        if (_closing) return;
        try
        {
            // Not when its page is gone, nor when the focus is elsewhere already (a dialog).
            if (overlay.HasFocus && previousFocus is { XamlRoot: not null, IsLoaded: true } && ShownInRoot(previousFocus))
            {
                previousFocus.Focus(FocusState.Programmatic);
            }
        }
        finally
        {
            // Whatever the focus does: an overlay left in the tree would block every click, its keys no longer taken.
            RootGrid.Children.Remove(overlay);
        }
        StartupTrace.Write("what's new: ended");
    }

    /// <summary>The window closes: no timer or tour touches it after this.</summary>
    private void StopWhatsNew()
    {
        _whatsNewRetryTimer?.Stop();
        EndWhatsNew();
    }

    // Watching

    private bool HasLeftWhatsNewStop => _whatsNewCurrent is { } current && !_model.CurrentPlace.Equals(current);

    /// <summary>A recording starting ends the tour (macOS <c>startRecording</c>); so does going anywhere it did not go.</summary>
    private void OnWhatsNewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.IsStarting) or nameof(AppViewModel.RecordingSnapshot):
                if (_model.IsStarting || _model.IsRecording) EndWhatsNew();
                break;
            case nameof(AppViewModel.Route) or nameof(AppViewModel.SidebarTab) or nameof(AppViewModel.SidebarHidden)
                or nameof(AppViewModel.SettingsSection) or nameof(AppViewModel.SettingsSubTab):
                // Raised inside the tour's own prepare too, before it notes where it went: checked once the change is done.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closing && _whatsNewOverlay is not null && HasLeftWhatsNewStop) EndWhatsNew();
                });
                break;
        }
    }

    private void OnWhatsNewRootSizeChanged(object sender, SizeChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, RelayoutWhatsNew);

    /// <summary>
    /// After a resize or a re-attach of the chrome: the cutout follows the shown stop's target (all dimmed while it is out
    /// of the window). Not while moving to another stop, which shows its own.
    /// </summary>
    private void RelayoutWhatsNew()
    {
        if (_closing || _whatsNewOverlay is not { Visibility: Visibility.Visible } overlay || _whatsNewMove is not null) return;
        var target = WhatsNewTargetElement(_whatsNewStops[_whatsNewIndex]);
        var frame = target is null ? null : WhatsNewFrame(target);
        overlay.Move(frame, target is null ? 0 : CornerRadiusOf(target), WhatsNewRoom, Toolbar.ActualHeight);
    }

    /// <summary>
    /// Minimized or hidden (also on a library stop, where the route stays): the tour ends unwritten (macOS
    /// <c>windowWillMiniaturize</c>, <c>windowWillClose</c>).
    /// </summary>
    private void OnWhatsNewAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Whatever the change flags say (the Linux shim's are not known to be set for a minimize).
        if (_closing) return;
        var minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (minimized || !AppWindow.IsVisible) EndWhatsNew();
    }

    private void OnWhatsNewVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (!_closing && !args.Visible) EndWhatsNew();
    }

    /// <summary>
    /// Linux: a minimize from the window manager (GNOME) raises neither <c>AppWindow.Changed</c> nor
    /// <c>VisibilityChanged</c> on Uno X11, only a deactivation. The window is checked once 250 ms later (the
    /// minimize has landed by then); minimized or hidden, the tour ends as <see cref="OnWhatsNewAppWindowChanged"/> ends it.
    /// </summary>
    private void OnWhatsNewActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_closing || args.WindowActivationState != WindowActivationState.Deactivated) return;
        _whatsNewMinimizeCheck?.Stop();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = WhatsNewMinimizeCheckDelay;
        timer.IsRepeating = false;
        timer.Tick += (t, _) =>
        {
            t.Stop();
            if (_whatsNewMinimizeCheck == t) _whatsNewMinimizeCheck = null;
            if (_closing || _whatsNewOverlay is null) return;
            var minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
            if (minimized || !AppWindow.IsVisible) EndWhatsNew();
        };
        _whatsNewMinimizeCheck = timer;
        timer.Start();
    }

    /// <summary>
    /// The focus left the callout (a page that came in took it): it goes back, once the move is done. Not to a dialog,
    /// menu or flyout, which keep it.
    /// </summary>
    private void OnWhatsNewFocusLeft() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (!_closing && WhatsNewShown && _whatsNewOverlay is { HasFocus: false } overlay && !PopupOpen()) overlay.FocusCallout();
    });

    // Keys

    /// <summary>
    /// While a stop shows, first in <see cref="OnRootPreviewKeyDown"/> (macOS <c>handleTourKey</c>): Left is Back, Right
    /// and Enter (the keypad's too) are Next, Esc is Skip, once per press; Tab and Shift+Tab go round the callout's
    /// buttons. Every other key stops here, so that none acts on the content under the tour, except those with Alt or the
    /// Windows key (Alt+F4, Alt+Tab, Win+arrows: the system's) and Space on a focused callout button (it presses it).
    /// True when the tour owns the key: the caller does nothing else with it. Nothing while a dialog, menu or flyout is
    /// open: the keys are its own.
    /// </summary>
    private bool HandleWhatsNewKey(KeyRoutedEventArgs e)
    {
        if (!WhatsNewShown || PopupOpen() || _whatsNewOverlay is not { } overlay) return false;
        var alt = e.KeyStatus.IsMenuKeyDown || ConversationListView.IsKeyDown(VirtualKey.Menu);
        var win = ConversationListView.IsKeyDown(VirtualKey.LeftWindows) || ConversationListView.IsKeyDown(VirtualKey.RightWindows);
        if (alt || win || e.Key is VirtualKey.Menu or VirtualKey.LeftWindows or VirtualKey.RightWindows) return true;
        var shift = ConversationListView.IsKeyDown(VirtualKey.Shift);
        if (e.Key == VirtualKey.Space && overlay.HasFocus) return true;
        e.Handled = true;
        if (e.Key == VirtualKey.Tab)
        {
            if (!ConversationListView.IsKeyDown(VirtualKey.Control)) overlay.CycleFocus(backward: shift);
            return true;
        }
        if (e.KeyStatus.WasKeyDown || shift || ConversationListView.IsKeyDown(VirtualKey.Control)) return true;
        switch (e.Key)
        {
            case VirtualKey.Left:
                WhatsNewBack();
                break;
            // Enter presses Skip or Back when Tab put the focus there.
            case VirtualKey.Enter when overlay.PressFocusedButton():
                break;
            case VirtualKey.Right or VirtualKey.Enter:
                WhatsNewNext();
                break;
            case VirtualKey.Escape:
                FinishWhatsNew();
                break;
        }
        return true;
    }

    // Moving

    /// <summary>
    /// Shows the first stop of <paramref name="candidates"/> whose target settles; <paramref name="otherwise"/> when
    /// there is none. The current stop stays on screen until then.
    /// </summary>
    private async void GoToWhatsNewStop(IReadOnlyList<int> candidates, Action otherwise)
    {
        var move = new CancellationTokenSource();
        _whatsNewMove = move;
        try
        {
            foreach (var candidate in candidates)
            {
                if (move.IsCancellationRequested) return;
                if (HasLeftWhatsNewStop)
                {
                    EndWhatsNew();
                    return;
                }
                var stop = _whatsNewStops[candidate];
                PrepareWhatsNewStop(stop);
                if (await SettledWhatsNewTarget(stop, move.Token) is not { } settled) continue;
                if (move.IsCancellationRequested) return;
                _whatsNewMove = null;
                _whatsNewIndex = candidate;
                _whatsNewOverlay?.Show(
                    settled.Frame, settled.Radius, candidate + 1, _whatsNewStops.Count, stop.Title, stop.Message, WhatsNewRoom, Toolbar.ActualHeight);
                // A page that came in (Settings, the list) may have taken the focus.
                _whatsNewOverlay?.FocusCallout();
                return;
            }
            if (move.IsCancellationRequested) return;
            _whatsNewMove = null;
            otherwise();
        }
        catch (Exception e)
        {
            // Never takes the window down: the tour ends unwritten.
            AppLog.Warning("app", $"What's new: {AppLog.Describe(e)}");
            EndWhatsNew();
        }
    }

    /// <summary>A query hides the sidebar's tabs and the Settings sections: both searches are cleared first.</summary>
    private void PrepareWhatsNewStop(WhatsNewStop stop)
    {
        CollapseSearch();
        _model.SearchTerm = "";
        _model.SettingsSearchTerm = "";
        stop.Prepare(_model);
        _whatsNewCurrent = _model.CurrentPlace;
    }

    /// <summary>
    /// The target's frame and corner radius once it stopped moving inside the window; null when it does not in time. A
    /// Settings row is brought into view once found (its page is made when Settings loads), and settles only once the
    /// search box beside it stopped moving too.
    /// </summary>
    private async Task<(Rect Frame, double Radius)?> SettledWhatsNewTarget(WhatsNewStop stop, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        Rect? last = null;
        Rect? lastSearch = null;
        var reads = 0;
        var revealedReads = -1;
        var scrolled = false;
        while (clock.Elapsed < WhatsNewSettleLimit)
        {
            if (token.IsCancellationRequested || _closing) return null;
            var target = WhatsNewTargetElement(stop);
            var frame = target is null ? null : WhatsNewFrame(target);
            Rect? search = null;
            if (stop.Target == WhatsNewTarget.SettingsRow && RouteHost.Content is SettingsPage settings)
            {
                search = WhatsNewFrame(settings.SearchField);
                // Once it is laid out: a tab switched in this tick has not arranged its rows yet.
                if (target is { ActualHeight: > 0 } && revealedReads < 0)
                {
                    settings.RevealTourRow(target, byScroller: false);
                    revealedReads = 0;
                }
                else if (target is not null && frame is null && !scrolled && ++revealedReads >= WhatsNewScrollFallbackReads)
                {
                    settings.RevealTourRow(target, byScroller: true);
                    scrolled = true;
                }
            }
            reads = frame == last && search == lastSearch ? reads + 1 : 1;
            last = frame;
            lastSearch = search;
            if (frame is { } settled && target is not null && reads >= WhatsNewSettledReads) return (settled, CornerRadiusOf(target));
            try
            {
                await Task.Delay(WhatsNewReadInterval, token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>The element the stop points at, when its page shows it.</summary>
    private FrameworkElement? WhatsNewTargetElement(WhatsNewStop stop) => stop.Target switch
    {
        // The tabs' track, around the SelectorBar.
        WhatsNewTarget.SidebarTabs => SidebarTabsBar.Parent as FrameworkElement ?? SidebarTabsBar,
        WhatsNewTarget.SidebarFilter => FilterButton,
        WhatsNewTarget.SettingsSearch => (RouteHost.Content as SettingsPage)?.SearchField,
        WhatsNewTarget.SettingsRow when stop.Row is { } row => (RouteHost.Content as SettingsPage)?.TourRow(row),
        _ => null,
    };

    /// <summary>The window's size, which the overlay covers.</summary>
    private Size WhatsNewRoom => new(RootGrid.ActualWidth, RootGrid.ActualHeight);

    /// <summary>
    /// Where <paramref name="element"/> is in <c>RootGrid</c> (the overlay's space); null unless it is shown, not empty,
    /// and all of it is inside the window and the scroll viewers around it.
    /// </summary>
    private Rect? WhatsNewFrame(FrameworkElement element)
    {
        if (element.XamlRoot is null || !ShownInRoot(element)) return null;
        var frame = BoundsInRoot(element);
        if (frame is not { Width: > 0, Height: > 0 } bounds || !Inside(bounds, new Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight)))
        {
            return null;
        }
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null && parent != RootGrid; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer scroller && (BoundsInRoot(scroller) is not { } viewport || !Inside(bounds, viewport))) return null;
        }
        return bounds;
    }

    private Rect? BoundsInRoot(FrameworkElement element)
    {
        try
        {
            return element.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        catch (ArgumentException)
        {
            // Left the window's tree meanwhile.
            return null;
        }
    }

    /// <summary>Under <c>RootGrid</c>, with no collapsed element on the way.</summary>
    private bool ShownInRoot(DependencyObject element)
    {
        for (DependencyObject? e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e == RootGrid) return true;
            if (e is UIElement { Visibility: Visibility.Collapsed }) return false;
        }
        return false;
    }

    /// <summary>Half a pixel of slack: layout rounding.</summary>
    private static bool Inside(Rect inner, Rect outer) =>
        inner.Left >= outer.Left - 0.5 && inner.Top >= outer.Top - 0.5
        && inner.Right <= outer.Right + 0.5 && inner.Bottom <= outer.Bottom + 0.5;

    /// <summary>The target's own corner radius, which the ring follows a few pixels out.</summary>
    private static double CornerRadiusOf(FrameworkElement element) => element switch
    {
        Control control => control.CornerRadius.TopLeft,
        Border border => border.CornerRadius.TopLeft,
        Grid grid => grid.CornerRadius.TopLeft,
        StackPanel panel => panel.CornerRadius.TopLeft,
        _ => 0,
    };
}
