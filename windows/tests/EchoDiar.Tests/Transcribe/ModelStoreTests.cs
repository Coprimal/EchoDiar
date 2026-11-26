using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using EchoDiar.Core.Models;
using EchoDiar.Transcribe;

namespace EchoDiar.Tests.Transcribe;

// Security of the only model downloader: what the HF tree lists is untrusted, and a model is installed only
// after every file matches its listed size and SHA-256.
public sealed class ModelStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHub _hub = new();

    public ModelStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Models => Path.Combine(_dir, "Models");

    private ModelStore Store() => new(Models, new HttpClient(_hub), freeBytes: _ => long.MaxValue);

    // A traversal path or a Windows device name in the listing fails the whole download before any file is
    // fetched or written, even under an allowlisted prefix.
    [Theory]
    [InlineData("../../pwned.bin")]
    [InlineData("..\\..\\pwned.bin")]
    [InlineData("/pwned.bin")]
    [InlineData("NUL")]
    [InlineData("ggml-base.bin/CON.bin")]
    // Windows strips a trailing dot or space: these would land on ggml-base.bin.part, the in-progress file of another.
    [InlineData("ggml-base.bin.part.")]
    [InlineData("ggml-base.bin.part ")]
    [InlineData("dir./x")]
    public async Task ATraversalPathInTheTreeIsRejectedAndNothingIsWritten(string hostile)
    {
        var entry = ModelCatalog.Entry("whisper-base")! with { DiskBytes = 4 };
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", [1, 2, 3, 4]), Remote(hostile, [6, 6, 6])]);

        var error = await Assert.ThrowsAsync<ModelStoreException>(() => Store().DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelStoreError.UnsafePath, error.Kind);
        Assert.DoesNotContain(_hub.Requests, uri => uri.AbsolutePath.Contains("/resolve/"));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(Models, ".partial-" + entry.Id)));
        Assert.False(Directory.Exists(Path.Combine(Models, entry.Id)));
    }

    // A SHA-256 mismatch on any file (here the second repo's) leaves no installed model and no staging folder;
    // with the right hashes, both repos' files land in Models/<id>/ and the model is installed.
    [Fact]
    public async Task AShaMismatchLeavesNoInstalledModel()
    {
        byte[] segmentation = [1, 2, 3, 4, 5];
        byte[] embedding = [7, 8, 9];
        var catalog = ModelCatalog.Entry("sherpa-pyannote-3")!;
        // Listed hashes only (the catalog's would not match these bytes).
        var entry = catalog with { DiskBytes = 8, Sha256 = null, ExtraFiles = catalog.ExtraFiles! with { Sha256 = null } };
        var extra = entry.ExtraFiles!;
        var embeddingName = extra.Files[0];
        var installed = Path.Combine(Models, entry.Id);
        var store = Store();

        // The main repo's listing is paginated; README.md is not allowlisted.
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("README.md", [0])], nextCursor: "page2");
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("model.onnx", segmentation)], cursor: "page2");
        _hub.Tree(extra.Repo, extra.Revision, [Remote(embeddingName, embedding, sha: Sha([0xBA, 0xD]))]);

        var error = await Assert.ThrowsAsync<ModelStoreException>(() => store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelStoreError.ChecksumMismatch, error.Kind);
        Assert.False(store.IsInstalled(entry));
        Assert.False(Directory.Exists(installed));
        Assert.False(Directory.Exists(Path.Combine(Models, ".partial-" + entry.Id)));

        _hub.Tree(extra.Repo, extra.Revision, [Remote(embeddingName, embedding)]);
        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(store.IsInstalled(entry));
        Assert.Equal(segmentation, System.IO.File.ReadAllBytes(Path.Combine(installed, "model.onnx")));
        Assert.Equal(embedding, System.IO.File.ReadAllBytes(Path.Combine(installed, embeddingName)));
        Assert.Equal([ModelStore.MarkerName, embeddingName, "model.onnx"],
            Directory.EnumerateFiles(installed).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(Models, ".partial-" + entry.Id)));

        // A reinstall whose final move fails (its staging folder vanished) keeps the previous install.
        var staging = Path.Combine(Models, ".partial-" + entry.Id);
        var vanish = new SyncProgress(p => { if (p.File == "") Directory.Delete(staging, recursive: true); });
        await Assert.ThrowsAnyAsync<IOException>(() => store.DownloadAsync(entry, vanish, TestContext.Current.CancellationToken));

        Assert.True(store.IsInstalled(entry));
        Assert.Equal(segmentation, System.IO.File.ReadAllBytes(Path.Combine(installed, "model.onnx")));
        Assert.Equal([entry.Id], Directory.EnumerateDirectories(Models).Select(Path.GetFileName));
    }

    // A file the listing does not mark as LFS needs the catalog's SHA-256, and the catalog's hash wins over a
    // listed LFS oid; otherwise nothing is installed. With the right catalog hash it installs.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AFileIsCheckedAgainstTheCatalogHash(bool listedAsLfs, bool catalogHasHash)
    {
        byte[] tokens = [1, 2, 3];
        var entry = ModelCatalog.Entry("parakeet-v3-int8")! with
        {
            Files = ["tokens.txt"], DiskBytes = tokens.Length,
            Sha256 = catalogHasHash ? new Dictionary<string, string> { ["tokens.txt"] = Sha([9, 9, 9]) } : null,
        };
        _hub.Tree(entry.Repo!, entry.Revision!, [("tokens.txt", tokens, listedAsLfs ? Sha(tokens) : null)]);
        var store = Store();

        var error = await Assert.ThrowsAsync<ModelStoreException>(() => store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelStoreError.ChecksumMismatch, error.Kind);
        if (!listedAsLfs && !catalogHasHash) Assert.DoesNotContain(_hub.Requests, uri => uri.AbsolutePath.Contains("/resolve/"));
        Assert.False(store.IsInstalled(entry));
        Assert.False(Directory.Exists(Path.Combine(Models, entry.Id)));
        Assert.False(Directory.Exists(Path.Combine(Models, ".partial-" + entry.Id)));

        await store.DownloadAsync(entry with { Sha256 = new Dictionary<string, string> { ["tokens.txt"] = Sha(tokens) } },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(store.IsInstalled(entry));
    }

    // A listing whose next page links back to itself fails instead of paging forever.
    [Fact]
    public async Task ALoopingListingFails()
    {
        var entry = ModelCatalog.Entry("whisper-base")! with { DiskBytes = 4 };
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", [1, 2, 3, 4])], nextCursor: "loop");
        _hub.Tree(entry.Repo!, entry.Revision!, [], cursor: "loop", nextCursor: "loop");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<ModelStoreException>(() => Store().DownloadAsync(entry, cancellationToken: timeout.Token));

        Assert.Equal(ModelStoreError.ListingFailed, error.Kind);
        Assert.True(_hub.Requests.Count <= 3);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories));
    }

    // The SHA-256s checked at download are kept in Models/<id>/.verified, and a load (VerifiedFolder) goes on only
    // while it matches the catalog and each file's size and last write time.
    [Fact]
    public async Task ADownloadWritesTheMarkerALoadChecks()
    {
        byte[] model = [1, 2, 3, 4];
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        var store = Store();

        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        var folder = Path.Combine(Models, entry.Id);
        using var marker = JsonDocument.Parse(System.IO.File.ReadAllBytes(Path.Combine(folder, ModelStore.MarkerName)));
        Assert.Equal(entry.Id, marker.RootElement.GetProperty("id").GetString());
        var file = Assert.Single(marker.RootElement.GetProperty("files").EnumerateArray().ToList());
        Assert.Equal("ggml-base.bin", file.GetProperty("path").GetString());
        Assert.Equal(Sha(model), file.GetProperty("sha256").GetString());
        Assert.Equal(model.Length, store.InstalledBytes(entry));
        Assert.Equal(folder, store.VerifiedFolder(entry));
    }

    // A marker that does not match the catalog is not trusted: the file is hashed, fails, and the install is removed
    // (it shows as not installed, to be downloaded again).
    [Fact]
    public async Task AMarkerThatDoesNotMatchTheCatalogIsNotVerified()
    {
        byte[] model = [1, 2, 3, 4];
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        var store = Store();
        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        var updated = Base([9, 9, 9, 9]);

        Assert.True(store.IsInstalled(updated));
        Assert.Null(store.VerifiedFolder(updated));
        Assert.False(store.IsInstalled(updated));
        Assert.False(Directory.Exists(Path.Combine(Models, entry.Id)));
    }

    // A same-size file planted without a marker, or put over a verified one, is never handed to a loader; an install
    // from before markers whose files match the catalog is hashed once and gets its marker.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASameSizeFileIsNotLoadedUntilItMatches(bool overDownload)
    {
        byte[] model = [1, 2, 3, 4];
        var entry = Base(model);
        var folder = Path.Combine(Models, entry.Id);
        var path = Path.Combine(folder, "ggml-base.bin");
        var store = Store();
        if (overDownload)
        {
            _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
            await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);
        }
        else
        {
            Directory.CreateDirectory(folder);
        }

        System.IO.File.WriteAllBytes(path, [6, 6, 6, 6]);
        System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));

        Assert.True(store.IsInstalled(entry));
        Assert.Null(store.VerifiedFolder(entry));
        Assert.False(Directory.Exists(folder));

        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllBytes(path, model);

        Assert.Equal(folder, store.VerifiedFolder(entry));
        Assert.True(System.IO.File.Exists(Path.Combine(folder, ModelStore.MarkerName)));
        Assert.Equal(folder, store.VerifiedFolder(entry));
    }

    // A failed check that deletes the install tells the app (its rows show Download again); an install from before
    // markers that matches only gets its marker, and nothing is raised.
    [Fact]
    public void InstallRemovedIsRaisedOnlyWhenAFailedCheckDeletesTheInstall()
    {
        byte[] model = [1, 2, 3, 4];
        var entry = Base(model);
        var folder = Path.Combine(Models, entry.Id);
        var path = Path.Combine(folder, "ggml-base.bin");
        var store = Store();
        var removed = new List<ModelEntry>();
        store.InstallRemoved += removed.Add;
        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllBytes(path, model);

        Assert.Equal(folder, store.VerifiedFolder(entry));
        Assert.Equal(folder, store.MarkedFolder(entry));
        Assert.Empty(removed);

        System.IO.File.WriteAllBytes(path, [6, 6, 6, 6]);
        System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));

        Assert.Null(store.MarkedFolder(entry));
        Assert.True(Directory.Exists(folder));
        Assert.Null(store.VerifiedFolder(entry));
        Assert.False(Directory.Exists(folder));
        Assert.Same(entry, Assert.Single(removed));
    }

    // Callers that verify the same marker-less install at once hash it under one lock: each gets the folder, and the
    // marker is written once without a sharing violation.
    [Fact]
    public async Task ConcurrentChecksOfOneInstallAllSucceed()
    {
        var model = new byte[1 << 20];
        new Random(1).NextBytes(model);
        var entry = Base(model);
        var folder = Path.Combine(Models, entry.Id);
        Directory.CreateDirectory(folder);
        System.IO.File.WriteAllBytes(Path.Combine(folder, "ggml-base.bin"), model);
        var store = Store();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.VerifiedFolder(entry))));

        Assert.All(results, r => Assert.Equal(folder, r));
        Assert.Equal(folder, store.MarkedFolder(entry));
        Assert.Empty(Directory.EnumerateFiles(Models, ".verified-*"));
    }

    // A marker that lists a path twice (as many records as files) is no match, never an exception: the files are
    // hashed again and the marker rewritten.
    [Fact]
    public void AMarkerListingAPathTwiceIsNotTrusted()
    {
        byte[] model = [1, 2, 3, 4];
        var entry = ModelCatalog.Entry("whisper-base")! with
        {
            Files = ["a.bin", "b.bin"],
            DiskBytes = 2 * model.Length,
            Sha256 = new Dictionary<string, string> { ["a.bin"] = Sha(model), ["b.bin"] = Sha(model) },
        };
        var folder = Path.Combine(Models, entry.Id);
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.bin", "b.bin" }) System.IO.File.WriteAllBytes(Path.Combine(folder, name), model);
        var record = new
        {
            path = "a.bin", sha256 = Sha(model), bytes = model.Length,
            modifiedTicks = System.IO.File.GetLastWriteTimeUtc(Path.Combine(folder, "a.bin")).Ticks,
        };
        System.IO.File.WriteAllBytes(Path.Combine(folder, ModelStore.MarkerName),
            JsonSerializer.SerializeToUtf8Bytes(new { id = entry.Id, files = new[] { record, record } }));
        var store = Store();

        Assert.True(store.IsInstalled(entry));
        Assert.Null(store.MarkedFolder(entry));
        Assert.Equal(folder, store.VerifiedFolder(entry));
        Assert.Equal(folder, store.MarkedFolder(entry));
    }

    // A body cut mid-file is resumed with Range: bytes=<n>- (one 2 s retry wait); the 206 tail appends to the .part
    // and the whole file passes its SHA-256, so the model is installed.
    [Fact]
    public async Task ADownloadCutMidFileResumesFromWhereItStopped()
    {
        var model = new byte[1000];
        new Random(2).NextBytes(model);
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        _hub.Cut("ggml-base.bin", after: 400);
        var store = Store();

        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([(null, 200), ("bytes=400-", 206)], _hub.Resolves("ggml-base.bin"));
        Assert.True(store.IsInstalled(entry));
        Assert.Equal(model, System.IO.File.ReadAllBytes(Path.Combine(Models, entry.Id, "ggml-base.bin")));
        Assert.False(Directory.Exists(store.PartialFolder(entry)));
    }

    // A .part that already holds the whole file gets a 416 to its Range request: no byte is downloaded again, and
    // the file goes straight to verification and is installed.
    [Fact]
    public async Task A416OnACompletePartInstallsWithoutDownloadingAgain()
    {
        byte[] model = [1, 2, 3, 4, 5, 6];
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        var store = Store();
        var staging = Path.Combine(store.PartialFolder(entry), entry.Id);
        Directory.CreateDirectory(staging);
        System.IO.File.WriteAllText(Path.Combine(store.PartialFolder(entry), ".revision"),
            entry.Revision + "\n" + (entry.ExtraFiles?.Revision ?? ""));
        System.IO.File.WriteAllBytes(Path.Combine(staging, "ggml-base.bin.part"), model);

        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([("bytes=6-", 416)], _hub.Resolves("ggml-base.bin"));
        Assert.True(store.IsInstalled(entry));
        Assert.Equal(model, System.IO.File.ReadAllBytes(Path.Combine(Models, entry.Id, "ggml-base.bin")));
        Assert.False(Directory.Exists(store.PartialFolder(entry)));
    }

    // A stop from Interrupt (Offline mode turned on) keeps the partial download (its .revision pin and the .part) for
    // the next download to resume; a user Cancel (the token) deletes it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInterruptKeepsThePartialAndACancelDeletesIt(bool userCancel)
    {
        var model = new byte[1000];
        new Random(3).NextBytes(model);
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        var blocked = _hub.Block("ggml-base.bin", after: 400);
        var store = Store();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var download = store.DownloadAsync(entry, cancellationToken: cancel.Token);
        await blocked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var partial = store.PartialFolder(entry);
        if (userCancel)
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);

            Assert.False(Directory.Exists(partial));
        }
        else
        {
            store.Interrupt(entry.Id);
            var error = await Assert.ThrowsAsync<ModelStoreException>(() => download);

            Assert.Equal(ModelStoreError.Interrupted, error.Kind);
            Assert.True(System.IO.File.Exists(Path.Combine(partial, ".revision")));
            Assert.Equal(400, new FileInfo(Path.Combine(partial, entry.Id, "ggml-base.bin.part")).Length);
        }
        Assert.False(store.IsInstalled(entry));
        Assert.False(Directory.Exists(Path.Combine(Models, entry.Id)));
    }

    // HF answers a resolve request with a 302 to its CDN (another https host) or, for a non-LFS file, to a relative
    // /api/resolve-cache/ path. Each try starts again from the resolve URL and follows the hop, and a resume's
    // Range: bytes=n- reaches the target.
    [Theory]
    [InlineData("https://cdn-lfs.hf.example/repos/ab/cd/ggml-base.bin")]
    [InlineData("/api/resolve-cache/models/ggerganov/whisper.cpp/rev/ggml-base.bin")]
    public async Task AResolveRedirectIsFollowedWithTheRange(string location)
    {
        var model = new byte[1000];
        new Random(4).NextBytes(model);
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        var resolve = $"https://huggingface.co/{entry.Repo}/resolve/{entry.Revision}/ggml-base.bin";
        var target = new Uri(new Uri(resolve), location).AbsoluteUri;
        _hub.Redirect(resolve, location);
        _hub.Cut("ggml-base.bin", after: 400);
        var store = Store();

        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([(resolve, null, 302), (target, null, 200), (resolve, "bytes=400-", 302), (target, "bytes=400-", 206)],
            _hub.Served.Select(s => (s.Uri.AbsoluteUri, s.Range, s.Status)));
        Assert.True(store.IsInstalled(entry));
        Assert.Equal(model, System.IO.File.ReadAllBytes(Path.Combine(Models, entry.Id, "ggml-base.bin")));
    }

    // A redirect to http:// is never followed: the download fails with the redirect's status and nothing is installed.
    [Fact]
    public async Task AnHttpRedirectIsNotFollowed()
    {
        byte[] model = [1, 2, 3, 4];
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        _hub.Redirect($"https://huggingface.co/{entry.Repo}/resolve/{entry.Revision}/ggml-base.bin",
            "http://cdn-lfs.hf.example/repos/ab/cd/ggml-base.bin");
        var store = Store();

        var error = await Assert.ThrowsAsync<ModelStoreException>(() => store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ModelStoreError.HttpStatus, error.Kind);
        Assert.DoesNotContain(_hub.Requests, uri => uri.Scheme == Uri.UriSchemeHttp);
        Assert.False(store.IsInstalled(entry));
    }

    // A file already under its final name in a kept partial download is hashed again: a same-size file with other
    // bytes is deleted and downloaded again, so the marker only vouches for verified bytes.
    [Fact]
    public async Task AStagedFileOfTheRightSizeIsHashedBeforeItIsKept()
    {
        byte[] model = [1, 2, 3, 4];
        var entry = Base(model);
        _hub.Tree(entry.Repo!, entry.Revision!, [Remote("ggml-base.bin", model)]);
        var store = Store();
        var staging = Path.Combine(store.PartialFolder(entry), entry.Id);
        Directory.CreateDirectory(staging);
        System.IO.File.WriteAllText(Path.Combine(store.PartialFolder(entry), ".revision"),
            entry.Revision + "\n" + (entry.ExtraFiles?.Revision ?? ""));
        System.IO.File.WriteAllBytes(Path.Combine(staging, "ggml-base.bin"), [6, 6, 6, 6]);

        await store.DownloadAsync(entry, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([(null, 200)], _hub.Resolves("ggml-base.bin"));
        Assert.Equal(model, System.IO.File.ReadAllBytes(Path.Combine(Models, entry.Id, "ggml-base.bin")));
        Assert.Equal(Path.Combine(Models, entry.Id), store.MarkedFolder(entry));
    }

    // The resume decision, taken from the response before any byte of the body is written (Swift ModelStoreResumeTests).
    [Theory]
    [InlineData(206, 1L, "Append")]
    [InlineData(206, 500L, "Append")]
    [InlineData(206, 999L, "Append")]
    [InlineData(206, 0L, "Append")]
    [InlineData(206, 1_000L, "Fail")]
    [InlineData(206, 1_500L, "Fail")]
    [InlineData(200, 0L, "Restart")]
    [InlineData(200, 500L, "Restart")]
    [InlineData(200, 1_000L, "Restart")]
    [InlineData(416, 1_000L, "Complete")]
    [InlineData(416, 0L, "Fail")]
    [InlineData(416, 999L, "Fail")]
    [InlineData(416, 1_001L, "Fail")]
    [InlineData(204, 500L, "Fail")]
    [InlineData(302, 500L, "Fail")]
    [InlineData(404, 0L, "Fail")]
    [InlineData(404, 500L, "Fail")]
    [InlineData(500, 500L, "Fail")]
    [InlineData(503, 0L, "Fail")]
    public void TheResumeStepFollowsTheStatusAndThePartSize(int status, long partialBytes, string step) =>
        Assert.Equal(step, ModelStore.ResumeStep(status, partialBytes, expected: 1_000).ToString());

    /// <summary>whisper-base with one fake file whose catalog hash is that of <paramref name="model"/>.</summary>
    private static ModelEntry Base(byte[] model) => ModelCatalog.Entry("whisper-base")! with
    {
        DiskBytes = model.Length,
        Sha256 = new Dictionary<string, string> { ["ggml-base.bin"] = Sha(model) },
    };

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static (string Path, byte[] Data, string? Sha) Remote(string path, byte[] data, string? sha = null) =>
        (path, data, sha ?? Sha(data));

    private sealed class SyncProgress(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    /// <summary>
    /// Serves HF tree pages and file downloads from memory and records every request. A file request honours
    /// <c>Range: bytes=n-</c> (206 with the tail, 416 when n is past the end); the first body of a file can be cut
    /// (<see cref="Cut"/>) or held (<see cref="Block"/>) after some bytes, and a URL can answer with a 302
    /// (<see cref="Redirect"/>).
    /// </summary>
    private sealed class FakeHub : HttpMessageHandler
    {
        private readonly Dictionary<string, (byte[] Body, string? Link)> _responses = [];
        private readonly Dictionary<string, byte[]> _files = [];
        private readonly Dictionary<string, string> _redirects = [];
        private readonly Dictionary<string, (int After, TaskCompletionSource? Reached)> _breaks = [];

        public List<Uri> Requests { get; } = [];

        /// <summary>Every file request (a redirect included): its URL, its Range header and the status served.</summary>
        public List<(Uri Uri, string? Range, int Status)> Served { get; } = [];

        /// <summary>The Range header and status of each resolve request for <paramref name="file"/>, in order.</summary>
        public List<(string? Range, int Status)> Resolves(string file) =>
            [.. Served.Where(s => s.Uri.AbsolutePath.EndsWith("/" + file)).Select(s => (s.Range, s.Status))];

        /// <summary>The first body of <paramref name="file"/> fails with a network error after <paramref name="after"/> bytes.</summary>
        public void Cut(string file, int after) => _breaks[file] = (after, null);

        /// <summary>
        /// The first body of <paramref name="file"/> stops after <paramref name="after"/> bytes until its read is cancelled;
        /// the task completes once it waits there.
        /// </summary>
        public Task Block(string file, int after)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _breaks[file] = (after, reached);
            return reached.Task;
        }

        public void Tree(
            string repo, string revision, (string Path, byte[] Data, string? Sha)[] files,
            string? cursor = null, string? nextCursor = null)
        {
            var tree = $"https://huggingface.co/api/models/{repo}/tree/{revision}?recursive=1";
            var items = files.Select(f => new
            {
                type = "file",
                oid = "0000000000000000000000000000000000000000",
                size = f.Data.Length,
                path = f.Path,
                // A null SHA lists the file as a plain git blob (no lfs block).
                lfs = f.Sha is null ? null : new { oid = f.Sha, size = f.Data.Length, pointerSize = 134 },
            });
            string? link = nextCursor is null ? null : $"<{tree}&cursor={nextCursor}>; rel=\"next\"";
            _responses[cursor is null ? tree : $"{tree}&cursor={cursor}"] = (JsonSerializer.SerializeToUtf8Bytes(items), link);
            foreach (var file in files)
            {
                _files[$"https://huggingface.co/{repo}/resolve/{revision}/{file.Path}"] = file.Data;
            }
        }

        /// <summary>
        /// <paramref name="url"/> answers with a 302 to <paramref name="location"/> (absolute or relative), which serves
        /// the bytes <paramref name="url"/> served.
        /// </summary>
        public void Redirect(string url, string location)
        {
            _redirects[url] = location;
            _files[new Uri(new Uri(url), location).AbsoluteUri] = _files[url];
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            var url = request.RequestUri!.OriginalString;
            if (_redirects.TryGetValue(url, out var location))
            {
                Served.Add((request.RequestUri, request.Headers.Range?.ToString(), 302));
                var redirect = new HttpResponseMessage(HttpStatusCode.Found) { Content = new ByteArrayContent([]) };
                redirect.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                return Task.FromResult(redirect);
            }
            if (_files.TryGetValue(url, out var body)) return Task.FromResult(Resolve(request, body));
            if (!_responses.TryGetValue(url, out var response))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });
            }
            var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(response.Body) };
            if (response.Link is not null) message.Headers.TryAddWithoutValidation("Link", response.Link);
            return Task.FromResult(message);
        }

        private HttpResponseMessage Resolve(HttpRequestMessage request, byte[] body)
        {
            var range = request.Headers.Range;
            var from = range?.Ranges.Single().From ?? 0;
            var status = range is null ? HttpStatusCode.OK : from >= body.Length ? HttpStatusCode.RequestedRangeNotSatisfiable : HttpStatusCode.PartialContent;
            Served.Add((request.RequestUri!, range?.ToString(), (int)status));
            if (status == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                var refused = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
                refused.Content.Headers.ContentRange = new ContentRangeHeaderValue(body.Length);
                return refused;
            }
            var tail = body[(int)from..];
            var file = request.RequestUri!.AbsolutePath[(request.RequestUri.AbsolutePath.LastIndexOf('/') + 1)..];
            HttpContent content = new ByteArrayContent(tail);
            if (_breaks.Remove(file, out var cut)) content = new StreamContent(new BrokenStream(tail, cut.After, cut.Reached));
            var message = new HttpResponseMessage(status) { Content = content };
            if (status == HttpStatusCode.PartialContent)
            {
                message.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, body.Length - 1, body.Length);
            }
            return message;
        }
    }

    /// <summary>
    /// A body that yields its first <c>after</c> bytes, then fails like a dropped connection, or, with
    /// <c>reached</c>, signals it and waits until its read is cancelled.
    /// </summary>
    private sealed class BrokenStream(byte[] data, int after, TaskCompletionSource? reached) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < after)
            {
                var count = Math.Min(buffer.Length, after - _position);
                data.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }
            if (reached is null) throw new IOException("The connection was reset.");
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
