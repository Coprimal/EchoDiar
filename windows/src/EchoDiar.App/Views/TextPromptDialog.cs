using EchoDiar.Core.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EchoDiar.App.Views;

/// <summary>The texts a <see cref="TextPromptDialog"/> saved, trimmed; an absent field gives "".</summary>
internal sealed record TextPromptResult(string Name, string Description);

/// <summary>
/// The name and description editor for tags, folders and smart folders (macOS <c>OrganizeTextEditor</c> in
/// OrganizeSettingsView.swift), and a confirmation, built in code. Both go through the window's dialog queue
/// (<c>showDialog</c>, <see cref="TitleBarToolbar.ShowDialogAsync"/>: one <see cref="ContentDialog"/> at a time) and never
/// call <see cref="ContentDialog.ShowAsync"/> themselves. The queue throws the result away, so the answer is read from
/// the primary button's click.
/// </summary>
internal static class TextPromptDialog
{
    // Fluent's SystemFillColorCritical and TextFillColorSecondary, for when the theme dictionaries can't be read.
    private const uint CriticalLight = 0xFFC42B1C;
    private const uint CriticalDark = 0xFFFF99A4;
    private const uint SecondaryLight = 0x9E000000;
    private const uint SecondaryDark = 0xC5FFFFFF;

    /// <summary>
    /// Shows <paramref name="title"/> with a "Name" box when <paramref name="name"/> is not null and a wrapping
    /// "Description" box (with <paramref name="descriptionCaption"/> under it) when <paramref name="description"/> is
    /// not null, each filled with that text. Save is off while <paramref name="nameIsValid"/> is false for the trimmed
    /// name (a name box only). Save runs <paramref name="save"/> with the trimmed texts: an error text keeps the dialog
    /// open with it shown (cleared once the name changes), null closes it. <paramref name="nameNote"/> gives a note to
    /// show for the trimmed name, or null; an error shows in its place. The texts saved, or null when cancelled or when
    /// another dialog is open.
    /// </summary>
    internal static async Task<TextPromptResult?> ShowAsync(
        Func<ContentDialog, Task<bool>> showDialog,
        XamlRoot root,
        string title,
        string? name = null,
        string? description = null,
        string? descriptionCaption = null,
        Func<string, bool>? nameIsValid = null,
        Func<string, string, Task<string?>>? save = null,
        Func<string, string?>? nameNote = null)
    {
        var theme = Theme(root);
        var content = new StackPanel { MinWidth = 400, Spacing = 12 };
        TextBox? nameBox = null;
        if (name is not null)
        {
            nameBox = new TextBox { Header = Loc.T("Name"), Text = name };
            content.Children.Add(nameBox);
        }
        TextBox? descriptionBox = null;
        if (description is not null)
        {
            descriptionBox = new TextBox
            {
                Header = Loc.T("Description"),
                Text = description,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 64,
            };
            var field = new StackPanel { Spacing = 4, Children = { descriptionBox } };
            if (descriptionCaption is not null)
            {
                field.Children.Add(new TextBlock
                {
                    Text = descriptionCaption,
                    Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = TagColors.ThemeBrush("TextFillColorSecondary", theme, SecondaryLight, SecondaryDark),
                });
            }
            content.Children.Add(field);
        }
        var error = new TextBlock
        {
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TagColors.ThemeBrush("SystemFillColorCritical", theme, CriticalLight, CriticalDark),
            Visibility = Visibility.Collapsed,
        };
        content.Children.Add(error);
        var note = new TextBlock
        {
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TagColors.ThemeBrush("TextFillColorSecondary", theme, SecondaryLight, SecondaryDark),
            Visibility = Visibility.Collapsed,
        };
        content.Children.Add(note);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = title,
            Content = content,
            PrimaryButtonText = Loc.T("Save"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        TextPromptResult? saved = null;
        var saving = false;
        var done = false;
        string Trimmed(TextBox? box) => box?.Text.Trim() ?? "";
        void UpdateSave() => dialog.IsPrimaryButtonEnabled =
            !saving && (nameBox is null || (nameIsValid ?? (n => n.Length > 0))(Trimmed(nameBox)));
        if (nameBox is not null)
        {
            nameBox.TextChanged += (_, _) =>
            {
                error.Visibility = Visibility.Collapsed;
                note.Text = nameNote?.Invoke(Trimmed(nameBox)) ?? "";
                note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateSave();
            };
        }
        UpdateSave();
        dialog.Opened += (_, _) =>
        {
            if ((nameBox ?? descriptionBox) is not { } first) return;
            first.Focus(FocusState.Programmatic);
            first.SelectAll();
        };
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            // Closes only once the save has answered (EventEditorDialog's pattern).
            e.Cancel = true;
            if (saving) return;
            var result = new TextPromptResult(Trimmed(nameBox), Trimmed(descriptionBox));
            saving = true;
            UpdateSave();
            string? message;
            try
            {
                message = save is null ? null : await save(result.Name, result.Description);
            }
            catch (Exception ex)
            {
                // Never left saving: the dialog could not be closed.
                AppLog.Warning("app", $"could not save \"{title}\": {AppLog.Describe(ex)}");
                message = ex.Message;
            }
            saving = false;
            if (message is null)
            {
                saved = result;
                done = true;
                dialog.Hide();
                return;
            }
            error.Text = message;
            error.Visibility = Visibility.Visible;
            note.Visibility = Visibility.Collapsed;
            UpdateSave();
        };
        // Esc or Cancel waits for a save under way.
        dialog.Closing += (_, e) =>
        {
            if (!done && saving) e.Cancel = true;
        };

        if (!await showDialog(dialog)) return null;
        return saved;
    }

    /// <summary>
    /// Asks <paramref name="title"/> and <paramref name="message"/> (either may be null: a long question reads better as
    /// the wrapping message, with no title) with <paramref name="confirm"/> and Cancel, Cancel the default, like the
    /// toolbar's delete confirmations. False when cancelled or when another dialog is open.
    /// </summary>
    internal static async Task<bool> ConfirmAsync(
        Func<ContentDialog, Task<bool>> showDialog, XamlRoot root, string? title, string? message, string confirm)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = title,
            Content = message is null ? null : new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = confirm,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        var confirmed = false;
        dialog.PrimaryButtonClick += (_, _) => confirmed = true;
        return await showDialog(dialog) && confirmed;
    }

    /// <summary>The theme of the window's content, the dialog's own.</summary>
    private static ElementTheme Theme(XamlRoot root) =>
        root.Content is FrameworkElement element ? element.ActualTheme : ElementTheme.Default;
}
