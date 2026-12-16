using EchoDiar.App.ViewModels;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;
using Windows.ApplicationModel.DataTransfer;

namespace EchoDiar.App.Views;

/// <summary>
/// The Folders tab's folder section (macOS FoldersListView.swift), hosted at the top of <see cref="ConversationListView"/>
/// in <see cref="LibraryListMode.Folders"/>, after the recording's and the imports' cards. It is its own head item
/// ("Folders", New Folder or the "No folders yet." box), then one list item per row of the view model's
/// <see cref="LibraryFolderTree"/>: folder rows (chevron, folder icon, name, count), smart folder rows (a filter icon),
/// and the expanded rows' cards, which the list makes (<see cref="AppendItems"/>'s <c>card</c>) so they open and select as
/// its own. Items, not a panel, so the list keeps them in its scroller, its keyboard handling and its virtualization.
/// A click (or Enter, or Space from the keyboard) on a row expands or collapses it at once
/// (<see cref="AppViewModel.ToggleFolder"/>, in memory). The rows' menus are made as they open, from the current
/// <see cref="AppViewModel.Organize"/>; every name and confirmation goes through <see cref="ShowDialog"/>.
/// </summary>
public sealed partial class FoldersListView : UserControl
{
    /// <summary>A tree level's indent (macOS <c>folderIndent</c>): a card is indented by its folder's depth times this.</summary>
    internal const double FolderIndent = 14;

    private readonly AppViewModel _model;

    /// <summary>The list item holding this head (the "Folders" header and the empty box).</summary>
    private readonly ListViewItem _host;

    /// <summary>The folder and smart folder rows by id, kept across updates so the list moves no item it already has.</summary>
    private readonly Dictionary<Guid, FolderRow> _rows = [];

    /// <summary>A name dialog or a confirmation is open (or opening).</summary>
    private bool _prompting;

    internal FoldersListView(AppViewModel model)
    {
        _model = model;
        InitializeComponent();
        _host = new ListViewItem
        {
            IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinHeight = 0,
            Content = this,
        };
        Plain(_host);
        NewFolderButton.Click += (_, _) => _ = NewFolderAsync(XamlRoot);
        CreateFolderLink.Click += (_, _) => _ = NewFolderAsync(XamlRoot);
    }

    /// <summary>
    /// The window's dialog queue (<see cref="TitleBarToolbar.ShowDialogAsync"/>), the list's
    /// (<see cref="ConversationListView.ShowDialog"/>): the names and the Delete confirmations. Nothing is asked without it.
    /// </summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog { get; set; }

    /// <summary>
    /// Appends the section's items to <paramref name="items"/>, in list order: this head (the empty box while
    /// <see cref="LibraryFolderTree.ShowsEmptyBox"/>, else New Folder), then a row per folder and smart folder, with
    /// <paramref name="card"/>'s item for each card row. Nothing while <see cref="LibraryFolderTree.Hidden"/> (a search or
    /// filter matches no folder). Rows no longer listed are let go.
    /// </summary>
    internal void AppendItems(LibraryFolderTree tree, List<ListViewItem> items, Func<LibraryFolderRow, ListViewItem> card)
    {
        var listed = new HashSet<Guid>();
        if (!tree.Hidden)
        {
            // WinUI can clear an item's content (see ConversationListView._items): put back.
            if (!ReferenceEquals(_host.Content, this)) _host.Content = this;
            EmptyBox.Visibility = Show(tree.ShowsEmptyBox);
            NewFolderButton.Visibility = Show(!tree.ShowsEmptyBox);
            items.Add(_host);
            foreach (var row in tree.Rows)
            {
                if (row.Kind == LibraryFolderRowKind.Card)
                {
                    items.Add(card(row));
                    continue;
                }
                listed.Add(row.Id);
                items.Add(RowItem(row));
            }
        }
        foreach (var id in _rows.Keys.Where(id => !listed.Contains(id)).ToList()) _rows.Remove(id);
    }

    /// <summary>
    /// The list item of a folder row, kept by folder id; null when the folder is not listed (collapsed parent, no match).
    /// Smart folder rows are not given out: meetings are never dropped on them.
    /// </summary>
    internal ListViewItem? FolderRowItem(Guid folderId) =>
        _rows.TryGetValue(folderId, out var row) && row.Row.Kind == LibraryFolderRowKind.Folder ? row.Item : null;

    // Dropped cards (macOS ConversationDrop)

    /// <summary>
    /// The data format of dragged cards (<see cref="ConversationCard"/>, macOS <c>ConversationIDs</c>): their meetings'
    /// ids, one per line (<see cref="JoinIds"/>).
    /// </summary>
    internal const string ConversationIdsFormat = "EchoDiar.ConversationIds";

    internal static string JoinIds(IEnumerable<Guid> ids) => string.Join("\n", ids);

    /// <summary>
    /// Makes <paramref name="item"/> (a folder row, or "No Folder" with a null <paramref name="folderId"/>) take dragged
    /// cards while <paramref name="accepts"/> says so: highlighted while one is over it, the meetings moved to the folder
    /// (out of every folder for "No Folder") when dropped. Only <see cref="ConversationIdsFormat"/>, which the item then
    /// handles, so the list's file drop (<see cref="ConversationListView"/>) neither refuses it nor shows its highlight;
    /// dragged files go on to that drop. The caller sets <see cref="UIElement.AllowDrop"/>.
    /// </summary>
    internal void AcceptDrops(ListViewItem item, Guid? folderId, Func<bool>? accepts = null)
    {
        void Unlight()
        {
            item.ClearValue(Control.BackgroundProperty);
            _highlighted.Remove(item);
        }
        SolidColorBrush? hover = null;
        bool Takes(DragEventArgs e) => (accepts?.Invoke() ?? true) && e.DataView.Contains(ConversationIdsFormat);
        void Over(object sender, DragEventArgs e)
        {
            if (!Takes(e)) return;
            e.Handled = true;
            e.AcceptedOperation = DataPackageOperation.Move;
            hover ??= DropHoverBrush();
            if (!ReferenceEquals(item.Background, hover)) item.Background = hover;
            _highlighted.Add(item);
        }
        // Also when the item handled them itself (as its Tapped).
        item.AddHandler(UIElement.DragEnterEvent, new DragEventHandler(Over), handledEventsToo: true);
        item.AddHandler(UIElement.DragOverEvent, new DragEventHandler(Over), handledEventsToo: true);
        // Leaving a child of the item bubbles here too: its next DragOver highlights it again.
        item.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler((_, _) => Unlight()), handledEventsToo: true);
        item.AddHandler(UIElement.DropEvent, new DragEventHandler(async (_, e) =>
        {
            // No DragLeave follows a drop.
            Unlight();
            if (!Takes(e)) return;
            e.Handled = true;
            e.AcceptedOperation = DataPackageOperation.Move;
            var deferral = e.GetDeferral();
            object? data;
            try
            {
                data = await e.DataView.GetDataAsync(ConversationIdsFormat);
            }
            catch (Exception error)
            {
                AppLog.Warning("organize", $"could not read the dropped cards: {error.GetType().Name} 0x{error.HResult:X8}");
                return;
            }
            finally
            {
                deferral.Complete();
            }
            var ids = LibraryIds(data as string);
            if (ids.Count > 0) _ = _model.MoveConversationsAsync(ids, folderId);
        }), handledEventsToo: true);
    }

    /// <summary>Rows <see cref="AcceptDrops"/> highlighted and not yet cleared.</summary>
    private readonly HashSet<ListViewItem> _highlighted = [];

    /// <summary>Clears every row still highlighted, when a card's drag ends (<see cref="ConversationListView.DragEnded"/>).</summary>
    internal void ClearDropHighlights()
    {
        foreach (var item in _highlighted) item.ClearValue(Control.BackgroundProperty);
        _highlighted.Clear();
    }

    /// <summary>The library's meetings among the dropped ids, once each, in order; malformed and unknown ids are left out.</summary>
    private List<Guid> LibraryIds(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var library = _model.Conversations.Select(c => c.Id).ToHashSet();
        var ids = new List<Guid>();
        foreach (var part in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var id) && library.Contains(id) && !ids.Contains(id)) ids.Add(id);
        }
        return ids;
    }

    /// <summary>macOS ConversationDrop's fill: the accent color at 18 %, a new brush (never a shared theme brush changed).</summary>
    private static SolidColorBrush DropHoverBrush()
    {
        var color = Application.Current.Resources.TryGetValue("SystemAccentColor", out var value) && value is Windows.UI.Color accent
            ? accent
            : Colors.Gray;
        return new SolidColorBrush(color) { Opacity = 0.18 };
    }

    /// <summary>Hover and pressed draw nothing on <paramref name="item"/>: a header, not a row to click.</summary>
    internal static void Plain(ListViewItem item)
    {
        var clear = new SolidColorBrush(Colors.Transparent);
        item.Resources["ListViewItemBackgroundPointerOver"] = clear;
        item.Resources["ListViewItemBackgroundPressed"] = clear;
    }

    // Rows

    /// <summary>A folder's or smart folder's row, updated from <paramref name="row"/>.</summary>
    private ListViewItem RowItem(LibraryFolderRow row)
    {
        if (!_rows.TryGetValue(row.Id, out var view))
        {
            view = new FolderRow(this, row.Id);
            _rows[row.Id] = view;
        }
        view.Update(row);
        return view.Item;
    }

    /// <summary>
    /// macOS FolderTreeRow: chevron, icon, name and count, the whole row expanding or collapsing it; its menu (folder or
    /// smart folder) is filled as it opens.
    /// </summary>
    private sealed class FolderRow
    {
        private readonly FoldersListView _owner;
        private readonly Guid _id;
        private readonly Grid _content;
        private readonly FontIcon _chevron;
        private readonly FontIcon _icon;
        private readonly TextBlock _name;
        private readonly TextBlock _count;
        private readonly MenuFlyout _menu = new();

        /// <summary>Edit Filter… was picked: the filter flyout opens once the menu has closed.</summary>
        private bool _editFilterAfterMenu;

        internal FolderRow(FoldersListView owner, Guid id)
        {
            _owner = owner;
            _id = id;
            var resources = owner.Resources;
            _chevron = new FontIcon { Style = (Style)resources["FolderRowIcon"], FontSize = 10, Width = 14 };
            _icon = new FontIcon { Style = (Style)resources["FolderRowIcon"], FontSize = 16 };
            _name = new TextBlock { Style = (Style)resources["FolderRowName"] };
            _count = new TextBlock { Style = (Style)resources["FolderRowCount"] };
            // Transparent: the whole row takes the click.
            _content = new Grid { ColumnSpacing = 6, Background = new SolidColorBrush(Colors.Transparent) };
            _content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_icon, 1);
            Grid.SetColumn(_name, 2);
            Grid.SetColumn(_count, 3);
            _content.Children.Add(_chevron);
            _content.Children.Add(_icon);
            _content.Children.Add(_name);
            _content.Children.Add(_count);
            Item = new ListViewItem
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 0,
                Content = _content,
                ContextFlyout = _menu,
            };
#if !HAS_UNO
            // LINUX-PERMANENT: Uno does not implement IsDoubleTapEnabled (Uno0001); its default is kept there.
            // A quick second click collapses again: two Tapped, never a DoubleTapped.
            Item.IsDoubleTapEnabled = false;
#endif
            // Also when the item handled them itself.
            Item.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, _) => _owner._model.ToggleFolder(_id)), handledEventsToo: true);
            Item.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true);
            // Dragged cards move into a folder; smart folder rows take none (AllowDrop set in Update).
            _owner.AcceptDrops(Item, _id, () => Row?.Kind == LibraryFolderRowKind.Folder);
            _menu.Opening += (_, _) => FillMenu();
            _menu.Closed += (_, _) =>
            {
                if (!_editFilterAfterMenu) return;
                _editFilterAfterMenu = false;
#if HAS_UNO
                // Linux: Uno queues a Hide of the flyout open by the menu's Closed, so it opens on the turn after (as MomentsBar).
                _owner.DispatcherQueue.TryEnqueue(() =>
                    new LibraryFilterFlyout(_owner._model, LibraryFilterMode.EditSmartFolder(_id)).ShowAt(Item));
#else
                new LibraryFilterFlyout(_owner._model, LibraryFilterMode.EditSmartFolder(_id)).ShowAt(Item);
#endif
            };
        }

        internal ListViewItem Item { get; }

        /// <summary>The row it shows now.</summary>
        internal LibraryFolderRow Row { get; private set; } = null!;

        internal void Update(LibraryFolderRow row)
        {
            Row = row;
            if (!ReferenceEquals(Item.Content, _content)) Item.Content = _content;
            var smart = row.Kind == LibraryFolderRowKind.SmartFolder;
            Item.AllowDrop = !smart;
            _content.Padding = new Thickness(8 + (row.Depth - 1) * FolderIndent, 6, 8, 6);
            // Chevron down or right; macOS "folder" and "folder.badge.gearshape" (Settings › Organize's smart folder icon).
            SetGlyph(_chevron, row.Expanded ? "" : "");
            SetGlyph(_icon, smart ? "" : "");
            RecordingCard.SetText(_name, row.Name);
            RecordingCard.SetText(_count, row.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
            AutomationProperties.SetName(Item, $"{row.Name}, {_count.Text}");
            AutomationProperties.SetHelpText(Item, Loc.T(row.Expanded ? "Collapse" : "Expand"));
        }

        private static void SetGlyph(FontIcon icon, string glyph)
        {
            if (icon.Glyph != glyph) icon.Glyph = glyph;
        }

        /// <summary>Enter, or Space reached with the keyboard (a clicked row leaves Space to the window), once while held.</summary>
        private void OnKeyDown(object sender, KeyRoutedEventArgs e)
        {
            var toggles = e.Key == VirtualKey.Enter || (e.Key == VirtualKey.Space && Item.FocusState == FocusState.Keyboard);
            if (!toggles || e.KeyStatus.WasKeyDown) return;
            e.Handled = true;
            _owner._model.ToggleFolder(_id);
        }

        /// <summary>
        /// Folders: New Subfolder… (not at the maximum depth), Rename…, Move to, Delete…. Smart folders: Edit Filter…,
        /// Rename…, Delete…. From the current folders; a row gone meanwhile gets an empty menu.
        /// </summary>
        private void FillMenu()
        {
            _menu.Items.Clear();
            var folders = _owner._model.Organize.Folders;
            if (Row.Kind == LibraryFolderRowKind.SmartFolder)
            {
                if (!folders.SmartFolders.Any(s => s.Id == _id)) return;
                _menu.Items.Add(MenuItem(Loc.T("Edit Filter…"), () => _editFilterAfterMenu = true));
                _menu.Items.Add(MenuItem(Loc.T("Rename…"), () => _ = _owner.RenameSmartFolderAsync(_id, Item.XamlRoot)));
                _menu.Items.Add(new MenuFlyoutSeparator());
                _menu.Items.Add(MenuItem(Loc.T("Delete…"), () => _ = _owner.DeleteSmartFolderAsync(_id, Item.XamlRoot)));
                return;
            }
            if (folders.Folders.FirstOrDefault(f => f.Id == _id) is not { } folder) return;
            var subfolder = MenuItem(Loc.T("New Subfolder…"), () => _ = _owner.NewFolderAsync(Item.XamlRoot, _id));
            subfolder.IsEnabled = folders.Depth(_id) < LibraryFolders.MaxDepth;
            _menu.Items.Add(subfolder);
            _menu.Items.Add(MenuItem(Loc.T("Rename…"), () => _ = _owner.RenameFolderAsync(_id, Item.XamlRoot)));
            var move = new MenuFlyoutSubItem { Text = Loc.T("Move to") };
            var (topLevel, targets) = MoveTargets(folder, folders);
            if (topLevel) move.Items.Add(MenuItem(Loc.T("Top Level"), () => _ = _owner._model.MoveFolderAsync(_id, null)));
            if (topLevel && targets.Count > 0) move.Items.Add(new MenuFlyoutSeparator());
            foreach (var (targetId, path) in targets)
            {
                move.Items.Add(MenuItem(path, () => _ = _owner._model.MoveFolderAsync(_id, targetId)));
            }
            move.IsEnabled = move.Items.Count > 0;
            _menu.Items.Add(move);
            _menu.Items.Add(new MenuFlyoutSeparator());
            _menu.Items.Add(MenuItem(Loc.T("Delete…"), () => _ = _owner.DeleteFolderAsync(_id, Item.XamlRoot)));
        }

        private static MenuFlyoutItem MenuItem(string text, Action click)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => click();
            return item;
        }
    }

    /// <summary>
    /// Where the folder can move (macOS <c>moveTargets</c>, as Settings › Organize): "Top Level" when it is not there
    /// yet, and the folders <see cref="LibraryFolders.Move"/> accepts, by path, without its current parent. Each move is
    /// tried on a copy of every folder: <c>Move</c> changes the folder itself.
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
        targets.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Path, b.Path));
        return (folder.ParentID is not null && Allowed(null), targets);
    }

    // Names and confirmations (macOS FolderPrompts, the texts of Settings › Organize)

    /// <summary>
    /// "Add Folder" (top level) or "Add Subfolder" (under <paramref name="parentId"/>): asks for a name and creates the
    /// folder; a name a sibling has keeps the dialog open with the reason. <paramref name="root"/>: the window's, from
    /// the element the action came from (the head may be out of the list while a search hides the folders).
    /// </summary>
    internal Task NewFolderAsync(XamlRoot? root, Guid? parentId = null) => PromptAsync(
        root, parentId is null ? Loc.T("Add Folder") : Loc.T("Add Subfolder"), "",
        async name => await _model.CreateFolderAsync(name, parentId) is null ? DuplicateFolder : null);

    private Task RenameFolderAsync(Guid id, XamlRoot? root)
    {
        if (_model.Organize.Folders.Folders.FirstOrDefault(f => f.Id == id) is not { } folder) return Task.CompletedTask;
        return PromptAsync(root, Loc.T("Rename Folder"), folder.Name,
            async name => await _model.RenameFolderAsync(id, name) ? null : DuplicateFolder);
    }

    /// <summary>Smart folder names may repeat: only a blank one is refused, which Save does not allow.</summary>
    private Task RenameSmartFolderAsync(Guid id, XamlRoot? root)
    {
        if (_model.Organize.Folders.SmartFolders.FirstOrDefault(s => s.Id == id) is not { } smart) return Task.CompletedTask;
        return PromptAsync(root, Loc.T("Rename Smart Folder"), smart.Name, async name =>
        {
            await _model.RenameSmartFolderAsync(id, name);
            return null;
        });
    }

    private async Task DeleteFolderAsync(Guid id, XamlRoot? root)
    {
        if (_model.Organize.Folders.Folders.FirstOrDefault(f => f.Id == id) is not { } folder) return;
        var message = Loc.Format(
            "Delete the folder \"%@\"? Only the folder is deleted: its meetings stay in your library, with no folder. Its subfolders move up one level.",
            folder.Name);
        if (await ConfirmAsync(root, message)) await _model.DeleteFolderAsync(id);
    }

    private async Task DeleteSmartFolderAsync(Guid id, XamlRoot? root)
    {
        if (_model.Organize.Folders.SmartFolders.FirstOrDefault(s => s.Id == id) is not { } smart) return;
        var message = Loc.Format("Delete the smart folder \"%@\"? Its meetings stay in your library.", smart.Name);
        if (await ConfirmAsync(root, message)) await _model.DeleteSmartFolderAsync(id);
    }

    private static string DuplicateFolder => Loc.T("A folder with this name already exists here.");

    /// <summary>
    /// A name dialog (<see cref="TextPromptDialog.ShowAsync"/>), Save off while the name is blank once stored; nothing
    /// while another is up or without a window.
    /// </summary>
    private async Task PromptAsync(XamlRoot? root, string title, string name, Func<string, Task<string?>> save)
    {
        if (_prompting || root is null || ShowDialog is not { } show) return;
        _prompting = true;
        try
        {
            await TextPromptDialog.ShowAsync(show, root, title, name,
                nameIsValid: n => LibraryFolders.NormalizedName(n) is not null,
                save: (n, _) => save(n));
        }
        finally
        {
            _prompting = false;
        }
    }

    /// <summary>A Delete confirmation, the question as its message; false when cancelled or another dialog is up.</summary>
    private async Task<bool> ConfirmAsync(XamlRoot? root, string message)
    {
        if (_prompting || root is null || ShowDialog is not { } show) return false;
        _prompting = true;
        try
        {
            return await TextPromptDialog.ConfirmAsync(show, root, null, message, Loc.T("Delete"));
        }
        finally
        {
            _prompting = false;
        }
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
