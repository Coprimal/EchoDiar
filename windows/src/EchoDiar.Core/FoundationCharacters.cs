using System.Globalization;

namespace EchoDiar.Core;

/// <summary>Foundation character sets the macOS app splits and trims with, so both apps clean text alike.</summary>
public static class FoundationCharacters
{
    /// <summary>Foundation <c>CharacterSet.newlines</c>.</summary>
    public static readonly char[] Newlines = ['\n', '\u000B', '\u000C', '\r', '\u0085', '\u2028', '\u2029'];

    /// <summary>Foundation <c>CharacterSet.whitespaces</c>: Unicode Zs, tab and U+200B (listed from the set on macOS).</summary>
    public static bool IsWhitespace(char c) =>
        c is '\t' or '\u200B' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
}
