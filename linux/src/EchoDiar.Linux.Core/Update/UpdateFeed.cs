using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace EchoDiar.Linux.Core.Update;

/// <summary>Why a feed was refused.</summary>
public enum UpdateFeedError
{
    /// <summary>The caller's public key or asset base is unusable (only a test override can be).</summary>
    BadConfiguration,

    /// <summary>The feed is over <see cref="UpdateFeed.MaxFeedBytes"/>.</summary>
    TooLarge,

    /// <summary>The signature is not one of these bytes by this key. The feed was not parsed.</summary>
    BadSignature,

    /// <summary>Signed, but not schema v1: not JSON, a repeated key, a missing field or a bad value.</summary>
    Malformed,

    /// <summary>Signed, but without a build for this architecture.</summary>
    NoAssetForArchitecture,

    /// <summary>Signed, but the download is not under the allowed asset base.</summary>
    ForeignAssetUrl,
}

/// <summary>What <see cref="UpdateFeed.Read"/> found.</summary>
public abstract record UpdateFeedResult;

/// <summary>The feed can't be used; nothing in it may be.</summary>
public sealed record UpdateFeedRejected(UpdateFeedError Error) : UpdateFeedResult;

/// <summary>A valid feed whose version is the running one or older.</summary>
public sealed record UpdateFeedUpToDate : UpdateFeedResult;

/// <summary>A valid feed with a newer version, and its download for the asked architecture.</summary>
/// <param name="Version">X.Y.Z.</param>
/// <param name="NotesUrl">A page the browser may open; null when the feed's is not on an allowed host.</param>
/// <param name="Sha256">64 hex digits, for <see cref="UpdateFeed.CheckDownloadAsync"/>.</param>
public sealed record UpdateFeedOffer(
    Version Version, int Build, DateTimeOffset PubDate, Uri? NotesUrl, Uri AssetUrl, string Sha256, long Size)
    : UpdateFeedResult;

/// <summary>What <see cref="UpdateFeed.CheckDownloadAsync"/> found; only <c>Ok</c> may be run.</summary>
public enum UpdateDownloadCheck
{
    WrongSize,
    WrongHash,
    Ok,
}

/// <summary>
/// The Linux update feed, <c>update-feed.json</c> with its detached <c>.sig</c> (written by linux/tools/FeedSigner: the
/// base64 Ed25519 signature of the exact feed bytes, and a newline). Both are untrusted input: <see cref="Read"/> checks
/// the signature before it parses anything, and never throws. No HTTP and no files here.
/// <para>Schema v1; every field is required, unknown fields are ignored, and a repeated key refuses the feed:</para>
/// <code>
/// {
///   "version": "1.9.0",                   X.Y.Z, no leading zeros
///   "build": 26,                          a number over 0
///   "pub_date": "2026-12-15T10:00:00Z",   ISO 8601
///   "notes_url": "https://github.com/Coprimal/EchoDiar/releases/tag/v1.9.0",
///   "assets": {                           keys x86_64 and aarch64; only the asked one is read
///     "x86_64": { "url": "…", "sha256": "64 hex digits", "size": a number of bytes }
///   }
/// }
/// </code>
/// </summary>
public static class UpdateFeed
{
    /// <summary>The base64 Ed25519 public key of the release feed (private key: the release Mac's Keychain).</summary>
    public const string ProductionPublicKey = "Byh4lfLln+iHp0H+TmCXFVDvG2JrPP9rsnkYcSYt+Ms=";

    /// <summary>Where a release's downloads are.</summary>
    public const string ProductionAssetBase = "https://github.com/Coprimal/EchoDiar/releases/download/";

    /// <summary>The largest feed read; the downloader must stop at this size too (also for the <c>.sig</c>).</summary>
    public const int MaxFeedBytes = 64 * 1024;

    /// <summary>The largest download a feed may name.</summary>
    public const long MaxAssetBytes = 2L << 30;

    /// <summary>The length of a base64 Ed25519 signature (64 bytes).</summary>
    private const int SignatureChars = 88;

    /// <summary>The <c>assets</c> key of this process, so of the build to replace it with. An architecture without Linux
    /// builds gives a name no feed has.</summary>
    public static string CurrentArchitecture => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x86_64",
        Architecture.Arm64 => "aarch64",
        var other => other.ToString(),
    };

    /// <summary>Checks <paramref name="feed"/> against <paramref name="signature"/>, then reads it. Never throws.</summary>
    /// <param name="signature">The <c>.sig</c> file's bytes; whitespace at its end is ignored.</param>
    /// <param name="running">The running version, with three or four parts (a missing part counts as 0).</param>
    /// <param name="architecture"><see cref="CurrentArchitecture"/>.</param>
    /// <param name="publicKey">Base64: <see cref="ProductionPublicKey"/>, or a test's.</param>
    /// <param name="assetBase">What the download's URL must start with, ending in a slash:
    /// <see cref="ProductionAssetBase"/>, or a test server's. It decides the scheme too.</param>
    public static UpdateFeedResult Read(
        ReadOnlyMemory<byte> feed, ReadOnlySpan<byte> signature, Version running, string architecture, string publicKey,
        string assetBase)
    {
        // Without its slash, "http://host/a" would allow "http://host/another/".
        if (ParseKey(publicKey) is not { } key || ExactUri(assetBase) is null || !assetBase.EndsWith('/'))
            return new UpdateFeedRejected(UpdateFeedError.BadConfiguration);
        if (feed.Length > MaxFeedBytes) return new UpdateFeedRejected(UpdateFeedError.TooLarge);
        if (!IsSigned(feed.Span, signature, key)) return new UpdateFeedRejected(UpdateFeedError.BadSignature);
        try
        {
            using var doc = JsonDocument.Parse(feed, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return ReadSigned(doc.RootElement, running, architecture, assetBase);
        }
        catch (Exception) // JsonException, or a missing or wrong-kind field
        {
            return new UpdateFeedRejected(UpdateFeedError.Malformed);
        }
    }

    /// <summary>Reads <paramref name="download"/> to its end, or just past the offer's size, and compares its size and
    /// sha256 with the offer's. The stream's own I/O errors and a cancellation are thrown.</summary>
    public static async Task<UpdateDownloadCheck> CheckDownloadAsync(
        Stream download, UpdateFeedOffer offer, CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long size = 0;
        int read;
        while ((read = await download.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            size += read;
            if (size > offer.Size) return UpdateDownloadCheck.WrongSize;
            sha256.AppendData(buffer, 0, read);
        }
        if (size != offer.Size) return UpdateDownloadCheck.WrongSize;
        return Convert.ToHexString(sha256.GetHashAndReset()).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase)
            ? UpdateDownloadCheck.Ok
            : UpdateDownloadCheck.WrongHash;
    }

    private static Ed25519PublicKeyParameters? ParseKey(string publicKey)
    {
        var bytes = new byte[Ed25519PublicKeyParameters.KeySize];
        // False too when the key decodes to more than 32 bytes.
        if (!Convert.TryFromBase64String(publicKey, bytes, out var length) || length != bytes.Length) return null;
        try
        {
            return new Ed25519PublicKeyParameters(bytes);
        }
        catch (ArgumentException) // not a point of the curve
        {
            return null;
        }
    }

    private static bool IsSigned(ReadOnlySpan<byte> feed, ReadOnlySpan<byte> signature, Ed25519PublicKeyParameters key)
    {
        signature = signature.TrimEnd(" \t\r\n"u8);
        var bytes = new byte[Ed25519PrivateKeyParameters.SignatureSize];
        // The length first: the decoder skips whitespace anywhere.
        if (signature.Length != SignatureChars
            || Base64.DecodeFromUtf8(signature, bytes, out _, out var length) != OperationStatus.Done
            || length != bytes.Length)
            return false;
        var verifier = new Ed25519Signer();
        verifier.Init(forSigning: false, key);
        verifier.BlockUpdate(feed);
        return verifier.VerifySignature(bytes);
    }

    /// <summary>Reads a feed whose signature was checked. Throws when a field is missing or of another kind.</summary>
    private static UpdateFeedResult ReadSigned(JsonElement root, Version running, string architecture, string assetBase)
    {
        var version = ParseVersion(root.GetProperty("version").GetString());
        var build = root.GetProperty("build").GetInt32();
        var pubDate = root.GetProperty("pub_date").GetDateTimeOffset();
        var notes = root.GetProperty("notes_url").GetString();
        if (!root.GetProperty("assets").TryGetProperty(architecture, out var asset))
            return new UpdateFeedRejected(UpdateFeedError.NoAssetForArchitecture);
        var url = asset.GetProperty("url").GetString();
        var sha256 = asset.GetProperty("sha256").GetString();
        var size = asset.GetProperty("size").GetInt64();
        if (version is null || build <= 0 || notes is null || url is null
            || sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit) || size is <= 0 or > MaxAssetBytes)
            return new UpdateFeedRejected(UpdateFeedError.Malformed);
        if (AssetUri(url, assetBase) is not { } assetUri) return new UpdateFeedRejected(UpdateFeedError.ForeignAssetUrl);
        // The app does not know its own build number, so the version alone decides.
        return version > new Version(running.Major, running.Minor, Math.Max(running.Build, 0))
            ? new UpdateFeedOffer(version, build, pubDate, NotesUri(notes), assetUri, sha256, size)
            : new UpdateFeedUpToDate();
    }

    /// <summary>X.Y.Z as <see cref="Version"/> writes it: no sign, space or leading zero.</summary>
    private static Version? ParseVersion(string? text) =>
        Version.TryParse(text, out var version) && version is { Build: >= 0, Revision: -1 } && version.ToString() == text
            ? version
            : null;

    /// <summary>The URL when it is <paramref name="assetBase"/> plus plain path segments: no "..", escape, query, fragment
    /// or backslash.</summary>
    private static Uri? AssetUri(string url, string assetBase) =>
        url.StartsWith(assetBase, StringComparison.Ordinal)
        && url[assetBase.Length..].Split('/').All(segment => segment is not ("" or "." or "..")
            && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            ? ExactUri(url)
            : null;

    /// <summary>The URL when the browser may open it: https, on GitHub or the project's site.</summary>
    private static Uri? NotesUri(string url) =>
        ExactUri(url) is { Scheme: "https", Host: "github.com" or "echodiar.coprimal.dev", IsDefaultPort: true, UserInfo: "" }
            uri
            ? uri
            : null;

    /// <summary>An absolute URL that parsing does not change, so that every reader sees the same one.</summary>
    private static Uri? ExactUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsoluteUri == url ? uri : null;
}
