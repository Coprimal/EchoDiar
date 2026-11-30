using EchoDiar.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EchoDiar.App.Views;

/// <summary>
/// Notes position Panel (macOS NotesView.swift <c>NotesSplit</c>): the AI panel's card (the recording page's side panel)
/// with the Notes card below it, or right of it with <see cref="AppSettings.StackedPanes"/> (the inner split across the
/// outer one), the gap between them dragging to resize them (<see cref="AppSettings.NotesPanelFraction"/>, the same split
/// on every page: the host saves what <see cref="PaneSplitter.Resized"/> reports). Always the same grid and elements, the
/// gap and the Notes card zero-length and collapsed while hidden, so showing or hiding Notes never builds the main card
/// anew (the chat's scroll and question stay). The host puts its editor in the Notes card only while it shows.
/// </summary>
internal static class NotesSplit
{
    /// <summary>The gap between the two cards, as the outer split's.</summary>
    private const double Gap = 10;

    /// <summary>
    /// One over the other (the panes side by side): the main card at least 160 px high, the Notes card 120. Side by side
    /// (the panes stacked): the main card keeps the outer split's 300 px minimum for the AI panel, which its narrowest
    /// header fits, the Notes card 200 (macOS <c>NotesSplit</c>).
    /// </summary>
    private const double MainMinHeight = 160;
    private const double NotesMinHeight = 120;
    private const double MainMinWidth = 300;
    private const double NotesMinWidth = 200;

    /// <summary>
    /// <paramref name="grid"/>'s rows (side by side) or columns (<paramref name="stacked"/>) made again: the main card, the
    /// gap and the Notes card, the last two zero-length and collapsed unless <paramref name="shown"/>. Shown, the gap
    /// resizes them along that axis with their minimums, within <see cref="AppSettings.NotesPanelFractionRange"/>, from
    /// <paramref name="fraction"/> (the main card's share).
    /// </summary>
    public static void Arrange(Grid grid, FrameworkElement main, PaneSplitter splitter, FrameworkElement notesCard,
        bool shown, bool stacked, double fraction)
    {
        var vertical = !stacked;
        var rows = grid.RowDefinitions;
        var columns = grid.ColumnDefinitions;
        rows.Clear();
        columns.Clear();
        var star = new GridLength(1, GridUnitType.Star);
        foreach (var length in new[] { star, new GridLength(shown ? Gap : 0), shown ? star : new GridLength(0) })
        {
            if (vertical) rows.Add(new RowDefinition { Height = length });
            else columns.Add(new ColumnDefinition { Width = length });
        }
        foreach (var (element, index) in new (FrameworkElement, int)[] { (main, 0), (splitter, 1), (notesCard, 2) })
        {
            Grid.SetRow(element, vertical ? index : 0);
            Grid.SetColumn(element, vertical ? 0 : index);
        }
        // Collapsed first: a hidden gap keeps nothing (PaneSplitter.Clamp).
        splitter.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        notesCard.Visibility = splitter.Visibility;
        if (!shown) return;
        splitter.FractionRange = AppSettings.NotesPanelFractionRange;
        splitter.Arrange(vertical, vertical ? MainMinHeight : MainMinWidth, vertical ? NotesMinHeight : NotesMinWidth);
        splitter.SetFraction(fraction);
    }
}
