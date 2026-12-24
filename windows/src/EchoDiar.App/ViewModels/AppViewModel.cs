using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using EchoDiar.AI.Cloud;
using EchoDiar.App.Services;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Calendar;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.Screen;
using EchoDiar.Platform.SystemServices;
using EchoDiar.Transcribe;
using Microsoft.UI.Dispatching;

namespace EchoDiar.App.ViewModels;

public enum RouteKind { List, Conversation, Recording, Settings, Calendar }

/// <summary>
/// The tab of the conversation's AI panel, beside its transcript (macOS <c>AppModel.DetailTab</c>); Catch-up only for a
/// conversation with catch-ups.
/// </summary>
public enum DetailTab { Summary, CatchUp, Chat, Notes }

/// <summary>The recording page's right panel tab (macOS <c>AppModel.RecordingTab</c>): Catch-up | Chat | Notes.</summary>
public enum RecordingTab { CatchUp, Chat, Notes }

/// <summary>What the main window shows: the library list, one conversation, the recording page, Settings or the Calendar page.</summary>
public sealed record Route(RouteKind Kind, Guid? ConversationId = null)
{
    public static Route List { get; } = new(RouteKind.List);

    public static Route Recording { get; } = new(RouteKind.Recording);

    public static Route Settings { get; } = new(RouteKind.Settings);

    public static Route Calendar { get; } = new(RouteKind.Calendar);

    public static Route ForConversation(Guid id) => new(RouteKind.Conversation, id);
}

/// <summary>
/// The app state the screens show (the Windows counterpart of the macOS <c>AppModel</c>, MVP subset): navigation, the
/// library, recording, transcription jobs and model downloads. Lives on the UI thread; every service event is
/// dispatched to it.
/// </summary>
public sealed partial class AppViewModel : ObservableObject
{
    /// <summary>15 Hz: the elapsed time and level meters while recording.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(67);

    /// <summary>How long a title edit waits for the next keystroke before it is saved.</summary>
    private static readonly TimeSpan TitleSaveDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>How long <see cref="Shutdown"/> waits for a start under way and the stop that finishes the audio.</summary>
    private const uint ShutdownWaitMilliseconds = 10_000;

    private readonly AppServices _services;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly Dictionary<string, CancellationTokenSource> _downloadTokens = [];
    /// <summary>
    /// Each submitted job's cancellation, by conversation id, so Stop can cancel it (macOS <c>transcriptionTasks</c>).
    /// The token tells a job's own entry from a later job's for the same conversation, which it must not remove when it ends.
    /// </summary>
    private readonly Dictionary<Guid, (Guid Token, CancellationTokenSource Cts)> _transcriptionJobs = [];
    /// <summary>
    /// Jobs Stop cancelled that have not ended yet: their card shows "Stopping…" from the click on, while the job
    /// unwinds (its progress stays until <see cref="JobStep.Cancelled"/>, so no second job starts beside it).
    /// </summary>
    private readonly HashSet<Guid> _stopping = [];

    /// <summary>
    /// Launch: settings load, then recovery. A recording starts only after it, so it uses the loaded settings and
    /// recovery never marks the new session.
    /// </summary>
    private Task _recovery = Task.CompletedTask;

    /// <summary>
    /// The window closed: a start under way stops its recording instead of leaving it running, and nothing reaches the
    /// UI any more (no property change, no dispatched event, no timer, no step after a recording).
    /// </summary>
    private volatile bool _closing;

    /// <summary>The engine start under way, which <see cref="Shutdown"/> waits for before stopping.</summary>
    private Task<string?>? _startTask;

    /// <summary>The running recording's folder, for the steps after it ends.</summary>
    private string? _activeFolder;

    /// <summary>The current recording's screen video.</summary>
    private readonly ScreenRecordingController _screen;

    /// <summary>
    /// The current recording is marked "screen only" (<see cref="RecordingSession.SkipsTranscription"/>): no live
    /// transcript, no automatic transcription. Set before the engine creates the session, cleared at its end (macOS
    /// <c>currentRecordingSkipsTranscription</c>).
    /// </summary>
    private bool _recordingSkipsTranscription;

    private bool _systemAudioOff;

    /// <summary>
    /// The file time the screen video ends at, read just before a stop from EchoDiar stopped the audio; taken by the
    /// end snapshot. Guarded by <see cref="_videoStopGate"/>.
    /// </summary>
    private double? _videoStopTime;
    private readonly object _videoStopGate = new();

    private Route _route = Route.List;

    /// <summary>The library page the Calendar page was opened from.</summary>
    private Route _calendarReturnRoute = Route.List;

    private DetailTab _detailTab = DetailTab.Summary;
    private int _chatFocusRequests;
    private bool _aiPanelCollapsed;
    private AppSettings _settings = new();
    private IReadOnlyList<Conversation> _conversations = [];
    private RecordingEngine.Snapshot _recordingSnapshot = new();
    private double _micLevel;
    private double _systemLevel;
    private bool _isStarting;
    private string? _recordingError;
    private string? _recordingTitle;

    /// <summary>Saves <see cref="RecordingTitle"/> to <c>session.json</c> 300 ms after the last edit.</summary>
    private DispatcherQueueTimer? _titleSaveTimer;

    /// <summary>The last title write; each next one, and the stop, runs after it.</summary>
    private Task _titleWrite = Task.CompletedTask;
    private IReadOnlyDictionary<Guid, JobProgress> _transcriptionProgress = new Dictionary<Guid, JobProgress>();
    private IReadOnlyDictionary<Guid, string> _transcriptionErrors = new Dictionary<Guid, string>();
    private IReadOnlyDictionary<string, double> _downloads = new Dictionary<string, double>();
    private IReadOnlyDictionary<string, string> _downloadErrors = new Dictionary<string, string>();
    private IReadOnlySet<string> _installedModelIds = new HashSet<string>();
    private IReadOnlyList<AudioProcessGroup> _recordTargets = [];

    internal AppViewModel(AppServices services, DispatcherQueue dispatcher)
    {
        _services = services;
        _dispatcher = dispatcher;
        OrganizeStore = new OrganizeStore(services.Library.Root);
        _pollTimer = dispatcher.CreateTimer();
        _pollTimer.Interval = PollInterval;
        _pollTimer.Tick += (_, _) => PollRecording();
        Updater = new Updater(dispatcher);
        Updater.PropertyChanged += OnUpdaterChanged;
        EndPromptNotifier = new EndPromptNotifier(() => Settings.EndPromptNotification);
        _screen = new ScreenRecordingController(services.Engine, services.Paths.Probes, Post);
        _screen.Changed += () =>
        {
            OnPropertyChanged(nameof(ScreenOn));
            OnPropertyChanged(nameof(CanStartDuringRecording));
            OnPropertyChanged(nameof(Notice));
        };
        _screen.StartMissed += () =>
        {
            // Not over a next recording, whose own start cleared the message.
            if (!_closing && !IsRecording && !IsStarting)
                RecordingError = Loc.T("The recording ended before its screen video started: it has only the sound.");
        };
    }

    // State

    public Route Route
    {
        get => _route;
        private set
        {
            // Another page (the library, Settings, the Calendar) clears the search (macOS MainView.swift), before the route
            // changes: the library lists every conversation again before the page and the sidebar are shown. The list,
            // a conversation and the recording keep it, for the sidebar it filters (search results can be opened one after
            // another). The Settings page's search goes with it.
            if (PageOf(value) != PageOf(_route))
            {
                SearchTerm = "";
                SettingsSearchTerm = "";
            }
            // Another conversation opened (from outside the list too: Calendar, a citation) shows on its sidebar page,
            // before the route changes so the sidebar finds its card. Only here: paging with a conversation open stays
            // on the new page.
            if (value.ConversationId is { } id && id != _route.ConversationId) ShowLibraryPageOf(id);
            SetProperty(ref _route, value);
        }
    }

    /// <summary>The AI panel's tab: kept while another conversation opens from the sidebar.</summary>
    public DetailTab DetailTab
    {
        get => _detailTab;
        set => SetProperty(ref _detailTab, value);
    }

    /// <summary>
    /// The open conversation's AI panel is collapsed to a rail of tab buttons beside (under) the transcript (macOS
    /// <c>aiPanelCollapsed</c>). In memory only.
    /// </summary>
    public bool AIPanelCollapsed
    {
        get => _aiPanelCollapsed;
        set => SetProperty(ref _aiPanelCollapsed, value);
    }

    /// <summary>
    /// Bumped by an explicit request for the open conversation's Chat (Ctrl+I), so its question takes the focus even
    /// when Chat is already the tab; a conversation merely opened on Chat leaves the focus to the list (macOS
    /// <c>chatFocusRequests</c>).
    /// </summary>
    public int ChatFocusRequests
    {
        get => _chatFocusRequests;
        private set => SetProperty(ref _chatFocusRequests, value);
    }

    /// <summary>The conversation whose sidebar title is being renamed: opening Chat then leaves the cursor in its field.</summary>
    internal Guid? RenamingConversation { get; set; }

    public AppSettings Settings
    {
        get => _settings;
        private set
        {
            // Turning "wait" off releases a job waiting for energy saver.
            _services.Deferral.Enabled = value.DeferTranscriptionWhenConstrained;
            var old = _settings;
            // Before anything follows the change; the launch load sets it before the updater starts.
            ApplyOfflineMode(value.OfflineMode, turnedOn: value.OfflineMode && !old.OfflineMode);
            // The launch load included: AI jobs started afterwards spell the terms (macOS setSpellingTerms).
            _services.AI.SetSpellingTerms(value.Vocabulary);
            _services.AI.SetModelIdleMinutes(value.ModelIdleMinutes);
            if (!SetProperty(ref _settings, value)) return;
            OnPropertyChanged(nameof(RecordingLanguage));
            // "No system audio" counts only with "Record the screen too" on (macOS updateSettings).
            if (!value.ScreenRecordingEnabled) SystemAudioOff = false;
            if (value.ScreenRecordingEnabled != old.ScreenRecordingEnabled) OnPropertyChanged(nameof(ScreenRecordingOn));
            // The camera bubble follows its option during a video too (macOS setOverlays), wherever it was changed.
            if (value.ScreenCamera != old.ScreenCamera) _screen.SetCameraOption(value.ScreenCamera);
            if (value.ScreenCameraBlur != old.ScreenCameraBlur) _screen.SetCameraBlur(value.ScreenCameraBlur);
            SyncMeetingDetection();
            OnCalendarSettingsChanged(old.Calendar, value.Calendar);
            if (value.LibraryPageSize != old.LibraryPageSize) ResetLibraryPage();
        }
    }

    /// <summary>The library, newest first.</summary>
    public IReadOnlyList<Conversation> Conversations
    {
        get => _conversations;
        private set
        {
            if (!SetProperty(ref _conversations, value)) return;
            ClampLibraryPage();
            _ = LoadSearchDocumentsAsync();
        }
    }

    /// <summary>The recording state, with the elapsed time read at 15 Hz while recording.</summary>
    public RecordingEngine.Snapshot RecordingSnapshot
    {
        get => _recordingSnapshot;
        private set
        {
            var muted = _recordingSnapshot.MicMuted;
            var systemMuted = _recordingSnapshot.SystemMicMuted;
            if (!SetProperty(ref _recordingSnapshot, value)) return;
            OnPropertyChanged(nameof(IsRecording));
            if (value.MicMuted != muted) OnPropertyChanged(nameof(MicMuted));
            if (value.SystemMicMuted != systemMuted) OnPropertyChanged(nameof(SystemMicMuted));
        }
    }

    public bool IsRecording => RecordingSnapshot.State != RecordingEngine.State.Idle;

    /// <summary>The mic's peak level on a -60...0 dBFS scale (0...1), while recording.</summary>
    public double MicLevel
    {
        get => _micLevel;
        private set => SetProperty(ref _micLevel, value);
    }

    /// <summary>The system audio's peak level on a -60...0 dBFS scale (0...1), while recording.</summary>
    public double SystemLevel
    {
        get => _systemLevel;
        private set => SetProperty(ref _systemLevel, value);
    }

    /// <summary>A start is under way (waiting for recovery or opening the devices).</summary>
    public bool IsStarting
    {
        get => _isStarting;
        private set => SetProperty(ref _isStarting, value);
    }

    /// <summary>Why the last start or resume failed, or why the engine stopped on its own.</summary>
    public string? RecordingError
    {
        get => _recordingError;
        private set => SetProperty(ref _recordingError, value);
    }

    /// <summary>
    /// The current recording's title, trimmed: the calendar event's at start, then what the user types (written to
    /// <c>session.json</c>); null while blank (the default title) and when not recording (macOS <c>recordingTitle</c>).
    /// </summary>
    public string? RecordingTitle
    {
        get => _recordingTitle;
        private set => SetProperty(ref _recordingTitle, value);
    }

    /// <summary>Queued and running jobs by conversation id, and "needs model" results.</summary>
    public IReadOnlyDictionary<Guid, JobProgress> TranscriptionProgress
    {
        get => _transcriptionProgress;
        private set => SetProperty(ref _transcriptionProgress, value);
    }

    /// <summary>The last failed job's error by conversation id.</summary>
    public IReadOnlyDictionary<Guid, string> TranscriptionErrors
    {
        get => _transcriptionErrors;
        private set => SetProperty(ref _transcriptionErrors, value);
    }

    /// <summary>Running model downloads: catalog id to fraction (0...1).</summary>
    public IReadOnlyDictionary<string, double> Downloads
    {
        get => _downloads;
        private set => SetProperty(ref _downloads, value);
    }

    /// <summary>The last failed download's error by catalog id.</summary>
    public IReadOnlyDictionary<string, string> DownloadErrors
    {
        get => _downloadErrors;
        private set => SetProperty(ref _downloadErrors, value);
    }

    /// <summary>Catalog ids of the installed models.</summary>
    public IReadOnlySet<string> InstalledModelIds
    {
        get => _installedModelIds;
        private set
        {
            var old = _installedModelIds;
            if (!SetProperty(ref _installedModelIds, value)) return;
            OnPropertyChanged(nameof(HasTranscriptionModel));
            OnPropertyChanged(nameof(NeedsDiarizer));
            if (EmbeddingInstallChanged(old, value)) SyncLibraryIndex();
        }
    }

    /// <summary>
    /// At least one speech recognition model is installed, or the default engine is a configured cloud one (or a cloud one
    /// whose key is not read yet).
    /// </summary>
    public bool HasTranscriptionModel => ModelCatalog.Asr.Any(e => InstalledModelIds.Contains(e.Id)) || DefaultASRIsCloud
        || CloudTranscription.ProviderId(Settings.DefaultASRModelID) is not null && !ProvidersModel.KeysRead;

    /// <summary>
    /// "Tell speakers apart" is on but no diarization model is installed, the default diarizer is no configured cloud one
    /// and the default engine is no cloud one that labels the speakers itself.
    /// </summary>
    public bool NeedsDiarizer =>
        Settings.Diarization && !ModelCatalog.Diarization.Any(e => InstalledModelIds.Contains(e.Id)) && !CloudDiarizerAvailable
        && !DefaultASRLabelsSpeakers;

    /// <summary>The apps that can be recorded on their own, from the last refresh.</summary>
    public IReadOnlyList<AudioProcessGroup> RecordTargets
    {
        get => _recordTargets;
        private set => SetProperty(ref _recordTargets, value);
    }

    // Launch

    /// <summary>Loads the settings, recovers sessions a crash left open, then lists the library and the models.</summary>
    public async Task StartAsync()
    {
        _services.Library.Changed += list =>
        {
            StartupTrace.Write($"Library.Changed raised ({list.Count} conversations)");
            Post(() =>
            {
                StartupTrace.Write($"begin Conversations = {list.Count}");
                Conversations = list;
                DropDeletedVoiceAttempts();
                // An imported file's placeholder gives way to its listed conversation in the same update.
                AdoptImportedConversations();
                StartupTrace.Write("end Conversations");
                OnLibraryListed();
                if (_pendingUrlOpen is { } id)
                {
                    _pendingUrlOpen = null;
                    OpenFromUrl(id);
                }
            });
        };
        _services.Pipeline.Progress += progress => Post(() => ApplyProgress(progress));
#if HAS_UNO
        // Linux: the end of a recording waits for the record shortcut's keys (OnRecordHotKeyPressed).
        _services.Engine.SnapshotChanged += snapshot => Post(() => ApplySnapshotKeysUp(snapshot));
#else
        _services.Engine.SnapshotChanged += snapshot => Post(() => ApplySnapshot(snapshot));
#endif
        // An install that failed its check was deleted: its rows show Download again.
        _services.Models.InstallRemoved += removed => Post(() => _ = RefreshInstalledModelsAsync());
        FollowRouteChanges();
        _recovery = LoadAndRecoverAsync();
        await _recovery;
        // Before the setup below can complete them.
        PrepareWhatsNew();
        // Made with the loaded settings, so the cloud engines' keys are read for every saved provider (off the UI thread).
        ProvidersModel.Changed += OnProvidersChanged;
        // With the loaded settings (detection on or off).
        StartMeetingServices();
        // After the system events (its wake sync), with the loaded settings; the window already shows.
        StartCalendar();
        // With the loaded settings (each shortcut on or off).
        StartHotKeys();
        // Reads the tags and folders off the UI thread; the library load does not wait for it (macOS observeOrganize).
        _ = ObserveOrganizeAsync();
        _ = LoadRememberedVoicesAsync();
        // With the settings, before the library (macOS AppModel.start()).
        if (!Settings.OnboardingCompleted && !_closing) OnboardingRequested?.Invoke();
        StartupTrace.Write("begin library load");
        var list = await _services.Library.RefreshAsync();
        StartupTrace.Write($"end library load ({list.Count} conversations)");
        await RefreshInstalledModelsAsync();
        StartupTrace.Write($"installed models: {InstalledModelIds.Count}");
        _launchScan = CompressLeftoversAsync();
        // Auto-delete's launch run waits for the scan (RunRetentionAsync).
        SyncRetention();
        _ = VerifyInstalledModelsAsync();
        // After the library, so its check does not compete with the launch.
        if (!_closing) Updater.Start();
    }

    /// <summary>
    /// Once launch has settled (after the leftover scan): each installed model without a valid marker (an install from
    /// before markers) is hashed now, one at a time on a lowest-priority thread, so a load or a recording start seldom
    /// has to (<see cref="ModelStore.VerifiedFolder"/>; one that fails is deleted and its row refreshed).
    /// </summary>
    private async Task VerifyInstalledModelsAsync()
    {
        await _launchScan;
        var entries = ModelCatalog.All.Where(e => InstalledModelIds.Contains(e.Id) && !Downloads.ContainsKey(e.Id)).ToList();
        if (entries.Count == 0 || _closing) return;
        await Task.Factory.StartNew(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.Lowest;
            foreach (var entry in entries)
            {
                if (_closing) return;
                try
                {
                    _services.Models.VerifiedFolder(entry);
                }
                catch (Exception e)
                {
                    AppLog.Error("models", $"could not verify model {entry.Id}: {AppLog.Describe(e)}");
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private async Task LoadAndRecoverAsync()
    {
        Settings = await Task.Run(() =>
        {
            StartupTrace.Write("begin settings load");
            var settings = _services.Settings.Load();
            StartupTrace.Write("end settings load");
            return settings;
        });
        // Before anything else can log them (recovery, a later failure in StartAsync): the provider URLs, hosts, names and
        // header values join the redactor (ApplySettings replaces them on edits); then the launch header, one line per
        // field (AppLog writes it only once App configured it).
        Redactor.Shared.SetProviderLiterals(DiagnosticReport.ProviderLiterals(Settings));
        var header = DiagnosticReport.SystemInfoText(SystemInfoCollector.Collect(Settings, _services.Paths.Root));
        foreach (var line in header.Split('\n')) AppLog.Info("app", line);
        // Before any launch-time automatic path (library indexing, retried transcriptions) reads the providers; saved
        // through the usual delayed write (macOS migratingProviderAvailability().migratingAISettings()).
        ApplySettings(Settings.MigratingProviderAvailability().MigratingAISettings());
        OnPropertyChanged(nameof(NeedsDiarizer));
        StartupTrace.Write("settings applied");
        await Task.Run(Recover);
    }

    /// <summary>
    /// Stops a running recording before the app quits, so its audio file is finished; a start under way is waited for
    /// and stops itself. The last settings write is waited for too, then the live transcribers' unload (which does not
    /// decide the result). Every notes draft is written first, waited for at most 2 s on its own. All run off the UI
    /// thread, waited for at most 10 s without pumping its messages: a managed
    /// wait on this STA thread would run queued XAML work while the window closes. False when the wait timed out (a
    /// device open that hangs holds the engine): the engine must then not be touched again, and launch recovery
    /// finishes the session next time.
    /// </summary>
    public bool Shutdown()
    {
        _closing = true;
        // Before the system events go: its wake handler is removed from them.
        StopCalendar();
        // On the UI thread, before anything waits (the system events' window lives on it); silent, as _closing is set.
        StopMeetingServices();
        // Same thread rule: the shortcuts' window lives on the UI thread.
        StopHotKeys();
        // The AI job stops and keeps what it streamed; nothing waits for it.
        ShutdownAI();
        // The index pass stops; nothing waits for it either.
        ShutdownRAG();
        // An update check under way is cancelled (an install goes on: Windows quits the app for it).
        Updater.Dispose();
        _pollTimer.Stop();
        // A title edit still waiting for its delay is written now, and waited for before the stop.
        FlushRecordingTitle();
        var titleWrite = _titleWrite;
        // Every notes draft not saved yet is written now (macOS flushAllNotes), waited for below at most 2 s.
        FlushAllNotes();
        var notesWrite = _notesQueue;
        // A run under way asks before each deletion, and is told every conversation is busy now.
        _retention?.Stop();
        // Downloads pause, keeping their partial files: the next download resumes them (a Cancel would delete them).
        foreach (var id in _downloadTokens.Keys) _services.Models.Interrupt(id);
        // Queued compressions never start; one under way is cut off by the exit and redone at the next launch.
        _compressionCancel.Cancel();
        // A settings change still waiting for its debounce is written now, and waited for with the stop.
        FlushSettings();
        var settingsWrite = _settingsWrite;
        // Live transcribers stop now, in parallel with the recording's stop; waited for after it, apart.
        var transcribers = DisposeRecordingTranscribers();
        // The screen picker and outline close; the video is finished here, since the end snapshot no longer runs, and
        // a video that ended (early, or with a recording stopped just before the quit) is waited for while it finishes.
        var (video, videoEnded) = _screen.Shutdown();
        var waited = Stopwatch.StartNew();
        var start = _startTask;
        var stop = Task.Run(() =>
        {
            try
            {
                start?.Wait();
            }
            catch (AggregateException)
            {
                // A failed start left nothing running.
            }
            titleWrite.Wait(); // Never faults: each write catches its own error.
            var videoStop = StopEngine(video);
            try
            {
                video?.StopAsync(videoStop).Wait();
            }
            catch (AggregateException e)
            {
                AppLog.Error("screen", $"could not finish the screen video on quit: {AppLog.Describe(e)}");
            }
            videoEnded?.Wait(); // Never faults; at once when already finished.
        });
        // Before the stop's wait, which may give up: a stalled volume cannot keep the app from quitting either.
        var notesHandle = ((IAsyncResult)notesWrite).AsyncWaitHandle.SafeWaitHandle;
        if (WaitForSingleObject(notesHandle, NotesShutdownWaitMilliseconds) != WaitObject0)
        {
            AppLog.Error("library", "the notes were not saved in time on quit.");
        }
        var handle = ((IAsyncResult)Task.WhenAll(stop, settingsWrite)).AsyncWaitHandle.SafeWaitHandle;
        if (WaitForSingleObject(handle, ShutdownWaitMilliseconds) != WaitObject0)
        {
            AppLog.Error("recording", "the recording did not stop in time on quit.");
            return false;
        }
        if (stop.Exception is { } error) AppLog.Error("recording", $"could not stop recording on quit: {AppLog.Describe(error)}");
        // The engine no longer calls the transcribers; one still decoding only delays the exit, within the same 10 s.
        var left = (uint)Math.Max(0, ShutdownWaitMilliseconds - waited.ElapsedMilliseconds);
        var transcribersHandle = ((IAsyncResult)transcribers).AsyncWaitHandle.SafeWaitHandle;
        if (WaitForSingleObject(transcribersHandle, left) != WaitObject0)
        {
            AppLog.Warning("transcribe", "the live transcriber did not stop in time on quit.");
        }
        return true;
    }

    private const uint WaitObject0 = 0;

    private const uint WaitTimeout = 0x102;

    /// <summary>
    /// Waits on a task's wait handle: kernel32's wait on Windows (no message pumping, so no reentrancy on the UI thread,
    /// unlike <see cref="WaitHandle.WaitOne(int)"/> on an STA thread); elsewhere <see cref="WaitHandle.WaitOne(int)"/>,
    /// which has no STA to pump. Either way <see cref="WaitObject0"/> once the handle is set, else
    /// <see cref="WaitTimeout"/>, with no throw when the task faulted (unlike <see cref="Task.Wait()"/>).
    /// </summary>
    private static uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, uint milliseconds)
    {
        if (OperatingSystem.IsWindows()) return Kernel32WaitForSingleObject(handle, milliseconds);
        return new BorrowedWaitHandle(handle).WaitOne((int)milliseconds) ? WaitObject0 : WaitTimeout;
    }

    [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject")]
    private static extern uint Kernel32WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, uint milliseconds);

    /// <summary>Waits on a handle another WaitHandle owns (the task's); never disposed, so the handle stays open.</summary>
    private sealed class BorrowedWaitHandle : WaitHandle
    {
        public BorrowedWaitHandle(Microsoft.Win32.SafeHandles.SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread, unless the window closed before or meanwhile.</summary>
    private void Post(Action action)
    {
        if (_closing) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (!_closing) action();
        });
    }

    /// <summary>Silent once the window closed: its controls fail every call, and a failure in a dispatched callback ends the app.</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_closing) base.OnPropertyChanged(e);
    }

    private void Recover()
    {
        DateTimeOffset? startedAt = null;
        try
        {
            using var process = Process.GetCurrentProcess();
            startedAt = process.StartTime;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // Without a start time every session with this pid counts as this process's own.
        }
        StartupTrace.Write("begin recovery");
        var recovered = SessionRecovery.Recover(_services.Paths.Conversations, ProcessInfo.IsAlive, Environment.ProcessId, startedAt);
        foreach (var result in recovered) Debug.WriteLine($"EchoDiar: {result.State} {result.Folder} ({result.Duration:0.0} s)");
        StartupTrace.Write($"end recovery ({recovered.Count} recovered)");
    }

    // Navigation

    /// <summary>
    /// Shows the conversation: with Summary in its AI panel from the library list, on the shown tab from the sidebar
    /// (macOS ConversationCard <c>open</c>).
    /// </summary>
    public void Open(Guid id)
    {
        if (Route.Kind == RouteKind.List) DetailTab = DetailTab.Summary;
        Route = Route.ForConversation(id);
    }

    /// <summary>The conversation an <c>echodiar://open</c> URL asked for before the library was first listed; the last one wins.</summary>
    private Guid? _pendingUrlOpen;

    /// <summary>
    /// An <c>echodiar://</c> URL (App, on the UI thread, once <see cref="StartAsync"/> has begun) (macOS AppModel
    /// <c>handle</c>). <c>open</c> selects the conversation at once (its page loads as from a card), or once the library
    /// is first listed, and brings the main window forward (from the tray too); an id not in the library selects and
    /// shows nothing (a launch by the URL shows the window anyway). The recording commands act only while Settings
    /// allows them, as Record does (<see cref="RequestRecording"/>); a start while a recording runs or starts, and a stop
    /// while idle, do nothing.
    /// </summary>
    public void HandleUrl(AppUrl url)
    {
        if (_closing) return;
        PostponeWhatsNew();
        if (url is AppUrl.Open open)
        {
            if (_libraryLoaded) OpenFromUrl(open.Id);
            else _pendingUrlOpen = open.Id;
            return;
        }
        _ = RunUrlRecordingCommandAsync(url);
    }

    /// <summary>After the settings load and recovery, so the switch read is the saved one (a launch by the URL).</summary>
    private async Task RunUrlRecordingCommandAsync(AppUrl url)
    {
        try
        {
            await _recovery;
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"launch failed, {UrlLog.Route(url)} ignored: {AppLog.Describe(e)}");
            UrlLog.Write(App.DataRoot, $"launch failed, {UrlLog.Route(url)} ignored: {e.GetType().Name}");
            return;
        }
        if (_closing) return;
        if (!Settings.UrlRecordingCommandsEnabled)
        {
            AppLog.Info("app", $"URL recording commands are off, {UrlLog.Route(url)} ignored");
            UrlLog.Write(App.DataRoot, $"recording commands are off, {UrlLog.Route(url)} ignored");
            return;
        }
        switch (url)
        {
            case AppUrl.StartRecording when !IsRecording:
            case AppUrl.ToggleRecording:
                RequestRecording();
                break;
            case AppUrl.StopRecording when IsRecording:
                _ = StopRecordingAsync();
                break;
        }
    }

    private void OpenFromUrl(Guid id)
    {
        if (Conversations.All(c => c.Id != id))
        {
            AppLog.Warning("app", $"no conversation {id} for the URL");
            UrlLog.Write(App.DataRoot, $"no conversation {id} ({Conversations.Count} listed)");
            return;
        }
        Open(id, DetailTab.Summary);
        MainWindowRequested?.Invoke();
    }

    /// <summary>Ctrl+I: the open conversation's Chat tab, with the cursor in its question (macOS <c>requestChat</c>).</summary>
    public void RequestChat()
    {
        DetailTab = DetailTab.Chat;
        AIPanelCollapsed = false;
        ChatFocusRequests++;
    }

    public void ShowRecording() => Route = Route.Recording;

    /// <summary>The library list, from any page, without the library chat (macOS showLibrary, ⌘2).</summary>
    public void ShowLibrary()
    {
        Route = Route.List;
        GlobalChatOpen = false;
    }

    /// <summary>The main window is shown (not hidden in the tray), even behind other apps or minimized; set by the App.</summary>
    internal Func<bool> MainWindowOpen { get; set; } = () => false;

    /// <summary>The main window was closed to the tray: it opens again on the list, without a search (macOS windowWillClose).</summary>
    internal void MainWindowHidden()
    {
        if (_closing) return;
        InterruptWhatsNew();
        Route = Route.List;
        SearchTerm = "";
        SettingsSearchTerm = "";
    }

    /// <summary>
    /// The setup window should show, from its first step (macOS <c>OnboardingWindow.shared.show</c>): at launch until
    /// it is completed, and from "Run setup again". Raised on the UI thread.
    /// </summary>
    public event Action? OnboardingRequested;

    /// <summary>
    /// "Run setup again" in General: leaves the flag as it is, so an existing user never sees the setup at launch again
    /// (macOS AppModel <c>showOnboarding</c>).
    /// </summary>
    public void ShowOnboarding()
    {
        if (_closing) return;
        OnboardingRequested?.Invoke();
    }

    /// <summary>
    /// The setup's Skip setup, Finish, or a close the user started (not quitting): saved through the settings queue like
    /// every settings change.
    /// </summary>
    public void CompleteOnboarding() => ApplySettings(Settings.CompletingOnboarding());

    /// <summary>
    /// The Calendar page; Back returns to the library page it was opened from (from Settings, to the page Settings was
    /// opened from) (macOS AppModel <c>openCalendar</c>).
    /// </summary>
    public void OpenCalendar()
    {
        switch (Route.Kind)
        {
            case RouteKind.Calendar:
                break;
            case RouteKind.Settings:
                if (_settingsReturnRoute.Kind != RouteKind.Calendar) _calendarReturnRoute = _settingsReturnRoute;
                break;
            default:
                _calendarReturnRoute = Route;
                break;
        }
        Route = Route.Calendar;
    }

    /// <summary>
    /// Back: a conversation or the recording goes to the list (the sidebar keeps its tab); the list has nowhere to go
    /// back to (the library chat is a sidebar tab, not a page); Settings and the Calendar page go to the page they were
    /// opened from, or the list when that conversation is gone or that recording has ended (macOS AppModel
    /// <c>goBack</c>).
    /// </summary>
    public void GoBack()
    {
        if (Route.Kind == RouteKind.List) return;
        Route = Route.Kind switch
        {
            RouteKind.Settings => ReturnRoute(_settingsReturnRoute),
            RouteKind.Calendar => ReturnRoute(_calendarReturnRoute),
            _ => Route.List,
        };
    }

    /// <summary>The pages that slide on macOS (MainView.swift <c>Page</c>): the list, a conversation and the recording share
    /// the library page.</summary>
    public static int PageOf(Route route) => route.Kind switch
    {
        RouteKind.Settings => 2,
        RouteKind.Calendar => 3,
        _ => 1,
    };

    // Deleting

    /// <summary>Not while it is recorded, compressed or transcribed.</summary>
    public bool CanDelete(Conversation conversation) =>
        conversation.Status is not (ConversationStatus.Recording or ConversationStatus.Compressing) && !IsTranscribing(conversation.Id);

    /// <summary>
    /// Raised on the UI thread before a conversation's audio, video or folder is deleted: its open player and video pane
    /// must close the files first, or the move to the Recycle Bin finds them in use.
    /// </summary>
    public event Action<Guid>? ReleasingAudio;

    /// <summary>
    /// Moves the conversation to the Recycle Bin; its page goes back to the list first (to <paramref name="replacement"/>
    /// instead, on the same tab: a delete from the keyboard opens the next card without showing the list), and once its AI
    /// job, cancelled first without saving (also after a Stop), has ended: a summary or chat written after the move would
    /// recreate the folder (macOS <c>deleteConversation</c>).
    /// </summary>
    public async Task DeleteConversationAsync(Guid id, Guid? replacement = null)
    {
        ReleasingAudio?.Invoke(id);
        if (Route.ConversationId == id) Route = replacement is { } next ? Route.ForConversation(next) : Route.List;
        // Its AI job's stream now ends with an error, which must not show as the AI error.
        var added = _deletingConversationIds.Add(id);
        try
        {
            await CancelAIJobAsync(id);
            await StopSavingVoicesAsync(id);
            // Its page may have been opened again meanwhile.
            ReleasingAudio?.Invoke(id);
            // Its transcript stays in the warm chat model's state until that model is unloaded; nothing waits for it.
            _ = _services.AI.ReleaseWarmModelAsync(id);
            await _services.Library.DeleteAsync(id);
            await OrganizeConversationsDeletedAsync([id]);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not delete conversation {id}: {AppLog.Describe(e)}");
        }
        finally
        {
            if (added) _deletingConversationIds.Remove(id);
        }
    }

    /// <summary>Moves the conversation's audio to the Recycle Bin; its transcript, summary and chat stay.</summary>
    public async Task DeleteAudioAsync(Guid id)
    {
        ReleasingAudio?.Invoke(id);
        try
        {
            await StopSavingVoicesAsync(id);
            // Its page may have been opened again meanwhile.
            ReleasingAudio?.Invoke(id);
            await _services.Library.DeleteAudioAsync(id);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not delete the audio of conversation {id}: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// Moves the conversation's video to the Recycle Bin; its audio, transcript, summary and chat stay (macOS
    /// <c>deleteVideo</c>). Its open page lets go of the files first and, listed again without the video, reopens the
    /// audio without the pane. The caller asks first.
    /// </summary>
    public async Task DeleteVideoAsync(Guid id)
    {
        ReleasingAudio?.Invoke(id);
        try
        {
            await _services.Library.DeleteVideoAsync(id);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not delete the video of conversation {id}: {AppLog.Describe(e)}");
        }
    }

    // Recording

    /// <summary>
    /// Records <paramref name="app"/>'s audio (null: all system audio) and the mic, after launch recovery.
    /// <paramref name="calendarEvent"/>: the calendar event recorded, whose title is the recording's from the first
    /// <c>session.json</c> and which, with "Stop when the event ends", prompts a stop after its end. The recording page shows at once ("Starting…" until it runs). A
    /// start from EchoDiar's own windows, shortcuts or tray brings the main window forward on it; without
    /// <paramref name="bringForward"/> (the pill's Record and Join, automatic starts) it is only selected in a shown window,
    /// so the meeting app keeps the focus (macOS <c>startRecording</c>).
    /// <paramref name="screen"/> is also recorded once the engine runs (a video that cannot start leaves the sound as it
    /// is); <paramref name="systemAudio"/> false records the mic only; <paramref name="skipsTranscription"/> marks the
    /// recording "screen only", never transcribed automatically. Only a pick from the screen picker of
    /// <see cref="RequestRecording"/> passes them; every other start records the system audio and transcribes.
    /// </summary>
    public async Task StartRecordingAsync(
        AudioProcessGroup? app, CalendarEvent? calendarEvent = null, bool bringForward = true, ScreenSource? screen = null,
        bool systemAudio = true, bool skipsTranscription = false)
    {
        if (IsRecording || IsStarting || _closing) return;
        // A picker opened by Record picks nothing now (a calendar or meeting start while it is open).
        _screen.CancelPicker();
        lock (_videoStopGate) _videoStopTime = null;
        _recordingEvent = null;
        if (Updater.IsInstalling)
        {
            // Windows closes the app once the update is downloaded: the recording would be cut off.
            AutoStartedAppName = null;
            RecordingError = InstallingNotice;
            return;
        }
        IsStarting = true;
        RecordingError = null;
        RecordingSkipsTranscription = skipsTranscription;
        // Before the page shows, so the recording page and card show it from their first frame.
        var eventTitle = TrimmedTitle(calendarEvent?.Title);
        var eventAttendees = calendarEvent?.AttendeeNames ?? [];
        RecordingTitle = eventTitle;
        // A catch-up still writing for the previous recording finishes and saves in its folder, out of sight.
        ResetCatchUps();
        ResetRecordingPage();
        RecordingNotes = "";
        if (bringForward)
        {
            ShowRecording();
            MainWindowRequested?.Invoke();
        }
        else if (MainWindowOpen())
        {
            ShowRecording();
        }
        RecordingSourceName = app?.Name;
        RecordingSourceRootPid = app?.RootPid;
        var root = _services.Paths.Conversations;
        try
        {
            await _recovery;
            var language = RecordingLanguage;
            var micEndpointId = Settings.MicDeviceUID;
            // Before the engine starts, with the engine's first marker language, so the prior's engine is the one the
            // Stop job resolves to. A "screen only" recording has no live transcript (macOS startRecordingTranscriber).
            if (skipsTranscription)
            {
                _services.Engine.LiveSink = null;
                RecordingCaptions = null;
            }
            else
            {
                await AttachRecordingTranscriberAsync(language);
            }
            var target = CaptureTarget.Global;
            Guid? sessionId = null;
            _startTask = Task.Run<string?>(() =>
            {
                if (_closing) return null;
                target = Resolved(app);
                var folder = _services.Engine.Start(
                    target, language, micEndpointId, root, eventTitle, systemAudio, skipsTranscription, eventAttendees);
                // The conversation's id, for the default folder (its session.json was just written).
                sessionId = ReadSession(folder)?.Id;
                if (!_closing) return folder;
                // The window closed while the devices opened: nothing else would stop this recording.
                _services.Engine.Stop();
                return null;
            });
            var folder = await _startTask;
            // The window may have closed while the devices opened: Shutdown stopped the timer for good.
            if (_closing) return;
            _activeFolder = folder;
            SyncLiveSize();
            if (_activeFolder is null) return;
            if (sessionId is { } id) FileNewMeeting(id);
            // Notes typed while it started, now that their folder exists.
            if (RecordingNotes.Length > 0)
            {
                EditNotes(RecordingNotes, _activeFolder);
                FlushNotes(_activeFolder);
            }
            if (screen is { } source) _screen.Start(source, _activeFolder, Settings, skipsTranscription);
            AppLog.Info("recording", $"recording started (mic on, system audio {(systemAudio ? "on" : "off")}, "
                + $"screen {(screen is not null ? "on" : "off")})");
            _ = LoadLiveChatAsync(_activeFolder);
            _pollTimer.Start();
            BeginEndWatch(target);
            CalendarRecordingStarted(calendarEvent);
            // Edited while the devices opened, when the engine had no session to write it to.
            if (RecordingTitle != eventTitle) QueueTitleWrite();
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not start recording: {AppLog.Describe(e)}");
            CancelRecordingTranscriber();
            RecordingSkipsTranscription = false;
            RecordingSourceName = null;
            RecordingSourceRootPid = null;
            AutoStartedAppName = null;
            RecordingTitle = null;
            RecordingNotes = "";
            RecordingError = e is RecordingDiskFullException
                ? Loc.T("There is not enough free disk space to record.")
                : $"{Loc.T("The recording could not start.")} ({e.Message})";
            // The recording page opened before the start; nothing to show there now.
            if (Route.Kind == RouteKind.Recording) Route = Route.List;
        }
        finally
        {
            IsStarting = false;
        }
    }

    /// <summary>Ctrl+R and the hot key: <see cref="RequestRecording"/>.</summary>
    public void ToggleRecording() => RequestRecording();

    /// <summary>
    /// The effective "Record the screen too" (macOS <c>settings.screenRecordingEnabled</c>): the stored option, unless
    /// the build's flag turned screen recording off. Record opens the screen picker, and the picked recording reads
    /// <see cref="SystemAudioOff"/> and "Transcribe this recording", only on it.
    /// </summary>
    public bool ScreenRecordingOn => Features.ScreenRecording && Settings.ScreenRecordingEnabled;

    /// <summary>
    /// "No system audio" in the Record menu, offered with "Record the screen too" on (turning it off clears this): a
    /// screen recording then records the mic only. Choosing it sets the target back to all system audio; picking a
    /// target clears it. Memory only, as <see cref="SelectedTarget"/> (macOS <c>systemAudioOff</c>).
    /// </summary>
    public bool SystemAudioOff
    {
        get => _systemAudioOff;
        set
        {
            if (value) SelectedTarget = null;
            SetProperty(ref _systemAudioOff, value);
        }
    }

    /// <summary>A screen video is starting or running in the current recording, paused included (macOS <c>isOn</c>).</summary>
    public bool ScreenOn => _screen.IsOn;

    /// <summary>
    /// The screen can be turned on in the current recording: it is off and the video has not ended on an error. The
    /// screen buttons also stay off while paused; turning the screen off works while paused.
    /// </summary>
    public bool CanStartDuringRecording => _screen.CanStartDuringRecording;

    /// <summary>Why the screen video ended before the recording or could not be turned on; null = nothing to say.</summary>
    public string? Notice => _screen.Notice;

    /// <summary>
    /// Record, Ctrl+R, the hot key, Start in the tray and the welcome pane (macOS <c>toggleRecording</c>): stops a
    /// running recording; nothing while one starts; with <see cref="ScreenRecordingOn"/> opens the screen picker, whose
    /// pick starts the recording; else records <see cref="SelectedTarget"/>.
    /// </summary>
    public void RequestRecording()
    {
        if (IsRecording) _ = StopRecordingAsync();
        else if (IsStarting) return;
        else if (ScreenRecordingOn) _ = PickScreenAsync(duringRecording: false);
        else _ = StartRecordingAsync(SelectedTarget);
    }

    /// <summary>
    /// The screen toggle of the toolbar, the pill and the tray, any number of times in a recording (macOS
    /// <c>toggleScreenRecording</c>). On: opens the screen picker; the pick turns the screen on. Not while paused, nor
    /// once the video ended on an error. Off: the screen is off from the audio file's current time.
    /// </summary>
    public void ToggleScreenRecording()
    {
        if (_activeFolder is null) return;
        if (_screen.IsOn) _screen.ScreenOff();
        else if (_screen.CanStartDuringRecording && _services.Engine.CurrentSnapshot().State == RecordingEngine.State.Recording)
        {
            _ = PickScreenAsync(duringRecording: true);
        }
    }

    /// <summary>
    /// Opens the screen picker; the pick is checked against the state it arrives in (macOS <c>startPickedScreen</c>). For
    /// a new recording: <see cref="SelectedTarget"/> (all system audio and the mic only with <see cref="SystemAudioOff"/>)
    /// with the screen, marked "screen only" when "Transcribe this recording" is off; dropped when a recording runs or
    /// starts meanwhile. During a recording: the screen turned on, unless it ended, paused or the screen came on
    /// meanwhile. Esc starts nothing.
    /// </summary>
    private async Task PickScreenAsync(bool duringRecording)
    {
        if (await _screen.PickAsync(duringRecording, Settings.ScreenShowsCursor) is not { } source || _closing) return;
        if (!duringRecording)
        {
            if (IsRecording || IsStarting) return;
            var systemAudioOff = SystemAudioOff;
            await StartRecordingAsync(systemAudioOff ? null : SelectedTarget, screen: source, systemAudio: !systemAudioOff,
                skipsTranscription: !Settings.ScreenTranscribes);
            return;
        }
        if (_activeFolder is not { } folder || _services.Engine.CurrentSnapshot().State != RecordingEngine.State.Recording
            || !_screen.CanStartDuringRecording)
        {
            return;
        }
        _screen.StartDuringRecording(source, folder, Settings, _recordingSkipsTranscription);
    }

    /// <summary>Pauses (both devices closed) or resumes the recording.</summary>
    public async Task TogglePauseAsync()
    {
        var state = RecordingSnapshot.State;
        if (state == RecordingEngine.State.Idle) return;
        var transcriber = _recordingTranscriber;
        // The video pauses before the sound and resumes after it, so it never runs past the audio file's clock.
        if (state == RecordingEngine.State.Recording) _screen.Pause();
        try
        {
            await Task.Run(() =>
            {
                if (state == RecordingEngine.State.Recording)
                {
                    _services.Engine.Pause();
                    // The writer flushed its last frames through the sink before Pause returned.
                    transcriber?.Flush();
                }
                else
                {
                    _services.Engine.Resume();
                }
            });
            if (state == RecordingEngine.State.Paused)
            {
                _screen.Resume();
            }
            else if (_recordingTranscriber is { } late && !ReferenceEquals(late, transcriber))
            {
                // Started mid-recording (StartLiveRealtimeNow) while the pause was on its way: its sockets close too.
                await Task.Run(late.Flush);
            }
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not resume recording: {AppLog.Describe(e)}");
            RecordingError = $"{Loc.T("The recording could not resume.")} ({e.Message})";
        }
    }

    /// <summary>Stops the recording after the title edits still waiting for their delay; the end snapshot runs the steps after it.</summary>
    public Task StopRecordingAsync()
    {
        if (IsRecording) AppLog.Info("recording", $"recording stopped ({LogSeconds(RecordingSnapshot.Elapsed)} s)");
        FlushRecordingTitle();
        var titleWrite = _titleWrite;
        var video = _screen.Recorder;
        return Task.Run(async () =>
        {
            await titleWrite;
            StopEngine(video);
        });
    }

    /// <summary>
    /// Stops the audio (off the UI thread). The screen <paramref name="video"/>, if any, is paused first and its end read
    /// from the engine just before the audio stops, so no frame is written past it; the end snapshot finishes the video
    /// at that time. Returns it (null without a video, or when the engine was already idle).
    /// </summary>
    private double? StopEngine(ScreenRecorder? video)
    {
        double? time = null;
        if (video is not null)
        {
            video.Pause();
            time = _services.Engine.FileTime(Stopwatch.GetElapsedTime(0).Ticks);
        }
        lock (_videoStopGate) _videoStopTime = time;
        _services.Engine.Stop();
        return time;
    }

    /// <summary>
    /// Renames the current recording at once (the page and the card) and in its <c>session.json</c> 300 ms after the
    /// last edit, off the UI thread; blank goes back to the recorded calendar event's title, or the default one. Ignored
    /// when not recording (macOS <c>setRecordingTitle</c>).
    /// </summary>
    public void SetRecordingTitle(string? title)
    {
        if (_closing || (!IsRecording && !IsStarting)) return;
        var trimmed = TrimmedTitle(title);
        if (trimmed == RecordingTitle) return;
        RecordingTitle = trimmed;
        // A title hides the calendar suggestion; clearing it looks for one again.
        UpdateCalendarSuggestion();
        if (_titleSaveTimer is null)
        {
            _titleSaveTimer = _dispatcher.CreateTimer();
            _titleSaveTimer.Interval = TitleSaveDelay;
            _titleSaveTimer.IsRepeating = false;
            _titleSaveTimer.Tick += (_, _) => QueueTitleWrite();
        }
        _titleSaveTimer.Stop();
        _titleSaveTimer.Start();
    }

    /// <summary>Writes a title edit still waiting for its delay now (the recording stops).</summary>
    private void FlushRecordingTitle()
    {
        if (_titleSaveTimer is { IsRunning: true }) QueueTitleWrite();
    }

    /// <summary>Writes the current title to the engine off the UI thread, after the writes queued before.</summary>
    private void QueueTitleWrite()
    {
        _titleSaveTimer?.Stop();
        var title = RecordingTitle ?? _recordingEvent?.Title;
        _titleWrite = _titleWrite.ContinueWith(_ =>
        {
            try
            {
                _services.Engine.SetTitle(title);
            }
            catch (Exception e)
            {
                AppLog.Error("recording", $"could not save the recording title: {AppLog.Describe(e)}");
            }
        }, TaskScheduler.Default);
    }

    /// <summary><paramref name="title"/> without surrounding whitespace; null when blank.</summary>
    private static string? TrimmedTitle(string? title) => string.IsNullOrWhiteSpace(title) ? null : title.Trim();

    /// <summary>Reloads the apps for the target picker, off the UI thread.</summary>
    public async Task RefreshRecordTargetsAsync()
    {
        try
        {
            RecordTargets = await Task.Run(() => AudioSessions.Groups());
        }
        catch (Exception e)
        {
            AppLog.Warning("recording", $"could not list audio apps: {AppLog.Describe(e)}");
        }
    }

    /// <summary>A picked app gets its current processes (they may have changed since the picker was filled).</summary>
    private static CaptureTarget Resolved(AudioProcessGroup? app)
    {
        if (app is null) return CaptureTarget.Global;
        var fresh = AudioSessions.Groups().FirstOrDefault(g => g.Exe == app.Exe);
        return CaptureTarget.ForApp(fresh ?? app);
    }

    private void PollRecording()
    {
        if (_closing) return;
        var snapshot = _services.Engine.CurrentSnapshot();
        if (snapshot.State == RecordingEngine.State.Idle)
        {
            StopPolling();
            return;
        }
        RecordingSnapshot = snapshot;
        var (mic, system) = _services.Engine.CurrentLevels();
        MicLevel = Fraction(mic);
        SystemLevel = Fraction(system);
    }

    private void StopPolling()
    {
        _pollTimer.Stop();
        MicLevel = 0;
        SystemLevel = 0;
    }

    /// <summary>The single consumer of the engine's snapshots: an end snapshot, user stop or not, finishes the recording.</summary>
    private void ApplySnapshot(RecordingEngine.Snapshot snapshot)
    {
        if (_closing) return;
        RecordingSnapshot = snapshot;
        if (snapshot.State != RecordingEngine.State.Idle)
        {
            if (!_pollTimer.IsRunning) _pollTimer.Start();
            return;
        }
        StopPolling();
        RecordingSourceName = null;
        RecordingSourceRootPid = null;
        // An edit still waiting is dropped: the engine has no session to write it to now.
        _titleSaveTimer?.Stop();
        RecordingTitle = null;
        CalendarSuggestion = null;
        _dismissedSuggestionIds.Clear();
        if (snapshot.EndReason is not { } reason) return;
        EndEndWatch();
        TakeRecordingEvent();
        // The next recording starts with the remembered or default language again.
        if (_languageOverride is not null)
        {
            _languageOverride = null;
            OnPropertyChanged(nameof(RecordingLanguage));
        }
        if (StopMessage(reason) is { } message) RecordingError = message;
        var folder = _activeFolder;
        // The notes typed since their last save go into this recording's folder before it is let go.
        if (folder is not null) FlushNotes(folder);
        _activeFolder = null;
        SyncLiveSize();
        // Taken at once (a next recording starts its own video); it ends at the time read before a stop from EchoDiar
        // stopped the audio, else (the engine stopped on its own) at the audio file's length.
        double? stopTime;
        lock (_videoStopGate)
        {
            stopTime = _videoStopTime;
            _videoStopTime = null;
        }
        var video = _screen.Finish(stopTime ?? snapshot.Elapsed);
        RecordingSkipsTranscription = false;
        var transcriber = TakeRecordingTranscriber();
        if (folder is not null) _ = FinishRecordingAsync(folder, transcriber, video);
        else if (transcriber is not null) CancelRecordingTranscriber(transcriber);
    }

    /// <summary>
    /// Lists the recording (its title, if any, comes from <c>session.json</c>) once its screen <paramref name="video"/>
    /// is finished, opens it when the recording page is showing, then compresses and transcribes it with what the live
    /// transcriber transcribed, which drains meanwhile.
    /// </summary>
    private async Task FinishRecordingAsync(string folder, RecordingTranscriber? transcriber, Task? video)
    {
        // The recording page's tab at Stop, before a new recording can reset it: the same tab, the recording's
        // catch-ups in Catch-up (Summary when it has none, see AIPanelView); a chat going on during the recording
        // carries on in Chat, the notes in Notes (Summary in Panel mode, where Notes is no tab).
        var openTab = RecordingTab switch
        {
            RecordingTab.Chat => DetailTab.Chat,
            RecordingTab.Notes => Settings.NotesPosition == NotesPosition.Panel ? DetailTab.Summary : DetailTab.Notes,
            _ => DetailTab.CatchUp,
        };
        var prior = transcriber is null ? null : FinishRecordingTranscriberAsync(transcriber);
        if (_closing) return;
        try
        {
            // Nothing reads the video before its file is finished (never faults).
            if (video is not null) await video;
            if (_closing) return;
            var list = await _services.Library.RefreshAsync();
            var session = await Task.Run(() => ReadSession(folder));
            if (_closing) return;
            if (Route.Kind == RouteKind.Recording)
            {
                if (session is not null && list.Any(c => c.Id == session.Id))
                {
                    DetailTab = openTab;
                    Route = Route.ForConversation(session.Id);
                }
                else
                {
                    DetailTab = DetailTab.Summary;
                    Route = Route.List;
                }
            }
            await CompressAndTranscribeAsync(folder, session, prior);
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not finish \"{folder}\": {AppLog.Describe(e)}");
        }
    }

    private static string? StopMessage(RecordingEngine.EndReason reason) => reason switch
    {
        RecordingEngine.EndReason.DiskFull => Loc.T("Recording stopped: disk is full."),
        RecordingEngine.EndReason.WriteFailed => Loc.T("Recording stopped: could not write audio."),
        RecordingEngine.EndReason.CaptureFailed => Loc.T("Recording stopped: audio capture failed."),
        _ => null,
    };

    /// <summary>A peak level (0...1) on a -60...0 dBFS scale.</summary>
    private static double Fraction(float level) =>
        level > 0 ? Math.Clamp((20 * Math.Log10(level) + 60) / 60, 0, 1) : 0;

    // Notes

    /// <summary>How long a notes edit waits for the next keystroke before it is saved (macOS: 1 s).</summary>
    private static readonly TimeSpan NotesSaveDelay = TimeSpan.FromSeconds(1);

    /// <summary>How long <see cref="Shutdown"/> waits for the notes writes: a stalled volume must not keep the app from quitting.</summary>
    private const uint NotesShutdownWaitMilliseconds = 2_000;

    /// <summary>
    /// Notes typed after their <c>notes.md</c> was read and not handed to <see cref="_notesQueue"/> yet, by the folder
    /// they were typed for (<see cref="NotesKey"/>), never the one shown when they are written (macOS <c>notesDrafts</c>).
    /// On the UI thread.
    /// </summary>
    private readonly Dictionary<string, string> _notesDrafts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each draft's save, <see cref="NotesSaveDelay"/> after its last edit.</summary>
    private readonly Dictionary<string, DispatcherQueueTimer> _notesSaveTimers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders whose <c>notes.md</c> exists but could not be read: their notes are never saved over it.</summary>
    private readonly HashSet<string> _unreadableNotesFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every <c>notes.md</c> read and write, one after the other off the UI thread (the serial writer): a read after a
    /// save sees it, and two saves never land out of order. Never faults: each step catches its own error.
    /// </summary>
    private Task _notesQueue = Task.CompletedTask;

    private string _recordingNotes = "";

    /// <summary>
    /// The current recording's notes as its Notes tab shows them, with <c>\n</c> line breaks: kept here, not in the page,
    /// so they outlive it and wait in memory for the recording's folder while it starts (<see cref="EditRecordingNotes"/>;
    /// macOS <c>recordingNotes</c>). Cleared at each start and when a start fails.
    /// </summary>
    public string RecordingNotes
    {
        get => _recordingNotes;
        private set => SetProperty(ref _recordingNotes, value);
    }

    /// <summary>
    /// <paramref name="text"/> with every <c>\r\n</c> and lone <c>\r</c> turned into <c>\n</c>, as <c>notes.md</c> keeps
    /// them (the TextBox breaks lines with <c>\r</c>): drafts and the texts compared with them are kept this way.
    /// </summary>
    internal static string NormalizedNotes(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>The key of <paramref name="folder"/>'s notes: its full path without a trailing separator.</summary>
    private static string NotesKey(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    /// <summary>
    /// The notes of the conversation in <paramref name="folder"/>: its draft not saved yet, else its <c>notes.md</c>, read
    /// off the UI thread after every write handed over before; "" when there is none. Null when <c>notes.md</c> exists
    /// but cannot be read (permissions, a cloud file not downloaded); <paramref name="forEditing"/> (the Notes tab) then
    /// marks the folder, so <see cref="EditNotes"/> ignores it and nothing overwrites the file (macOS <c>loadNotes</c>).
    /// Copy as prompt reads without it, so it never turns an open editor's folder unreadable.
    /// </summary>
    internal async Task<string?> LoadNotesAsync(string folder, bool forEditing = false)
    {
        var key = NotesKey(folder);
        if (_notesDrafts.TryGetValue(key, out var draft)) return draft;
        var read = _notesQueue.ContinueWith(_ => ReadNotesFile(key), TaskScheduler.Default);
        _notesQueue = read;
        var notes = await read;
        if (forEditing && !_closing)
        {
            if (notes is null) _unreadableNotesFolders.Add(key);
            else _unreadableNotesFolders.Remove(key);
        }
        return notes;
    }

    /// <summary>
    /// Notes typed for the conversation in <paramref name="folder"/>: kept as its draft, saved <see cref="NotesSaveDelay"/>
    /// after the last edit (macOS <c>editNotes</c>). Ignored for a folder whose <c>notes.md</c> could not be read, and
    /// once the window closed.
    /// </summary>
    internal void EditNotes(string text, string folder)
    {
        var key = NotesKey(folder);
        if (_closing || _unreadableNotesFolders.Contains(key)) return;
        _notesDrafts[key] = NormalizedNotes(text);
        if (!_notesSaveTimers.TryGetValue(key, out var timer))
        {
            timer = _dispatcher.CreateTimer();
            timer.Interval = NotesSaveDelay;
            timer.IsRepeating = false;
            timer.Tick += (_, _) => FlushNotes(key);
            _notesSaveTimers[key] = timer;
        }
        timer.Stop();
        timer.Start();
    }

    /// <summary>
    /// Hands the draft of <paramref name="folder"/>, if any, to the writer now (the tab, the conversation or the page goes
    /// away, Stop, a summary, quit; macOS <c>flushNotes</c>).
    /// </summary>
    internal void FlushNotes(string folder)
    {
        var key = NotesKey(folder);
        if (_notesSaveTimers.Remove(key, out var timer)) timer.Stop();
        if (!_notesDrafts.Remove(key, out var text)) return;
        _notesQueue = _notesQueue.ContinueWith(_ => WriteNotesFile(text, key), TaskScheduler.Default);
    }

    /// <summary>
    /// Hands the draft of <paramref name="folder"/> to the writer and returns the writer's tail, done once every notes
    /// write handed over so far has run: a summary waits for it before <c>AIService</c> reads <c>notes.md</c>.
    /// </summary>
    private Task FlushedNotes(string folder)
    {
        FlushNotes(folder);
        return _notesQueue;
    }

    /// <summary>At quit: every draft to the writer, which <see cref="Shutdown"/> waits for.</summary>
    private void FlushAllNotes()
    {
        foreach (var key in _notesDrafts.Keys.ToList()) FlushNotes(key);
    }

    /// <summary>
    /// The recording page's Notes tab typed <paramref name="text"/>: saved into the recording's folder like a
    /// conversation's notes once that exists, kept in <see cref="RecordingNotes"/> until then. Ignored once the recording
    /// has ended (macOS <c>editRecordingNotes</c>).
    /// </summary>
    internal void EditRecordingNotes(string text)
    {
        text = NormalizedNotes(text);
        if (_closing || (!IsRecording && !IsStarting && _activeFolder is null) || text == RecordingNotes) return;
        RecordingNotes = text;
        if (_activeFolder is { } folder) EditNotes(text, folder);
    }

    /// <summary>The recording page's Notes tab goes away: the draft of the recording's folder, if any, is written now.</summary>
    internal void FlushRecordingNotes()
    {
        if (_activeFolder is { } folder) FlushNotes(folder);
    }

    /// <summary>The text of <c>notes.md</c> in <paramref name="folder"/>; "" when there is none, null when it exists but cannot be read.</summary>
    private static string? ReadNotesFile(string folder)
    {
        try
        {
            return File.ReadAllText(Path.Combine(folder, Conversation.NotesFileName));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return "";
        }
        catch (Exception e)
        {
            // Permissions, a cloud file not downloaded, a sharing violation...: never a fault, which would stop the queue.
            AppLog.Error("library", $"could not read the notes of {Path.GetFileName(folder)}: {AppLog.Describe(e)}");
            return null;
        }
    }

    private static void WriteNotesFile(string text, string folder)
    {
        try
        {
            Conversation.WriteNotes(text, folder);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not save the notes of {Path.GetFileName(folder)}: {AppLog.Describe(e)}");
        }
    }

    // Transcription

    /// <summary>Queued or running, or still between its recording's end and compression; a "needs model" result is not.</summary>
    public bool IsTranscribing(Guid id) => _finishing.Contains(id) || HasJob(id);

    /// <summary>A job is queued or running; a "needs model" result is not.</summary>
    private bool HasJob(Guid id) =>
        TranscriptionProgress.TryGetValue(id, out var progress) && progress.Step != JobStep.NeedsModel;

    /// <summary>Stop was clicked and the job has not ended yet ("Stopping…").</summary>
    public bool IsStopping(Guid id) => _stopping.Contains(id);

    /// <summary>
    /// A submitted job is queued, deferred or running and not already stopping; <c>_finishing</c> alone (between the
    /// transcription and the compression of a recording) has no job to stop.
    /// </summary>
    public bool CanStopTranscription(Guid id) =>
        _transcriptionJobs.ContainsKey(id)
        && TranscriptionProgress.TryGetValue(id, out var progress) && progress.Step != JobStep.NeedsModel
        && !_stopping.Contains(id);

    /// <summary>
    /// Stop: cancels the conversation's job, which ends as <see cref="JobStep.Cancelled"/> (the conversation back to its
    /// state before the job, its audio kept) unless its transcript was already written. Checked again here: a flyout
    /// can outlive its job. The screens show "Stopping…" at once; the cancellation runs off the click.
    /// </summary>
    public void StopTranscription(Guid id)
    {
        if (!CanStopTranscription(id) || !_transcriptionJobs.TryGetValue(id, out var entry)) return;
        _stopping.Add(id);
        // The screens that read IsStopping follow TranscriptionProgress, so it is raised for them.
        OnPropertyChanged(nameof(TranscriptionProgress));
        _ = entry.Cts.CancelAsync();
    }

    /// <summary>
    /// The conversation's Transcribe and Retry, and the transcript's Re-transcribe (<paramref name="engineId"/>: a
    /// catalog or cloud engine id from "Retry with another engine" or "Transcribe again with", null = the default resolution;
    /// <paramref name="language"/> replaces the recording's language markers, null keeps them): queues it unless a job
    /// for it is active or it has no audio.
    /// </summary>
    public async Task TranscribeAsync(Guid id, string? engineId = null, string? language = null)
    {
        if (IsTranscribing(id) || Conversations.FirstOrDefault(c => c.Id == id) is not { HasAudio: true } conversation) return;
        if (language is not null) RememberLanguage(language);
        var session = await Task.Run(() => ReadSession(conversation.Folder));
        // The launch scan may have started compressing it meanwhile.
        if (session is not null && !IsTranscribing(id)) _ = SubmitTranscription(conversation.Folder, session, engineId, language);
    }

    /// <summary>
    /// Queues a job with <paramref name="engineId"/>, else the default engine when it is installed and handles the
    /// recording's first language (else the pipeline's default resolution), and the speaker settings;
    /// <paramref name="language"/> replaces the recording's language markers. A failed or probe recording is never
    /// transcribed. <paramref name="deleteAudioAfter"/> null = "Delete audio after transcription", read when the job
    /// succeeds (macOS <c>submitTranscription</c>). <paramref name="prior"/>: what the recording's live transcriber
    /// transcribed (see <see cref="TranscriptionJob.Prior"/>). <paramref name="processNow"/> runs it even while energy
    /// saver would defer it. A cloud engine or diarizer runs as <see cref="PlanCloud"/> decides; the first run per
    /// provider and destination waits for the main window's confirmation instead (nothing is queued or uploaded then).
    /// Returns the job (true when it succeeded and was not stopped), null when none was queued.
    /// </summary>
    private Task<bool>? SubmitTranscription(
        string folder, RecordingSession session, string? engineId = null, string? language = null, bool? deleteAudioAfter = null,
        PriorTranscription? prior = null, bool processNow = false)
    {
        var id = session.Id;
        if (_closing || session.Probe || session.State == SessionState.Failed || HasJob(id)) return null;
        if (Updater.IsInstalling)
        {
            // Windows closes the app once the update is downloaded: the job would be cut off.
            TranscriptionErrors = With(TranscriptionErrors, id, InstallingNotice);
            return null;
        }
        if (PlanCloud(engineId, id, folder, language, prior) is not { } cloud) return null;
        engineId = cloud.EngineId;
        var firstLanguage = language ?? session.LanguageMarkers.MinBy(m => m.FileTime)?.Language ?? "auto";
        var job = new TranscriptionJob
        {
            ConversationID = id,
            Folder = folder,
            // The mono fallback: session.json names the mic file; the system file sits next to it.
            SystemFileName = session.AudioFileName == AudioCompressor.MicFileName ? AudioCompressor.SystemFileName : null,
            EngineID = engineId ?? PreferredEngine(firstLanguage),
            Language = language,
            ProcessNow = processNow,
            SpeakerCountHint = Settings.SpeakerCountHint,
            DiarizerID = Settings.DefaultDiarizerModelID,
            Diarize = Settings.Diarization,
            Prior = prior,
            // A copy: the job keeps the terms it was queued with.
            Vocabulary = [.. Settings.Vocabulary ?? []],
        };
        TranscriptionErrors = Without(TranscriptionErrors, id);
        // Set now so the screens show the job before the pipeline's first event arrives.
        TranscriptionProgress = With(TranscriptionProgress, id, new JobProgress(id, JobStep.Queued, 0));
        var jobToken = Guid.NewGuid();
        var cts = new CancellationTokenSource();
        _transcriptionJobs[id] = (jobToken, cts);
        return RunTranscriptionAsync(job, deleteAudioAfter, cloud, jobToken, cts.Token);
    }

    /// <summary>
    /// True when the job succeeded and was not stopped; its audio then goes to the Recycle Bin when asked, before the
    /// reload. The cloud engines of <paramref name="cloud"/> are made with their keys off the UI thread.
    /// <paramref name="cancellationToken"/> (Stop) goes to the pipeline only, so a stopped job always ends with its
    /// event. Ends by removing the job's own <c>_transcriptionJobs</c> entry (<paramref name="jobToken"/>).
    /// </summary>
    private async Task<bool> RunTranscriptionAsync(
        TranscriptionJob job, bool? deleteAudioAfter, CloudPlan cloud, Guid jobToken, CancellationToken cancellationToken)
    {
        var id = job.ConversationID;
        var succeeded = false;
        // Ids only: a custom provider is `custom (<kind>)`, never its name or URL; the folder name stays out too.
        var engineLabel = cloud.Asr is { } asrConfig ? DiagnosticReport.ProviderLabel(asrConfig.Id, Settings) : "on-device";
        var model = cloud.Asr is { } modelConfig ? cloud.AsrModel ?? CloudTranscription.Model(modelConfig) : job.EngineID;
        var modelLabel = string.IsNullOrEmpty(model) ? "default" : model;
        var knownDuration = Conversations.FirstOrDefault(c => c.Id == id)?.Duration;
        var submitted = Stopwatch.GetTimestamp();
        try
        {
            var transcript = await Task.Run(() =>
            {
                // Off the UI thread: a folder not listed yet has its duration read from disk.
                var audioDuration = knownDuration ?? AudioDuration(job.Folder);
                AppLog.Info("transcribe", $"transcription started (engine {engineLabel}, model {modelLabel}, audio "
                    + $"{(audioDuration is { } seconds ? LogSeconds(seconds) + " s" : "unknown")})");
                var asr = cloud.Asr is { } config ? _services.MakeCloudEngine(config, cloud.AsrModel) : null;
                var diarizer = cloud.Diarizer is { } diarizerConfig
                    ? _services.MakeCloudEngine(diarizerConfig, CloudTranscription.DiarizationModel(diarizerConfig))
                    : null;
                return _services.Pipeline.TranscribeAsync(job, asr, diarizer, cancellationToken);
            });
            succeeded = true;
            var segments = await Task.Run(() => SegmentCount(transcript));
            AppLog.Info("transcribe", $"transcription finished ({LogSeconds(Stopwatch.GetElapsedTime(submitted).TotalSeconds)} s, "
                + $"{segments?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} segments)");
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || _stopping.Contains(id))
        {
            // Stopped: the pipeline's Cancelled event carries it to the screens.
            AppLog.Info("transcribe", $"transcription cancelled ({LogSeconds(Stopwatch.GetElapsedTime(submitted).TotalSeconds)} s)");
        }
        catch (TranscriptionException e) when (e.Kind == TranscriptionErrorKind.Cloud)
        {
            // The kind only ("HTTP 400", "invalid API key"): the reason can quote the provider's error body, and the
            // detail names the provider (`Describe` would show a custom provider's display name).
            AppLog.Error("transcribe", $"transcription failed ({LogSeconds(Stopwatch.GetElapsedTime(submitted).TotalSeconds)} s, "
                + $"engine {engineLabel}): {CloudFailureKind(e.Detail, cloud.Asr?.DisplayName, cloud.Diarizer?.DisplayName)}");
        }
        catch (Exception e)
        {
            // The pipeline's Failed or NeedsModel event carries it to the screens.
            AppLog.Error("transcribe", $"transcription failed ({LogSeconds(Stopwatch.GetElapsedTime(submitted).TotalSeconds)} s, "
                + $"engine {engineLabel}): {AppLog.Describe(e)}");
        }
        // A Stop that lands after the transcript was written keeps the audio.
        if (succeeded && !_closing && !cancellationToken.IsCancellationRequested && !_stopping.Contains(id)
            && (deleteAudioAfter ?? Settings.DeleteAudioAfterTranscription))
        {
            await DeleteAudioAsync(job.ConversationID);
        }
        try
        {
            await _services.Library.ReloadAsync(job.ConversationID);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not reload \"{job.Folder}\": {AppLog.Describe(e)}");
        }
        // Before the mark is cleared below: a stopped job's caller must not trash its audio either.
        var stopped = cancellationToken.IsCancellationRequested || _stopping.Contains(id);
        if (_transcriptionJobs.TryGetValue(id, out var entry) && entry.Token == jobToken)
        {
            _transcriptionJobs.Remove(id);
            entry.Cts.Dispose();
            // No terminal event cleared the mark (e.g. the job's task ended first): no id stays "Stopping…".
            if (_stopping.Remove(id))
            {
                if (TranscriptionProgress.ContainsKey(id)) TranscriptionProgress = Without(TranscriptionProgress, id);
                else OnPropertyChanged(nameof(TranscriptionProgress));
            }
        }
        return succeeded && !stopped;
    }

    /// <summary>Seconds with one decimal and <c>.</c> whatever the culture, for the log lines (macOS <c>%.1f</c>).</summary>
    private static string LogSeconds(double seconds) =>
        seconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The recorded seconds from the folder's <c>conversation.json</c>; null when it cannot be read.</summary>
    private static double? AudioDuration(string folder)
    {
        try
        {
            return Conversation.Read(folder).Duration;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The segments of the transcript at <paramref name="transcriptPath"/>; null when it cannot be read.</summary>
    private static int? SegmentCount(string transcriptPath)
    {
        try
        {
            return Path.GetDirectoryName(transcriptPath) is { } folder ? Transcript.Read(folder).Segments.Count : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The kind of a cloud failure (<c>HTTP 400</c>, <c>invalid API key</c>) from its <c>"&lt;provider&gt;: &lt;reason&gt;"</c>
    /// detail: the provider's display name (one of <paramref name="names"/>) is cut off, then the reason up to its first
    /// <c>:</c>, which may quote the provider's error body. A detail without one of the names gives no text of it.
    /// </summary>
    private static string CloudFailureKind(string detail, params string?[] names)
    {
        // The longest first: one name may start with the other.
        foreach (var name in names.OrderByDescending(n => n?.Length ?? 0))
        {
            if (string.IsNullOrEmpty(name) || !detail.StartsWith(name + ": ", StringComparison.Ordinal)) continue;
            var reason = detail[(name.Length + 2)..];
            var colon = reason.IndexOf(':', StringComparison.Ordinal);
            return (colon < 0 ? reason : reason[..colon]).Trim();
        }
        return "cloud error";
    }

    /// <summary>The default ASR model from the settings when it is installed and handles <paramref name="language"/>; else null.</summary>
    private string? PreferredEngine(string language) =>
        Settings.DefaultASRModelID is { } id
        && ModelCatalog.Entry(id) is { Kind: ModelKind.Asr } entry
        && _services.Models.IsInstalled(entry)
        && TranscriptionPipeline.Supports(entry, language)
            ? id
            : null;

    /// <summary>Keeps one entry per job; the conversation is reloaded at each step change (the pipeline writes its status).</summary>
    private void ApplyProgress(JobProgress progress)
    {
        var id = progress.ConversationID;
        TranscriptionProgress.TryGetValue(id, out var previous);
        switch (progress.Step)
        {
            case JobStep.Finished:
                _stopping.Remove(id);
                TranscriptionProgress = Without(TranscriptionProgress, id);
                break;
            case JobStep.Failed:
                _stopping.Remove(id);
                TranscriptionProgress = Without(TranscriptionProgress, id);
                TranscriptionErrors = With(TranscriptionErrors, id, progress.Detail ?? Loc.T("Transcription failed"));
                break;
            case JobStep.Cancelled:
                // Stopped: the card goes back to its state before the job, with no failure reason.
                _stopping.Remove(id);
                TranscriptionProgress = Without(TranscriptionProgress, id);
                break;
            default:
                // A NeedsModel job has ended too.
                if (progress.Step == JobStep.NeedsModel) _stopping.Remove(id);
                // Whole percents only: the screens redraw at most 100 times per job step.
                if (previous is null || previous.Step != progress.Step || Percent(previous) != Percent(progress))
                {
                    TranscriptionProgress = With(TranscriptionProgress, id, progress);
                }
                break;
        }
        if (previous?.Step == progress.Step) return;
        var reload = ReloadAsync(id);
        // After the reload, so the organize run reads the transcribed conversation (macOS autoOrganize).
        if (progress.Step == JobStep.Finished) _ = AutoOrganizeAfterAsync(reload, id);
    }

    /// <summary>Waits for <paramref name="reload"/> (which never throws), then queues the meeting's automatic organize run.</summary>
    private async Task AutoOrganizeAfterAsync(Task reload, Guid id)
    {
        await reload;
        await AutoOrganizeAsync(id);
    }

    private async Task ReloadAsync(Guid id)
    {
        try
        {
            await _services.Library.ReloadAsync(id);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not reload {id}: {AppLog.Describe(e)}");
        }
    }

    private static int Percent(JobProgress progress) => (int)(progress.Fraction * 100);

    private static RecordingSession? ReadSession(string folder)
    {
        try
        {
            return RecordingSession.Read(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // Models

    /// <summary>Downloads a catalog model into <c>Models\&lt;id&gt;\</c>, with its progress in <see cref="Downloads"/>.</summary>
    public void DownloadModel(string id)
    {
        if (Downloads.ContainsKey(id) || ModelCatalog.Entry(id) is not { } entry) return;
        var cancellation = new CancellationTokenSource();
        _downloadTokens[id] = cancellation;
        DownloadErrors = Without(DownloadErrors, id);
        Downloads = With(Downloads, id, 0.0);
        _ = RunDownloadAsync(entry, cancellation);
    }

    public void CancelDownload(string id)
    {
        if (_downloadTokens.TryGetValue(id, out var cancellation)) cancellation.Cancel();
    }

    private async Task RunDownloadAsync(ModelEntry entry, CancellationTokenSource cancellation)
    {
        var progress = new DownloadProgress(fraction => Post(() =>
        {
            if (Downloads.ContainsKey(entry.Id)) Downloads = With(Downloads, entry.Id, fraction);
        }));
        try
        {
            await Task.Run(() => _services.Models.DownloadAsync(entry, progress, cancellation.Token));
            // Any installed model can stand in for a missing default: jobs that needed one can run now.
            TranscriptionProgress = TranscriptionProgress
                .Where(p => p.Value.Step != JobStep.NeedsModel)
                .ToDictionary(p => p.Key, p => p.Value);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            AppLog.Error("models", $"model download failed for {entry.Id}: {AppLog.Describe(e)}");
            DownloadErrors = With(DownloadErrors, entry.Id, e.Message);
        }
        finally
        {
            _downloadTokens.Remove(entry.Id);
            cancellation.Dispose();
            Downloads = Without(Downloads, entry.Id);
        }
        await RefreshInstalledModelsAsync();
    }

    private async Task RefreshInstalledModelsAsync()
    {
        try
        {
            InstalledModelIds = await Task.Run(() =>
            {
                StartupTrace.Write("begin installed models scan");
                var ids = (IReadOnlySet<string>)ModelCatalog.All.Where(_services.Models.IsInstalled).Select(e => e.Id).ToHashSet();
                StartupTrace.Write("end installed models scan");
                return ids;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("models", $"could not read the installed models: {AppLog.Describe(e)}");
        }
    }

    /// <summary>Reports a download's fraction at most every half percent, from any thread.</summary>
    private sealed class DownloadProgress(Action<double> report) : IProgress<ModelDownloadProgress>
    {
        private int _step = -1;

        public void Report(ModelDownloadProgress value)
        {
            var step = (int)(value.Fraction * 200);
            int last;
            do
            {
                last = Volatile.Read(ref _step);
                if (step <= last) return;
            }
            while (Interlocked.CompareExchange(ref _step, step, last) != last);
            report(value.Fraction);
        }
    }

    // Immutable dictionary updates: every change is a new instance, so bindings see it.

    private static Dictionary<TKey, TValue> With<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> source, TKey key, TValue value)
        where TKey : notnull => new(source) { [key] = value };

    private static IReadOnlyDictionary<TKey, TValue> Without<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> source, TKey key)
        where TKey : notnull
    {
        if (!source.ContainsKey(key)) return source;
        var copy = new Dictionary<TKey, TValue>(source);
        copy.Remove(key);
        return copy;
    }
}
