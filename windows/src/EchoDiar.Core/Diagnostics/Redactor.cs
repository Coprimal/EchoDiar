using System.Text;
using System.Text.RegularExpressions;

namespace EchoDiar.Core.Diagnostics;

/// <summary>
/// Removes what a diagnostic log must never hold: paths (they carry conversation titles and user file names), URL
/// credentials, queries and fragments, API keys and tokens, emails, and the registered literal secrets (keys, custom
/// provider URLs, hosts and names). A port of the macOS <c>Redactor</c>; the contract shared by both is
/// <c>windows/tests/EchoDiar.Tests/Fixtures/log-redaction.json</c>: its <c>notes</c> give the six ordered steps, and every
/// case must match byte for byte. The text is scanned as Unicode scalars (code points, as Swift does) with ASCII-only
/// character classes and ordinal comparisons; a lone surrogate reads as U+FFFD.
/// </summary>
public sealed class Redactor
{
    /// <summary>The one the app logs through: home = the user profile folder, library root set by <see cref="AppLog.Configure"/>.</summary>
    public static Redactor Shared { get; } = new();

    private readonly Lock _gate = new();
    private readonly RootForms? _home;
    private string? _library;
    /// <summary>Secret keys, additive (<see cref="Register"/>).</summary>
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    /// <summary>Provider values, replaced as a whole (<see cref="SetProviderLiterals"/>).</summary>
    private HashSet<string> _providers = new(StringComparer.Ordinal);
    /// <summary>Both sets, longest first, ties in code point order. Replaced, never changed in place, so a snapshot stays valid.</summary>
    private int[][] _literals = [];

    /// <summary>Home = <see cref="Environment.SpecialFolder.UserProfile"/>, no library root.</summary>
    public Redactor() : this(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) { }

    /// <summary><paramref name="home"/> adds path starts (step 6 a), null = none; <paramref name="library"/> is the library root, replaced with <c>&lt;library&gt;</c> (step 1).</summary>
    public Redactor(string? home, string? library = null)
    {
        _home = string.IsNullOrEmpty(home) ? null : new RootForms(Scalars(home));
        _library = library;
    }

    /// <summary>Sets the library root (null = none). <see cref="AppLog.Configure"/> sets it.</summary>
    public void SetLibrary(string? root)
    {
        lock (_gate) _library = root;
    }

    /// <summary>
    /// Adds secret keys (API key values), replaced with <c>&lt;redacted&gt;</c> wherever they occur, for good. Values
    /// shorter than 4 Unicode scalars are ignored. Thread-safe.
    /// </summary>
    public void Register(IEnumerable<string> literals)
    {
        var added = LiteralSet(literals);
        if (added.Count == 0) return;
        lock (_gate)
        {
            if (added.IsSubsetOf(_keys)) return;
            _keys.UnionWith(added);
            SortLiterals();
        }
    }

    /// <summary>
    /// Replaces the provider values replaced with <c>&lt;redacted&gt;</c> (custom provider base URLs, hosts and display
    /// names, header values) by <paramref name="literals"/>: a value no longer set, such as a prefix typed on the way to
    /// the full URL, stops counting. Values shorter than 4 Unicode scalars are ignored. Thread-safe.
    /// </summary>
    public void SetProviderLiterals(IEnumerable<string> literals)
    {
        var providers = LiteralSet(literals);
        lock (_gate)
        {
            if (providers.SetEquals(_providers)) return;
            _providers = providers;
            SortLiterals();
        }
    }

    /// <summary>The values of at least 4 Unicode scalars, normalized through <see cref="Scalars"/> (a lone surrogate reads as U+FFFD).</summary>
    private static HashSet<string> LiteralSet(IEnumerable<string> literals) =>
        new(literals.Select(Scalars).Where(l => l.Length >= 4).Select(Text), StringComparer.Ordinal);

    /// <summary>Rebuilds <see cref="_literals"/> from both sets; called under <see cref="_gate"/>.</summary>
    private void SortLiterals()
    {
        var sorted = _keys.Union(_providers, StringComparer.Ordinal).Select(Scalars).ToList();
        sorted.Sort((a, b) => a.Length != b.Length ? b.Length.CompareTo(a.Length) : a.AsSpan().SequenceCompareTo(b));
        _literals = [.. sorted];
    }

    /// <summary>The six steps of the contract: library root, URLs, literals, secret patterns, emails, paths.</summary>
    public string Redact(string text)
    {
        int[][] literals;
        string? library;
        lock (_gate)
        {
            literals = _literals;
            library = _library;
        }
        var t = new List<int>(Scalars(text));
        if (!string.IsNullOrEmpty(library)) t = ReplaceRoot(t, new RootForms(Scalars(library)), LibraryToken);
        t = Urls(t);
        foreach (var literal in literals) t = ReplaceAll(t, literal, RedactedToken);
        t = Secrets(t);
        t = Emails(t);
        t = Paths(t, _home);
        return Text(t);
    }

    /// <summary>
    /// <see cref="Redact"/>, then masks the values of the <c>.ips</c> identifier keys (<c>crashReporterKey</c>,
    /// <c>sleepWakeUUID</c>, <c>bootSessionUUID</c>, <c>deviceIdentifierForVendor</c>, <c>userID</c>) as <c>"&lt;redacted&gt;"</c>.
    /// </summary>
    public string RedactCrashReport(string text) => CrashKeys.Replace(Redact(text), "$1\"<redacted>\"");

    // Character classes (ASCII only)

    private static readonly int[] RedactedToken = Scalars("<redacted>");
    private static readonly int[] LibraryToken = Scalars("<library>");
    private static readonly int[] PathToken = Scalars("<path>");
    private static readonly int[] SchemeSeparator = Scalars("://");

    private static int[] Scalars(string s)
    {
        var list = new List<int>(s.Length);
        foreach (var rune in s.EnumerateRunes()) list.Add(rune.Value);
        return [.. list];
    }

    private static string Text(IEnumerable<int> t)
    {
        var builder = new StringBuilder();
        foreach (var c in t)
        {
            if (c < 0x10000) builder.Append((char)c);
            else builder.Append(char.ConvertFromUtf32(c));
        }
        return builder.ToString();
    }

    private static bool IsAlpha(int c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool IsAlnum(int c) => IsAlpha(c) || c is >= '0' and <= '9';
    /// <summary>A-Z a-z 0-9 _ -</summary>
    private static bool IsName(int c) => IsAlnum(c) || c is '_' or '-';
    private static bool IsSpace(int c) => c is ' ' or '\t' or '\r' or '\n';
    private static bool IsQuote(int c) => c is '"' or '\'' or '\u201C' or '\u201D';
    private static int Lower(int c) => c is >= 'A' and <= 'Z' ? c + 32 : c;

    /// <summary><paramref name="p"/> starts at <paramref name="i"/>, exact (or ASCII case-insensitive).</summary>
    private static bool Has(List<int> t, int i, int[] p, bool caseInsensitive = false)
    {
        if (i + p.Length > t.Count) return false;
        for (var k = 0; k < p.Length; k++)
        {
            var match = caseInsensitive ? Lower(t[i + k]) == Lower(p[k]) : t[i + k] == p[k];
            if (!match) return false;
        }
        return true;
    }

    /// <summary>Start of text or a non-name character before <paramref name="i"/>.</summary>
    private static bool NameBoundary(List<int> t, int i) => i == 0 || !IsName(t[i - 1]);

    private static void AddRange(List<int> output, List<int> t, int start, int end)
    {
        for (var k = start; k < end; k++) output.Add(t[k]);
    }

    private static List<int> ReplaceAll(List<int> t, int[] literal, int[] replacement)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            if (Has(t, i, literal))
            {
                output.AddRange(replacement);
                i += literal.Length;
            }
            else
            {
                output.Add(t[i]);
                i++;
            }
        }
        return output;
    }

    // Roots (library, home)

    /// <summary>
    /// The written forms of a root: Windows-style (<c>X:\</c> or <c>X:/</c>) as <c>\</c>, <c>/</c> and <c>\\</c>, matched
    /// ASCII case-insensitively; others as written and JSON-escaped (<c>\/</c>), matched exactly. Longest first.
    /// </summary>
    private sealed class RootForms
    {
        public RootForms(int[] r)
        {
            var windows = r.Length >= 3 && IsAlpha(r[0]) && r[1] == ':' && r[2] is '\\' or '/';
            List<int[]> list;
            if (windows)
            {
                var back = r.Select(c => c == '/' ? '\\' : c).ToArray();
                var slash = back.Select(c => c == '\\' ? '/' : c).ToArray();
                var escaped = back.SelectMany(c => c == '\\' ? new int[] { '\\', '\\' } : [c]).ToArray();
                list = [back, slash, escaped];
            }
            else
            {
                list = [r, r.SelectMany(c => c == '/' ? new int[] { '\\', '/' } : [c]).ToArray()];
            }
            // OrderByDescending is stable: equal lengths keep their order.
            Forms = [.. list.OrderByDescending(f => f.Length)];
            CaseInsensitive = windows;
        }

        public int[][] Forms { get; }
        public bool CaseInsensitive { get; }
    }

    /// <summary>Length of the root form at <paramref name="i"/> when the next character is the end or not A-Z a-z 0-9 _ - . ; else 0.</summary>
    private static int MatchRoot(List<int> t, int i, RootForms root)
    {
        foreach (var form in root.Forms)
        {
            if (!Has(t, i, form, root.CaseInsensitive)) continue;
            var j = i + form.Length;
            if (j == t.Count || !(IsName(t[j]) || t[j] == '.')) return form.Length;
        }
        return 0;
    }

    private static List<int> ReplaceRoot(List<int> t, RootForms root, int[] replacement)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            var n = MatchRoot(t, i, root);
            if (n > 0)
            {
                output.AddRange(replacement);
                i += n;
            }
            else
            {
                output.Add(t[i]);
                i++;
            }
        }
        return output;
    }

    /// <summary>
    /// <c>.&lt;ext&gt;</c> when the last component of <paramref name="run"/> has a '.' past its first character followed
    /// by 1-5 ASCII letters or digits, else empty.
    /// </summary>
    private static List<int> Ext(IReadOnlyList<int> run)
    {
        var start = 0;
        for (var k = run.Count - 1; k >= 0; k--)
        {
            if (run[k] is '/' or '\\')
            {
                start = k + 1;
                break;
            }
        }
        var dot = -1;
        for (var k = run.Count - 1; k >= start; k--)
        {
            if (run[k] == '.')
            {
                dot = k;
                break;
            }
        }
        if (dot <= start) return [];
        var length = run.Count - (dot + 1);
        if (length is < 1 or > 5) return [];
        for (var k = dot + 1; k < run.Count; k++) if (!IsAlnum(run[k])) return [];
        List<int> ext = ['.'];
        for (var k = dot + 1; k < run.Count; k++) ext.Add(run[k]);
        return ext;
    }

    // Step 2, URLs

    private static bool IsSchemeChar(int c) => IsAlnum(c) || c is '+' or '.' or '-';

    /// <summary>Index right after <c>scheme://</c> when one starts at <paramref name="i"/>, else -1.</summary>
    private static int SchemeEnd(List<int> t, int i)
    {
        if (!IsAlpha(t[i])) return -1;
        var j = i + 1;
        while (j < t.Count && IsSchemeChar(t[j])) j++;
        return Has(t, j, SchemeSeparator) ? j + 3 : -1;
    }

    private static List<int> Urls(List<int> t)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            var start = i == 0 || !IsSchemeChar(t[i - 1]) ? SchemeEnd(t, i) : -1;
            if (start < 0)
            {
                output.Add(t[i]);
                i++;
                continue;
            }
            var j = start;
            while (j < t.Count && !(IsSpace(t[j]) || IsQuote(t[j]) || t[j] == ')')) j++;
            var scheme = t.GetRange(i, start - 3 - i);
            var isFile = scheme.Select(Lower).SequenceEqual(Scalars("file"));
            var rest = t.GetRange(start, j - start);
            var cut = rest.FindIndex(c => c is '?' or '#');
            if (cut >= 0) rest = rest.GetRange(0, cut);
            // Userinfo up to the last '@' left, also when the password holds '/'.
            var at = isFile ? -1 : rest.LastIndexOf('@');
            if (at >= 0) rest = rest.GetRange(at + 1, rest.Count - at - 1);
            var slash = rest.IndexOf('/');
            var authority = slash >= 0 ? rest.GetRange(0, slash) : rest;
            var path = slash >= 0 ? rest.GetRange(slash, rest.Count - slash) : [];
            if (isFile)
            {
                output.AddRange(PathToken);
                output.AddRange(Ext(path));
            }
            else
            {
                // A ':' not followed by a port is what a password cut at its '?' or '#' leaves (u:p).
                var colon = authority.LastIndexOf(':');
                if (colon >= 0 && (colon == authority.Count - 1 || authority.Skip(colon + 1).Any(c => c is < '0' or > '9')))
                    authority = [.. RedactedToken];
                output.AddRange(scheme);
                output.AddRange(SchemeSeparator);
                output.AddRange(authority);
                output.AddRange(path);
            }
            i = j;
        }
        return output;
    }

    // Step 4, secret patterns

    private static readonly int[][] Headers =
    [
        .. new[]
        {
            "x-goog-api-key", "x-gladia-key", "xi-api-key", "x-api-key", "api-key", "authorization",
            "apikey", "accesstoken", "refreshtoken", "clientsecret", "password", "secret",
        }.Select(Scalars),
    ];
    private static readonly int[][] AuthWords = [.. new[] { "bearer", "token" }.Select(Scalars)];
    private static readonly int[][] QueryNames =
    [
        .. new[] { "api_key", "apikey", "accesstoken", "refreshtoken", "clientsecret", "password", "secret", "token", "key" }
            .Select(Scalars),
    ];
    private static readonly int[][] JsonNames =
    [
        .. new[] { "authorization", "apikey", "accesstoken", "refreshtoken", "clientsecret", "password", "secret", "token", "key" }
            .Select(Scalars),
    ];
    /// <summary>Also match right after '_' or '-', as the end of a compound name (<c>access_token</c>, <c>x-client-secret</c>).</summary>
    private static readonly int[][] CompoundWords = [.. new[] { "password", "secret", "token", "key" }.Select(Scalars)];
    private static readonly int[] SkDash = Scalars("sk-");
    private static readonly int[] SkUnderscore = Scalars("sk_");

    /// <summary>
    /// The first of <paramref name="names"/> (ASCII case-insensitive, after a name boundary) at <paramref name="i"/> directly
    /// followed by <paramref name="next"/>; with <paramref name="compound"/>, also one of <see cref="CompoundWords"/> right after '_' or '-'.
    /// </summary>
    private static int[]? Name(List<int> t, int i, int[][] names, int next, bool compound = false)
    {
        int[][] candidates;
        if (NameBoundary(t, i)) candidates = names;
        else if (compound && t[i - 1] is '_' or '-') candidates = CompoundWords;
        else return null;
        foreach (var name in candidates)
        {
            if (Has(t, i, name, caseInsensitive: true) && i + name.Length < t.Count && t[i + name.Length] == next) return name;
        }
        return null;
    }

    /// <summary>
    /// The value at <paramref name="j"/> in 4a and 4d as (start, end): the text inside a leading '"' or "'" (up to the same
    /// quote, CR or LF), else the run up to the first <paramref name="stop"/> character.
    /// </summary>
    private static (int Start, int End) ValueRange(List<int> t, int j, Func<int, bool> stop)
    {
        if (j < t.Count && t[j] is '"' or '\'')
        {
            var quote = t[j];
            var end = j + 1;
            while (end < t.Count && !(t[end] == quote || t[end] is '\r' or '\n')) end++;
            return (j + 1, end);
        }
        var k = j;
        while (k < t.Count && !stop(t[k])) k++;
        return (j, k);
    }

    private static List<int> Secrets(List<int> t) => JsonForms(QueryForms(SkTokens(AuthTokens(HeaderForms(t)))));

    /// <summary>4a: <c>x-api-key: value</c> and the other headers: the value up to CR, LF, a quote, ',' or ';', or a quoted value.</summary>
    private static List<int> HeaderForms(List<int> t)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            var header = Name(t, i, Headers, ':', compound: true);
            if (header is null)
            {
                output.Add(t[i]);
                i++;
                continue;
            }
            var j = i + header.Length + 1;
            while (j < t.Count && t[j] is ' ' or '\t') j++;
            var (start, end) = ValueRange(t, j, c => c is '\r' or '\n' or '"' or '\'' or ',' or ';');
            AddRange(output, t, i, start);
            if (end > start) output.AddRange(RedactedToken);
            i = end;
        }
        return output;
    }

    private static bool IsTokenChar(int c) => IsAlnum(c) || c is '.' or '_' or '~' or '+' or '/' or '=' or '-';

    /// <summary>4b: <c>Bearer &lt;token&gt;</c> / <c>Token &lt;token&gt;</c> with a token of at least 16 characters.</summary>
    private static List<int> AuthTokens(List<int> t)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            var word = Name(t, i, AuthWords, ' ');
            if (word is not null)
            {
                var j = i + word.Length;
                while (j < t.Count && t[j] == ' ') j++;
                var k = j;
                while (k < t.Count && IsTokenChar(t[k])) k++;
                if (k - j >= 16)
                {
                    AddRange(output, t, i, j);
                    output.AddRange(RedactedToken);
                    i = k;
                    continue;
                }
            }
            output.Add(t[i]);
            i++;
        }
        return output;
    }

    /// <summary>4c: lowercase <c>sk-</c> or <c>sk_</c> and at least 16 name characters.</summary>
    private static List<int> SkTokens(List<int> t)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            if ((Has(t, i, SkDash) || Has(t, i, SkUnderscore)) && NameBoundary(t, i))
            {
                var k = i + 3;
                while (k < t.Count && IsName(t[k])) k++;
                if (k - (i + 3) >= 16)
                {
                    output.AddRange(RedactedToken);
                    i = k;
                    continue;
                }
            }
            output.Add(t[i]);
            i++;
        }
        return output;
    }

    /// <summary>
    /// 4d: <c>api_key=</c>, <c>token=</c>, <c>password=</c> and the others: the value up to '&amp;', '#', whitespace, a quote
    /// or ')', or a quoted value.
    /// </summary>
    private static List<int> QueryForms(List<int> t)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            var query = Name(t, i, QueryNames, '=', compound: true);
            if (query is not null)
            {
                var (start, end) = ValueRange(
                    t, i + query.Length + 1, c => c is '&' or '#' or ')' || IsSpace(c) || IsQuote(c));
                if (end > start)
                {
                    AddRange(output, t, i, start);
                    output.AddRange(RedactedToken);
                    i = end;
                    continue;
                }
            }
            output.Add(t[i]);
            i++;
        }
        return output;
    }

    /// <summary>A 4e JSON name: as a whole one of <see cref="JsonNames"/>, or ending with '_' or '-' and one of <see cref="CompoundWords"/>.</summary>
    private static bool IsSecretJsonName(List<int> name)
    {
        if (JsonNames.Any(n => n.Length == name.Count && Has(name, 0, n, caseInsensitive: true))) return true;
        return CompoundWords.Any(word =>
        {
            var at = name.Count - word.Length;
            return at > 0 && name[at - 1] is '_' or '-' && Has(name, at, word, caseInsensitive: true);
        });
    }

    /// <summary>Index right after the value's opening quote when <c>"&lt;JSON name&gt;" : "</c> starts at <paramref name="i"/>, else -1.</summary>
    private static int JsonValueStart(List<int> t, int i)
    {
        if (t[i] != '"') return -1;
        var e = i + 1;
        while (e < t.Count && IsName(t[e])) e++;
        if (e == i + 1 || e >= t.Count || t[e] != '"' || !IsSecretJsonName(t.GetRange(i + 1, e - i - 1))) return -1;
        var j = e + 1;
        while (j < t.Count && t[j] is ' ' or '\t') j++;
        if (j >= t.Count || t[j] != ':') return -1;
        j++;
        while (j < t.Count && t[j] is ' ' or '\t') j++;
        if (j >= t.Count || t[j] != '"') return -1;
        return j + 1;
    }

    /// <summary>4e: <c>"api_key": "value"</c> and the other JSON names: the value up to an unescaped '"', CR or LF.</summary>
    private static List<int> JsonForms(List<int> t)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            var j = JsonValueStart(t, i);
            if (j >= 0)
            {
                var k = j;
                while (k < t.Count && t[k] is not ('"' or '\r' or '\n'))
                {
                    // A '\' skips the next character (so '\"' does not end the value), but never a line break.
                    k += t[k] == '\\' && k + 1 < t.Count && t[k + 1] is not ('\r' or '\n') ? 2 : 1;
                }
                if (k > j)
                {
                    AddRange(output, t, i, j);
                    output.AddRange(RedactedToken);
                    i = k;
                    continue;
                }
            }
            output.Add(t[i]);
            i++;
        }
        return output;
    }

    // Step 5, emails; .ips identifiers. ASCII classes only, no IgnoreCase, so no culture or Unicode folding.

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.CultureInvariant);

    private static readonly Regex CrashKeys = new(
        "(\"(?:crashReporterKey|sleepWakeUUID|bootSessionUUID|deviceIdentifierForVendor|userID)\"[ \\t]*:[ \\t]*)"
        + "(?:\"[^\"\\r\\n]*\"|-?[0-9]+)", RegexOptions.CultureInvariant);

    private static List<int> Emails(List<int> t) => new(Scalars(Email.Replace(Text(t), "<email>")));

    // Step 6, paths

    private static readonly int[][] Exempt =
    [
        .. new[]
        {
            "/System/", "/usr/lib/", "/Applications/EchoDiar.app/",
            @"\/System\/", @"\/usr\/lib\/", @"\/Applications\/EchoDiar.app\/",
        }.Select(Scalars),
    ];
    private static readonly int[][] Leads = [.. new[] { "/", "~/", @"\/" }.Select(Scalars)];

    private static bool PathStarts(List<int> t, int i, RootForms? home)
    {
        if (home is not null && MatchRoot(t, i, home) > 0) return true;
        if (IsAlpha(t[i]) && i + 2 < t.Count && t[i + 1] == ':' && t[i + 2] is '\\' or '/' && (i == 0 || !IsAlnum(t[i - 1])))
            return true;
        if (!(i == 0 || IsSpace(t[i - 1]) || IsQuote(t[i - 1]) || t[i - 1] is '(' or '=')) return false;
        if (Exempt.Any(e => Has(t, i, e))) return false;
        if (IsUnc(t, i, 2) || IsUnc(t, i, 1)) return true;
        var lead = Leads.FirstOrDefault(l => Has(t, i, l));
        if (lead is null) return false;
        var next = i + lead.Length;
        return next < t.Count && !IsSpace(t[next]);
    }

    /// <summary>
    /// (d) A UNC path, <c>\\server\s…</c> (<paramref name="n"/> = 1) or JSON-escaped <c>\\\\server\\s…</c> (<paramref name="n"/> = 2,
    /// every '\' doubled): a server of name characters, '.', '?' or '$' (so <c>\\?\</c> and <c>\\.\</c> count), a separator,
    /// then neither whitespace, '\' nor the end.
    /// </summary>
    private static bool IsUnc(List<int> t, int i, int n)
    {
        bool Backslashes(int at, int count)
        {
            if (at + count > t.Count) return false;
            for (var k = at; k < at + count; k++) if (t[k] != '\\') return false;
            return true;
        }
        if (!Backslashes(i, 2 * n)) return false;
        var server = i + 2 * n;
        var j = server;
        while (j < t.Count && (IsName(t[j]) || t[j] is '.' or '?' or '$')) j++;
        if (j == server || !Backslashes(j, n)) return false;
        j += n;
        return j < t.Count && !IsSpace(t[j]) && t[j] != '\\';
    }

    private static int PathEnd(List<int> t, int i)
    {
        int? close = i > 0 && IsQuote(t[i - 1]) ? (t[i - 1] == '\u201C' ? '\u201D' : t[i - 1]) : null;
        var j = i;
        while (j < t.Count)
        {
            var c = t[j];
            if (c is '\r' or '\n') break;
            if (close is { } closing)
            {
                if (c == closing) break;
            }
            else if (c == ':' && j + 1 < t.Count && t[j + 1] == ' ')
            {
                break;
            }
            j++;
        }
        return j;
    }

    private static List<int> Paths(List<int> t, RootForms? home)
    {
        var output = new List<int>(t.Count);
        var i = 0;
        while (i < t.Count)
        {
            if (PathStarts(t, i, home))
            {
                var j = PathEnd(t, i);
                output.AddRange(PathToken);
                output.AddRange(Ext(t.GetRange(i, j - i)));
                // A path start is never a terminator, so j > i; the guard keeps a malformed home from looping.
                i = Math.Max(j, i + 1);
            }
            else
            {
                output.Add(t[i]);
                i++;
            }
        }
        return output;
    }
}
