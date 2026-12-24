using System.ComponentModel;
using CommunityToolkit.WinUI.Controls;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Model;
using EchoDiar.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;

namespace EchoDiar.App.Views;

/// <summary>
/// A folder in Settings › Organize's tree (content mode, the page's item template): its row, made in code, and its
/// subfolders. Expanded unless the user collapsed it.
/// </summary>
public sealed class OrganizeFolderNode
{
    private readonly Func<FrameworkElement> _row;

    internal OrganizeFolderNode(Guid id, string name, Func<FrameworkElement> row, List<OrganizeFolderNode> children, bool isExpanded)
    {
        Id = id;
        Name = name;
        _row = row;
        Children = children;
        IsExpanded = isExpanded;
    }

    public Guid Id { get; }
    public string Name { get; }

    /// <summary>
    /// A new row on each read: a container that binds the node again (a re-expanded subtree, a recycled container) gets
    /// its own, never one still in another container.
    /// </summary>
    public FrameworkElement Row => _row();
    public List<OrganizeFolderNode> Children { get; }
    public bool IsExpanded { get; }
}

/// <summary>
/// Settings › Organize (macOS OrganizeSettingsView.swift), the AI, Tags and Folders inner tabs; the title bar picks the
/// tab (<see cref="AppViewModel.SubTabOf"/>). AI picks the Organize model (<see cref="AISettingsPage.ModelPicker"/> for
/// <see cref="AIPurpose.Organize"/>, "None" first) and what it does after a transcription. Tags and Folders follow
/// <see cref="AppViewModel.Organize"/>; every change goes through the view model's organize actions (off the UI thread),
/// and every name, description and confirmation through <see cref="TextPromptDialog"/> in the toolbar's dialog
/// queue (<see cref="ShowDialog"/>). Rows are made again only when what they show changes.
/// </summary>
public sealed partial class OrganizeSettingsPage : UserControl
{
    // macOS ids (SettingsTab.organize.subTabs).
    public const string AITab = "ai";
    public const string TagsTab = "tags";
    public const string FoldersTab = "folders";

    /// <summary>macOS <c>SettingsTab.organize.subTabs</c>.</summary>
    public static IReadOnlyList<SettingsSubTab> SubTabs { get; } =
    [
        new(AITab, "AI"),
        new(TagsTab, "Tags"),
        new(FoldersTab, "Folders"),
    ];

    /// <summary>The words for every row of Organize (macOS <c>organizeWords</c>). Before SearchEntries, which reads it.</summary>
    private static readonly string[] OrganizeWords = ["tag", "label", "folder", "AI", "rename", "title", "auto"];

    /// <summary>The searchable rows (macOS SettingsSearch.swift, Organize), each the Tag of its element.</summary>
    public static IReadOnlyList<SettingsEntry> SearchEntries { get; } =
    [
        new("Organize model", [.. OrganizeWords, "LLM", "model", "provider"], AITab),
        new("Name meetings after transcription", OrganizeWords, AITab),
        new("Add the date to the title", [.. OrganizeWords, "date"], AITab),
        new("Tag meetings after transcription", OrganizeWords, AITab),
        new("Put meetings in a folder after transcription", OrganizeWords, AITab),
        new("Tags", [.. OrganizeWords, "color", "description"], TagsTab),
        new("Let AI create new tags", [.. OrganizeWords, "new", "existing"], TagsTab),
        new("Folders", [.. OrganizeWords, "subfolder", "description"], FoldersTab),
        new("Default folder", [.. OrganizeWords, "default", "new", "recording", "import"], FoldersTab),
        new("Smart folders", [.. OrganizeWords, "filter", "saved filter"], FoldersTab),
    ];

    /// <summary>Tags, folders, move targets and smart folders by name (macOS <c>localizedStandardCompare</c>).</summary>
    private static readonly StringComparer NameOrder = StringComparer.CurrentCultureIgnoreCase;

    private readonly AppViewModel _model;
    private readonly ProvidersViewModel _providers;
    private readonly AISettingsPage.ModelPicker _modelPicker;

    /// <summary>The controls are being set from the settings: their change events are not the user's.</summary>
    private bool _syncing;

    /// <summary>A name, description or delete dialog is up.</summary>
    private bool _editing;

    /// <summary>Folders whose subfolders are hidden.</summary>
    private readonly HashSet<Guid> _collapsed = [];

    /// <summary>What the tag rows show (id, name, description, color, count), rebuilt only when it changes.</summary>
    private List<(Guid Id, string Name, string Description, string Color, int Count)> _tagRows = [];

    /// <summary>What the folder tree shows (id, name, description, parent), rebuilt only when it changes.</summary>
    private List<(Guid Id, string Name, string Description, Guid? Parent)> _folderRows = [];

    /// <summary>The default folder picker's choices (null = "None", then folder ids) and their texts, rebuilt only when these change.</summary>
    private List<(Guid? Id, string Text)> _defaultFolderItems = [];

    /// <summary>The smart folders the rows show, rebuilt only when these change.</summary>
    private List<(Guid Id, string Name)> _smartRows = [];

    /// <summary>Shows the name, description and delete dialogs in the toolbar's dialog queue; false when another dialog is open.</summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog { get; set; }

    public OrganizeSettingsPage(AppViewModel model)
    {
        _model = model;
        _providers = model.ProvidersModel;
        InitializeComponent();
        TagsDescription.Text = Loc.T("A meeting has up to 5 tags. The AI reads each tag's description to choose them.");
        _modelPicker = new AISettingsPage.ModelPicker(ModelCombo, _providers, AIPurpose.Organize, () => _syncing,
            () => _model.ApplySettings(_model.Settings with { OrganizeAIProviderID = null, OrganizeAIModel = null }));
        ProvidersButton.Click += (_, _) => _model.OpenSettings(SettingsSearch.Providers);

        NamesToggle.Toggled += (_, _) => Set(NamesToggle, s => s.OrganizeNamesMeetings, (s, on) => s with { OrganizeNamesMeetings = on });
        TitleDateToggle.Toggled += (_, _) => Set(TitleDateToggle, s => s.OrganizeTitleDate, (s, on) => s with { OrganizeTitleDate = on });
        TagsToggle.Toggled += (_, _) => Set(TagsToggle, s => s.OrganizeTagsMeetings, (s, on) => s with { OrganizeTagsMeetings = on });
        CreatesTagsToggle.Toggled += (_, _) => Set(CreatesTagsToggle, s => s.OrganizeCreatesTags, (s, on) => s with { OrganizeCreatesTags = on });
        FilesToggle.Toggled += (_, _) => Set(FilesToggle, s => s.OrganizeFilesMeetings, (s, on) => s with { OrganizeFilesMeetings = on });
        DefaultFolderCombo.SelectionChanged += (_, _) =>
        {
            var index = DefaultFolderCombo.SelectedIndex;
            if (_syncing || index < 0 || index >= _defaultFolderItems.Count) return;
            var id = _defaultFolderItems[index].Id;
            if (id == ShownDefaultFolderId()) return;
            _model.SettingsModel.Update(s => s with { DefaultFolderID = id });
        };

        AddTagButton.Click += (_, _) => _ = AddTagAsync();
        AddFolderButton.Click += (_, _) => _ = AddFolderAsync(null);
        FolderTree.Expanding += (_, e) =>
        {
            if (e.Item is OrganizeFolderNode node) _collapsed.Remove(node.Id);
        };
        FolderTree.Collapsed += (_, e) =>
        {
            if (e.Item is OrganizeFolderNode node) _collapsed.Add(node.Id);
        };
        // The swatches are drawn in the theme's colors.
        ActualThemeChanged += (_, _) =>
        {
            _tagRows = [];
            RefreshTags();
        };

        Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            _providers.Changed += Refresh;
            Refresh();
            ShowTab();
            // The saved keys and the installed models read again: the model picker's choices follow them.
            _ = _providers.RefreshKeysAsync();
            _ = _model.RefreshModelsAsync();
        };
        Unloaded += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            _providers.Changed -= Refresh;
        };
    }

    /// <summary>The picked tab; none picked yet is AI.</summary>
    private string Tab => _model.SubTabOf(SettingsSearch.Organize) ?? AITab;

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_model.IsClosing) return;
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.SettingsSubTab):
                ShowTab();
                break;
            case nameof(AppViewModel.Organize):
            case nameof(AppViewModel.Conversations):
                RefreshLists();
                break;
        }
    }

    /// <summary>The picked tab's panel, in the same frame (click first).</summary>
    private void ShowTab()
    {
        var tab = Tab;
        AIPanel.Visibility = Show(tab != TagsTab && tab != FoldersTab);
        TagsPanel.Visibility = Show(tab == TagsTab);
        FoldersPanel.Visibility = Show(tab == FoldersTab);
    }

    /// <summary>A toggle's change, when it is the user's and differs from the setting.</summary>
    private void Set(ToggleSwitch toggle, Func<AppSettings, bool> get, Func<AppSettings, bool, AppSettings> set)
    {
        var on = toggle.IsOn;
        if (_syncing || on == get(_model.Settings)) return;
        _model.SettingsModel.Update(s => set(s, on));
    }

    /// <summary>Every control shows the current settings, providers, tags and folders.</summary>
    private void Refresh()
    {
        if (_model.IsClosing) return;
        var settings = _model.Settings;
        var provider = _providers.OrganizeProvider;
        var noModel = provider is null;
        _syncing = true;
        try
        {
            _modelPicker.Refresh();
            NamesToggle.IsOn = settings.OrganizeNamesMeetings;
            TitleDateToggle.IsOn = settings.OrganizeTitleDate;
            TagsToggle.IsOn = settings.OrganizeTagsMeetings;
            CreatesTagsToggle.IsOn = settings.OrganizeCreatesTags;
            FilesToggle.IsOn = settings.OrganizeFilesMeetings;
        }
        finally
        {
            _syncing = false;
        }
        NamesCard.IsEnabled = !noModel;
        TitleDateCard.IsEnabled = !noModel && settings.OrganizeNamesMeetings;
        TagsCard.IsEnabled = !noModel;
        FilesCard.IsEnabled = !noModel;
        NoModelText.Visibility = Show(noModel);
        LeavesText.Text = provider?.LeavesPCNote ?? "";
        LeavesRow.Visibility = Show(provider?.LeavesPCNote is not null);
        RefreshLists();
    }

    private void RefreshLists()
    {
        RefreshTags();
        RefreshDefaultFolder();
        RefreshFolders();
        RefreshSmartFolders();
    }

    // Tags

    private void RefreshTags()
    {
        var tags = _model.Organize.Tags;
        // Counted among the library's conversations only, so stale ids never inflate a count.
        var members = _model.Conversations.Select(c => c.Id).ToHashSet();
        var sorted = tags.Tags.OrderBy(t => t.Name, NameOrder).ToList();
        List<(Guid Id, string Name, string Description, string Color, int Count)> rows =
            [.. sorted.Select(t => (t.Id, t.Name, t.Description, t.Color, tags.Count(t.Id, members)))];
        // The AI may not create tags and there is none to pick, so it tags nothing.
        var noTagsToPick = rows.Count == 0 && !_model.Settings.OrganizeCreatesTags;
        NoTagsToPickText.Visibility = Show(noTagsToPick && _model.Settings.OrganizeTagsMeetings);
        NoTagsText.Text = noTagsToPick ? Loc.T("No tags yet. Add a tag, or let AI create new tags.") : Loc.T("No tags yet.");
        NoTagsText.Visibility = Show(rows.Count == 0);
        TagsFrame.Visibility = Show(rows.Count > 0);
        if (rows.SequenceEqual(_tagRows)) return;
        _tagRows = rows;
        TagsList.Items.Clear();
        for (var i = 0; i < sorted.Count; i++) TagsList.Items.Add(TagRow(sorted[i], rows[i].Count));
    }

    /// <summary>A tag's row: its color, its badge and description, its count and its "…" menu.</summary>
    private ListViewItem TagRow(LibraryTag tag, int count)
    {
        var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var badge = TagColors.Badge(tag);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        info.Children.Add(badge);
        if (tag.Description.Length > 0)
        {
            info.Children.Add(new TextBlock
            {
                Style = (Style)Resources["NoteStyle"],
                Text = tag.Description,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        var countText = new TextBlock
        {
            Style = (Style)Resources["SectionDescriptionStyle"],
            Text = Loc.Plural("%lld meetings", count),
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var id = tag.Id;
        var row = Row(ColorButton(tag), info, countText, MoreButton(tag.Name, () => TagMenu(id)));
        return new ListViewItem { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    }

    /// <summary>The tag's color, one of the 10 palette swatches in a flyout; a key from a newer build is kept and listed.</summary>
    private DropDownButton ColorButton(LibraryTag tag)
    {
        var id = tag.Id;
        var current = Swatch(tag.Color, 12);
        var button = new DropDownButton { Content = current, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, $"{Loc.T("Color")}, {tag.Name}");
        ToolTipService.SetToolTip(button, Loc.T("Color"));
        List<string> keys = [.. LibraryTags.Palette];
        if (!keys.Contains(tag.Color)) keys.Add(tag.Color);

        const int columns = 5;
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r < (keys.Count + columns - 1) / columns; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var flyout = new Flyout { Content = grid };
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var swatch = new Grid { Children = { Swatch(key, 18) } };
            if (key == tag.Color)
            {
                // The picked color, as macOS's menu checks it.
                swatch.Children.Add(new FontIcon
                {
                    Glyph = "",
                    FontSize = 10,
                    Foreground = TagColors.Fill(key, ActualTheme),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            var pick = new Button { Content = swatch, Padding = new Thickness(6), MinWidth = 0, MinHeight = 0 };
            // The palette key, as macOS's accessibility label (keys are not translated).
            AutomationProperties.SetName(pick, key);
            pick.Click += (_, _) =>
            {
                flyout.Hide();
                if (key == tag.Color) return;
                // Shown at once; the row follows once the change is saved.
                current.Fill = TagColors.Swatch(key, ActualTheme);
                _ = _model.SetTagColorAsync(id, key);
            };
            Grid.SetColumn(pick, i % columns);
            Grid.SetRow(pick, i / columns);
            grid.Children.Add(pick);
        }
        button.Flyout = flyout;
        return button;
    }

    private Ellipse Swatch(string key, double size) =>
        new() { Width = size, Height = size, Fill = TagColors.Swatch(key, ActualTheme), VerticalAlignment = VerticalAlignment.Center };

    private MenuFlyout? TagMenu(Guid id)
    {
        if (FindTag(id) is null) return null;
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Loc.T("Rename…"), () => _ = RenameTagAsync(id)));
        menu.Items.Add(Item(Loc.T("Edit Description…"), () => _ = EditTagDescriptionAsync(id)));
        var merge = new MenuFlyoutSubItem { Text = Loc.T("Merge Into") };
        foreach (var target in _model.Organize.Tags.Tags.Where(t => t.Id != id).OrderBy(t => t.Name, NameOrder))
        {
            var targetId = target.Id;
            merge.Items.Add(Item(target.Name, () => _ = ConfirmMergeTagAsync(id, targetId)));
        }
        merge.IsEnabled = merge.Items.Count > 0;
        menu.Items.Add(merge);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(Loc.T("Delete…"), () => _ = ConfirmDeleteTagAsync(id)));
        return menu;
    }

    private LibraryTag? FindTag(Guid id) => _model.Organize.Tags.Tags.FirstOrDefault(t => t.Id == id);

    private Task AddTagAsync() => PromptAsync(
        Loc.T("Add Tag"), name: "", description: "", caption: Loc.T("Used by AI to choose this tag."), nameIsValid: ValidTagName,
        save: async (name, description) =>
        {
            // CreateTagAsync gives back an existing tag of that name: refused here, as on macOS.
            if (_model.Organize.Tags.Tag(name) is not null) return DuplicateTag;
            await _model.CreateTagAsync(name, description);
            return null;
        });

    private Task RenameTagAsync(Guid id)
    {
        if (FindTag(id) is not { } tag) return Task.CompletedTask;
        return PromptAsync(Loc.T("Rename Tag"), name: tag.Name, nameIsValid: ValidTagName, save: async (name, _) =>
        {
            if (_model.Organize.Tags.Tag(name) is { } other && other.Id != id) return DuplicateTag;
            await _model.RenameTagAsync(id, name);
            return null;
        });
    }

    private Task EditTagDescriptionAsync(Guid id)
    {
        if (FindTag(id) is not { } tag) return Task.CompletedTask;
        return PromptAsync(Loc.T("Edit Description"), description: tag.Description, caption: Loc.T("Used by AI to choose this tag."),
            save: async (_, description) =>
            {
                await _model.SetTagDescriptionAsync(id, description);
                return null;
            });
    }

    private async Task ConfirmDeleteTagAsync(Guid id)
    {
        if (FindTag(id) is not { } tag) return;
        var message = Loc.Format("Delete the tag \"%@\"? It is removed from its meetings; the meetings stay in your library.", tag.Name);
        if (await ConfirmAsync(message)) await _model.DeleteTagAsync(id);
    }

    private async Task ConfirmMergeTagAsync(Guid id, Guid targetId)
    {
        if (FindTag(id) is not { } tag || FindTag(targetId) is not { } target) return;
        var message = Loc.Format(
            "Merge the tag \"%@\" into \"%@\"? Its meetings and smart folders move to the other tag, and this tag is deleted. This cannot be undone.",
            tag.Name, target.Name);
        if (await ConfirmAsync(message, Loc.T("Merge"))) await _model.MergeTagAsync(id, targetId);
    }

    private static string DuplicateTag => Loc.T("A tag with this name already exists.");

    /// <summary>Not empty once stored ("#" or "," alone is).</summary>
    private static bool ValidTagName(string name) => LibraryTags.NormalizedName(name) is not null;

    // Folders

    /// <summary>
    /// The default folder picker (macOS <c>defaultFolderPicker</c>): "None", then every folder by path. A stored id that
    /// is no longer a folder shows "None". Still editable while the AI files meetings, which
    /// <see cref="LibraryFolders.FolderForNewMeeting"/> then ignores; its description says so.
    /// </summary>
    private void RefreshDefaultFolder()
    {
        var folders = _model.Organize.Folders;
        List<(Guid? Id, string Text)> items = [(null, Loc.T("None"))];
        items.AddRange(folders.Folders
            .Select(f => (Id: (Guid?)f.Id, Path: folders.Path(f.Id)))
            .Where(f => f.Path is not null)
            .Select(f => (f.Id, Text: f.Path!))
            .OrderBy(f => f.Text, NameOrder));
        DefaultFolderCard.Description = _model.Settings.OrganizeFilesMeetings
            ? Loc.T("The AI picks the folder while \"Put meetings in a folder after transcription\" is on.")
            : Loc.T("New recordings and imported files go into this folder.");
        _syncing = true;
        try
        {
            if (!items.SequenceEqual(_defaultFolderItems))
            {
                _defaultFolderItems = items;
                DefaultFolderCombo.Items.Clear();
                foreach (var (_, text) in items) DefaultFolderCombo.Items.Add(text);
            }
            var shown = ShownDefaultFolderId();
            DefaultFolderCombo.SelectedIndex = Math.Max(0, _defaultFolderItems.FindIndex(i => i.Id == shown));
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>The stored default folder, null ("None") when it is unset or no longer a folder.</summary>
    private Guid? ShownDefaultFolderId() =>
        _model.Settings.DefaultFolderID is { } id && _model.Organize.Folders.Folders.Any(f => f.Id == id) ? id : null;

    private void RefreshFolders()
    {
        var folders = _model.Organize.Folders;
        List<(Guid Id, string Name, string Description, Guid? Parent)> rows =
            [.. folders.Folders.Select(f => (f.Id, f.Name, f.Description, f.ParentID))];
        NoFoldersText.Visibility = Show(rows.Count == 0);
        FoldersFrame.Visibility = Show(rows.Count > 0);
        if (rows.SequenceEqual(_folderRows)) return;
        _folderRows = rows;
        FolderTree.ItemsSource = FolderNodes(folders);
    }

    /// <summary>
    /// The folders as a tree, siblings by name. A folder whose parent is unknown (a hand-edited file) is listed at the
    /// top level, as <see cref="LibraryFolders.Depth"/> counts it.
    /// </summary>
    private List<OrganizeFolderNode> FolderNodes(LibraryFolders folders)
    {
        var ids = folders.Folders.Select(f => f.Id).ToHashSet();
        var children = folders.Folders.ToLookup(f => f.ParentID is { } parent && ids.Contains(parent) ? parent : (Guid?)null);
        var seen = new HashSet<Guid>();
        List<OrganizeFolderNode> Visit(Guid? parentId)
        {
            List<OrganizeFolderNode> nodes = [];
            foreach (var folder in children[parentId].OrderBy(f => f.Name, NameOrder))
            {
                if (!seen.Add(folder.Id)) continue;
                nodes.Add(new OrganizeFolderNode(
                    folder.Id, folder.Name, () => FolderRow(folder), Visit(folder.Id), !_collapsed.Contains(folder.Id)));
            }
            return nodes;
        }
        return Visit(null);
    }

    /// <summary>A folder's row: its icon, name and description, and its "…" menu.</summary>
    private FrameworkElement FolderRow(LibraryFolder folder)
    {
        var icon = new FontIcon { Style = (Style)Resources["NoticeIconStyle"], Glyph = "" };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = folder.Name,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        if (folder.Description.Length > 0)
        {
            text.Children.Add(new TextBlock
            {
                Style = (Style)Resources["NoteStyle"],
                Text = folder.Description,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        var id = folder.Id;
        return Row(icon, text, null, MoreButton(folder.Name, () => FolderMenu(id)));
    }

    /// <summary>The folder's menu, made as it opens from the current folders.</summary>
    private MenuFlyout? FolderMenu(Guid id)
    {
        var folders = _model.Organize.Folders;
        if (folders.Folders.FirstOrDefault(f => f.Id == id) is not { } folder) return null;
        var menu = new MenuFlyout();
        var addSubfolder = Item(Loc.T("Add Subfolder…"), () => _ = AddFolderAsync(id));
        addSubfolder.IsEnabled = folders.Depth(id) < LibraryFolders.MaxDepth;
        menu.Items.Add(addSubfolder);
        menu.Items.Add(Item(Loc.T("Rename…"), () => _ = RenameFolderAsync(id)));
        menu.Items.Add(Item(Loc.T("Edit Description…"), () => _ = EditFolderDescriptionAsync(id)));
        var move = new MenuFlyoutSubItem { Text = Loc.T("Move to") };
        var (topLevel, targets) = MoveTargets(folder, folders);
        if (topLevel) move.Items.Add(Item(Loc.T("Top Level"), () => _ = _model.MoveFolderAsync(id, null)));
        if (topLevel && targets.Count > 0) move.Items.Add(new MenuFlyoutSeparator());
        foreach (var (targetId, path) in targets) move.Items.Add(Item(path, () => _ = _model.MoveFolderAsync(id, targetId)));
        move.IsEnabled = move.Items.Count > 0;
        menu.Items.Add(move);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(Loc.T("Delete…"), () => _ = ConfirmDeleteFolderAsync(id)));
        return menu;
    }

    /// <summary>
    /// Where the folder can move (macOS <c>moveTargets</c>): "Top Level" when it is not there yet, and the folders
    /// <see cref="LibraryFolders.Move"/> accepts (not itself or a subfolder, not too deep, no name clash), by path,
    /// without its current parent. Each move is tried on a copy of every folder: <c>Move</c> changes the folder itself.
    /// </summary>
    private static (bool TopLevel, List<(Guid Id, string Path)> Folders) MoveTargets(LibraryFolder folder, LibraryFolders folders)
    {
        bool Allowed(Guid? parentId)
        {
            var copy = new LibraryFolders { Folders = [.. folders.Folders.Select(f => f with { })] };
            return copy.Move(folder.Id, parentId);
        }
        List<(Guid Id, string Path)> targets = [];
        foreach (var target in folders.Folders)
        {
            if (target.Id == folder.ParentID || !Allowed(target.Id) || folders.Path(target.Id) is not { } path) continue;
            targets.Add((target.Id, path));
        }
        targets.Sort((a, b) => NameOrder.Compare(a.Path, b.Path));
        return (folder.ParentID is not null && Allowed(null), targets);
    }

    private LibraryFolder? FindFolder(Guid id) => _model.Organize.Folders.Folders.FirstOrDefault(f => f.Id == id);

    private Task AddFolderAsync(Guid? parentId) => PromptAsync(
        parentId is null ? Loc.T("Add Folder") : Loc.T("Add Subfolder"), name: "", nameIsValid: ValidFolderName,
        save: async (name, _) => await _model.CreateFolderAsync(name, parentId) is null ? DuplicateFolder : null);

    private Task RenameFolderAsync(Guid id)
    {
        if (FindFolder(id) is not { } folder) return Task.CompletedTask;
        return PromptAsync(Loc.T("Rename Folder"), name: folder.Name, nameIsValid: ValidFolderName,
            save: async (name, _) => await _model.RenameFolderAsync(id, name) ? null : DuplicateFolder);
    }

    private Task EditFolderDescriptionAsync(Guid id)
    {
        if (FindFolder(id) is not { } folder) return Task.CompletedTask;
        return PromptAsync(Loc.T("Edit Description"), description: folder.Description, caption: Loc.T("Used by AI to choose this folder."),
            save: async (_, description) =>
            {
                await _model.SetFolderDescriptionAsync(id, description);
                return null;
            });
    }

    private async Task ConfirmDeleteFolderAsync(Guid id)
    {
        if (FindFolder(id) is not { } folder) return;
        var message = Loc.Format(
            "Delete the folder \"%@\"? Only the folder is deleted: its meetings stay in your library, with no folder. Its subfolders move up one level.",
            folder.Name);
        if (await ConfirmAsync(message)) await _model.DeleteFolderAsync(id);
    }

    private static string DuplicateFolder => Loc.T("A folder with this name already exists here.");

    /// <summary>Not empty once stored ("/" alone is); for smart folders too.</summary>
    private static bool ValidFolderName(string name) => LibraryFolders.NormalizedName(name) is not null;

    // Smart folders

    private void RefreshSmartFolders()
    {
        List<(Guid Id, string Name)> rows =
            [.. _model.Organize.Folders.SmartFolders.Select(s => (s.Id, s.Name)).OrderBy(s => s.Name, NameOrder)];
        NoSmartFoldersText.Visibility = Show(rows.Count == 0);
        if (rows.SequenceEqual(_smartRows)) return;
        _smartRows = rows;
        SmartFoldersList.Children.Clear();
        foreach (var (id, name) in rows)
        {
            SmartFoldersList.Children.Add(new SettingsCard
            {
                // macOS "folder.badge.gearshape": a saved filter.
                HeaderIcon = new FontIcon { Glyph = "" },
                Header = new TextBlock { Text = name, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap },
                Content = MoreButton(name, () => SmartFolderMenu(id)),
            });
        }
    }

    private MenuFlyout? SmartFolderMenu(Guid id)
    {
        if (FindSmartFolder(id) is null) return null;
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Loc.T("Rename…"), () => _ = RenameSmartFolderAsync(id)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(Loc.T("Delete…"), () => _ = ConfirmDeleteSmartFolderAsync(id)));
        return menu;
    }

    private SmartFolder? FindSmartFolder(Guid id) => _model.Organize.Folders.SmartFolders.FirstOrDefault(s => s.Id == id);

    private Task RenameSmartFolderAsync(Guid id)
    {
        if (FindSmartFolder(id) is not { } smart) return Task.CompletedTask;
        return PromptAsync(Loc.T("Rename Smart Folder"), name: smart.Name, nameIsValid: ValidFolderName, save: async (name, _) =>
        {
            await _model.RenameSmartFolderAsync(id, name);
            return null;
        });
    }

    private async Task ConfirmDeleteSmartFolderAsync(Guid id)
    {
        if (FindSmartFolder(id) is not { } smart) return;
        var message = Loc.Format("Delete the smart folder \"%@\"? Its meetings stay in your library.", smart.Name);
        if (await ConfirmAsync(message)) await _model.DeleteSmartFolderAsync(id);
    }

    // Rows and dialogs

    /// <summary>A row: <paramref name="lead"/>, <paramref name="body"/> filling the width, then <paramref name="trail"/> and <paramref name="more"/>.</summary>
    private static Grid Row(FrameworkElement lead, FrameworkElement body, FrameworkElement? trail, FrameworkElement more)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(lead);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        if (trail is not null)
        {
            Grid.SetColumn(trail, 2);
            grid.Children.Add(trail);
        }
        Grid.SetColumn(more, 3);
        grid.Children.Add(more);
        return grid;
    }

    /// <summary>A row's "…" button (macOS <c>MoreMenu</c>): its menu is made when clicked, from the current tags and folders.</summary>
    private static Button MoreButton(string name, Func<MenuFlyout?> menu)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 14 },
            Padding = new Thickness(8, 6, 8, 6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, $"{Loc.T("More")}, {name}");
        ToolTipService.SetToolTip(button, Loc.T("More"));
        button.Click += (_, _) => menu()?.ShowAt(button);
        return button;
    }

    private static MenuFlyoutItem Item(string text, Action click)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>The name and description dialog (<see cref="TextPromptDialog.ShowAsync"/>); nothing while another is up.</summary>
    private async Task PromptAsync(
        string title, string? name = null, string? description = null, string? caption = null,
        Func<string, bool>? nameIsValid = null, Func<string, string, Task<string?>>? save = null)
    {
        if (_editing || XamlRoot is not { } root || ShowDialog is not { } show) return;
        _editing = true;
        try
        {
            await TextPromptDialog.ShowAsync(show, root, title, name, description, caption, nameIsValid, save);
        }
        finally
        {
            _editing = false;
        }
    }

    /// <summary>
    /// A confirmation, the question as its message, with <paramref name="confirm"/> ("Delete" when null) and Cancel; false
    /// when cancelled or another dialog is up.
    /// </summary>
    private async Task<bool> ConfirmAsync(string message, string? confirm = null)
    {
        if (_editing || XamlRoot is not { } root || ShowDialog is not { } show) return false;
        _editing = true;
        try
        {
            return await TextPromptDialog.ConfirmAsync(show, root, null, message, confirm ?? Loc.T("Delete"));
        }
        finally
        {
            _editing = false;
        }
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
