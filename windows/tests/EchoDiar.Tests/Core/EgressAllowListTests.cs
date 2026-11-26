using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace EchoDiar.Tests.Core;

/// <summary>
/// Port of macOS EgressAllowListTests: a source scan behind Offline mode (<c>NetworkPolicy</c>). Every file under
/// <c>windows/src</c> (<c>obj</c> and <c>bin</c> folders left out) that names a network type or builds a client, handler or
/// socket must be listed here with the gate that covers it, so a new request site fails here until it goes through a gate.
/// Comments are stripped before matching (string contents are kept, so a token inside a string still counts).
/// <list type="bullet">
/// <item>Tier 1, network type names, as whole identifiers (a letter, digit or <c>_</c> on either side means another name:
/// <c>HttpClient</c> does not match <c>HttpClientHandler</c> or <c>IHttpClientFactory</c>, each listed type is its own
/// token). Type names, not constructions, because a target-typed <c>new(...)</c> does not name its type.</item>
/// <item>Tier 2, construction sites (<c>new HttpClient</c>, <c>WebRequest.Create</c>, ...), allowed in three files only.
/// Whitespace and line breaks between the parts are ignored. Tier 2 cannot see a target-typed <c>HttpClient x = new();</c>
/// or a fully qualified <c>new System.Net.Http.HttpClient</c>; tier 1 still flags such a file when it is not listed, but in
/// a tier-1-only file it goes unseen.</item>
/// </list>
/// A source scan cannot see egress that does not appear as these tokens:
/// <list type="bullet">
/// <item>CLI processes (they reach the network themselves; gated in <c>CLIRunner.RunAsync</c>).</item>
/// <item><c>foundry service status</c>, run by <c>LocalHostDiscovery</c>: a local status query; what the foundry program
/// itself does is outside our control.</item>
/// <item><c>&lt;cli&gt; --version</c> probes in <c>ShellEnvironment</c> (local).</item>
/// <item>Windows Store and App Installer update checks (gated in <c>Updater.cs</c> (<c>NetworkPolicy.Offline</c>); the
/// OnLaunch checks in <c>windows/EchoDiar.appinstaller</c> are run by Windows and cannot be gated).</item>
/// <item>Phi Silica <c>LanguageModel.EnsureReadyAsync</c> (<c>WindowsAIProvider.cs</c>; may download through Windows):
/// refused while Offline mode is on (gate in <c>WindowsAIProvider.RunAsync</c>).</item>
/// <item><c>Windows.System.Launcher.LaunchUriAsync</c> (opens the user's browser on an explicit click).</item>
/// </list>
/// </summary>
public sealed class EgressAllowListTests
{
    private const string Src = "windows/src/";
    private const string AI = Src + "EchoDiar.AI/";
    private const string Cloud = AI + "Cloud/";

    private const string ProviderClient =
        "_http = ProviderHttp.Client(handler): RedirectGuard.SendAsync checks the request and each redirect target";

    /// <summary>Files that may name a network type, each with the gate that covers it.</summary>
    private static readonly Dictionary<string, string> TypeNames = new()
    {
        [AI + "LLMProvider.cs"] =
            "ProviderHttp.Client wraps every transport in RedirectGuard (CheckPolicy on the request, NetworkPolicy.Allows on redirects)",
        [AI + "AnthropicClient.cs"] = ProviderClient,
        [AI + "OpenAICompatibleClient.cs"] = ProviderClient,
        [Cloud + "AssemblyAITranscriber.cs"] = ProviderClient,
        [Cloud + "DeepgramTranscriber.cs"] = ProviderClient,
        [Cloud + "ElevenLabsTranscriber.cs"] = ProviderClient,
        [Cloud + "GeminiAudioTranscriber.cs"] = ProviderClient,
        [Cloud + "GladiaTranscriber.cs"] = ProviderClient,
        [Cloud + "OpenAICompatibleTranscriber.cs"] = ProviderClient,
        [Cloud + "SonioxTranscriber.cs"] = ProviderClient,
        [Cloud + "SpeechmaticsTranscriber.cs"] = ProviderClient,
        [Cloud + "XAITranscriber.cs"] = ProviderClient,
        [Cloud + "CloudRealtime.cs"] =
            "RealtimeConnection.ConnectAsync: CheckPolicy, SharedInvoker without redirects; SocketUrlAsync uses ProviderHttp.Client",
        [Src + "EchoDiar.Transcribe/RealtimeLiveStream.cs"] =
            "takes an invoker test seam only; connects through RealtimeConnection.SocketUrlAsync / ConnectAsync",
        [Src + "EchoDiar.Transcribe/ModelStore.cs"] = "takes the injected client; listing pages and file fetches go through ModelStore.CheckPolicy",
        [Src + "EchoDiar.App/Services/AppServices.cs"] = "builds ModelStore's client; every request on it goes through ModelStore.CheckPolicy",
    };

    /// <summary>Files that may build a client, handler or socket, each with its gate.</summary>
    private static readonly Dictionary<string, string> Constructions = new()
    {
        [AI + "LLMProvider.cs"] = "ProviderHttp.Shared / Wrap: new(new RedirectGuard(...)) over a no-redirect SocketsHttpHandler",
        [Cloud + "CloudRealtime.cs"] = "ClientWebSocket and SharedInvoker in RealtimeConnection.ConnectAsync, after ProviderHttp.CheckPolicy",
        [Src + "EchoDiar.App/Services/AppServices.cs"] =
            "ModelStore's HttpClient over a no-redirect SocketsHttpHandler; ModelStore.CheckPolicy before every request and redirect",
    };

    private static readonly string[] NetworkTypes =
    [
        "HttpClient", "HttpClientHandler", "SocketsHttpHandler", "HttpMessageInvoker", "ClientWebSocket", "TcpClient",
        "UdpClient", "WebClient", "WebRequest",
    ];

    private static readonly string[] ConstructedTypes =
    [
        "HttpClient", "SocketsHttpHandler", "HttpClientHandler", "HttpMessageInvoker", "ClientWebSocket", "TcpClient",
        "UdpClient",
    ];

    private sealed record Pattern(string Token, Regex Regex);

    private sealed record Rule(string Name, Pattern[] Patterns, IReadOnlySet<string> Allowed);

    /// <summary>A token as a whole identifier: no identifier character right before or after it.</summary>
    private static Pattern Identifier(string token) =>
        new(token, new($@"(?<!\w){Regex.Escape(token)}(?!\w)", RegexOptions.CultureInvariant));

    /// <summary>
    /// A construction written as <paramref name="regex"/> (whole identifiers, any whitespace or line break between the
    /// parts), so <c>new  HttpClient (</c> matches <c>new HttpClient</c>.
    /// </summary>
    private static Pattern Construction(string token, string regex) =>
        new(token, new($@"(?<!\w){regex}(?!\w)", RegexOptions.CultureInvariant));

    private static readonly Rule[] Rules =
    [
        new("tier 1: network type outside the allow-list",
            NetworkTypes.Select(Identifier).ToArray(),
            TypeNames.Keys.ToHashSet()),
        new("tier 2: client, handler or socket built outside the allow-list",
            ConstructedTypes.Select(type => Construction("new " + type, $@"new\s+{type}"))
                .Append(Construction("WebRequest.Create", @"WebRequest\s*\.\s*Create"))
                .Append(Construction("new(new RedirectGuard", @"new\s*\(\s*new\s+RedirectGuard"))
                .ToArray(),
            Constructions.Keys.ToHashSet()),
    ];

    public sealed record Violation(string Path, int Line, string Token, string Rule)
    {
        public override string ToString() => $"{Path}:{Line}: {Token} ({Rule})";
    }

    /// <summary>
    /// Violations in one file's source; <paramref name="path"/> is relative to the checkout root, with <c>/</c>. Pure, so a
    /// synthetic line can be checked without editing a real file.
    /// </summary>
    internal static List<Violation> Violations(string path, string source)
    {
        var code = WithoutComments(source).Code;
        var found = new List<Violation>();
        foreach (var rule in Rules.Where(rule => !rule.Allowed.Contains(path)))
            foreach (var pattern in rule.Patterns)
                foreach (Match match in pattern.Regex.Matches(code))
                    found.Add(new(path, LineOf(code, match.Index), pattern.Token, rule.Name));
        return found.OrderBy(v => v.Line).ToList();
    }

    private static int LineOf(string code, int index) => code.AsSpan(0, index).Count('\n') + 1;

    private enum Kind { Code, Regular, Verbatim, Raw }

    /// <summary>One nesting level: code (an interpolation hole when not the bottom one) or a string literal.</summary>
    private sealed class Frame(Kind kind, bool interpolated = false, int quotes = 0, int dollars = 0)
    {
        public Kind Kind { get; } = kind;
        public bool Interpolated { get; } = interpolated;
        public int Quotes { get; } = quotes;
        public int Dollars { get; } = dollars;
        public int Braces { get; set; }
    }

    /// <summary>
    /// <paramref name="source"/> with its <c>//</c>, <c>///</c> and <c>/* */</c> comments blanked out (line breaks kept, so
    /// line numbers stay), and whether the scan ended back in plain code (false means the scanner lost track of a literal).
    /// Understands regular, verbatim (<c>@"..."</c>, <c>""</c> escape), interpolated (<c>$"..{hole}.."</c>, holes scanned
    /// as code) and raw (<c>"""..."""</c>, <c>$$"""</c>) strings and char literals (<c>'"'</c>, <c>'\''</c>).
    /// </summary>
    internal static (string Code, bool Balanced) WithoutComments(string source)
    {
        var text = new StringBuilder(source);
        var stack = new Stack<Frame>();
        stack.Push(new Frame(Kind.Code));
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            var frame = stack.Peek();
            switch (frame.Kind)
            {
                case Kind.Code:
                    if (c == '/' && next == '/')
                    {
                        while (i < source.Length && source[i] != '\n') text[i++] = ' ';
                    }
                    else if (c == '/' && next == '*')
                    {
                        var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        end = end < 0 ? source.Length : end + 2;
                        for (; i < end; i++) if (source[i] != '\n') text[i] = ' ';
                    }
                    else if (c == '\'')
                    {
                        i++;
                        while (i < source.Length && source[i] != '\'' && source[i] != '\n') i += source[i] == '\\' ? 2 : 1;
                        i++;
                    }
                    else if (c is '"' or '$' or '@' && StringStart(source, i) is { } start)
                    {
                        stack.Push(start.Frame);
                        i += start.Length;
                    }
                    else if (c == '{')
                    {
                        frame.Braces++;
                        i++;
                    }
                    else if (c == '}' && frame.Braces == 0 && stack.Count > 1)
                    {
                        stack.Pop();
                        i++;
                    }
                    else
                    {
                        if (c == '}') frame.Braces--;
                        i++;
                    }
                    break;
                case Kind.Regular:
                    if (c == '\\') i += 2;
                    else if (c is '"' or '\n') { stack.Pop(); i++; }
                    else i += OpenHole(source, i, frame, stack);
                    break;
                case Kind.Verbatim:
                    if (c == '"' && next == '"') i += 2;
                    else if (c == '"') { stack.Pop(); i++; }
                    else i += OpenHole(source, i, frame, stack);
                    break;
                case Kind.Raw:
                    var run = Run(source, i, '"');
                    if (run >= frame.Quotes) { stack.Pop(); i += run; }
                    else if (run > 0) i += run;
                    else i += OpenHole(source, i, frame, stack);
                    break;
            }
        }
        return (text.ToString(), stack.Count == 1 && stack.Peek().Braces == 0);
    }

    /// <summary>The length of the opener and the string frame when a string literal starts at <paramref name="i"/>.</summary>
    private static (int Length, Frame Frame)? StringStart(string source, int i)
    {
        var j = i;
        var dollars = 0;
        var verbatim = false;
        for (; j < source.Length && source[j] is '$' or '@'; j++)
        {
            if (source[j] == '$') dollars++;
            else verbatim = true;
        }
        if (j >= source.Length || source[j] != '"') return null;
        var quotes = Run(source, j, '"');
        if (quotes >= 3) return (j - i + quotes, new Frame(Kind.Raw, dollars > 0, quotes, dollars));
        return (j - i + 1, new Frame(verbatim ? Kind.Verbatim : Kind.Regular, dollars > 0, dollars: dollars));
    }

    /// <summary>
    /// How far to move inside a string at <paramref name="i"/>: a hole opener (<c>{</c>, or as many braces as the raw
    /// string's <c>$</c> count) pushes a code frame; doubled braces in a one-<c>$</c> string are literal.
    /// </summary>
    private static int OpenHole(string source, int i, Frame frame, Stack<Frame> stack)
    {
        if (!frame.Interpolated || source[i] != '{') return 1;
        var braces = Run(source, i, '{');
        if (frame.Kind != Kind.Raw)
        {
            if (braces >= 2) return 2;
            stack.Push(new Frame(Kind.Code));
            return 1;
        }
        if (braces >= frame.Dollars) stack.Push(new Frame(Kind.Code));
        return braces;
    }

    private static int Run(string source, int i, char c)
    {
        var j = i;
        while (j < source.Length && source[j] == c) j++;
        return j - i;
    }

    /// <summary>The checkout root: <c>&lt;root&gt;/windows/tests/EchoDiar.Tests/Core/&lt;file&gt;</c>.</summary>
    private static string Root([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "..", ".."));

    /// <summary>Every <c>.cs</c> file under <c>windows/src</c> except in <c>obj</c> and <c>bin</c>, keyed by its path from the root.</summary>
    private static Dictionary<string, string> Sources()
    {
        var root = Root();
        var src = Path.Combine(root, "windows", "src");
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(file => (File: file, Path: Path.GetRelativePath(root, file).Replace('\\', '/')))
            .Where(entry => !entry.Path.Split('/').Any(part => part is "obj" or "bin"))
            .ToDictionary(entry => entry.Path, entry => File.ReadAllText(entry.File));
    }

    [Fact]
    public void SourcesHaveNoUngatedEgress()
    {
        var files = Sources();
        Assert.True(files.Count > 0, "No source files found under windows/src.");

        // A renamed or moved allow-listed file must fail here, not silently drop out of the list.
        var missing = TypeNames.Keys.Union(Constructions.Keys).Where(path => !files.ContainsKey(path)).Order().ToList();
        Assert.True(missing.Count == 0, $"Allow-listed files not found: {string.Join(", ", missing)}");

        // A scanner that loses track of a literal hides the rest of a file; each must end back in plain code.
        var unbalanced = files.Keys.Where(path => !WithoutComments(files[path]).Balanced).Order().ToList();
        Assert.True(unbalanced.Count == 0, $"Comment stripping lost track of a literal in: {string.Join(", ", unbalanced)}");

        // Each allow-listed file still needs its entry (no stale entries): it must contain a token of that tier.
        var stale = Rules.SelectMany(rule => rule.Allowed
                .Where(path => files.TryGetValue(path, out var source)
                               && !rule.Patterns.Any(p => p.Regex.IsMatch(WithoutComments(source).Code)))
                .Select(path => $"{path} ({rule.Name})"))
            .Order().ToList();
        Assert.True(stale.Count == 0, $"Allow-listed without a matching token: {string.Join(", ", stale)}");

        var violations = files.Keys.Order().SelectMany(path => Violations(path, files[path])).ToList();
        Assert.True(violations.Count == 0, $"Ungated egress:\n{string.Join("\n", violations)}");
    }

    [Fact]
    public void MatcherFlagsConstructionOutsideAllowList()
    {
        var path = AI + "Synthetic.cs";
        var found = Violations(path, "var client = new HttpClient();");
        Assert.Contains(found, v => v.Token == "new HttpClient" && v.Line == 1 && v.Path == path);
        Assert.Contains(found, v => v.Token == "HttpClient" && v.Rule.StartsWith("tier 1"));
        Assert.Equal($"{path}:1: new HttpClient (tier 2: client, handler or socket built outside the allow-list)",
            found.Single(v => v.Token == "new HttpClient").ToString());

        Assert.Empty(Violations(Src + "EchoDiar.App/Services/AppServices.cs", "var client = new HttpClient();"));
        // A tier-1-only file may name the type but not build it.
        var transcriber = Violations(Cloud + "DeepgramTranscriber.cs", "var client = new HttpClient();");
        Assert.Equal("new HttpClient", Assert.Single(transcriber).Token);
    }

    [Theory]
    [InlineData("var c = new  HttpClient ();", "new HttpClient")]
    [InlineData("var c = new\n    HttpClient();", "new HttpClient")]
    [InlineData("var r = WebRequest . Create(u);", "WebRequest.Create")]
    [InlineData("HttpClient Make(HttpMessageHandler t) => new (new RedirectGuard(t));", "new(new RedirectGuard")]
    [InlineData("var s = new System.Net.WebSockets.ClientWebSocket();", "ClientWebSocket")]
    public void MatcherFlagsTokenVariants(string source, string token)
    {
        var found = Violations(AI + "Synthetic.cs", source);
        Assert.Contains(found, v => v.Token == token && v.Line == 1);
    }

    [Theory]
    [InlineData("var f = HttpClientFactory.Create();")]
    [InlineData("IHttpClient client = Make();")]
    [InlineData("var k = new RealtimeKeepAlive(new RealtimeMessage.Text(\"ping\"));")]
    [InlineData("RealtimeKeepAlive? KeepAlive => new(new RealtimeMessage.Text(\"x\"), TimeSpan.Zero);")]
    public void MatcherMatchesWholeIdentifiersOnly(string source)
    {
        Assert.Empty(Violations(AI + "Synthetic.cs", source));
    }

    [Theory]
    // Comments are ignored.
    [InlineData("// var c = new HttpClient();")]
    [InlineData("var a = 1; /// see <see cref=\"HttpClient\"/>")]
    [InlineData("var a = /* new HttpClient() */ 1;")]
    [InlineData("/*\n new TcpClient()\n*/ var a = 1;")]
    public void MatcherIgnoresComments(string source)
    {
        Assert.Empty(Violations(AI + "Synthetic.cs", source));
    }

    [Theory]
    // A `//` inside a literal does not start a comment, so the token after it still counts.
    [InlineData("var u = \"https://x.y\"; var c = new HttpClient();")]
    [InlineData("var q = \"a\\\"//b\"; var c = new HttpClient();")]
    [InlineData("var p = @\"C:\\\"; var u = \"//\"; var c = new HttpClient();")]
    [InlineData("var p = @\"say \"\"//\"\" \"; var c = new HttpClient();")]
    [InlineData("var s = $\"{a}//{b}\"; var c = new HttpClient();")]
    [InlineData("var s = $\"{(x ? \"a\" : \"}\")}//\"; var c = new HttpClient();")]
    [InlineData("var s = $@\"{a}\\//\"; var c = new HttpClient();")]
    [InlineData("var q = '\"'; var u = \"//\"; var c = new HttpClient();")]
    [InlineData("var q = '\\''; var u = \"//\"; var c = new HttpClient();")]
    [InlineData("var r = \"\"\"\n  a \" // \"\" b\n  \"\"\"; var c = new HttpClient();")]
    [InlineData("var r = $$\"\"\"\n  {x} {{y}} //\n  \"\"\"; var c = new HttpClient();")]
    public void MatcherSeesTokensAfterLiterals(string source)
    {
        var found = Violations(AI + "Synthetic.cs", source);
        Assert.Contains(found, v => v.Token == "new HttpClient");
        Assert.True(WithoutComments(source).Balanced);
    }

    [Fact]
    public void MatcherKeepsLineNumbersAcrossBlockComments()
    {
        var source = "/* line 1\n new HttpClient()\n line 3 */\nvar a = 1;\nvar c = new HttpClient();";
        var found = Violations(AI + "Synthetic.cs", source);
        Assert.Equal(5, Assert.Single(found, v => v.Token == "new HttpClient").Line);
    }
}
