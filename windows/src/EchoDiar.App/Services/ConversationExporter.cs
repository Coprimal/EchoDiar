using System.Diagnostics;
using System.Text;
using EchoDiar.App.Views;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Json;
using EchoDiar.Core.Model;
#if HAS_UNO
using EchoDiar.Platform.SystemServices;
#endif
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
#if !HAS_UNO
using Microsoft.Web.WebView2.Core;
#endif
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace EchoDiar.App.Services;

/// <summary>
/// The card's Export and Share actions (macOS <c>ConversationExporter.swift</c>): Markdown, PDF and SRT files of one
/// conversation, or its Markdown shared through the Windows share sheet. Only the Markdown (export and Share) has the
/// user's notes and moments; PDF and SRT do not. The save dialog shows at once; the conversation's files are read, and
/// Markdown and SRT built and written, off the UI thread. The PDF's HTML is built off the UI thread, then printed to
/// the file by a hidden WebView2 on the UI thread (WebView2 needs it); on Linux, which has none, PdfDocumentWriter
/// draws it off the UI thread. Failures are logged and shown in the window's dialog.
/// </summary>
internal static class ConversationExporter
{
    public static async Task ExportMarkdownAsync(Conversation conversation, XamlRoot? root)
    {
        if (Target.Of(conversation, root) is not { } target) return;
        if (await ChooseFileAsync(target, "Markdown", ".md") is not { } path) return;
        try
        {
            await Task.Run(() => Write(path, Content.Read(target, notesAndMoments: true).Markdown(target)));
        }
        catch (Exception e)
        {
            await FailAsync(target, e, "Markdown export");
        }
    }

    public static async Task ExportSrtAsync(Conversation conversation, XamlRoot? root)
    {
        if (Target.Of(conversation, root) is not { } target) return;
        if (await ChooseFileAsync(target, "SubRip (SRT)", ".srt") is not { } path) return;
        try
        {
            await Task.Run(() =>
            {
                var content = Content.Read(target);
                Write(path, ConversationExport.Srt(content.Segments, content.Name));
            });
        }
        catch (Exception e)
        {
            await FailAsync(target, e, "SRT export");
        }
    }

    public static async Task ExportPdfAsync(Conversation conversation, XamlRoot? root)
    {
        if (Target.Of(conversation, root) is not { } target) return;
        if (await ChooseFileAsync(target, "PDF", ".pdf") is not { } path) return;
#if HAS_UNO
        // LINUX-PERMANENT: no WebView2 to print it.
        try
        {
            await Task.Run(() => PdfDocumentWriter.Write(Content.Read(target).Html(target), path));
        }
        catch (Exception e)
        {
            await FailAsync(target, e, "PDF export");
        }
#else
        string html;
        try
        {
            html = await Task.Run(() => Content.Read(target).Html(target));
        }
        catch (Exception e)
        {
            await FailAsync(target, e, "PDF export");
            return;
        }
        await PrintPdfAsync(target, html, path);
#endif
    }

    /// <summary>
    /// Writes the Markdown to a file in its own folder under <see cref="ShareRoot"/>, then shows the Windows share sheet
    /// with it. The target app may read the file after the sheet closes, so it stays until the next Share, which first
    /// deletes every older share folder; it is deleted at once only when the sheet never got it.
    /// </summary>
    public static async Task ShareAsync(Conversation conversation, XamlRoot? root)
    {
        if (Target.Of(conversation, root) is not { } target) return;
        StorageFile file;
        var folder = Path.Combine(ShareRoot, Guid.NewGuid().ToString("N"));
        try
        {
            var path = await Task.Run(() =>
            {
                DeleteShares();
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, FileName(target.Title) + ".md");
                Write(path, Content.Read(target, notesAndMoments: true).Markdown(target));
                return path;
            });
            // Before the sheet shows, so DataRequested hands it over at once.
            file = await StorageFile.GetFileFromPathAsync(path);
        }
        catch (Exception e)
        {
            DeleteShare(folder);
            await FailAsync(target, e, "share");
            return;
        }
        try
        {
            var manager = DataTransferManagerInterop.GetForWindow(target.Window);
            // The window has one manager: a request the sheet never made must not hand over an older file.
            if (_shareRequest is { } previous) previous.Manager.DataRequested -= previous.Handler;
            // The sheet needs a title.
            var title = string.IsNullOrWhiteSpace(target.Title) ? "Recording" : target.Title;
            TypedEventHandler<DataTransferManager, DataRequestedEventArgs>? handler = null;
            handler = (sender, args) =>
            {
                sender.DataRequested -= handler;
                _shareRequest = null;
                args.Request.Data.Properties.Title = title;
                args.Request.Data.SetStorageItems(new IStorageItem[] { file });
            };
            manager.DataRequested += handler;
            _shareRequest = (manager, handler);
            DataTransferManagerInterop.ShowShareUIForWindow(target.Window);
        }
        catch (Exception e)
        {
            if (_shareRequest is { } pending)
            {
                pending.Manager.DataRequested -= pending.Handler;
                _shareRequest = null;
            }
            DeleteShare(folder);
            await FailAsync(target, e, "share");
        }
    }

    /// <summary>The app's own folder in the temporary folder: one subfolder per Share.</summary>
    private static string ShareRoot => Path.Combine(Path.GetTempPath(), "EchoDiar-share");

    /// <summary>Deletes every earlier Share's folder; one a target app still holds stays for the next Share.</summary>
    private static void DeleteShares()
    {
        string[] folders;
        try
        {
            if (!Directory.Exists(ShareRoot)) return;
            folders = Directory.GetDirectories(ShareRoot);
        }
        catch (Exception e)
        {
            AppLog.Warning("export", $"could not list the share folders: {AppLog.Describe(e)}");
            return;
        }
        foreach (var folder in folders) DeleteShare(folder);
    }

    /// <summary>Deletes one Share's folder (best effort: a failure only logs).</summary>
    private static void DeleteShare(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e)
        {
            AppLog.Warning("export", $"could not delete a share folder: {AppLog.Describe(e)}");
        }
    }

    /// <summary>The share sheet's request handler that has not run yet (UI thread only).</summary>
    private static (DataTransferManager Manager, TypedEventHandler<DataTransferManager, DataRequestedEventArgs> Handler)? _shareRequest;

    // Target

    /// <summary>
    /// What an action needs, taken at the click: the card's conversation changes with each update, and the card may
    /// leave the tree while the save dialog is open.
    /// </summary>
    private sealed record Target(string Title, string Folder, DateTimeOffset CreatedAt, bool HasTranscript, XamlRoot Root,
        WindowId WindowId, nint Window)
    {
        public static Target? Of(Conversation conversation, XamlRoot? root)
        {
            if (root?.ContentIslandEnvironment is not { } environment) return null;
            var id = environment.AppWindowId;
            return new Target(conversation.Title, conversation.Folder, conversation.CreatedAt, conversation.HasTranscript,
                root, id, Win32Interop.GetWindowFromWindowId(id));
        }
    }

    // Content

    /// <summary>
    /// What the exports are made of: the transcript's segments and display names, the newest summary with its checked
    /// task lines, and, for the Markdown only, the user's notes and moments.
    /// </summary>
    private sealed record Content(IReadOnlyList<Transcript.Segment> Segments, Transcript? Source, string? Summary,
        IReadOnlySet<int>? Checked, string Notes, IReadOnlyList<Bookmark> Bookmarks)
    {
        /// <summary>
        /// Reads the conversation's files, its notes and moments too when <paramref name="notesAndMoments"/> (private
        /// text: only the Markdown export and Share have them). Throws when it has a transcript that cannot be read, so
        /// an export never silently leaves it out; an unreadable checklist only loses the checks (the summary's own
        /// marks stay), unreadable notes or moments leave their section out.
        /// </summary>
        public static Content Read(Target target, bool notesAndMoments = false)
        {
            var transcript = target.HasTranscript ? Transcript.Read(target.Folder) : null;
            string? summary = null;
            IReadOnlySet<int>? checkedOrdinals = null;
            if (Conversation.ReadSummaryVersions(target.Folder).LastOrDefault() is { } newest)
            {
                summary = newest.Text;
                try
                {
                    checkedOrdinals = Checklist.Read(target.Folder).Checked(newest.Number, newest.Text);
                }
                catch (Exception e)
                {
                    AppLog.Warning("export", $"could not read the checklist of \"{target.Folder}\": {AppLog.Describe(e)}");
                }
            }
            var notes = notesAndMoments ? Conversation.ReadNotes(target.Folder) : "";
            IReadOnlyList<Bookmark> bookmarks = notesAndMoments ? Conversation.ReadBookmarks(target.Folder) : [];
            return new Content(transcript?.Segments ?? [], transcript, summary, checkedOrdinals, notes, bookmarks);
        }

        /// <summary>The speaker's display name, as the transcript shows it.</summary>
        public string Name(string speaker) => Source?.DisplayName(speaker) ?? Transcript.DefaultName(speaker);

        public string Markdown(Target target) => ConversationExport.Markdown(
            target.Title, target.CreatedAt, Segments, Name, Summary, Checked, TimeZoneInfo.Local, Notes, Bookmarks);

        public string Html(Target target) => ConversationExport.Html(
            target.Title, target.CreatedAt, Segments, Name, Summary, Checked, TimeZoneInfo.Local);
    }

    // Files

    /// <summary>
    /// The save dialog with the conversation's title as the name; null when cancelled, failed or refused. Never inside
    /// the conversation's folder nor the library's: nothing is written over a conversation's files.
    /// </summary>
    private static async Task<string?> ChooseFileAsync(Target target, string typeName, string extension)
    {
        var picker = new FileSavePicker(target.WindowId)
        {
            SuggestedFileName = FileName(target.Title),
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        picker.FileTypeChoices.Add(typeName, [extension]);
        string? path;
        try
        {
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception e)
        {
            AppLog.Error("export", $"the save dialog failed: {AppLog.Describe(e)}");
            return null;
        }
        if (string.IsNullOrEmpty(path)) return null;
        if (IsInside(path, target.Folder) || IsInside(path, App.Paths.Conversations))
        {
            await ShowAsync(target, Loc.T("Choose a place outside the conversation's folder."));
            return null;
        }
        return path;
    }

    private static bool IsInside(string path, string folder)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The conversation's title without the characters a file name cannot hold, or "Recording" (as macOS, no key).</summary>
    private static string FileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string([.. title.Select(c => invalid.Contains(c) ? '-' : c)]).Trim().TrimEnd('.');
        return name.Length == 0 ? "Recording" : name;
    }

    /// <summary>UTF-8 without a byte order mark, written atomically.</summary>
    private static void Write(string path, string text) => AtomicFile.Write(path, Encoding.UTF8.GetBytes(text));

#if !HAS_UNO
    // PDF

    /// <summary>A fallback print's WebView: kept until the next PDF export, since the system print dialog outlives the call.</summary>
    private static CoreWebView2Controller? _fallbackPrint;

    /// <summary>How long the document may take to load, and the PDF to print, before the export gives up.</summary>
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(30), PrintTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Prints the escaped HTML (no script, no external resource) to <paramref name="path"/> in a locked-down WebView
    /// (<see cref="Harden"/>) with its own profile. Primary route: a hidden WebView2 (a controller on the window, never
    /// in the XAML tree) and <c>PrintToPdfAsync</c>, portrait, default margins, backgrounds on. Fallback, when that call
    /// throws or reports failure: the system print dialog on the same loaded document, where the user picks "Microsoft
    /// Print to PDF". Without a WebView2 environment, when the document does not load, or when loading or printing
    /// times out or the WebView's process fails, nothing can print: the WebView closes and the error shows.
    /// </summary>
    private static async Task PrintPdfAsync(Target target, string html, string path)
    {
        var fallback = _fallbackPrint;
        _fallbackPrint = null;
        Close(fallback);
        CoreWebView2Environment environment;
        CoreWebView2Controller controller;
        try
        {
            // Its own user data folder, apart from any other WebView; the same options every time, as a folder needs.
            environment = await CoreWebView2Environment.CreateWithOptionsAsync(
                "", Path.Combine(App.Paths.Root, "WebView2Export"), new CoreWebView2EnvironmentOptions());
            controller = await environment.CreateCoreWebView2ControllerAsync(
                CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)target.Window));
        }
        catch (Exception e)
        {
            await FailAsync(target, e, "PDF export (WebView2)");
            return;
        }
        var keep = false;
        Exception? failure = null;
        CoreWebView2? webView = null;
        var processFailed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                processFailed.TrySetException(new WebViewFailedException($"The WebView2 process failed: {args.ProcessFailedKind}."));
            }
        }
        try
        {
            controller.IsVisible = false;
            webView = controller.CoreWebView2;
            webView.ProcessFailed += OnProcessFailed;
            Harden(environment, webView);
            if (!await WithinAsync(NavigateAsync(webView, html), processFailed.Task, LoadTimeout, "load"))
            {
                throw new InvalidOperationException("The document did not load.");
            }
            try
            {
                var settings = environment.CreatePrintSettings();
                settings.Orientation = CoreWebView2PrintOrientation.Portrait;
                settings.ShouldPrintBackgrounds = true;
                if (await WithinAsync(webView.PrintToPdfAsync(path, settings).AsTask(), processFailed.Task, PrintTimeout, "print")) return;
                AppLog.Warning("export", "PrintToPdfAsync reported a failure; showing the print dialog");
            }
            catch (Exception e) when (e is not WebViewFailedException)
            {
                AppLog.Warning("export", $"PrintToPdfAsync failed, showing the print dialog: {AppLog.Describe(e)}");
            }
            // A print that failed because the process died ends with the error, not a dialog on a dead WebView.
            if (processFailed.Task.IsCompleted) await processFailed.Task;
            webView.ShowPrintUI(CoreWebView2PrintDialogKind.System);
            _fallbackPrint = controller;
            keep = true;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (webView is not null) webView.ProcessFailed -= OnProcessFailed;
            if (!keep) Close(controller);
        }
        if (failure is not null) await FailAsync(target, failure, "PDF export");
    }

    /// <summary>
    /// Locks <paramref name="webView"/> down to the one document <see cref="NavigateAsync"/> loads, so the page never
    /// rests on the HTML's escaping alone: no script, dev tools, context menus, web messages, script dialogs, status bar,
    /// autofill or host objects; no frame navigation and no new window; and every resource request answered with an
    /// empty 403 (the <c>NavigateToString</c> document itself does not go through <c>WebResourceRequested</c>). The
    /// handlers stay for the WebView's life, the fallback print dialog's too.
    /// </summary>
    private static void Harden(CoreWebView2Environment environment, CoreWebView2 webView)
    {
        var settings = webView.Settings;
        settings.IsScriptEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreHostObjectsAllowed = false;
        webView.FrameNavigationStarting += (_, args) => args.Cancel = true;
        webView.NewWindowRequested += (_, args) => args.Handled = true;
        webView.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        webView.WebResourceRequested += (_, args) =>
            args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
    }

    /// <summary>Closes <paramref name="controller"/>; one that is already gone only logs.</summary>
    private static void Close(CoreWebView2Controller? controller)
    {
        try
        {
            controller?.Close();
        }
        catch (Exception e)
        {
            AppLog.Warning("export", $"could not close a print WebView: {e.GetType().Name}");
        }
    }

    /// <summary>
    /// Loads <paramref name="html"/>; true once it has loaded. Only the navigation this call starts may run: any later
    /// one (a refresh, a link) is cancelled for the WebView's life.
    /// </summary>
    private static async Task<bool> NavigateAsync(CoreWebView2 webView, string html)
    {
        var loaded = new TaskCompletionSource<bool>();
        var allowed = true;
        ulong? id = null;
        webView.NavigationStarting += (_, args) =>
        {
            if (allowed)
            {
                allowed = false;
                id = args.NavigationId;
            }
            else
            {
                args.Cancel = true;
            }
        };
        void OnCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId == id) loaded.TrySetResult(args.IsSuccess);
        }
        webView.NavigationCompleted += OnCompleted;
        try
        {
            webView.NavigateToString(html);
            return await loaded.Task;
        }
        finally
        {
            webView.NavigationCompleted -= OnCompleted;
        }
    }

    /// <summary>
    /// The result of <paramref name="work"/>; throws <see cref="WebViewFailedException"/> when the WebView's process
    /// fails first or <paramref name="timeout"/> passes. Abandoned work is still observed, so a late failure is harmless.
    /// </summary>
    private static async Task<bool> WithinAsync(Task<bool> work, Task<bool> processFailed, TimeSpan timeout, string what)
    {
        _ = work.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        Task<bool> first;
        try
        {
            first = await Task.WhenAny(work, processFailed).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new WebViewFailedException($"The PDF {what} timed out after {timeout.TotalSeconds} s.");
        }
        return await first;
    }

    /// <summary>The PDF WebView timed out or its process failed: the export ends with the error, not the print dialog.</summary>
    private sealed class WebViewFailedException(string message) : Exception(message);
#endif

    // Errors

    private static Task FailAsync(Target target, Exception error, string what)
    {
        AppLog.Error("export", $"conversation {what} failed: {AppLog.Describe(error)}");
        return ShowAsync(target, Loc.T("Could not export the conversation."));
    }

    /// <summary>
    /// The message in the window's dialog queue (<see cref="TitleBarToolbar.ShowDialogAsync"/>), so it never collides
    /// with another dialog; dropped (and logged) when one is open.
    /// </summary>
    private static async Task ShowAsync(Target target, string message)
    {
        if (target.Root.Content is not { } content || Find<TitleBarToolbar>(content) is not { } toolbar)
        {
            AppLog.Warning("export", $"no window to show \"{message}\"");
            return;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = target.Root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = message,
            CloseButtonText = Loc.T("OK"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (!await toolbar.ShowDialogAsync(dialog)) AppLog.Warning("export", $"another dialog is open; not shown: \"{message}\"");
    }

    /// <summary>The first <typeparamref name="T"/> in <paramref name="element"/>'s visual tree, breadth first.</summary>
    private static T? Find<T>(DependencyObject element) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>([element]);
        while (queue.TryDequeue(out var next))
        {
            if (next is T found) return found;
            var count = VisualTreeHelper.GetChildrenCount(next);
            for (var i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(next, i));
        }
        return null;
    }
}
