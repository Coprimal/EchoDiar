using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.WinUI.Controls;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;
using UISettings = Windows.UI.ViewManagement.UISettings;
using VirtualKey = Windows.System.VirtualKey;

namespace EchoDiar.App.Views;

/// <summary>
/// The Settings route (macOS SettingsWindow.swift <c>SettingsView</c> and SettingsSearch.swift
/// <c>SettingsSearchResults</c>): the sidebar of sections with its search box, the selected one's page, and the
/// search's results. <see cref="AppViewModel.SettingsSection"/> is the selection, so
/// <see cref="AppViewModel.OpenSettings"/> deep-links. Picking a section clears the search.
/// </summary>
public sealed partial class SettingsPage : UserControl
{
    /// <summary>The settings are filtered once typing pauses this long (at once when cleared), as the library's box.</summary>
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(200);

    private readonly AppViewModel _model;
    private readonly DispatcherQueueTimer _searchTimer;

    /// <summary>Sections shown so far: kept while the page lives, like the macOS sections (their scans run once).</summary>
    private readonly Dictionary<string, FrameworkElement> _pages = [];

    private readonly Dictionary<string, NavigationViewItem> _items = [];

    /// <summary>The selection is being set from the model: not a pick.</summary>
    private bool _syncing;

    /// <summary>A pick or a result is being applied: the page updates once, after it.</summary>
    private bool _opening;

    /// <summary>The term the results were listed for.</summary>
    private string? _listedTerm;

    /// <summary>How long a row a search result opened stays highlighted, its pulses included (then it fades).</summary>
    private static readonly TimeSpan HighlightDuration = TimeSpan.FromMilliseconds(2500);

    /// <summary>One of the highlight's two pulses (macOS: down to 35 % and back, 0.175 s each way).</summary>
    private static readonly TimeSpan PulseDuration = TimeSpan.FromMilliseconds(350);

    private const int Pulses = 2;
    private const double PulseLow = 0.35;
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(400);

    /// <summary>The highlight's background: the accent at about 18 % alpha.</summary>
    private const byte TintAlpha = 46;

    private const double HighlightBorder = 2;
    private static readonly TimeSpan HighlightFrame = TimeSpan.FromMilliseconds(30);
    private static readonly UISettings UISettings = new();

    private DispatcherQueueTimer? _highlightTimer;
    private readonly Stopwatch _highlightClock = new();

    /// <summary>The highlight's tint and border, their opacity stepped by the timer (fresh brushes: the accent resource is shared).</summary>
    private SolidColorBrush? _highlightFill;
    private SolidColorBrush? _highlightStroke;

    /// <summary>The highlighted element and the local values its highlight replaced (<c>UnsetValue</c> = none).</summary>
    private FrameworkElement? _highlighted;
    private readonly List<(DependencyProperty Property, object Value)> _highlightSaved = [];

    /// <summary>The toolbar's dialog queue, handed to the sections that show their own dialog.</summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog { get; set; }

    public SettingsPage(AppViewModel model)
    {
        _model = model;
        InitializeComponent();
        foreach (var section in SettingsSearch.Sections)
        {
            var item = new NavigationViewItem
            {
                Content = Loc.T(section.Title),
                Icon = new FontIcon { FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"], Glyph = section.Glyph },
                Tag = section.Id,
            };
            _items[section.Id] = item;
            Nav.MenuItems.Add(item);
        }
        Nav.SelectionChanged += OnSelectionChanged;
        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = SearchDelay;
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            _model.SettingsSearchTerm = SearchBox.Text;
        };
        SearchBox.TextChanged += (_, _) => OnSearchTextChanged();
        // The inner text field handles Esc first.
        SearchBox.AddHandler(KeyDownEvent, new KeyEventHandler(OnSearchKeyDown), handledEventsToo: true);
        Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            Update();
            ShowRequestedRow();
            // macOS focuses the sidebar when Settings opens.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_model.IsClosing && Nav.SelectedItem is Control selected) selected.Focus(FocusState.Programmatic);
            });
        };
        Unloaded += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            // Typing not applied yet is dropped: a later tick would bring back a search the model has cleared since.
            _searchTimer.Stop();
            EndHighlight();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_opening) return;
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.SettingsSearchTerm):
            case nameof(AppViewModel.SettingsSection):
                Update();
                break;
            case nameof(AppViewModel.SettingsHighlightTitle):
                ShowRequestedRow();
                break;
        }
    }

    /// <summary>
    /// The row the setup's "More in Settings" asked for (<see cref="AppViewModel.SettingsHighlightTitle"/>, an English
    /// title): its section shows, not a search's results, the row is brought into view and highlighted, and the request
    /// is cleared. Settings may open with it, or hear it while open.
    /// </summary>
    private void ShowRequestedRow()
    {
        if (_model.IsClosing || _model.SettingsHighlightTitle is not { } title) return;
        if (_model.SettingsSearchTerm.Length > 0) Open(_model.SettingsSection, null);
        if (SectionHost.Content is FrameworkElement page) ShowRow(page, Loc.T(title));
        _model.SettingsHighlightTitle = null;
    }

    /// <summary>The search's sections and results while a term is searched, else every section and the selected one's page.</summary>
    private void Update()
    {
        SyncSearchBox();
        var term = _model.SettingsSearchTerm;
        var searching = term.Length > 0;
        var hits = searching ? SettingsSearch.SectionsWithHits(term).Select(s => s.Id).ToHashSet() : null;
        foreach (var (id, item) in _items)
        {
            item.Visibility = hits is null || hits.Contains(id) ? Visibility.Visible : Visibility.Collapsed;
        }
        _syncing = true;
        try
        {
            Nav.SelectedItem = searching ? null : _items.GetValueOrDefault(_model.SettingsSection);
        }
        finally
        {
            _syncing = false;
        }
        SectionHost.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        ResultsPanel.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        if (searching) ShowResults(term);
        else ShowSection(_model.SettingsSection);
    }

    private void ShowSection(string id)
    {
        _listedTerm = null;
        if (SettingsSearch.Section(id) is not { } section) return;
        if (!_pages.TryGetValue(id, out var page))
        {
            page = section.CreatePage(_model, ShowDialog);
            _pages[id] = page;
        }
        if (!ReferenceEquals(SectionHost.Content, page)) SectionHost.Content = page;
    }

    private void ShowResults(string term)
    {
        if (term == _listedTerm) return;
        _listedTerm = term;
        var items = SettingsSearch.Matching(term).ToList();
        ResultsList.Children.Clear();
        foreach (var item in items) ResultsList.Children.Add(ResultRow(item));
        ResultsScroller.ChangeView(null, 0, null, disableAnimation: true);
        ResultsScroller.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoResultsText.Visibility = items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        NoResultsText.Text = Loc.Format("No settings match \"%@\"", term);
    }

    /// <summary>A picked section shows, and the search is cleared (macOS: a sidebar pick while searching ends it).</summary>
    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncing || args.SelectedItem is not NavigationViewItem { Tag: string id }) return;
        Open(id, null);
    }

    /// <summary>
    /// A result's row, "Section › Tab › Row" with its section's icon. Made in code with its item: an ItemsRepeater does
    /// not set the DataContext of an x:Bind template's element, so a click could not tell which item it was.
    /// </summary>
    private SettingsCard ResultRow(SettingsSearchItem item)
    {
        var card = new SettingsCard
        {
            Header = item.Path,
            HeaderIcon = new FontIcon
            {
                FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                Glyph = SettingsSearch.Section(item.Section)?.Glyph ?? "",
            },
            IsClickEnabled = true,
        };
        card.Click += (_, _) => OpenResult(item);
        return card;
    }

    /// <summary>
    /// A result opens its section on its inner tab (and Local AI group, macOS <c>settingsLocalAIGroup</c>), clears the
    /// search and points at its row.
    /// </summary>
    private void OpenResult(SettingsSearchItem item)
    {
        StartupTrace.Write($"settings result opened {item.Section}/{item.Title}");
        if (item.LocalAIGroup is { } group) _model.SettingsLocalAIGroup = group;
        Open(item.Section, item.SubTab);
        if (SectionHost.Content is FrameworkElement page) ShowRow(page, item.Title);
    }

    /// <summary>
    /// Scrolls <paramref name="page"/> to the row titled <paramref name="title"/> (an element whose Tag is its entry's
    /// title, localized) and highlights it for a moment. A page made just now is laid out first.
    /// </summary>
    private void ShowRow(FrameworkElement page, string title)
    {
        if (page.IsLoaded)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => HighlightRow(page, title));
            return;
        }
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            page.Loaded -= OnLoaded;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => HighlightRow(page, title));
        }
        page.Loaded += OnLoaded;
    }

    /// <summary>
    /// The row comes to about 30 % from the top, and it (a TextBlock: its group, the nearest card or panel around it) gets
    /// an accent tint and a 2 px accent border with its own corner radius, past its edges without moving it: two pulses,
    /// held 2.5 s, then a 0.4 s fade (macOS SettingsHighlight.swift). Animations off: held 2.5 s, then removed.
    /// </summary>
    private void HighlightRow(FrameworkElement page, string title)
    {
        if (_model.IsClosing || FindRow(page, title) is not { } row) return;
        row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.3 });
        EndHighlight();
        if (HighlightTarget(row, page) is not { } target
            || !Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var accent)
            || accent is not SolidColorBrush { Color: var color }) return;
        _highlightStroke = new SolidColorBrush(color);
        _highlightFill = new SolidColorBrush(Color.FromArgb(TintAlpha, color.R, color.G, color.B));
        _highlighted = target;
        var (brush, thickness, radius, background) = HighlightProperties(target);
        var border = (Thickness)target.GetValue(thickness);
        // The margin gives back what the border adds, so the row and the page around it stay where they are.
        var margin = target.Margin;
        SetHighlighted(FrameworkElement.MarginProperty, new Thickness(
            margin.Left - (HighlightBorder - border.Left), margin.Top - (HighlightBorder - border.Top),
            margin.Right - (HighlightBorder - border.Right), margin.Bottom - (HighlightBorder - border.Bottom)));
        SetHighlighted(brush, _highlightStroke);
        SetHighlighted(thickness, new Thickness(HighlightBorder));
        SetHighlighted(background, _highlightFill);
        // A panel without corners takes the cards' radius; a control keeps its own.
        if (radius is not null && (CornerRadius)target.GetValue(radius) == default
            && Application.Current.Resources.TryGetValue("ControlCornerRadius", out var corners) && corners is CornerRadius cardRadius)
        {
            SetHighlighted(radius, cardRadius);
        }
        var animated = UISettings.AnimationsEnabled;
        _highlightTimer ??= CreateHighlightTimer();
        _highlightTimer.Interval = animated ? HighlightFrame : HighlightDuration;
        _highlightTimer.IsRepeating = animated;
        _highlightClock.Restart();
        _highlightTimer.Start();
    }

    /// <summary>The element that takes the highlight: a control, a Grid or a StackPanel, else the nearest one around it.</summary>
    private static FrameworkElement? HighlightTarget(FrameworkElement row, FrameworkElement page)
    {
        for (DependencyObject? element = row; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is Control or Grid or StackPanel) return (FrameworkElement)element;
            if (ReferenceEquals(element, page)) break;
        }
        return null;
    }

    /// <summary>The border brush, border thickness, corner radius (none on a control: it keeps its own) and background of <paramref name="target"/>.</summary>
    private static (DependencyProperty Brush, DependencyProperty Thickness, DependencyProperty? Radius, DependencyProperty Background)
        HighlightProperties(FrameworkElement target) => target switch
    {
        Grid => (Grid.BorderBrushProperty, Grid.BorderThicknessProperty, Grid.CornerRadiusProperty, Panel.BackgroundProperty),
        StackPanel => (StackPanel.BorderBrushProperty, StackPanel.BorderThicknessProperty, StackPanel.CornerRadiusProperty, Panel.BackgroundProperty),
        _ => (Control.BorderBrushProperty, Control.BorderThicknessProperty, null, Control.BackgroundProperty),
    };

    /// <summary>Sets <paramref name="property"/> on the highlighted element, keeping its local value for <see cref="EndHighlight"/>.</summary>
    private void SetHighlighted(DependencyProperty property, object value)
    {
        _highlightSaved.Add((property, _highlighted!.ReadLocalValue(property)));
        _highlighted.SetValue(property, value);
    }

    private DispatcherQueueTimer CreateHighlightTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Tick += (_, _) => StepHighlight();
        return timer;
    }

    /// <summary>The highlight's opacity at this moment: the pulses, held, the fade, then the end. Animations off: the end.</summary>
    private void StepHighlight()
    {
        // A tick queued before the highlight ended.
        if (_highlighted is null) return;
        var elapsed = _highlightClock.Elapsed;
        if (!_highlightTimer!.IsRepeating || elapsed >= HighlightDuration + FadeDuration)
        {
            EndHighlight();
            return;
        }
        double opacity;
        if (elapsed < PulseDuration * Pulses)
        {
            // 1 → PulseLow → 1 per pulse, eased.
            var phase = elapsed.TotalMilliseconds % PulseDuration.TotalMilliseconds / PulseDuration.TotalMilliseconds;
            opacity = 1 - (1 - PulseLow) * (1 - Math.Cos(2 * Math.PI * phase)) / 2;
        }
        else if (elapsed < HighlightDuration)
        {
            opacity = 1;
        }
        else
        {
            var left = 1 - (elapsed - HighlightDuration) / FadeDuration;
            opacity = left * left;
        }
        _highlightFill!.Opacity = _highlightStroke!.Opacity = opacity;
    }

    /// <summary>A running highlight ends: the timer stops and the element takes its own local values again.</summary>
    private void EndHighlight()
    {
        _highlightTimer?.Stop();
        if (_highlighted is { } element)
        {
            foreach (var (property, value) in _highlightSaved)
            {
                if (value == DependencyProperty.UnsetValue) element.ClearValue(property);
                else element.SetValue(property, value);
            }
        }
        _highlightSaved.Clear();
        _highlighted = null;
        _highlightFill = _highlightStroke = null;
    }

    /// <summary>
    /// The shown element under <paramref name="root"/> whose Tag is the source text of <paramref name="title"/>; hidden
    /// tabs and groups are skipped, so a title on two tabs (AI Settings' "AI answer language") finds the opened one.
    /// </summary>
    private static FrameworkElement? FindRow(DependencyObject root, string title)
    {
        if (root is UIElement { Visibility: Visibility.Collapsed }) return null;
        if (root is FrameworkElement { Tag: string tag } element && Loc.T(tag) == title) return element;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindRow(VisualTreeHelper.GetChild(root, i), title) is { } found) return found;
        }
        return null;
    }

    /// <summary>The search box, which the "What's new" tour points at.</summary>
    internal Control SearchField => SearchBox;

    /// <summary>
    /// The "What's new" tour's row: the shown element of the section's page whose Tag is the source text of
    /// <paramref name="title"/> (localized, as <see cref="FindRow"/>); null while the page is not loaded yet or the search
    /// lists results instead.
    /// </summary>
    internal FrameworkElement? TourRow(string title) =>
        !_model.IsClosing && SectionHost.Visibility == Visibility.Visible
        && SectionHost.Content is FrameworkElement { IsLoaded: true } page ? FindRow(page, title) : null;

    /// <summary>
    /// Brings the tour's <paramref name="row"/> to about 30 % from the top at once, without the highlight's pulse.
    /// <paramref name="byScroller"/>: through its scroll viewer's offset instead, when the first way left it out of view.
    /// </summary>
    internal void RevealTourRow(FrameworkElement row, bool byScroller)
    {
        if (!byScroller)
        {
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.3 });
            return;
        }
        for (var element = VisualTreeHelper.GetParent(row); element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is not ScrollViewer scroller) continue;
            var top = row.TransformToVisual(scroller).TransformPoint(default).Y + scroller.VerticalOffset;
            scroller.ChangeView(null, Math.Max(top - 0.3 * scroller.ViewportHeight, 0), null, disableAnimation: true);
            return;
        }
    }

    /// <summary>
    /// Clears the search and opens the section, then updates once: updating between the two would select the old
    /// section, or none, while the sidebar is applying the pick.
    /// </summary>
    private void Open(string section, string? subTab)
    {
        _opening = true;
        try
        {
            _model.SettingsSearchTerm = "";
            _model.OpenSettings(section, subTab);
        }
        finally
        {
            _opening = false;
        }
        Update();
    }

    // Search

    /// <summary>Ctrl+F (macOS <c>settingsSearchPresented</c>): the focus goes to the search box.</summary>
    public void FocusSearch() => SearchBox.Focus(FocusState.Programmatic);

    /// <summary>
    /// The model cleared the search (a picked section or result, another page of the window, the window hidden): the box
    /// follows, and typing not applied yet is dropped. The box's own clearing, or a blank term, leaves it as it is.
    /// </summary>
    private void SyncSearchBox()
    {
        if (_model.SettingsSearchTerm.Length > 0 || SearchBox.Text.Trim().Length == 0) return;
        _searchTimer.Stop();
        SearchBox.Text = "";
    }

    /// <summary>Filters once typing pauses; a cleared field shows the sections at once.</summary>
    private void OnSearchTextChanged()
    {
        _searchTimer.Stop();
        if (SearchBox.Text.Length == 0) _model.SettingsSearchTerm = "";
        else _searchTimer.Start();
    }

    /// <summary>Esc clears the search (macOS clears the query first).</summary>
    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || SearchBox.Text.Length == 0) return;
        e.Handled = true;
        SearchBox.Text = "";
    }
}
