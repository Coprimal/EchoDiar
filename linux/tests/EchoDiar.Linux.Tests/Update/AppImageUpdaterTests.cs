using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using EchoDiar.Core;
using EchoDiar.Linux.Core.Update;
using EchoDiar.Platform.SystemServices;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace EchoDiar.Linux.Tests.Update;

// Guards the file EchoDiar replaces itself with: only its own AppImage is ever replaced, only by a verified download, and
// whatever goes wrong leaves the old file as it was and nothing next to it. Nothing is sent while Offline mode is on.
[UnsupportedOSPlatform("windows")]
public sealed class AppImageUpdaterTests : IDisposable
{
    private const string FeedUrl = "https://feed.test/linux/update-feed.json";
    private const string AssetBase = "https://assets.test/download/";
    private const string AssetUrl = AssetBase + "v1.9.0/EchoDiar.AppImage";
    private const string CdnUrl = "https://cdn.test/blob?token=1";
    private const UnixFileMode OldMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;

    private static readonly Ed25519PrivateKeyParameters Key = new(RandomNumberGenerator.GetBytes(32));
    private static readonly byte[] OldFile = "the old AppImage"u8.ToArray();
    private static readonly byte[] NewFile = RandomNumberGenerator.GetBytes(700_000); // several reads

    private readonly string _folder = Directory.CreateTempSubdirectory("echodiar-update-").FullName;
    private readonly string _appImage;
    private readonly FakeServer _server = new();

    public AppImageUpdaterTests()
    {
        _appImage = Path.Combine(_folder, "EchoDiar.AppImage");
        File.WriteAllBytes(_appImage, OldFile);
        File.SetUnixFileMode(_appImage, OldMode);
        // As GitHub: the release URL redirects to another host.
        _server.Answers[AssetUrl] = () => Redirect(CdnUrl);
        _server.Answers[CdnUrl] = () => Body(NewFile);
        ServeFeed("1.9.0");
    }

    public void Dispose()
    {
        NetworkPolicy.Offline = false; // process-wide; only this class reads it in this project
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData("/home/me/EchoDiar.AppImage", "/tmp/.mount_ab", "/tmp/.mount_ab/usr/EchoDiar", true)]
    [InlineData("/home/me/EchoDiar.AppImage", "/tmp/.mount_ab/", "/tmp/.mount_ab/usr/EchoDiar", true)]
    // A TMPDIR that is a link: the process path has it resolved.
    [InlineData("/home/me/EchoDiar.AppImage", "/link/.mount_ab", "/real/.mount_ab/usr/EchoDiar", true)]
    [InlineData("/home/me/Terminal.AppImage", "/link/.mount_ab", "/real/.mount_abc/usr/EchoDiar", false)]
    [InlineData("/home/me/Terminal.AppImage", "/unmounted/.mount_ab", "/usr/lib/echodiar/EchoDiar", false)]
    // Started from another AppImage (a terminal), whose variables it inherits.
    [InlineData("/home/me/Terminal.AppImage", "/tmp/.mount_ab", "/usr/lib/echodiar/EchoDiar", false)]
    [InlineData("/home/me/Terminal.AppImage", "/tmp/.mount_ab", "/tmp/.mount_abc/usr/EchoDiar", false)]
    [InlineData("/home/me/Terminal.AppImage", null, "/usr/lib/echodiar/EchoDiar", false)]
    [InlineData("/home/me/Terminal.AppImage", "", "/usr/lib/echodiar/EchoDiar", false)]
    [InlineData("/home/me/gone.AppImage", "/tmp/.mount_ab", "/tmp/.mount_ab/usr/EchoDiar", false)]
    [InlineData("EchoDiar.AppImage", "/tmp/.mount_ab", "/tmp/.mount_ab/usr/EchoDiar", false)]
    [InlineData(null, "/tmp/.mount_ab", "/tmp/.mount_ab/usr/EchoDiar", false)]
    [InlineData("/home/me/EchoDiar.AppImage", "/tmp/.mount_ab", null, false)]
    public void TheAppImageIsTrustedOnlyWhenTheAppRunsFromIt(string? appImage, string? appDir, string? process, bool trusted) =>
        Assert.Equal(trusted ? appImage : null,
            AppImageUpdater.TrustedAppImage(appImage, appDir, process, path => !path.Contains("gone"),
                path => path.StartsWith("/unmounted/") ? null : path.Replace("/link/", "/real/")));

    [Fact]
    public void TheAppImageIsTrustedWhenAFolderAboveItsMountIsALink()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "real", ".mount_ab"));
        Directory.CreateSymbolicLink(Path.Combine(_folder, "link"), Path.Combine(_folder, "real"));
        // The temp folder's own path has a link on macOS.
        var process = AppImageUpdater.ResolveLinks(_folder) + "/real/.mount_ab/usr/EchoDiar";

        Assert.Equal(_appImage, AppImageUpdater.TrustedAppImage(
            _appImage, Path.Combine(_folder, "link", ".mount_ab"), process, File.Exists, AppImageUpdater.ResolveLinks));
        Assert.Null(AppImageUpdater.ResolveLinks(Path.Combine(_folder, "gone")));
    }

    [Fact]
    public async Task AVerifiedDownloadReplacesTheAppImageOnce()
    {
        var foreign = new[] { ".EchoDiar-update-notes.part", ".EchoDiar-update-0123456789abcdef0123456789abcdef.part.bak", "x.part" };
        foreach (var name in foreign) File.WriteAllText(Path.Combine(_folder, name), "");
        var before = Directory.GetFiles(_folder);
        File.WriteAllText(Path.Combine(_folder, ".EchoDiar-update-0123456789abcdef0123456789abcdef.part"), "a crash's leftover");
        File.SetUnixFileMode(_appImage, OldMode | UnixFileMode.SetUser); // never passed on to a downloaded file
        var updater = Updater();
        var percents = new List<int>();
        var partialModes = new HashSet<UnixFileMode>();

        Assert.Equal(AppImageInstallResult.Installed, await updater.InstallAsync(await OfferAsync(updater), percent =>
        {
            percents.Add(percent);
            partialModes.Add(File.GetUnixFileMode(Directory.EnumerateFiles(_folder).Single(path => !before.Contains(path))));
        }, Token));

        // Nobody else could read or run the file before it was verified.
        Assert.Equal([UnixFileMode.UserRead | UnixFileMode.UserWrite], partialModes);
        Assert.Equal(NewFile, File.ReadAllBytes(_appImage));
        Assert.Equal(OldMode | UnixFileMode.UserExecute, File.GetUnixFileMode(_appImage));
        Assert.Equal(foreign.Append("EchoDiar.AppImage").Order(), Names());
        Assert.Equal(new Version(1, 9, 0), updater.InstalledVersion);
        Assert.Equal(100, percents[^1]);

        // The next check offers the same version again: the running one is still the old one.
        _server.Requests.Clear();
        Assert.Equal(AppImageInstallResult.Installed, await updater.InstallAsync(await OfferAsync(updater), percents.Add, Token));
        Assert.DoesNotContain(AssetUrl, _server.Requests);
        ServeFeed("1.9.1");
        Assert.Equal(AppImageInstallResult.Installed, await updater.InstallAsync(await OfferAsync(updater), percents.Add, Token));
        Assert.Contains(AssetUrl, _server.Requests);
        Assert.Equal(new Version(1, 9, 1), updater.InstalledVersion);
    }

    [Theory]
    [InlineData("wrong hash")]
    [InlineData("too short")]
    [InlineData("too long")]
    [InlineData("HTTP error")]
    [InlineData("redirect to http")]
    [InlineData("cancelled")]
    public async Task AFailedDownloadLeavesTheOldFileAndNothingElse(string failure)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Type? thrown = null;
        switch (failure)
        {
            case "wrong hash":
                _server.Answers[CdnUrl] = () => Body([.. NewFile[..^1], (byte)(NewFile[^1] ^ 1)]);
                break;
            case "too short":
                _server.Answers[CdnUrl] = () => Body(NewFile[..^1]);
                break;
            case "too long":
                _server.Answers[CdnUrl] = () => Body([.. NewFile, 0]);
                break;
            case "HTTP error":
                _server.Answers[CdnUrl] = () => new HttpResponseMessage(HttpStatusCode.NotFound);
                thrown = typeof(HttpRequestException);
                break;
            case "redirect to http":
                _server.Answers[AssetUrl] = () => Redirect("http://cdn.test/blob?token=1");
                thrown = typeof(HttpRequestException);
                break;
            case "cancelled":
                thrown = typeof(OperationCanceledException);
                break;
        }
        var updater = Updater();
        var offer = await OfferAsync(updater);
        Task<AppImageInstallResult> Install() =>
            updater.InstallAsync(offer, _ => { if (failure == "cancelled") cancel.Cancel(); }, cancel.Token);

        if (thrown is not null)
        {
            Assert.IsType(thrown, await Record.ExceptionAsync(Install), exactMatch: false);
        }
        else
        {
            Assert.Equal(AppImageInstallResult.Corrupt, await Install());
            // The schedule does not fetch the same bad file again, the user's check does.
            _server.Requests.Clear();
            Assert.Equal(AppImageInstallResult.Corrupt, await Install());
            Assert.Empty(_server.Requests);
            updater.ForgetFailure();
            Assert.Equal(AppImageInstallResult.Corrupt, await Install());
            Assert.NotEmpty(_server.Requests);
        }

        Assert.Equal(OldFile, File.ReadAllBytes(_appImage));
        Assert.Equal(OldMode, File.GetUnixFileMode(_appImage));
        Assert.Equal(["EchoDiar.AppImage"], Names());
        Assert.Null(updater.InstalledVersion);
    }

    [Fact]
    public async Task AFolderItCannotWriteToIsFoundBeforeTheDownload()
    {
        var updater = Updater();
        var offer = await OfferAsync(updater);
        _server.Requests.Clear();
        var mode = File.GetUnixFileMode(_folder);
        File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(AppImageInstallResult.FolderNotWritable, await updater.InstallAsync(offer, _ => { }, Token));
        }
        finally
        {
            File.SetUnixFileMode(_folder, mode);
        }
        Assert.Empty(_server.Requests);
        Assert.Equal(OldFile, File.ReadAllBytes(_appImage));

        // Writable again: the next check puts the version in place.
        Assert.Equal(AppImageInstallResult.Installed, await updater.InstallAsync(offer, _ => { }, Token));
    }

    [Fact]
    public async Task AFileItCannotReplaceIsNotDownloadedAgain()
    {
        var updater = Updater();
        var offer = await OfferAsync(updater);
        Task<AppImageInstallResult> Install() => updater.InstallAsync(offer, percent =>
        {
            if (percent < 100) return;
            File.Delete(_appImage);
            Directory.CreateDirectory(_appImage); // rename(2) puts no file over a folder
        }, Token);
        Assert.Equal(AppImageInstallResult.FolderNotWritable, await Install());
        Directory.Delete(_appImage);
        File.WriteAllBytes(_appImage, OldFile);
        _server.Requests.Clear();

        Assert.Equal(AppImageInstallResult.FolderNotWritable, await Install());

        Assert.Empty(_server.Requests);
        Assert.Equal(["EchoDiar.AppImage"], Names());
    }

    [Fact]
    public async Task AFullDiskIsFoundBeforeTheDownload()
    {
        var updater = Updater();
        var offer = await OfferAsync(updater) with { Size = 1L << 50 }; // over ext4's file size limit, so refused at once
        _server.Requests.Clear();

        // Not FolderNotWritable: the folder is fine.
        await Assert.ThrowsAsync<IOException>(() => updater.InstallAsync(offer, _ => { }, Token));

        Assert.Empty(_server.Requests);
        Assert.Equal(["EchoDiar.AppImage"], Names());
    }

    [Theory]
    [InlineData(false, UpdateFeedError.BadSignature)]
    [InlineData(true, UpdateFeedError.TooLarge)]
    public async Task ARefusedFeedOffersNothingToDownload(bool oversize, UpdateFeedError error)
    {
        if (oversize) ServeFeed("1.9.0", UpdateFeed.MaxFeedBytes + 100);
        else _server.Answers[FeedUrl + ".sig"] = () => Body(Encoding.UTF8.GetBytes(Convert.ToBase64String(new byte[64])));

        Assert.Equal(new UpdateFeedRejected(error), await Updater().CheckAsync(Token));
        Assert.Equal([FeedUrl, FeedUrl + ".sig"], _server.Requests);
    }

    [Fact]
    public async Task OfflineModeStopsEveryRequestAndRedirect()
    {
        var updater = Updater();
        var offer = await OfferAsync(updater);
        _server.Requests.Clear();
        _server.Answers[AssetUrl] = () =>
        {
            NetworkPolicy.Offline = true;
            return Redirect(CdnUrl);
        };

        await Assert.ThrowsAsync<NetworkPolicyException>(() => updater.InstallAsync(offer, _ => { }, Token));
        await Assert.ThrowsAsync<NetworkPolicyException>(() => updater.CheckAsync(Token));

        Assert.Equal([AssetUrl], _server.Requests);
        Assert.Equal(["EchoDiar.AppImage"], Names());
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private AppImageUpdater Updater() =>
        new(new HttpClient(_server), FeedUrl, Convert.ToBase64String(Key.GeneratePublicKey().GetEncoded()), AssetBase,
            new Version(1, 8, 0), _appImage);

    private static async Task<UpdateFeedOffer> OfferAsync(AppImageUpdater updater) =>
        Assert.IsType<UpdateFeedOffer>(await updater.CheckAsync(Token));

    private IEnumerable<string> Names() => Directory.EnumerateFiles(_folder).Select(path => Path.GetFileName(path)).Order();

    private void ServeFeed(string version, int length = 0)
    {
        var feed = Encoding.UTF8.GetBytes($$"""
            {
              "version": "{{version}}", "build": 26, "pub_date": "2026-12-15T10:00:00Z",
              "notes_url": "https://github.com/Coprimal/EchoDiar/releases/latest",
              "assets": {
                "{{UpdateFeed.CurrentArchitecture}}": {
                  "url": "{{AssetUrl}}", "sha256": "{{Convert.ToHexString(SHA256.HashData(NewFile))}}", "size": {{NewFile.Length}}
                }
              }
            }
            """.PadRight(length));
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, Key);
        signer.BlockUpdate(feed, 0, feed.Length);
        var signature = Encoding.UTF8.GetBytes(Convert.ToBase64String(signer.GenerateSignature()) + "\n");
        _server.Answers[FeedUrl] = () => Body(feed);
        _server.Answers[FeedUrl + ".sig"] = () => Body(signature);
    }

    private static HttpResponseMessage Body(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } };

    /// <summary>Answers by URL; any other URL throws. Records the requests, which carry no header of their own.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Answers { get; } = [];

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Empty(request.Headers);
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Answers[request.RequestUri.AbsoluteUri]());
        }
    }
}
