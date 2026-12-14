using System.Text;

namespace EchoDiar.Linux.Core.Shell;

/// <summary>
/// The GVariant text of a string-array GSettings key, as <c>gsettings get</c> prints it and <c>gsettings set</c> reads
/// it (<c>org.gnome.shell enabled-extensions</c>). The parser is strict: anything it does not fully understand is null,
/// so the caller never rewrites a list it could not read (it holds the user's other extensions).
/// </summary>
public static class GSettingsText
{
    /// <summary>The strings of <c>['a', "b"]</c>, <c>[]</c> or <c>@as []</c>; null for anything else.</summary>
    public static IReadOnlyList<string>? ParseStringArray(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("@as ", StringComparison.Ordinal)) s = s[4..].TrimStart();
        if (s.Length < 2 || s[0] != '[' || s[^1] != ']') return null;
        var items = new List<string>();
        var i = SkipSpaces(s, 1);
        if (s[i] == ']') return i == s.Length - 1 ? items : null;
        while (true)
        {
            if (ReadString(s, ref i) is not { } item) return null;
            items.Add(item);
            i = SkipSpaces(s, i);
            if (i >= s.Length) return null;
            if (s[i] == ']') return i == s.Length - 1 ? items : null;
            if (s[i] != ',') return null;
            i = SkipSpaces(s, i + 1);
        }
    }

    /// <summary><paramref name="items"/> as <c>['a', 'b']</c>, quotes and backslashes escaped.</summary>
    public static string FormatStringArray(IEnumerable<string> items) =>
        "[" + string.Join(", ", items.Select(item => $"'{item.Replace("\\", "\\\\").Replace("'", "\\'")}'")) + "]";

    private static int SkipSpaces(string s, int i)
    {
        while (i < s.Length && s[i] == ' ') i++;
        return i;
    }

    // A quoted string at s[i]; i ends after its closing quote. Only \\, \' and \" escapes are understood.
    private static string? ReadString(string s, ref int i)
    {
        if (i >= s.Length || s[i] is not ('\'' or '"')) return null;
        var quote = s[i++];
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            var c = s[i++];
            if (c == quote) return sb.ToString();
            if (c == '\\')
            {
                if (i >= s.Length || s[i] is not ('\\' or '\'' or '"')) return null;
                c = s[i++];
            }
            sb.Append(c);
        }
        return null;
    }
}
