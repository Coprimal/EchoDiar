using EchoDiar.App.ViewModels;
using EchoDiar.Core;
using EchoDiar.Core.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;

namespace EchoDiar.App.Views;

/// <summary>
/// What a <see cref="LibraryFilterFlyout"/> edits (macOS <c>LibraryFilterPopover.Mode</c>): the session filter
/// (<see cref="Library"/>), or a copy of a smart folder's filter (<see cref="EditSmartFolder"/>).
/// </summary>
internal readonly record struct LibraryFilterMode(Guid? SmartFolderId)
{
    /// <summary><see cref="AppViewModel.LibraryFilter"/>, changed as it goes.</summary>
    public static LibraryFilterMode Library => default;

    /// <summary>A copy of that smart folder's filter, saved only by Save Changes.</summary>
    public static LibraryFilterMode EditSmartFolder(Guid id) => new(id);
}

/// <summary>
/// The library's filter flyout (macOS <c>LibraryFilterPopover</c>): tags (any of), source apps (any of), the folder and
/// "Only with a summary", every set condition required. <see cref="LibraryFilterMode.Library"/> edits the session filter
/// live, with Clear and Save as Smart Folder… (the filter, not the search text). <see
/// cref="LibraryFilterMode.EditSmartFolder"/> edits a copy of that smart folder's filter, with Clear, Cancel and Save
/// Changes. Its content is built from the in-memory library and <see cref="AppViewModel.Organize"/> each time it opens.
/// </summary>
internal sealed class LibraryFilterFlyout
{
    /// <summary>Tags, source apps and folder paths by name (macOS <c>localizedStandardCompare</c>).</summary>
    private static readonly StringComparer NameOrder = StringComparer.CurrentCultureIgnoreCase;

    private readonly AppViewModel _model;
    private readonly LibraryFilterMode _mode;
    private readonly Flyout _flyout;

    /// <summary>The flyout's content, set once; <see cref="Build"/> replaces its children.</summary>
    private readonly StackPanel _content = new() { MinWidth = 280, Spacing = 14 };

    /// <summary>The copy <see cref="LibraryFilterMode.EditSmartFolder"/> edits.</summary>
    private LibraryFilter _draft = new();

    /// <summary>Set while the content is built: the controls' own events then change nothing.</summary>
    private bool _building;

    /// <summary>Save as Smart Folder…'s name dialog is open (or opening).</summary>
    private bool _prompting;

    /// <summary>The element it was last opened under: its window's root shows the name dialog.</summary>
    private FrameworkElement? _anchor;

    private Button? _clearButton;
    private Button? _saveAsButton;

    internal LibraryFilterFlyout(AppViewModel model, LibraryFilterMode mode)
    {
        _model = model;
        _mode = mode;
        _flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, Content = _content };
        _flyout.Opening += (_, _) => OnOpening();
    }

    /// <summary>
    /// The window's dialog queue (<see cref="TitleBarToolbar.ShowDialogAsync"/>), for Save as Smart Folder…'s name; that
    /// button does nothing without it. Not used by <see cref="LibraryFilterMode.EditSmartFolder"/>.
    /// </summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog { get; set; }

    /// <summary>
    /// Opens it under <paramref name="anchor"/>. A smart folder that no longer exists opens nothing.
    /// </summary>
    internal void ShowAt(FrameworkElement anchor)
    {
        if (_mode.SmartFolderId is { } id && SmartFolder(id) is null) return;
        _anchor = anchor;
        _flyout.ShowAt(anchor);
    }

    /// <summary>Closes it (its button left the header, or the list was swapped for the chat).</summary>
    internal void Hide()
    {
        if (_flyout.IsOpen) _flyout.Hide();
    }

    private bool EditsLibrary => _mode.SmartFolderId is null;

    /// <summary>What the controls change: a copy of the session filter, or the smart folder's copy.</summary>
    private LibraryFilter Edited => EditsLibrary ? _model.LibraryFilter : _draft;

    /// <summary>Changes the edited filter: the session one is assigned back at once (the list follows live).</summary>
    private void Change(Action<LibraryFilter> edit)
    {
        if (_building) return;
        var filter = Edited;
        edit(filter);
        if (EditsLibrary) _model.LibraryFilter = filter;
        else _draft = filter;
        UpdateButtons();
    }

    private SmartFolder? SmartFolder(Guid id) => _model.Organize.Folders.SmartFolders.FirstOrDefault(s => s.Id == id);

    /// <summary>A copy with lists of its own: the organize snapshot's filter is never changed in place.</summary>
    private static LibraryFilter Copy(LibraryFilter filter) =>
        filter with { TagIDs = [.. filter.TagIDs], SourceApps = [.. filter.SourceApps] };

    /// <summary>Edit mode starts from the smart folder's saved filter at each opening.</summary>
    private void OnOpening()
    {
        if (_mode.SmartFolderId is { } id) _draft = SmartFolder(id) is { } smart ? Copy(smart.Filter) : new LibraryFilter();
        Build();
    }

    /// <summary>The content, from the current library, tags and folders, showing <see cref="Edited"/>.</summary>
    private void Build()
    {
        _building = true;
        try
        {
            var filter = Edited;
            var content = _content;
            content.Children.Clear();

            var tags = _model.Organize.Tags.Tags.OrderBy(t => t.Name, NameOrder).ToList();
            if (tags.Count > 0)
            {
                var rows = new StackPanel();
                foreach (var tag in tags)
                {
                    var tagId = tag.Id;
                    var box = new CheckBox { Content = TagColors.Badge(tag), IsChecked = filter.TagIDs.Contains(tagId) };
                    AutomationProperties.SetName(box, tag.Name);
                    box.Click += (_, _) => Change(f =>
                    {
                        f.TagIDs.RemoveAll(t => t == tagId);
                        if (box.IsChecked == true) f.TagIDs.Add(tagId);
                    });
                    rows.Children.Add(box);
                }
                content.Children.Add(Section(Loc.T("Tags"), Scrolling(rows)));
            }

            var apps = SourceApps(filter);
            if (apps.Count > 0)
            {
                var rows = new StackPanel();
                foreach (var app in apps)
                {
                    var name = app;
                    var box = new CheckBox
                    {
                        Content = name,
                        IsChecked = filter.SourceApps.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)),
                    };
                    box.Click += (_, _) => Change(f =>
                    {
                        f.SourceApps.RemoveAll(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
                        if (box.IsChecked == true) f.SourceApps.Add(name);
                    });
                    rows.Children.Add(box);
                }
                content.Children.Add(Section(Loc.T("Source apps"), Scrolling(rows)));
            }

            content.Children.Add(Section(Loc.T("Folder"), FolderPicker(filter)));

            var summary = new CheckBox { Content = Loc.T("Only with a summary"), IsChecked = filter.HasSummary == true };
            // Off is no condition, not "without a summary".
            summary.Click += (_, _) => Change(f => f.HasSummary = summary.IsChecked == true ? true : null);
            content.Children.Add(summary);

            content.Children.Add((UIElement)XamlReader.Load(
                "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Height='1'"
                + " Background='{ThemeResource DividerStrokeColorDefaultBrush}' />"));
            content.Children.Add(Buttons());
            UpdateButtons();
        }
        finally
        {
            _building = false;
        }
    }

    /// <summary>Any / No Folder / every folder's path ("Work / Clients"), by path; a folder that is gone selects none.</summary>
    private ComboBox FolderPicker(LibraryFilter filter)
    {
        var folders = _model.Organize.Folders;
        var paths = folders.Folders
            .Select(f => (f.Id, Path: folders.Path(f.Id)))
            .Where(f => f.Path is not null)
            .OrderBy(f => f.Path, NameOrder)
            .ToList();
        List<FolderCondition?> conditions = [null, FolderCondition.Unfiled, .. paths.Select(p => FolderCondition.Folder(p.Id))];
        var picker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(picker, Loc.T("Folder"));
        picker.Items.Add(Loc.T("Any"));
        picker.Items.Add(Loc.T("No Folder"));
        foreach (var (_, path) in paths) picker.Items.Add(path!);
        picker.SelectedIndex = conditions.IndexOf(filter.Folder);
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            var condition = conditions[picker.SelectedIndex];
            Change(f => f.Folder = condition);
        };
        return picker;
    }

    /// <summary>
    /// The library's source apps, ignoring case, with the filter's own first (an app whose meetings are gone can still
    /// be unticked), by name.
    /// </summary>
    private List<string> SourceApps(LibraryFilter filter)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var apps = new List<string>();
        foreach (var app in filter.SourceApps.Concat(_model.Conversations.Select(c => c.SourceAppName).OfType<string>()))
        {
            if (app.Length > 0 && seen.Add(app)) apps.Add(app);
        }
        return [.. apps.OrderBy(a => a, NameOrder)];
    }

    /// <summary>Clear, then Save as Smart Folder… (the session filter) or Cancel and Save Changes (a smart folder).</summary>
    private Grid Buttons()
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _clearButton = new Button { Content = Loc.T("Clear") };
        _clearButton.Click += (_, _) => Clear();
        row.Children.Add(_clearButton);

        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(trailing, 1);
        row.Children.Add(trailing);
        if (_mode.SmartFolderId is { } id)
        {
            _saveAsButton = null;
            var cancel = new Button { Content = Loc.T("Cancel") };
            cancel.Click += (_, _) => _flyout.Hide();
            var save = new Button
            {
                Content = Loc.T("Save Changes"),
                Style = Application.Current.Resources["AccentButtonStyle"] as Style,
            };
            save.Click += (_, _) =>
            {
                _ = _model.UpdateSmartFolderAsync(id, Copy(_draft));
                _flyout.Hide();
            };
            trailing.Children.Add(cancel);
            trailing.Children.Add(save);
        }
        else
        {
            _saveAsButton = new Button { Content = Loc.T("Save as Smart Folder…") };
            _saveAsButton.Click += (_, _) => _ = SaveAsSmartFolderAsync();
            trailing.Children.Add(_saveAsButton);
        }
        return row;
    }

    /// <summary>Clear off with nothing to clear; Save as Smart Folder… off while the filter is empty.</summary>
    private void UpdateButtons()
    {
        var empty = Edited.IsEmpty;
        if (_clearButton is not null) _clearButton.IsEnabled = !empty;
        if (_saveAsButton is not null) _saveAsButton.IsEnabled = !empty;
    }

    /// <summary>No condition at all; every control shows it at once.</summary>
    private void Clear()
    {
        if (EditsLibrary) _model.LibraryFilter = new LibraryFilter();
        else _draft = new LibraryFilter();
        Build();
    }

    /// <summary>
    /// Asks for the smart folder's name, then saves the session filter as it was when asked (macOS: the filter, not the
    /// search text). The flyout closes first: the window shows one dialog at a time, and a light-dismiss flyout must not
    /// sit over it. A save that fails keeps the dialog open with the name, as on macOS.
    /// </summary>
    private async Task SaveAsSmartFolderAsync()
    {
        if (_prompting || ShowDialog is not { } show || _anchor?.XamlRoot is not { } root) return;
        var filter = _model.LibraryFilter;
        if (filter.IsEmpty) return;
        _prompting = true;
        _flyout.Hide();
        try
        {
            await TextPromptDialog.ShowAsync(show, root, Loc.T("Save as Smart Folder…").TrimEnd('…', '.', ' '),
                name: "",
                nameIsValid: n => LibraryFolders.NormalizedName(n) is not null,
                // No text of its own for a failed save (the error is logged): an empty error keeps the dialog open.
                save: async (name, _) => await _model.SaveSmartFolderAsync(name, filter) is null ? "" : null);
        }
        finally
        {
            _prompting = false;
        }
    }

    private static StackPanel Section(string title, UIElement body)
    {
        var caption = (TextBlock)XamlReader.Load(
            "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'"
            + " Foreground='{ThemeResource TextFillColorSecondaryBrush}' />");
        caption.Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style;
        caption.Text = title;
        return new StackPanel { Spacing = 6, Children = { caption, body } };
    }

    /// <summary>A long list scrolls; a short one is as tall as its rows.</summary>
    private static ScrollViewer Scrolling(UIElement rows) => new()
    {
        Content = rows,
        MaxHeight = 150,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
}
