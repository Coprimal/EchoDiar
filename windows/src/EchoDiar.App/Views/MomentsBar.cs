using System.ComponentModel;
using System.Globalization;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Model;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using VirtualKey = Windows.System.VirtualKey;

namespace EchoDiar.App.Views;

/// <summary>
/// The marked moments of the conversation in a folder (<c>bookmarks.json</c>) as a row of "mm:ss label" buttons, by
/// time, each id once (macOS MomentsBar.swift), on the conversation page and the recording page: a click raises
/// <see cref="MomentSelected"/>; the context menu renames or deletes the moment, shown at once, then written by the
/// model's notes writer. A mouse wheel scrolls the row sideways. Read off the UI thread at each <see cref="Show"/> with
/// another folder, each time the bar is loaded and after each mark, rename or delete
/// (<see cref="AppViewModel.MomentsRevision"/>), which it follows only while loaded with a folder. Collapsed while there
/// is none (or no folder), so a margin the host gives it goes too. Its brushes are ThemeResources read from XAML, so
/// they follow Light and Dark.
/// </summary>
public sealed partial class MomentsBar : UserControl
{
    /// <summary>A moment's time is kept within 0 to this many seconds, so formatting or seeking it never fails.</summary>
    private const double MaxMomentTime = 10_000_000;

    /// <summary>A moment's label longer than this is cut on its chip (in full in its tooltip).</summary>
    private const int MaxMomentLabelLength = 40;

    private readonly ScrollViewer _scroller;

    /// <summary>The bar's icon, then the chips.</summary>
    private readonly StackPanel _panel;

    /// <summary>The label field of a moment: Enter saves (blank removes the label), Esc or a click elsewhere cancels.</summary>
    private readonly Flyout _renameFlyout;
    private readonly TextBlock _renameTitle;
    private readonly TextBox _renameBox;

    /// <summary>What <see cref="Show"/> last gave; the model whose changes the bar follows now, if any.</summary>
    private AppViewModel? _model;
    private string? _folder;
    private AppViewModel? _listening;

    /// <summary>
    /// The moments shown, by time, each id once; bumped at every read and at every <see cref="Show"/> with another
    /// folder, so an older read is dropped.
    /// </summary>
    private List<Bookmark> _moments = [];
    private int _generation;

    /// <summary>The moment whose label field is open.</summary>
    private Guid? _renamingMoment;

    public MomentsBar()
    {
        // Bottom padding: the overlay scroll bar shows under the buttons, not over them.
        _scroller = (ScrollViewer)XamlReader.Load(
            "<ScrollViewer xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " HorizontalScrollBarVisibility='Auto' HorizontalScrollMode='Auto'"
            + " VerticalScrollBarVisibility='Disabled' VerticalScrollMode='Disabled'>"
            + "<StackPanel Orientation='Horizontal' Spacing='6' Padding='14,0,14,10'>"
            + "<FontIcon VerticalAlignment='Center' FontFamily='{ThemeResource SymbolThemeFontFamily}' FontSize='14'"
            + " Foreground='{ThemeResource TextFillColorSecondaryBrush}' Glyph='&#xE7C1;' />"
            + "</StackPanel></ScrollViewer>");
        _panel = (StackPanel)_scroller.Content;
        AutomationProperties.SetName(_panel.Children[0], Loc.T("Moments"));
        _scroller.PointerWheelChanged += OnWheel;
        Content = _scroller;
        Visibility = Visibility.Collapsed;

        _renameTitle = (TextBlock)XamlReader.Load(
            "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " Foreground='{ThemeResource TextFillColorSecondaryBrush}' />");
        _renameTitle.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        _renameBox = new TextBox { PlaceholderText = Loc.T("Label") };
        _renameBox.KeyDown += OnRenameKeyDown;
        var form = new StackPanel { Width = 220, Spacing = 8 };
        form.Children.Add(_renameTitle);
        form.Children.Add(_renameBox);
        _renameFlyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, Content = form };
        _renameFlyout.Opened += (_, _) =>
        {
            _renameBox.Focus(FocusState.Programmatic);
            _renameBox.SelectAll();
        };
        _renameFlyout.Closed += (_, _) => _renamingMoment = null;

        // Marks, renames and deletes made while it was away.
        Loaded += (_, _) =>
        {
            Listen(_folder is not null);
            if (_folder is not null) _ = LoadAsync();
        };
        // Not when it is already back in the tree: moved to another host, its Unloaded can come after its Loaded.
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Listen(false);
        };
    }

    /// <summary>The tooltip of a chip without a label (what a click does there); set before the first <see cref="Show"/>.</summary>
    public string Help { get; set; } = "";

    /// <summary>A chip was clicked.</summary>
    public event Action<Bookmark>? MomentSelected;

    /// <summary>
    /// Shows the moments in <paramref name="folder"/>'s <c>bookmarks.json</c>, read through <paramref name="model"/>;
    /// none without a folder, which also stops following the model. The same model and folder again change nothing.
    /// </summary>
    public void Show(AppViewModel model, string? folder)
    {
        if (ReferenceEquals(model, _model) && string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) return;
        _model = model;
        _folder = folder;
        Listen(folder is not null && IsLoaded);
        if (folder is not null)
        {
            _ = LoadAsync();
            return;
        }
        // A read still running is dropped; another conversation never shows these moments.
        _generation++;
        _renameFlyout.Hide();
        SetMoments([]);
    }

    /// <summary>Follows <see cref="AppViewModel.MomentsRevision"/> of the shown model when <paramref name="on"/>, else nothing.</summary>
    private void Listen(bool on)
    {
        var model = on ? _model : null;
        if (ReferenceEquals(model, _listening)) return;
        if (_listening is not null) _listening.PropertyChanged -= OnModelChanged;
        _listening = model;
        if (model is not null) model.PropertyChanged += OnModelChanged;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.MomentsRevision)) _ = LoadAsync();
    }

    /// <summary>
    /// Reads the moments of the folder through the notes writer (<see cref="AppViewModel.LoadMomentsAsync"/>, off the UI
    /// thread) and shows them, unless a newer read started or the window closed meanwhile.
    /// </summary>
    private async Task LoadAsync()
    {
        var generation = ++_generation;
        if (_model is not { IsClosing: false } model || _folder is not { } folder) return;
        var loaded = await model.LoadMomentsAsync(folder);
        if (generation != _generation || _model is not { IsClosing: false }) return;
        SetMoments(UniqueMoments(loaded));
    }

    /// <summary>
    /// By time, each id once (the first kept): a hand-edited file may repeat one. A time that is not finite is dropped and
    /// the others kept within 0 to <see cref="MaxMomentTime"/> seconds, so formatting or seeking never fails (macOS
    /// <c>uniqueMoments</c>). A stable sort: moments at the same time keep the file's order.
    /// </summary>
    private static List<Bookmark> UniqueMoments(IEnumerable<Bookmark> moments)
    {
        var seen = new HashSet<Guid>();
        return moments
            .Where(moment => double.IsFinite(moment.Time) && seen.Add(moment.Id))
            .Select(moment => moment with { Time = Math.Clamp(moment.Time, 0, MaxMomentTime) })
            .OrderBy(moment => moment.Time)
            .ToList();
    }

    /// <summary>The chips of <paramref name="moments"/> after the bar's icon, made again only when they change; the bar collapses without any.</summary>
    private void SetMoments(List<Bookmark> moments)
    {
        if (moments.SequenceEqual(_moments)) return;
        _moments = moments;
        var children = _panel.Children;
        // The first child is the bar's icon.
        while (children.Count > 1) children.RemoveAt(children.Count - 1);
        foreach (var moment in moments) children.Add(MomentChip(moment));
        Visibility = moments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_renamingMoment is { } id && moments.TrueForAll(moment => moment.Id != id)) _renameFlyout.Hide();
    }

    /// <summary>
    /// A moment's button, "mm:ss label": a click raises <see cref="MomentSelected"/>; its tooltip is the label, else
    /// <see cref="Help"/>; its context menu renames or deletes it (macOS <c>momentChip</c>).
    /// </summary>
    private Button MomentChip(Bookmark moment)
    {
        var time = TranscriptViewModel.Timestamp(moment.Time);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var timeText = new TextBlock { Text = time, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(timeText, FontNumeralAlignment.Tabular);
        content.Children.Add(timeText);
        if (moment.Label is { } label)
        {
            content.Children.Add(new TextBlock
            {
                Text = ChipLabel(label), MaxLines = 1, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var chip = new Button { Content = content };
        AutomationProperties.SetName(chip, moment.Label is { } name ? $"{time} {name}" : time);
        ToolTipService.SetToolTip(chip, moment.Label ?? Help);
        chip.Click += (_, _) => MomentSelected?.Invoke(moment);
        var rename = new MenuFlyoutItem { Text = Loc.T("Rename") };
        // On a later turn: a flyout opened while the menu closes would be dismissed with it.
#if HAS_UNO
        // Linux: below, once the menu exists.
#else
        rename.Click += (_, _) => DispatcherQueue.TryEnqueue(() => OpenRename(moment, chip));
#endif
        var delete = new MenuFlyoutItem { Text = Loc.T("Delete") };
        delete.Click += (_, _) => DeleteMoment(moment.Id);
        var menu = new MenuFlyout();
#if HAS_UNO
        // Linux: Uno raises Click before it closes the menu, then queues the menu's Closed followed by a Hide of the
        // flyout open by then, which would be the rename one: opened from Closed, on the turn after it (QA 18.2).
        rename.Click += (_, _) =>
        {
            void OpenAfterClosed(object? sender, object e)
            {
                menu.Closed -= OpenAfterClosed;
                DispatcherQueue.TryEnqueue(() => OpenRename(moment, chip));
            }
            menu.Closed += OpenAfterClosed;
        };
#endif
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        chip.ContextFlyout = menu;
        return chip;
    }

    /// <summary>A long label cut on the chip, in full in its tooltip; never inside a character made of several UTF-16 units.</summary>
    private static string ChipLabel(string label)
    {
        var info = new StringInfo(label);
        return info.LengthInTextElements > MaxMomentLabelLength
            ? info.SubstringByTextElements(0, MaxMomentLabelLength - 1) + "…"
            : label;
    }

    /// <summary>
    /// A mouse wheel scrolls the moments sideways: a horizontal ScrollViewer ignores the vertical wheel, so chips past the
    /// edge could not be reached with a mouse (as the AI panel's prompt chips). A horizontal wheel or tilt keeps the
    /// ScrollViewer's own handling.
    /// </summary>
    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_scroller);
        if (point.Properties.IsHorizontalMouseWheel || _scroller.ScrollableWidth <= 0) return;
        var offset = _scroller.HorizontalOffset - point.Properties.MouseWheelDelta;
        _scroller.ChangeView(Math.Clamp(offset, 0, _scroller.ScrollableWidth), null, null);
        e.Handled = true;
    }

    /// <summary>The moment's label field ("Label for the moment at 01:23"), starting with its label; not once the chip or the moment is gone.</summary>
    private void OpenRename(Bookmark moment, Button target)
    {
        if (_model is not { IsClosing: false } || target.Parent is null || _moments.TrueForAll(m => m.Id != moment.Id)) return;
        _renamingMoment = moment.Id;
        var title = Loc.Format("Label for the moment at %@", TranscriptViewModel.Timestamp(moment.Time));
        _renameTitle.Text = title;
        _renameBox.Text = moment.Label ?? "";
        AutomationProperties.SetName(_renameBox, title);
        _renameFlyout.ShowAt(target);
    }

    /// <summary>Enter saves (a blank label removes it); Esc closes the flyout, which cancels.</summary>
    private void OnRenameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _renamingMoment is not { } id) return;
        e.Handled = true;
        var label = _renameBox.Text;
        _renameFlyout.Hide();
        RenameMoment(id, label);
    }

    /// <summary>Shown at once, then written by the model's notes writer (macOS <c>renameMoment</c>); nothing when the label is the same.</summary>
    private void RenameMoment(Guid id, string label)
    {
        var trimmed = label.Trim();
        var newLabel = trimmed.Length == 0 ? null : trimmed;
        var index = _moments.FindIndex(moment => moment.Id == id);
        if (index < 0 || _moments[index].Label == newLabel
            || _model is not { IsClosing: false } model || _folder is not { } folder) return;
        var moments = _moments.ToList();
        moments[index] = moments[index] with { Label = newLabel };
        SetMoments(moments);
        model.RenameMoment(id, trimmed, folder);
    }

    /// <summary>Gone at once, then removed by the model's notes writer (macOS <c>deleteMoment</c>).</summary>
    private void DeleteMoment(Guid id)
    {
        if (_model is not { IsClosing: false } model || _folder is not { } folder
            || _moments.TrueForAll(moment => moment.Id != id)) return;
        SetMoments(_moments.Where(moment => moment.Id != id).ToList());
        model.DeleteMoment(id, folder);
    }
}
