using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using EchoDiar.Linux.Core.Update;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace EchoDiar.Linux.Tests.Update;

// Guards what an update may run: only a feed signed with the app's key is parsed, only a newer version from the release
// downloads is offered, and only the file the feed names passes. Every refusal is a result, never an exception.
public sealed class UpdateFeedTests
{
    private const string Base = UpdateFeed.ProductionAssetBase;
    private const string Notes = "https://github.com/Coprimal/EchoDiar/releases/tag/v1.9.0";

    private static readonly Ed25519PrivateKeyParameters Key = NewKey();

    private static readonly string Hash = new('a', 64);

    private static readonly string ValidFeed = $$"""
        {
          "version": "1.9.0",
          "build": 26,
          "pub_date": "2026-12-15T10:00:00Z",
          "notes_url": "{{Notes}}",
          "assets": {
            "x86_64": { "url": "{{Base}}v1.9.0/EchoDiar-1.9.0-x86_64.AppImage", "sha256": "{{Hash}}", "size": 200 },
            "aarch64": { "url": "{{Base}}v1.9.0/EchoDiar-1.9.0-aarch64.AppImage", "sha256": "{{Hash}}", "size": 100 }
          }
        }
        """;

    [Theory]
    [InlineData("x86_64", 200)]
    [InlineData("aarch64", 100)]
    public void AValidFeedOffersTheArchitecturesDownload(string architecture, long size) =>
        Assert.Equal(
            new UpdateFeedOffer(
                new Version(1, 9, 0), 26, new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero), new Uri(Notes),
                new Uri($"{Base}v1.9.0/EchoDiar-1.9.0-{architecture}.AppImage"), Hash, size),
            Read(ValidFeed, architecture: architecture));

    [Fact]
    public void ASignatureThatIsNotTheKeysIsRefusedBeforeTheFeedIsParsed()
    {
        var feed = Encoding.UTF8.GetBytes(ValidFeed);
        var signature = Convert.ToBase64String(Sign(Key, feed));
        Assert.IsType<UpdateFeedOffer>(Read(feed, signature));
        Assert.IsType<UpdateFeedOffer>(Read(feed, signature + "\r\n"));

        var tampered = feed.ToArray();
        tampered[^1] = (byte)' ';
        AssertRejected(UpdateFeedError.BadSignature, Read(tampered, signature));
        AssertRejected(UpdateFeedError.BadSignature, Read("not JSON"u8.ToArray(), signature));
        AssertRejected(UpdateFeedError.BadSignature, Read(feed, Convert.ToBase64String(Sign(NewKey(), feed))));
        foreach (var bad in new[]
                 {
                     "", "\n", "not base64", signature[..^4], signature + "AAAA", "\n" + signature,
                     signature.Insert(40, "\n"), Convert.ToBase64String(new byte[64]),
                 })
            AssertRejected(UpdateFeedError.BadSignature, Read(feed, bad));
    }

    [Fact]
    public void AnOversizeFeedIsRefused()
    {
        Assert.IsType<UpdateFeedOffer>(Read(ValidFeed.PadRight(UpdateFeed.MaxFeedBytes)));
        AssertRejected(UpdateFeedError.TooLarge, Read(ValidFeed.PadRight(UpdateFeed.MaxFeedBytes + 1)));
    }

    // A field's JSON replaced (null: removed), in a feed signed with the right key.
    [Theory]
    [InlineData("version", null)]
    [InlineData("version", "1.9")]
    [InlineData("version", "\"1.9\"")]
    [InlineData("version", "\"1.9.0.0\"")]
    [InlineData("version", "\"1.9.0-beta\"")]
    [InlineData("version", "\"1.+9.0\"")]
    [InlineData("version", "\" 1.9.0\"")]
    [InlineData("version", "\"01.9.0\"")]
    [InlineData("version", "\"1.9.99999999999\"")]
    [InlineData("version", "\"\\ud800\"")]
    [InlineData("build", null)]
    [InlineData("build", "\"26\"")]
    [InlineData("build", "0")]
    [InlineData("pub_date", null)]
    [InlineData("pub_date", "\"yesterday\"")]
    [InlineData("notes_url", null)]
    [InlineData("notes_url", "1")]
    [InlineData("assets", null)]
    [InlineData("assets", "[]")]
    [InlineData("assets.x86_64", "null")]
    [InlineData("assets.x86_64.url", null)]
    [InlineData("assets.x86_64.url", "null")]
    [InlineData("assets.x86_64.sha256", null)]
    [InlineData("assets.x86_64.sha256", "\"abc\"")]
    [InlineData("assets.x86_64.sha256", "\"gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"")]
    [InlineData("assets.x86_64.size", null)]
    [InlineData("assets.x86_64.size", "\"200\"")]
    [InlineData("assets.x86_64.size", "0")]
    [InlineData("assets.x86_64.size", "-1")]
    [InlineData("assets.x86_64.size", "1.5")]
    [InlineData("assets.x86_64.size", "2147483649")]
    [InlineData("assets.x86_64.size", "99999999999999999999")]
    public void ASignedFeedOutsideTheSchemaIsMalformed(string field, string? json) =>
        AssertRejected(UpdateFeedError.Malformed, Read(With(field, json)));

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{} {}")]
    public void ASignedFeedThatIsNotOneObjectIsMalformed(string feed) =>
        AssertRejected(UpdateFeedError.Malformed, Read(feed));

    [Theory]
    [InlineData("\"build\": 26", "\"build\": 26, \"build\": 27")]
    [InlineData("\"build\": 26", "\"build\": 26, \"\\u0062uild\": 27")]
    [InlineData("\"size\": 200", "\"size\": 200, \"size\": 200")]
    public void ARepeatedKeyIsMalformed(string text, string repeated) =>
        AssertRejected(UpdateFeedError.Malformed, Read(ValidFeed.Replace(text, repeated)));

    [Fact]
    public void UnknownFieldsAreIgnoredAndAMissingArchitectureIsSaid()
    {
        Assert.IsType<UpdateFeedOffer>(Read(With("assets.x86_64.extra", "{\"a\":1}")));
        AssertRejected(UpdateFeedError.NoAssetForArchitecture, Read(With("assets.x86_64", null)));
        Assert.IsType<UpdateFeedOffer>(Read(ValidFeed, architecture: UpdateFeed.CurrentArchitecture));
    }

    [Theory]
    [InlineData("http://github.com/Coprimal/EchoDiar/releases/download/v1.9.0/a.AppImage")]
    [InlineData("https://evil.example/Coprimal/EchoDiar/releases/download/v1.9.0/a.AppImage")]
    [InlineData("https://github.com.evil.example/Coprimal/EchoDiar/releases/download/v1.9.0/a.AppImage")]
    [InlineData("https://github.com@evil.example/Coprimal/EchoDiar/releases/download/v1.9.0/a.AppImage")]
    [InlineData("https://github.com/Other/EchoDiar/releases/download/v1.9.0/a.AppImage")]
    [InlineData("https://github.com/coprimal/EchoDiar/releases/download/v1.9.0/a.AppImage")]
    [InlineData(Base)]
    [InlineData(Base + "v1.9.0/")]
    [InlineData(Base + "/a.AppImage")]
    [InlineData(Base + "../../../../Other/a.AppImage")]
    [InlineData(Base + "v1.9.0/./a.AppImage")]
    [InlineData(Base + "%2e%2e/%2E%2E/a.AppImage")]
    [InlineData(Base + "..%2fa.AppImage")]
    [InlineData(Base + "..\\a.AppImage")]
    [InlineData(Base + "v1.9.0/a.AppImage?x=1")]
    [InlineData(Base + "v1.9.0/a.AppImage#x")]
    [InlineData(Base + "v1.9.0/a.AppImage\n")]
    public void ADownloadOutsideTheAssetBaseIsForeign(string url) =>
        AssertRejected(UpdateFeedError.ForeignAssetUrl, Read(With("assets.x86_64.url", JsonValue.Create(url).ToJsonString())));

    [Fact]
    public void ATestOverrideReplacesTheAssetBaseAndABadOneIsRefused()
    {
        const string server = "http://192.168.128.1:8765/";
        var feed = With("assets.x86_64.url", $"\"{server}a.AppImage\"");
        Assert.IsType<UpdateFeedOffer>(Read(feed, assetBase: server));
        AssertRejected(UpdateFeedError.ForeignAssetUrl, Read(ValidFeed, assetBase: server));

        // A base must be absolute and end in its slash.
        foreach (var bad in new[] { "", "a/", "http://192.168.128.1:8765", server + "a" })
            AssertRejected(UpdateFeedError.BadConfiguration, Read(feed, assetBase: bad));
        foreach (var bad in new[] { "", "not base64", "AAAA", Convert.ToBase64String(Enumerable.Repeat((byte)0xff, 32).ToArray()) })
            AssertRejected(UpdateFeedError.BadConfiguration, Read(feed, publicKey: bad, assetBase: server));
    }

    // Not worth losing an update for: the offer stands, without the link.
    [Theory]
    [InlineData("https://echodiar.coprimal.dev/changelog.html#v1.9.0", true)]
    [InlineData("http://github.com/Coprimal/EchoDiar", false)]
    [InlineData("https://evil.example/", false)]
    [InlineData("https://github.com.evil.example/", false)]
    [InlineData("https://github.com@evil.example/", false)]
    [InlineData("https://user@github.com/", false)]
    [InlineData("https://github.com:8443/", false)]
    [InlineData("https://github.com\\@evil.example/", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    public void ANotesLinkOutsideTheProjectsHostsIsDropped(string url, bool kept)
    {
        var offer = Assert.IsType<UpdateFeedOffer>(Read(With("notes_url", JsonValue.Create(url).ToJsonString())));
        Assert.Equal(kept ? url : null, offer.NotesUrl?.AbsoluteUri);
    }

    [Theory]
    [InlineData("1.9.0", "1.8.10", true)]
    [InlineData("1.10.0", "1.9.0.0", true)]
    [InlineData("2.0.0", "1.99.99.0", true)]
    [InlineData("1.9.0", "1.9.0.0", false)] // the app's own version has four parts
    [InlineData("1.9.0", "1.9.0", false)]
    [InlineData("1.9.0", "1.10.0.0", false)]
    [InlineData("1.9.9", "1.9.10.0", false)]
    [InlineData("1.9.9", "2.0.0.0", false)]
    public void OnlyANewerVersionIsOffered(string version, string running, bool offered)
    {
        var result = Read(With("version", $"\"{version}\""), running: running);
        if (offered) Assert.Equal(new Version(version), Assert.IsType<UpdateFeedOffer>(result).Version);
        else Assert.IsType<UpdateFeedUpToDate>(result);
    }

    [Fact]
    public async Task OnlyTheFileTheFeedNamesPasses()
    {
        var file = RandomNumberGenerator.GetBytes(200_000);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(file));

        Assert.Equal(UpdateDownloadCheck.Ok, await Check(file, sha256, file.Length));
        Assert.Equal(UpdateDownloadCheck.Ok, await Check(file, sha256.ToUpperInvariant(), file.Length));
        Assert.Equal(UpdateDownloadCheck.WrongSize, await Check(file, sha256, file.Length - 1));
        Assert.Equal(UpdateDownloadCheck.WrongSize, await Check(file, sha256, file.Length + 1));
        file[^1] ^= 1;
        Assert.Equal(UpdateDownloadCheck.WrongHash, await Check(file, sha256, file.Length));

        static Task<UpdateDownloadCheck> Check(byte[] file, string sha256, long size) => UpdateFeed.CheckDownloadAsync(
            new MemoryStream(file),
            new UpdateFeedOffer(new Version(1, 9, 0), 26, default, null, new Uri(Base), sha256, size),
            TestContext.Current.CancellationToken);
    }

    // A typo in the constant would leave every installed copy without updates.
    [Fact]
    public void TheProductionKeyIsAUsableKey()
    {
        Assert.Equal(32, Convert.FromBase64String(UpdateFeed.ProductionPublicKey).Length);
        AssertRejected(UpdateFeedError.BadSignature, Read(ValidFeed, publicKey: UpdateFeed.ProductionPublicKey));
    }

    private static Ed25519PrivateKeyParameters NewKey() =>
        new(RandomNumberGenerator.GetBytes(Ed25519PrivateKeyParameters.KeySize));

    private static byte[] Sign(Ed25519PrivateKeyParameters key, byte[] feed)
    {
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, key);
        signer.BlockUpdate(feed, 0, feed.Length);
        return signer.GenerateSignature();
    }

    /// <summary>Reads <paramref name="feed"/> signed with <see cref="Key"/>, in FeedSigner's format.</summary>
    private static UpdateFeedResult Read(
        string feed, string running = "1.8.5.0", string architecture = "x86_64", string? publicKey = null,
        string assetBase = Base)
    {
        var bytes = Encoding.UTF8.GetBytes(feed);
        return UpdateFeed.Read(
            bytes, Encoding.ASCII.GetBytes(Convert.ToBase64String(Sign(Key, bytes)) + "\n"), new Version(running),
            architecture, publicKey ?? PublicKey, assetBase);
    }

    private static UpdateFeedResult Read(byte[] feed, string signature) => UpdateFeed.Read(
        feed, Encoding.ASCII.GetBytes(signature), new Version(1, 8, 5, 0), "x86_64", PublicKey, Base);

    private static string PublicKey => Convert.ToBase64String(Key.GeneratePublicKey().GetEncoded());

    private static void AssertRejected(UpdateFeedError error, UpdateFeedResult result) =>
        Assert.Equal(new UpdateFeedRejected(error), result);

    /// <summary><see cref="ValidFeed"/> with the field at a dotted path set to <paramref name="json"/>, or removed.</summary>
    private static string With(string path, string? json)
    {
        var keys = path.Split('.');
        var root = JsonNode.Parse(ValidFeed)!;
        var parent = keys[..^1].Aggregate(root, (node, key) => node[key]!).AsObject();
        parent.Remove(keys[^1]);
        if (json is null) return root.ToJsonString();
        parent[keys[^1]] = "@value";
        return root.ToJsonString().Replace("\"@value\"", json);
    }
}
