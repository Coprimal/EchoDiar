using System.ComponentModel;
using System.Diagnostics;
using EchoDiar.AI.Cloud;
using EchoDiar.App.Services;
using EchoDiar.App.Views;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.Audio;
using EchoDiar.Transcribe;
using Microsoft.UI.Dispatching;

namespace EchoDiar.App.ViewModels;

/// <summary>
/// The recording state the card, the recording page and the toolbar share (macOS AppModel: selectedTarget,
/// sourceApp, recordingError, micRoutesLost, recordingLanguage): what Record records, the recorded app, the
/// "Recording problem" answer, the lost-mic route change and the recording language; and the steps after a recording
/// (macOS finishRecording): transcription and compression to m4a.
/// </summary>
public sealed partial class AppViewModel
{
    private AudioProcessGroup? _selectedTarget;
    private string? _recordingSourceName;

    /// <summary>The language picked since the last recording ended; null = the default language.</summary>
    private string? _languageOverride;

    private IReadOnlyList<string>? _supportedLanguages;

    /// <summary>How often <see cref="LiveRecordingBytes"/> is read again (macOS <c>syncLiveSize</c>).</summary>
    private static readonly TimeSpan LiveSizeInterval = TimeSpan.FromSeconds(2);

    private long? _liveRecordingBytes;

    /// <summary>The folder <see cref="LiveRecordingBytes"/> is read for, and the end of its polling.</summary>
    private string? _liveSizeFolder;
    private CancellationTokenSource? _liveSizeCancel;

    /// <summary>The last language marker and settings writes; each next one runs after it.</summary>
    private Task _languageWrite = Task.CompletedTask;
    private Task _settingsWrite = Task.CompletedTask;

    /// <summary>
    /// Conversations in <see cref="CompressAndTranscribeAsync"/> until its last step returns, or compressed by
    /// <see cref="CompressLeftoversAsync"/>: between the transcription and the compression no status guards the audio,
    /// which the compressor rewrites and deletes (macOS finishingIDs).
    /// </summary>
    private readonly HashSet<Guid> _finishing = [];

    /// <summary>Cancelled on quit: queued compressions never start.</summary>
    private readonly CancellationTokenSource _compressionCancel = new();

    /// <summary>
    /// What Record records: null for all system audio, else the app picked in the Record menu. Picking one clears
    /// <see cref="SystemAudioOff"/> (macOS <c>targetBinding</c>).
    /// </summary>
    public AudioProcessGroup? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            SetProperty(ref _selectedTarget, value);
            SystemAudioOff = false;
        }
    }

    /// <summary>The recorded app's name from the start until the recording ends; null for all system audio.</summary>
    public string? RecordingSourceName
    {
        get => _recordingSourceName;
        private set => SetProperty(ref _recordingSourceName, value);
    }

    /// <summary>
    /// The current recording is marked "screen only": the recording page says transcription is off for it instead of
    /// why there is no live transcript (macOS <c>currentRecordingSkipsTranscription</c>). False when idle.
    /// </summary>
    public bool RecordingSkipsTranscription
    {
        get => _recordingSkipsTranscription;
        private set => SetProperty(ref _recordingSkipsTranscription, value);
    }

    /// <summary>
    /// The size of the recording's files so far (audio, video and the rest of its folder), read every 2 s off the UI
    /// thread while it records or is paused; null while idle and until the first read is back (macOS
    /// <c>liveRecordingBytes</c>).
    /// </summary>
    public long? LiveRecordingBytes
    {
        get => _liveRecordingBytes;
        private set => SetProperty(ref _liveRecordingBytes, value);
    }

    /// <summary>
    /// Polls <see cref="LiveRecordingBytes"/> for the recording's folder: one read off the UI thread, then 2 s, then the
    /// next. A read for another folder, or one back after the recording ended or the window closed, is dropped. No folder:
    /// stops and clears it. Called whenever the folder changes (macOS <c>syncLiveSize</c>).
    /// </summary>
    private void SyncLiveSize()
    {
        var folder = _activeFolder;
        if (folder == _liveSizeFolder) return;
        _liveSizeCancel?.Cancel();
        _liveSizeCancel = null;
        _liveSizeFolder = folder;
        LiveRecordingBytes = null;
        if (folder is null) return;
        _liveSizeCancel = new CancellationTokenSource();
        _ = PollLiveSizeAsync(folder, _liveSizeCancel.Token);
    }

    private async Task PollLiveSizeAsync(string folder, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var bytes = await Task.Run(() => LiveSize(folder), token);
                if (token.IsCancellationRequested || _closing || _liveSizeFolder != folder) return;
                // Unchanged (paused) values raise nothing.
                LiveRecordingBytes = bytes;
                await Task.Delay(LiveSizeInterval, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Bytes of the regular files in <paramref name="folder"/>, recursively, links skipped, as
    /// <see cref="LibraryStore.SizeOnDisk"/>; each file's length read again, since a directory listing can still give
    /// the old length of a file that is being written (the audio and the video).
    /// </summary>
    private static long LiveSize(string folder)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true,
        };
        try
        {
            long total = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                if (file.LinkTarget is not null) continue;
                file.Refresh();
                if (file.Exists) total += file.Length;
            }
            return total;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The mic is muted in the current recording (its channel written as silence); false when idle.</summary>
    public bool MicMuted => RecordingSnapshot.MicMuted;

    /// <summary>The system mutes the mic in use (device mute or input volume 0): its channel is silent and Mute does nothing.</summary>
    public bool SystemMicMuted => RecordingSnapshot.SystemMicMuted;

    /// <summary>
    /// Mutes or unmutes the mic, off the UI thread: reopening the device can take a while. The engine flips its state
    /// under its lock and publishes it, which <see cref="RecordingSnapshot"/> picks up (macOS <c>toggleMicMute</c>). Does
    /// nothing while the system mutes the mic.
    /// </summary>
    public void ToggleMicMute()
    {
        if (!IsRecording || SystemMicMuted) return;
        _ = Task.Run(() =>
        {
            try
            {
                _services.Engine.ToggleMicMuted();
            }
            catch (Exception e)
            {
                AppLog.Error("recording", $"could not mute or unmute the mic: {AppLog.Describe(e)}");
            }
        });
    }

    // Mark moment

    /// <summary>How long the Mark moment button shows that a moment was marked (macOS: 1.2 s).</summary>
    private static readonly TimeSpan MomentMarkedDuration = TimeSpan.FromSeconds(1.2);

    /// <summary>
    /// Times of the moments marked while the recording started, before its folder existed (macOS
    /// <c>pendingMomentTimes</c>): written into it when the start ends, dropped when it failed
    /// (<see cref="OnStartEndedForMoments"/>), so each start begins with none.
    /// </summary>
    private readonly List<double> _pendingMomentTimes = [];

    private bool _momentMarked;

    /// <summary>Turns <see cref="MomentMarked"/> off again.</summary>
    private DispatcherQueueTimer? _momentMarkedTimer;

    /// <summary>A moment was just marked: the Mark moment button shows it for a moment (macOS <c>momentMarked</c>).</summary>
    public bool MomentMarked
    {
        get => _momentMarked;
        private set => SetProperty(ref _momentMarked, value);
    }

    /// <summary>
    /// Mark moment (its global shortcut, the recording page's button): a bookmark at the recording's elapsed time, also
    /// while paused, appended by the notes writer off the UI thread; <see cref="MomentMarked"/> confirms it, no dialog
    /// (macOS <c>markMoment</c>). A press while the recording starts is kept until its folder exists. Nothing when no
    /// recording runs, or while it stops.
    /// </summary>
    public void MarkMoment()
    {
        if (_closing) return;
        if (IsRecording && _activeFolder is { } folder)
        {
            WriteMoment(RecordingSnapshot.Elapsed, folder);
        }
        else if (IsStarting)
        {
            // Until the engine publishes the new recording, the snapshot is the last one's: this one starts now.
            if (_pendingMomentTimes.Count == 0) PropertyChanged += OnStartEndedForMoments;
            _pendingMomentTimes.Add(IsRecording ? RecordingSnapshot.Elapsed : 0);
        }
        else
        {
            return;
        }
        MomentMarked = true;
        if (_momentMarkedTimer is null)
        {
            _momentMarkedTimer = _dispatcher.CreateTimer();
            _momentMarkedTimer.Interval = MomentMarkedDuration;
            _momentMarkedTimer.IsRepeating = false;
            _momentMarkedTimer.Tick += (_, _) => MomentMarked = false;
        }
        _momentMarkedTimer.Stop();
        _momentMarkedTimer.Start();
    }

    /// <summary>
    /// The start the pending moments were marked in has ended (<see cref="IsStarting"/> turns false right after the
    /// recording's folder is set, or after a failure left none): they are written into the folder, or dropped.
    /// </summary>
    private void OnStartEndedForMoments(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IsStarting) || IsStarting) return;
        PropertyChanged -= OnStartEndedForMoments;
        if (_activeFolder is { } folder)
        {
            foreach (var time in _pendingMomentTimes) WriteMoment(time, folder);
        }
        _pendingMomentTimes.Clear();
    }

    /// <summary>
    /// Appends a moment at <paramref name="time"/> to <paramref name="folder"/>'s <c>bookmarks.json</c> through the notes
    /// writer, after every notes read and write handed over before. A <c>bookmarks.json</c> that cannot be read is
    /// logged and never overwritten (<see cref="Conversation.AppendBookmark"/> throws before it writes).
    /// </summary>
    private void WriteMoment(double time, string folder)
    {
        _notesQueue = _notesQueue.ContinueWith(_ => AppendMoment(time, folder), TaskScheduler.Default);
        MomentsRevision++;
    }

    private static void AppendMoment(double time, string folder)
    {
        try
        {
            Conversation.AppendBookmark(time, null, folder);
        }
        catch (Exception e)
        {
            // Never a fault, which would stop the writer.
            AppLog.Error("recording", $"could not mark a moment in {Path.GetFileName(folder)}: {AppLog.Describe(e)}");
        }
    }

    // Moments

    private int _momentsRevision;

    /// <summary>
    /// Bumped each time a mark, rename or delete is handed to the notes writer (macOS <c>bookmarksRevision</c>): the
    /// transcript's moments bar reads <c>bookmarks.json</c> again, a read queued after that write.
    /// </summary>
    public int MomentsRevision
    {
        get => _momentsRevision;
        private set => SetProperty(ref _momentsRevision, value);
    }

    /// <summary>
    /// The folder of the recording running, where its moments are written (macOS <c>recordingMomentsFolder</c>); null
    /// until its start has made it and after it stopped. Not observable: readers read it again when
    /// <see cref="MomentsRevision"/> or <see cref="IsStarting"/> changes.
    /// </summary>
    internal string? RecordingMomentsFolder => _activeFolder;

    /// <summary>
    /// The moments in <paramref name="folder"/>'s <c>bookmarks.json</c>, read off the UI thread after every notes read and
    /// write handed over before (macOS <c>loadMoments</c>); none when there is no file or it cannot be read.
    /// </summary>
    internal async Task<List<Bookmark>> LoadMomentsAsync(string folder)
    {
        var read = _notesQueue.ContinueWith(_ => ReadMoments(folder), TaskScheduler.Default);
        _notesQueue = read;
        return await read;
    }

    /// <summary>
    /// Sets the label of moment <paramref name="id"/> in <paramref name="folder"/> (a blank <paramref name="label"/>
    /// removes it) through the notes writer (macOS <c>renameMoment</c>). Ignored once the window closed.
    /// </summary>
    internal void RenameMoment(Guid id, string label, string folder) =>
        ChangeMoments(() => Conversation.RenameBookmark(id, label, folder), folder, "rename");

    /// <summary>Removes moment <paramref name="id"/> from <paramref name="folder"/> through the notes writer (macOS <c>deleteMoment</c>).</summary>
    internal void DeleteMoment(Guid id, string folder) =>
        ChangeMoments(() => Conversation.DeleteBookmark(id, folder), folder, "delete");

    /// <summary>
    /// Runs <paramref name="change"/> on the notes writer. A <c>bookmarks.json</c> that cannot be read is logged and
    /// never overwritten (<see cref="Conversation.RenameBookmark"/> and <see cref="Conversation.DeleteBookmark"/> throw
    /// before they write).
    /// </summary>
    private void ChangeMoments(Action change, string folder, string what)
    {
        if (_closing) return;
        _notesQueue = _notesQueue.ContinueWith(_ =>
        {
            try
            {
                change();
            }
            catch (Exception e)
            {
                // Never a fault, which would stop the writer.
                AppLog.Error("recording", $"could not {what} a moment in {Path.GetFileName(folder)}: {AppLog.Describe(e)}");
            }
        }, TaskScheduler.Default);
        MomentsRevision++;
    }

    private static List<Bookmark> ReadMoments(string folder)
    {
        try
        {
            return Conversation.ReadBookmarks(folder);
        }
        catch (Exception e)
        {
            // Never a fault, which would stop the writer.
            AppLog.Error("recording", $"could not read the moments of {Path.GetFileName(folder)}: {AppLog.Describe(e)}");
            return [];
        }
    }

    /// <summary>The window closed: views stop their frame callbacks, since its controls fail every call.</summary>
    internal bool IsClosing => _closing;

    /// <summary>The "Recording problem" dialog was closed on <paramref name="shown"/>; a newer error stays.</summary>
    public void DismissRecordingError(string shown)
    {
        if (RecordingError == shown) RecordingError = null;
    }

    /// <summary>
    /// The language the next recording starts with, or the current one while recording: the pick, else the remembered
    /// pick when that setting is on, else the default language.
    /// </summary>
    public string RecordingLanguage =>
        _languageOverride ?? (Settings.RememberRecordingLanguage ? Settings.LastRecordingLanguage : null) ?? Settings.DefaultLanguage;

    /// <summary>
    /// Before recording: the next session's language, remembered when that setting is on. While recording (or
    /// starting): a language marker at the current time, never remembered.
    /// </summary>
    public void SetRecordingLanguage(string language)
    {
        // Picking the current language is remembered too, so a later default change doesn't override it.
        var remembers = !IsRecording && !IsStarting && Settings.RememberRecordingLanguage;
        if (language == RecordingLanguage)
        {
            if (remembers && Settings.LastRecordingLanguage != language) SaveSettings(Settings with { LastRecordingLanguage = language });
            return;
        }
        _languageOverride = language;
        OnPropertyChanged(nameof(RecordingLanguage));
        if (IsRecording)
        {
            // The live transcriber's next chunks.
            _liveLanguage = language;
            // In pick order, off the UI thread: the engine writes session.json under its lock.
            _languageWrite = _languageWrite.ContinueWith(_ =>
            {
                try
                {
                    _services.Engine.SetLanguage(language);
                }
                catch (Exception e)
                {
                    AppLog.Error("recording", $"could not add the language marker: {AppLog.Describe(e)}");
                }
            }, TaskScheduler.Default);
        }
        var settings = WithRecentLanguage(Settings, language);
        if (remembers) settings = settings with { LastRecordingLanguage = language };
        if (settings != Settings) SaveSettings(settings);
    }

    /// <summary>Codes the catalog's default engine accepts, sorted by name.</summary>
    public IReadOnlyList<string> SupportedLanguages() =>
        _supportedLanguages ??= [.. TranscriptionPipeline.SupportedLanguages(ModelCatalog.DefaultASR)
            .OrderBy(LanguageOptions.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Most recent first; Auto and the pinned languages are always listed, so they are not kept.</summary>
    private void RememberLanguage(string language)
    {
        var settings = WithRecentLanguage(Settings, language);
        if (settings != Settings) SaveSettings(settings);
    }

    /// <summary><paramref name="settings"/> with <paramref name="language"/> first in the recent languages, unless always listed.</summary>
    private static AppSettings WithRecentLanguage(AppSettings settings, string language) =>
        language == LanguageOptions.Auto || LanguageOptions.Pinned.Contains(language)
            ? settings
            : settings with
            {
                RecentLanguages = [.. settings.RecentLanguages.Where(l => l != language).Prepend(language).Take(LanguageOptions.MaxRecent)],
            };

    /// <summary>How transcripts play (macOS Settings › Storage "Playback"): both voices in both ears, or as recorded.</summary>
    public void SetPlaybackChannels(PlaybackChannels channels)
    {
        if (channels == Settings.PlaybackChannels) return;
        SaveSettings(Settings with { PlaybackChannels = channels });
    }

    /// <summary>Applies <paramref name="settings"/> now and saves them off the UI thread, in call order.</summary>
    private void SaveSettings(AppSettings settings)
    {
        Settings = settings;
        QueueSettingsWrite();
    }

    /// <summary>The engine reads the setting when the mic is lost, and reports it here through the UI thread.</summary>
    private void FollowRouteChanges()
    {
        _services.Engine.RouteBehavior = () => _settings.RouteChangeBehavior;
        _services.Engine.MicRouteLost += behavior => Post(() => OnMicRouteLost(behavior));
    }

    /// <summary>
    /// Ask: the end monitor's input-route-lost trigger (the pill asks, with its countdown); Stop: the stop of the end
    /// prompt; Continue: nothing (macOS micRoutesLost).
    /// </summary>
    private void OnMicRouteLost(RouteChangeBehavior behavior)
    {
        StartupTrace.Write($"MicRouteLost on the UI thread: {behavior}, recording {IsRecording}");
        if (!IsRecording) return;
        switch (behavior)
        {
            case RouteChangeBehavior.Ask:
                RecordEnd(new MeetingEndMonitor.Input.InputRouteLost());
                break;
            case RouteChangeBehavior.Stop:
                StopFromEndPrompt();
                break;
        }
    }

    // After a recording

    /// <summary>
    /// The post-stop sequence for one folder (macOS AppModel <c>finishRecording</c>). A recording auto-transcribed now
    /// (usable, not transcribed yet, its CAF has frames, no cloud confirmation pending) is transcribed from the CAF first; then its audio goes to the
    /// Recycle Bin (success with "Delete audio after transcription") or is compressed. Otherwise it is compressed first,
    /// then transcribed when "Transcribe automatically" is on. <paramref name="prior"/> (what the live transcriber
    /// transcribed, once it drained and unloaded its model) goes to the job either way.
    /// </summary>
    private async Task CompressAndTranscribeAsync(string folder, RecordingSession? session, Task<PriorTranscription?>? prior = null)
    {
        if (_closing) return;
        var id = session?.Id;
        if (id is { } added) SetFinishing(added, true);
        try
        {
            var transcribed = prior is null ? null : await prior;
            if (_closing) return;
            // Not for a "screen only" recording (macOS transcribesFirst: autoTranscribes(with:)).
            var autoTranscribe = session?.AutoTranscribes(Settings) == true;
            var needsNoModel = NeedsNoModel(transcribed);
            // Read here, not when the job starts: a deferred job would hold the CAF uncompressed until energy saver is off,
            // and a cloud confirmation (macOS consentPending) until it is answered.
            var deferred = _services.Deferral.ShouldDefer && !needsNoModel;
            var consentPending = AutoEngine(transcribed) == AutoEngineKind.ConsentPending;
            if (session is not null && !deferred && !consentPending && await Task.Run(() => TranscribesFirst(folder, session, autoTranscribe))
                && SubmitTranscription(folder, session, deleteAudioAfter: false, prior: transcribed, processNow: needsNoModel) is { } job)
            {
                var succeeded = await job;
                if (succeeded && !_closing && Settings.DeleteAudioAfterTranscription) await DeleteAudioAsync(session.Id);
                else await CompressAsync(folder);
                return;
            }
            if (await CompressAsync(folder) is { } result) await TranscribeAfterAsync(result, transcribed);
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not compress or transcribe \"{folder}\": {AppLog.Describe(e)}");
        }
        finally
        {
            if (id is { } removed) SetFinishing(removed, false);
        }
    }

    /// <summary>
    /// Launch: folders whose audio is still the CAF of a finished or recovered session (a recording stopped at quit) and
    /// folders left compressing by an interrupted job are compressed one at a time, then transcribed as after a stop
    /// (macOS AppModel <c>start</c>). A folder being transcribed is skipped (its CAF stays for the next launch); the
    /// others are marked finishing on the UI thread, so Transcribe stays off while the compressor rewrites the audio.
    /// </summary>
    private async Task CompressLeftoversAsync()
    {
        try
        {
            var folders = await Task.Run(() => UncompressedFolders(_services.Paths.Conversations));
            foreach (var (folder, id) in folders)
            {
                if (_closing) return;
                if (IsTranscribing(id)) continue;
                SetFinishing(id, true);
                try
                {
                    if (await CompressAsync(folder) is { } result) await TranscribeAfterAsync(result);
                }
                finally
                {
                    SetFinishing(id, false);
                }
            }
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not compress the leftover recordings: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// One compression with the current bitrate and keep-CAF settings, queued behind the others; the library is
    /// refreshed once the folder is marked compressing (the card shows it) and when the job ends. Null when the app quit
    /// before it started.
    /// </summary>
    private async Task<CompressionResult?> CompressAsync(string folder)
    {
        if (_closing) return null;
        CompressionResult result;
        try
        {
            result = await _services.Compressor.CompressAsync(
                folder, Settings.CompressionBitrateKbps, Settings.KeepUncompressedAudio, () => _ = RefreshLibraryAsync(),
                _compressionCancel.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        if (result.Failure is { } failure) AppLog.Error("recording", $"compression failed for \"{folder}\": {failure}");
        await RefreshLibraryAsync();
        return _closing ? null : result;
    }

    /// <summary>
    /// Queues the folder once compression is done, when "Transcribe automatically" is on (a failed compression leaves
    /// the CAF, which is used instead). Skipped when the folder has no usable audio or session, is marked "screen only"
    /// (<see cref="RecordingSession.AutoTranscribes(AppSettings)"/>), already has a transcript, or its last
    /// transcription failed (macOS <c>transcribe(after:)</c>). <paramref name="prior"/> goes to the job.
    /// </summary>
    private async Task TranscribeAfterAsync(CompressionResult result, PriorTranscription? prior = null)
    {
        if (!Settings.AutoTranscribe || _closing) return;
        if (result.Failure is AudioCompressionFailure.SessionUnreadable or AudioCompressionFailure.StillRecording
            or AudioCompressionFailure.UnsafeAudioFileName or AudioCompressionFailure.SourceUnreadable)
        {
            return;
        }
        var (session, conversation) = await Task.Run(() => (ReadSession(result.Folder), ReadConversation(result.Folder)));
        if (session is null || !session.AutoTranscribes(Settings) || conversation?.HasTranscript == true
            || conversation?.Status == ConversationStatus.TranscriptionFailed)
        {
            return;
        }
        _ = SubmitTranscription(result.Folder, session, prior: prior);
    }

    /// <summary>
    /// The job writes <paramref name="prior"/> without loading a model: no gaps to fill and speakers not told apart, or
    /// (a cloud realtime prior) already labelled by the stream on the system channel. It then runs now even while energy
    /// saver is on, and is transcribed before compression (macOS <c>needsNoModel</c>); should the pipeline find the
    /// prior unusable, its full batch runs now too.
    /// </summary>
    private bool NeedsNoModel(PriorTranscription? prior)
    {
        if (prior is null || prior.MicGaps.Count > 0 || prior.SystemGaps.Count > 0) return false;
        if (!Settings.Diarization) return true;
        return CloudTranscription.ProviderId(prior.EngineID) is not null && prior.System.Any(s => !string.IsNullOrEmpty(s.Speaker));
    }

    /// <summary>
    /// Whether the recording is transcribed from its CAF before compression: auto-transcribe is on, the recording is
    /// usable and not transcribed (or failed) yet, and its CAF has frames (the caller also checks that energy saver
    /// does not defer it). Reads files: off the UI thread.
    /// </summary>
    private static bool TranscribesFirst(string folder, RecordingSession session, bool autoTranscribe)
    {
        if (!autoTranscribe || session.Probe || session.State == SessionState.Failed) return false;
        var conversation = ReadConversation(folder);
        if (conversation?.HasTranscript == true || conversation?.Status == ConversationStatus.TranscriptionFailed) return false;
        if (session.AudioFileName != AudioCompressor.CafFileName
            || ConversationFiles.AudioPath(folder, session.AudioFileName) is not { } caf)
        {
            return false;
        }
        try
        {
            using var reader = new CafFile.Reader(caf);
            return reader.Frames > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Folders of finished or recovered sessions whose audio is still the CAF, and folders left compressing. Hidden
    /// entries, dot-folders and links are skipped (macOS <c>uncompressedFolders</c>). Each with its session id.
    /// </summary>
    private static List<(string Folder, Guid Id)> UncompressedFolders(string root)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        List<string> folders;
        try
        {
            folders = [.. Directory.EnumerateDirectories(root, "*", options)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        var leftovers = new List<(string Folder, Guid Id)>();
        foreach (var folder in folders)
        {
            // An import's staging folder (.import-*) is not marked Hidden on Windows.
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            if (ReadSession(folder) is not { Probe: false, State: SessionState.Stopped or SessionState.Recovered } session) continue;
            if (ReadConversation(folder)?.Status == ConversationStatus.Compressing
                || (session.AudioFileName == AudioCompressor.CafFileName
                    && ConversationFiles.AudioPath(folder, session.AudioFileName) is { } caf && File.Exists(caf)))
            {
                leftovers.Add((folder, session.Id));
            }
        }
        return leftovers;
    }

    private static Conversation? ReadConversation(string folder)
    {
        try
        {
            return Conversation.Read(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>The screens that read <see cref="IsTranscribing"/> follow <see cref="TranscriptionProgress"/>, so it is raised for them.</summary>
    private void SetFinishing(Guid id, bool finishing)
    {
        if (finishing ? _finishing.Add(id) : _finishing.Remove(id)) OnPropertyChanged(nameof(TranscriptionProgress));
    }

    private async Task RefreshLibraryAsync()
    {
        try
        {
            await _services.Library.RefreshAsync();
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not refresh the library: {AppLog.Describe(e)}");
        }
    }
}
