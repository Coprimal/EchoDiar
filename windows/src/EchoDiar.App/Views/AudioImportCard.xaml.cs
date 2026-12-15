using EchoDiar.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace EchoDiar.App.Views;

/// <summary>
/// An audio file being imported (macOS AudioImportCard), above the library's cards. A click opens it; Cancel import
/// (queued or importing) and Remove (failed) remove it. The list sets its state with <see cref="Update"/>, as for
/// <see cref="ConversationCard"/>.
/// </summary>
public sealed partial class AudioImportCard : UserControl
{
    private readonly AppViewModel _model;
#if HAS_UNO

    /// <summary>
    /// Linux: the context menu and its items. Uno's x:Name members of them read null once <see cref="Update"/> has
    /// detached the menu.
    /// </summary>
    private readonly MenuFlyout _cardMenu;
    private readonly MenuFlyoutItem _cancelImportItem;
    private readonly MenuFlyoutItem _removeItem;
#endif

    /// <summary>The tooltips as last set: one set again while shown closes under the pointer.</summary>
    private string? _titleTip;
    private string? _failureTip;

    internal AudioImportCard(AppViewModel model, AudioImport item)
    {
        _model = model;
        Item = item;
        InitializeComponent();
#if HAS_UNO
        _cardMenu = CardMenu;
        _cancelImportItem = CancelImportItem;
        _removeItem = RemoveItem;
#endif
        CancelImportItem.Click += (_, _) => _model.RemoveAudioImport(Item.Id);
        RemoveItem.Click += (_, _) => _model.RemoveAudioImport(Item.Id);
        RemoveButton.Click += (_, _) => _model.RemoveAudioImport(Item.Id);
        Tapped += OnTapped;
    }

    /// <summary>The import as last listed. Internal: the XAML type info would try to create a public property's type.</summary>
    internal AudioImport Item { get; private set; }

    /// <summary>Shows <paramref name="item"/>'s state; selected adds the accent fill and edge.</summary>
    internal void Update(AudioImport item, bool selected)
    {
        Item = item;
        SelectionFill.Visibility = Shown(selected);
        SelectionStroke.Visibility = Shown(selected);
        RecordingCard.SetText(TitleText, item.Title);
        SetTip(TitleText, item.Title, ref _titleTip);

        var failed = item.State == AudioImportState.Failed;
        var importing = item.State is AudioImportState.Importing or AudioImportState.Imported;
        StatusPanel.Visibility = Shown(!failed);
        ImportRing.Visibility = Shown(importing);
        ImportRing.IsActive = importing;
        RecordingCard.SetText(StatusText, Loc.T(importing ? "Importing…" : "Queued"));
        FailureText.Visibility = Shown(failed);
        RemoveButton.Visibility = Shown(failed);
        if (failed)
        {
            RecordingCard.SetText(FailureText, item.Failure ?? "");
            SetTip(FailureText, item.Failure ?? "", ref _failureTip);
        }

        // Once imported its conversation is about to be listed: nothing to cancel.
#if HAS_UNO
        _cancelImportItem.Visibility = Shown(item.State is AudioImportState.Queued or AudioImportState.Importing);
        _removeItem.Visibility = Shown(failed);
        CardGrid.ContextFlyout = item.State == AudioImportState.Imported ? null : _cardMenu;
#else
        CancelImportItem.Visibility = Shown(item.State is AudioImportState.Queued or AudioImportState.Importing);
        RemoveItem.Visibility = Shown(failed);
        CardGrid.ContextFlyout = item.State == AudioImportState.Imported ? null : CardMenu;
#endif
    }

    /// <summary>A click opens it at once; its Remove button takes its own clicks.</summary>
    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != this; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase) return;
        }
        _model.Open(Item.Id);
    }

    private static void SetTip(DependencyObject element, string tip, ref string? shown)
    {
        if (tip == shown) return;
        shown = tip;
        ToolTipService.SetToolTip(element, tip);
    }

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
