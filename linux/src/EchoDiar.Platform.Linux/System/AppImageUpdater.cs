using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using EchoDiar.Core;
using EchoDiar.Linux.Core.Update;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>What <see cref="AppImageUpdater.InstallAsync"/> ended with; a download that stopped throws instead.</summary>
public enum AppImageInstallResult
{
    /// <summary>The new version is the AppImage file now; the next start runs it.</summary>
    Installed,

    /// <summary>The AppImage's folder takes no new file, or the file could not be replaced.</summary>
    FolderNotWritable,

    /// <summary>The download is not the file the feed names.</summary>
    Corrupt,
}

/// <summary>
/// The Linux side of the app's Updater: reads the update feed (<see cref="UpdateFeed"/> checks it) and, for an AppImage,
/// puts a verified download in the place of the file the app runs from; that version runs after a restart. A .deb only
/// reads the feed. Every request and redirect goes through <see cref="NetworkPolicy"/>, has no header of its own (nothing
/// about the user or the machine), and stops on a timeout, which throws as any other failure does.
/// <para>
/// Not thread-safe: the Updater runs one check, and one install after it, at a time. Compiled into the tests too, so it
/// uses only the shared Core and Linux.Core.
/// </para>
/// </summary>
/// <param name="http">A client without automatic redirects and without a timeout.</param>
/// <param name="feedUrl">The feed; its signature is at the same URL plus <c>.sig</c>.</param>
/// <param name="publicKey"><see cref="UpdateFeed.Read"/>'s.</param>
/// <param name="assetBase"><see cref="UpdateFeed.Read"/>'s.</param>
/// <param name="running">The running version.</param>
/// <param name="appImage">The file to replace (<see cref="RunningAppImage"/>); null for a .deb.</param>
[UnsupportedOSPlatform("windows")]
public sealed partial class AppImageUpdater(
    HttpClient http, string feedUrl, string publicKey, string assetBase, Version running, string? appImage)
{
    private const string ProductionFeedUrl = "https://echodiar.coprimal.dev/linux/update-feed.json";

    /// <summary>Where the .deb installs the app.</summary>
    private const string DebFolder = "/usr/lib/echodiar/";

    /// <summary>The feed and its signature, together.</summary>
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A download with no new byte for this long (the response headers included) has stopped.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);

    private const int MaxRedirects = 10;
    private const int BufferSize = 128 * 1024;

    /// <summary>A new AppImage keeps the old one's permissions, never its setuid, setgid or sticky bit.</summary>
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;

    /// <summary>EROFS, an <see cref="IOException"/>'s HResult when the file system is read-only.</summary>
    private const int ReadOnlyFileSystem = 30;

    /// <summary>COR_E_IO: opening a file fails with it only when its preallocation found the disk full (or the file too
    /// large for it); any other failure has its errno or its own HResult.</summary>
    private const int PreallocationFailed = unchecked((int)0x80131620);

    /// <summary>A download that would fail the same way again, and how it failed.</summary>
    private sealed record Failure(string Sha256, AppImageInstallResult Result);

    private volatile Failure? _failure;

    /// <summary>The version <see cref="InstallAsync"/> put in place of the running one; null when none was.</summary>
    public Version? InstalledVersion { get; private set; }

    /// <summary>The updater of this process, on the production feed (a DEBUG build: or a test server's, from the
    /// environment).</summary>
    public static AppImageUpdater Create(Version running, string? appImage)
    {
        var (feedUrl, publicKey, assetBase) = (ProductionFeedUrl, UpdateFeed.ProductionPublicKey, UpdateFeed.ProductionAssetBase);
#if DEBUG
        feedUrl = Environment.GetEnvironmentVariable("ECHODIAR_UPDATE_FEED_URL") ?? feedUrl;
        publicKey = Environment.GetEnvironmentVariable("ECHODIAR_UPDATE_TEST_PUBKEY") ?? publicKey;
        assetBase = Environment.GetEnvironmentVariable("ECHODIAR_UPDATE_ASSET_BASE") ?? assetBase;
#endif
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new AppImageUpdater(http, feedUrl, publicKey, assetBase, running, appImage);
    }

    /// <summary>The AppImage file this process runs from, or null (a .deb, a publish folder, or the file is gone).</summary>
    public static string? RunningAppImage => TrustedAppImage(
        Environment.GetEnvironmentVariable("APPIMAGE"), Environment.GetEnvironmentVariable("APPDIR"),
        Environment.ProcessPath, File.Exists, ResolveLinks);

    /// <summary>This process runs from the .deb's folder.</summary>
    public static bool RunsFromDeb => Environment.ProcessPath?.StartsWith(DebFolder, StringComparison.Ordinal) == true;

    /// <summary>
    /// <paramref name="appImage"/> (<c>$APPIMAGE</c>) when it is this app's own: the process runs from under
    /// <paramref name="appDir"/> (<c>$APPDIR</c>, the AppImage's mount), as given or with its links resolved, as the
    /// process path's are (a TMPDIR that is a link). Otherwise both were inherited from another AppImage, such as the
    /// terminal that started EchoDiar, whose file must not be started or replaced.
    /// </summary>
    /// <param name="resolveLinks"><see cref="ResolveLinks"/>.</param>
    public static string? TrustedAppImage(string? appImage, string? appDir, string? processPath, Func<string, bool> fileExists,
        Func<string, string?> resolveLinks) =>
        appDir is not null && appDir.StartsWith('/')
        && (IsUnder(processPath, appDir) || IsUnder(processPath, resolveLinks(appDir)))
        && appImage is not null && appImage.StartsWith('/') && fileExists(appImage)
            ? appImage
            : null;

    private static bool IsUnder(string? path, string? folder) =>
        folder is not null
        && path?.StartsWith(Path.TrimEndingDirectorySeparator(folder) + "/", StringComparison.Ordinal) == true;

    /// <summary>The path with the links of all its folders resolved (<see cref="File.ResolveLinkTarget"/> follows only the
    /// last one); null when it does not exist.</summary>
    internal static string? ResolveLinks(string path)
    {
        var resolved = new byte[4096]; // PATH_MAX
        return realpath(path, resolved) == 0 ? null : Encoding.UTF8.GetString(resolved, 0, Array.IndexOf(resolved, (byte)0));
    }

    [DllImport("libc")]
    private static extern nint realpath(string path, [Out] byte[] resolved);

    /// <summary>Reads the feed; first deletes what a crash during a download left behind.</summary>
    public async Task<UpdateFeedResult> CheckAsync(CancellationToken cancellationToken)
    {
        DeleteLeftovers();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FeedTimeout);
        try
        {
            var feed = await ReadFeedFileAsync(feedUrl, timeout.Token).ConfigureAwait(false);
            var signature = await ReadFeedFileAsync(feedUrl + ".sig", timeout.Token).ConfigureAwait(false);
            return UpdateFeed.Read(feed, signature.Span, running, UpdateFeed.CurrentArchitecture, publicKey, assetBase);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The update server did not answer in time.");
        }
    }

    /// <summary>
    /// Downloads <paramref name="offer"/> into a hidden file next to the AppImage, which only the user can read until it
    /// is verified, and renames it over the AppImage. Whatever else happens, the AppImage stays as it was and the hidden
    /// file is deleted. A version already in place is not downloaded again, nor one that failed its verification or could
    /// not replace the file (until <see cref="ForgetFailure"/>): those answer at once. The file's space is reserved first
    /// (where the file system can), so that a full disk throws before any request and not while a recording writes.
    /// </summary>
    /// <param name="progress">The percent downloaded, at each change.</param>
    public async Task<AppImageInstallResult> InstallAsync(
        UpdateFeedOffer offer, Action<int> progress, CancellationToken cancellationToken)
    {
        if (offer.Version <= InstalledVersion) return AppImageInstallResult.Installed;
        if (_failure is { } failure && failure.Sha256 == offer.Sha256) return failure.Result;
        var target = Target();
        var mode = File.GetUnixFileMode(target); // Throws when the AppImage is gone, before anything is downloaded.
        var partial = Path.Combine(Path.GetDirectoryName(target)!, $".EchoDiar-update-{Guid.NewGuid():N}.part");
        FileStream file;
        try
        {
            file = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                PreallocationSize = offer.Size, // Not the file's length: that is still what was written.
            });
        }
        catch (IOException e) when (e.HResult == PreallocationFailed)
        {
            throw new IOException("There is not enough free disk space.", e); // .NET's text is mostly the hidden file's path.
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == ReadOnlyFileSystem)
        {
            Log($"no new file next to the AppImage: {e.Message}");
            return AppImageInstallResult.FolderNotWritable;
        }
        try
        {
            await using (file.ConfigureAwait(false))
            {
                var check = await DownloadAsync(offer, file, progress, cancellationToken).ConfigureAwait(false);
                if (check != UpdateDownloadCheck.Ok)
                {
                    Log($"the download of {offer.Version} was refused: {check}");
                    return Failed(AppImageInstallResult.Corrupt);
                }
                File.SetUnixFileMode(file.SafeFileHandle, mode & Permissions | UnixFileMode.UserExecute);
                file.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(partial, target, overwrite: true); // rename(2)
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"could not replace the AppImage: {e.Message}");
                return Failed(AppImageInstallResult.FolderNotWritable);
            }
            InstalledVersion = offer.Version;
            Log($"{offer.Version} is in place");
            return AppImageInstallResult.Installed;
        }
        finally
        {
            TryDelete(partial); // Already gone once renamed.
        }

        AppImageInstallResult Failed(AppImageInstallResult result)
        {
            _failure = new Failure(offer.Sha256, result);
            return result;
        }
    }

    /// <summary>The next <see cref="InstallAsync"/> downloads again what failed (the user asked for it).</summary>
    public void ForgetFailure() => _failure = null;

    /// <summary>Writes the offer's file to <paramref name="file"/>, at most its size, and checks what was written.</summary>
    private async Task<UpdateDownloadCheck> DownloadAsync(
        UpdateFeedOffer offer, FileStream file, Action<int> progress, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await GetAsync(offer.AssetUrl, stall.Token).ConfigureAwait(false);
            using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            var (written, percent) = (0L, -1);
            int read;
            while ((read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                written += read;
                if (written > offer.Size) return UpdateDownloadCheck.WrongSize;
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                var now = (int)(written * 100 / offer.Size);
                if (now != percent) progress(percent = now);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The server stopped sending.");
        }
        file.Position = 0;
        return await UpdateFeed.CheckDownloadAsync(file, offer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The feed or its signature; one byte more than allowed is enough for <see cref="UpdateFeed.Read"/> to refuse it.</summary>
    private async Task<ReadOnlyMemory<byte>> ReadFeedFileAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = new byte[UpdateFeed.MaxFeedBytes + 1];
        var length = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        return bytes.AsMemory(0, length);
    }

    /// <summary>
    /// A GET that follows redirects itself (GitHub sends a release download to another host), only to https and each
    /// through <see cref="NetworkPolicy"/>. Any answer but a success throws, with its status only.
    /// </summary>
    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            if (!NetworkPolicy.Allows(url, NetworkPolicy.Offline)) throw new NetworkPolicyException(url.Host);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var redirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
                if (!redirect || hop == MaxRedirects || response.Headers.Location is not { } location
                    || new Uri(url, location) is not { Scheme: "https" } target)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                url = target;
            }
        }
    }

    /// <summary>The file to replace: a link to the AppImage stays a link.</summary>
    private string Target() => File.ResolveLinkTarget(appImage!, returnFinalTarget: true)?.FullName ?? appImage!;

    private void DeleteLeftovers()
    {
        if (appImage is null) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(Target())!))
                if (PartialName().IsMatch(Path.GetFileName(path)))
                    TryDelete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"could not look for unfinished downloads: {e.Message}");
        }
    }

    [GeneratedRegex(@"\A\.EchoDiar-update-[0-9a-f]{32}\.part\z")]
    private static partial Regex PartialName();

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"could not delete an unfinished download: {e.Message}");
        }
    }

    private static void Log(string message) => Debug.WriteLine($"EchoDiar: update: {message}");
}
