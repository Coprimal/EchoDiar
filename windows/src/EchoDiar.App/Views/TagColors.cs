using EchoDiar.Core.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace EchoDiar.App.Views;

/// <summary>
/// The tag colors (macOS <c>TagColors.swift</c>): each <see cref="LibraryTags.Palette"/> key has a fill and a text color,
/// light and dark, the hex values of the plan README "Tag palette" table. An unknown key draws the theme's secondary text
/// on a neutral fill. Brushes are made in each call (on the UI thread), never kept in a static.
/// </summary>
internal static class TagColors
{
    /// <summary>Light fill, light text, dark fill, dark text, as 0xRRGGBB.</summary>
    private static readonly Dictionary<string, (uint LightFill, uint LightText, uint DarkFill, uint DarkText)> Table = new()
    {
        ["red"] = (0xFDE2E1, 0xB42318, 0x5C2523, 0xFFB4AB),
        ["blue"] = (0xDCE8FD, 0x1D4ED8, 0x1F3A66, 0xA8C7FA),
        ["green"] = (0xDCF5E3, 0x15803D, 0x1E4A2E, 0x9BE3B0),
        ["orange"] = (0xFEE9D6, 0xC2410C, 0x5E3417, 0xFFC08A),
        ["purple"] = (0xEDE3FD, 0x7E22CE, 0x43295F, 0xD8B9FF),
        ["teal"] = (0xD5F3F1, 0x0F766E, 0x154743, 0x8FE3DA),
        ["pink"] = (0xFCE3F1, 0xBE185D, 0x5A2341, 0xFFB0D5),
        ["yellow"] = (0xFDF3C7, 0xA16207, 0x514415, 0xF5D776),
        ["brown"] = (0xF0E6DC, 0x7C4A21, 0x4A3424, 0xE3C2A2),
        ["slate"] = (0xE4E8EE, 0x475569, 0x3A4250, 0xC5CEDB),
    };

    // Fluent's TextFillColorSecondary, for when the theme dictionaries can't be read.
    private const uint SecondaryTextLight = 0x9E000000;
    private const uint SecondaryTextDark = 0xC5FFFFFF;

    /// <summary>The badge fill of <paramref name="key"/> in <paramref name="theme"/> (an element's <c>ActualTheme</c>).</summary>
    internal static SolidColorBrush Fill(string key, ElementTheme theme)
    {
        var dark = IsDark(theme);
        if (!Table.TryGetValue(key, out var entry))
        {
            // macOS: secondary at 15 %.
            var secondary = SecondaryText(dark);
            return new SolidColorBrush(Color.FromArgb(38, secondary.R, secondary.G, secondary.B));
        }
        return new SolidColorBrush(Rgb(dark ? entry.DarkFill : entry.LightFill));
    }

    /// <summary>The badge text color of <paramref name="key"/> in <paramref name="theme"/>.</summary>
    internal static SolidColorBrush Text(string key, ElementTheme theme)
    {
        var dark = IsDark(theme);
        return new SolidColorBrush(Table.TryGetValue(key, out var entry)
            ? Rgb(dark ? entry.DarkText : entry.LightText)
            : SecondaryText(dark));
    }

    /// <summary>The color a menu shows for <paramref name="key"/>: its text color, as on macOS.</summary>
    internal static SolidColorBrush Swatch(string key, ElementTheme theme) => Text(key, theme);

    /// <summary>
    /// <paramref name="tag"/>'s name in a small capsule of its color, like the card's status pills. It recolors itself
    /// from its own <c>ActualTheme</c> when loaded and when the theme changes.
    /// </summary>
    internal static Border Badge(LibraryTag tag)
    {
        var label = new TextBlock
        {
            Text = tag.Name,
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var badge = new Border
        {
            Padding = new Thickness(8, 1, 8, 1),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(9),
            Child = label,
        };
        var color = tag.Color;
        void Apply()
        {
            badge.Background = Fill(color, badge.ActualTheme);
            label.Foreground = Text(color, badge.ActualTheme);
        }
        Apply();
        badge.Loaded += (_, _) => Apply();
        badge.ActualThemeChanged += (_, _) => Apply();
        return badge;
    }

    /// <summary>
    /// A solid brush of the theme color <paramref name="key"/> (e.g. "TextFillColorSecondary") in
    /// <paramref name="theme"/>, read from the theme dictionaries (the app-level brush keeps the theme the app started
    /// in); <paramref name="lightFallback"/> or <paramref name="darkFallback"/> (0xAARRGGBB) when they can't be read.
    /// </summary>
    internal static SolidColorBrush ThemeBrush(string key, ElementTheme theme, uint lightFallback, uint darkFallback)
    {
        var dark = IsDark(theme);
        return new(ThemeColor(key, dark, dark ? darkFallback : lightFallback));
    }

    private static Color SecondaryText(bool dark) =>
        ThemeColor("TextFillColorSecondary", dark, dark ? SecondaryTextDark : SecondaryTextLight);

    private static Color ThemeColor(string key, bool dark, uint fallback)
    {
        try
        {
            return MainWindow.ThemeColor(key, dark ? ElementTheme.Dark : ElementTheme.Light);
        }
        catch (Exception)
        {
            // A missing resource (its lookup throws) must not break a badge or a dialog.
            return Color.FromArgb((byte)(fallback >> 24), (byte)(fallback >> 16), (byte)(fallback >> 8), (byte)fallback);
        }
    }

    /// <summary>Default (not in the tree yet) is the app's theme.</summary>
    private static bool IsDark(ElementTheme theme) => theme switch
    {
        ElementTheme.Dark => true,
        ElementTheme.Light => false,
        _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
    };

    private static Color Rgb(uint hex) => Color.FromArgb(0xFF, (byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);
}
