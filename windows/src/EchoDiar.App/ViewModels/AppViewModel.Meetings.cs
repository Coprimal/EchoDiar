using System.Diagnostics;
using EchoDiar.App.Services;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.SystemServices;
using Microsoft.UI.Dispatching;

namespace EchoDiar.App.ViewModels;

/// <summary>
/// Meeting detection and the end monitor (macOS AppModel, "Meetings"): the detector's prompt or automatic start, the
/// end monitor of the recording in progress (its feeds, its 1 s evaluation, the end prompt's countdown), the lost-mic
/// question, and screen lock and sleep. Started at launch (<see cref="StartMeetingServices"/>), stopped first thing
/// at <see cref="Shutdown"/>. UI thread only; the detector's and the watches' events are posted to it.
/// </summary>
public sealed partial class AppViewModel
{
    /// <summary>"Recording &lt;App&gt;" stays on the pill this long after an automatic start.</summary>
    private static readonly TimeSpan AutoStartNoticeDuration = TimeSpan.FromSeconds(10);

    private MeetingDetector? _meetingDetector;
    private SystemEvents? _systemEvents;
    private bool _detectorRunning;

    /// <summary>Group exes of the meeting apps whose mic is on, per the detector (every known app, ignored ones too).</summary>
    private readonly HashSet<string> _meetingMics = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Group exes the detector reports in use, updated as it raises its events (its thread), before they are posted:
    /// a Detected whose Ended is already queued behind it neither starts a recording nor asks. Guarded by itself.
    /// A handler still running when detection is turned off may add an exe after the clear: harmless, its post is
    /// dropped while the detector is off, and the next Detected or Ended for that exe sets it right.
    /// </summary>
    private readonly HashSet<string> _raisedMeetings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The meeting app whose mic use was detected last; null once its mic is off.</summary>
    private DetectedMeeting? _detectedMeeting;

    /// <summary>Bumped per detected meeting: a browser title read for an earlier one is dropped.</summary>
    private int _detectionGeneration;

    private WebMeetingMatch? _webMatch;

    /// <summary>
    /// The web service a detected browser meeting seems to be in, from the browser's front window title (macOS
    /// <c>webMatch</c>); read with
    /// <see cref="WebMeetingMatchFor"/>, which drops a match left from an earlier detection. The pill follows it.
    /// </summary>
    public WebMeetingMatch? WebMatch
    {
        get => _webMatch;
        private set => SetProperty(ref _webMatch, value);
    }

    private EndWatch? _endWatch;
    private int _endWatchGeneration;
    private DispatcherQueueTimer? _autoStartNoticeTimer;

    /// <summary>The end monitor and its feeds for the recording in progress (macOS <c>EndWatch</c>).</summary>
    private sealed class EndWatch(MeetingEndMonitor monitor, DispatcherQueueTimer timer)
    {
        public MeetingEndMonitor Monitor { get; } = monitor;

        /// <summary>The 1 s evaluation.</summary>
        public DispatcherQueueTimer Timer { get; } = timer;

        /// <summary>Cancels the source's exit watch.</summary>
        public CancellationTokenSource ExitWatch { get; } = new();

        public ProcessActivityWatch? Activity { get; set; }

        /// <summary>The last <c>Audible</c> fed (the monitor starts silent).</summary>
        public bool Audible { get; set; }

        /// <summary>The last <c>SystemAudible</c> fed.</summary>
        public bool SystemAudible { get; set; }

        /// <summary>The last <c>Paused</c> fed.</summary>
        public bool Paused { get; set; }

        /// <summary>The meeting app whose mic feeds <c>SourceInputActive</c>: the recorded app's exe, null (any known one) for all system audio.</summary>
        public string? MeetingExe { get; set; }

        /// <summary>The last <c>SourceInputActive</c> fed; off is fed only after on.</summary>
        public bool MeetingMic { get; set; }
    }

    /// <summary>
    /// The apps Settings › Recording › Meetings lists, one per <see cref="MeetingApp.AppExe"/>: the detector's table (with
    /// the DEBUG <c>--meeting-app</c> stand-in), else the known apps.
    /// </summary>
    public IReadOnlyList<MeetingApp> DetectableMeetingApps =>
        [.. (_meetingDetector?.Apps ?? MeetingApps.Known).DistinctBy(a => a.AppExe, StringComparer.OrdinalIgnoreCase)];

    /// <summary>"Record" and "Always for &lt;App&gt;" on the detection prompt: records the detected app's processes.</summary>
    public void RecordDetectedMeeting(bool always = false)
    {
        if (_closing || PillPrompt is not PillPrompt.MeetingDetected asking) return;
        PillPrompt = null;
        // A browser only for its web service, on a strict title match: any web page using the mic would record.
        if (always && AlwaysBehaviorKey(asking.Meeting) is { } key)
        {
            SaveSettings(Settings with { PerAppBehavior = new(Settings.PerAppBehavior) { [key] = MeetingBehavior.Always } });
        }
        _ = StartRecordingAsync(asking.Meeting.Group, bringForward: false);
    }

    /// <summary>The web match of <paramref name="meeting"/> while it is still the detected meeting; null otherwise.</summary>
    public WebMeetingMatch? WebMeetingMatchFor(DetectedMeeting meeting) =>
        ReferenceEquals(_detectedMeeting, meeting) && WebMatch is { } match && ReferenceEquals(match.Meeting, meeting)
            ? match
            : null;

    /// <summary>The detection prompt's name: the web service's brand name when the title matched, else the app's.</summary>
    public string DetectedMeetingDisplayName(DetectedMeeting meeting) =>
        WebMeetingMatchFor(meeting)?.Service.DisplayName() ?? meeting.Name;

    /// <summary>
    /// The <c>PerAppBehavior</c> key "Always for &lt;name&gt;" stores for <paramref name="meeting"/>: the app's, or for a
    /// browser the web service's on a strict match only; null for a browser otherwise (any web page using the mic would
    /// record).
    /// </summary>
    public string? AlwaysBehaviorKey(DetectedMeeting meeting)
    {
        if (!meeting.App.IsBrowser) return meeting.App.AppExe;
        return WebMeetingMatchFor(meeting) is { Strict: true } match ? match.Service.SettingsKey() : null;
    }

    /// <summary>"Not now" on the detection prompt.</summary>
    public void DismissMeetingPrompt()
    {
        if (PillPrompt is PillPrompt.MeetingDetected) PillPrompt = null;
    }

    /// <summary>The detected meeting app's name, for the tray menu's "Detected: &lt;App&gt;"; null when none.</summary>
    public string? DetectedMeetingName => _detectedMeeting?.Name;

    /// <summary>The tray menu's "Stop asking for this app": the detected app is ignored from now on (macOS <c>stopAskingForDetectedApp</c>).</summary>
    public void StopAskingForDetectedApp()
    {
        if (_closing || _detectedMeeting is not { } meeting) return;
        SaveSettings(Settings with { PerAppBehavior = new(Settings.PerAppBehavior) { [meeting.App.AppExe] = MeetingBehavior.Ignore } });
        SetDetectedMeeting(null);
        DismissMeetingPrompt();
    }

    /// <summary>"Keep recording" on the end prompt: that trigger stays quiet for 10 min.</summary>
    public void KeepRecording()
    {
        if (_closing || PillPrompt is not PillPrompt.MeetingEnded ended) return;
        StartupTrace.Write($"end prompt kept: {ended.Reason}");
        PillPrompt = null;
        _endWatch?.Monitor.KeepRecording(ended.Reason, DateTimeOffset.Now);
        EvaluateEnd();
    }

    /// <summary>"Stop now" on the end prompt, the end of its countdown, and a lost mic with the "stop" route setting.</summary>
    public void StopFromEndPrompt()
    {
        StartupTrace.Write($"end prompt stop: {(PillPrompt as PillPrompt.MeetingEnded)?.Reason.ToString() ?? "no prompt"}");
        EndEndWatch();
        _ = StopRecordingAsync();
    }

    /// <summary>
    /// Sleep and lock events and meeting detection, once the settings are loaded; on the normal launch path only (the
    /// DEBUG harnesses never create the model). UI thread: <see cref="SystemEvents"/> lives on it.
    /// </summary>
    private void StartMeetingServices()
    {
        if (_closing || _meetingDetector is not null) return;
        try
        {
            var events = new SystemEvents(Trace);
            events.ScreenLocked += locked => RecordEnd(new MeetingEndMonitor.Input.ScreenLocked(locked));
            events.SystemSleep += OnSystemSleep;
            _systemEvents = events;
        }
        catch (Exception e)
        {
            // The app runs on without lock and sleep events.
            AppLog.Error("recording", $"could not listen to system events: {AppLog.Describe(e)}");
        }
        var detector = new MeetingDetector();
#if DEBUG
        detector.Log = message => StartupTrace.Write(message);
#endif
        detector.Detected += meeting =>
        {
            lock (_raisedMeetings) _raisedMeetings.Add(meeting.Exe);
            Post(() => OnMeetingDetected(meeting));
        };
        detector.Ended += meeting =>
        {
            lock (_raisedMeetings) _raisedMeetings.Remove(meeting.Exe);
            Post(() => OnMeetingEnded(meeting));
        };
        _meetingDetector = detector;
        SyncMeetingDetection();
    }

    /// <summary>Stops every watcher (detector, system events, the end watch); first thing at quit, on the UI thread.</summary>
    private void StopMeetingServices()
    {
        EndEndWatch();
        _autoStartNoticeTimer?.Stop();
        try
        {
            _meetingDetector?.Dispose();
        }
        catch (Exception e)
        {
            AppLog.Warning("recording", $"could not stop meeting detection: {AppLog.Describe(e)}");
        }
        _meetingDetector = null;
        _detectorRunning = false;
        try
        {
            _systemEvents?.Dispose();
        }
        catch (Exception e)
        {
            AppLog.Warning("recording", $"could not stop the system events: {AppLog.Describe(e)}");
        }
        _systemEvents = null;
    }

    /// <summary>Runs the detector while <c>meetingDetection</c> is on; off forgets the detected app and its prompt.</summary>
    private void SyncMeetingDetection()
    {
        if (_meetingDetector is not { } detector || _closing) return;
        var wanted = Settings.MeetingDetection;
        if (wanted == _detectorRunning) return;
        try
        {
            if (wanted) detector.Start();
            else detector.Stop();
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not {(wanted ? "start" : "stop")} meeting detection: {AppLog.Describe(e)}");
            return;
        }
        _detectorRunning = wanted;
        if (wanted) return;
        // The stopped detector raises no Ended: the monitor keeps the last mic state.
        _meetingMics.Clear();
        lock (_raisedMeetings) _raisedMeetings.Clear();
        SetDetectedMeeting(null);
        DismissMeetingPrompt();
    }

    /// <summary>
    /// "Ignore" apps are skipped; "Always" starts recording them (browsers still ask), and so does any app (browsers
    /// too) during a "Wait for the call" event, with that event; else the pill asks, unless a calendar prompt shows (its
    /// Record then records this app). Nothing starts while recording (macOS <c>meetingDetected</c>).
    /// </summary>
    private void OnMeetingDetected(DetectedMeeting meeting)
    {
        if (!_detectorRunning) return;
        StartupTrace.Write($"meeting detected: {meeting.Exe} ({meeting.Name})");
        _meetingMics.Add(meeting.Exe);
        SyncMeetingMic();
        var behavior = Settings.PerAppBehavior.GetValueOrDefault(meeting.App.AppExe, MeetingBehavior.Ask);
        if (behavior == MeetingBehavior.Ignore) return;
        if (behavior == MeetingBehavior.Always && meeting.App.IsBrowser) behavior = MeetingBehavior.Ask;
        SetDetectedMeeting(meeting);
        WebMatch = null;
        _detectionGeneration++;
        if (meeting.App.IsBrowser) _ = ReadBrowserTitleAsync(meeting);
        if (IsRecording || IsStarting) return;
        // Its mic went off before this post ran (its Ended is queued): nothing to record.
        lock (_raisedMeetings)
        {
            if (!_raisedMeetings.Contains(meeting.Exe)) return;
        }
        var waiting = TakeCalendarWaitEvent();
        if (behavior == MeetingBehavior.Always || waiting is not null)
        {
            AutoStartedAppName = waiting?.Title ?? meeting.Name;
            _ = StartRecordingAsync(meeting.Group, waiting, bringForward: false);
        }
        else if (PillPrompt is not PillPrompt.CalendarEvent)
        {
            // A calendar prompt stays: its Record records this app.
            PillPrompt = new PillPrompt.MeetingDetected(meeting);
        }
    }

    /// <summary>
    /// Upgrades a detected browser meeting once the browser's front window title is read off the UI thread, never
    /// blocking the detection (macOS <c>readBrowserTitle</c>): a match names the web service on the pill; a strict one
    /// with the service set to "Always" also starts recording, as <see cref="OnMeetingDetected"/> does for an app. The
    /// title is the front window's, not necessarily the tab using the mic (a heuristic), so it never suppresses a
    /// detection: a stored "Ignore" counts as "Ask". Dropped when another detection, its end, a recording or the user's
    /// answer on the pill came first. The title is only matched here, never kept, logged or posted.
    /// </summary>
    private async Task ReadBrowserTitleAsync(DetectedMeeting meeting)
    {
        var generation = _detectionGeneration;
        // A calendar prompt already up stays and still counts as asking, as for an app's "Always".
        var calendarPrompt = PillPrompt;
        WebMeetingService? service;
        bool strict;
        try
        {
            var title = await BrowserWindowTitle.TitleAsync(meeting.Group).ConfigureAwait(false);
            if (title is null || MeetingTitle.Service(title) is not { } found) return;
            service = found;
            strict = MeetingTitle.StrictService(title) == found;
        }
        catch (Exception e)
        {
            AppLog.Warning("recording", $"could not read the browser's window title: {e.GetType().Name}");
            return;
        }
        var match = new WebMeetingMatch(meeting, service.Value, strict);
        Post(() => ApplyWebMeetingMatch(match, generation, calendarPrompt));
    }

    /// <summary>The UI-thread half of <see cref="ReadBrowserTitleAsync"/>.</summary>
    private void ApplyWebMeetingMatch(WebMeetingMatch match, int generation, PillPrompt? calendarPrompt)
    {
        var meeting = match.Meeting;
        if (generation != _detectionGeneration || !ReferenceEquals(_detectedMeeting, meeting)) return;
        WebMatch = match;
        if (!match.Strict) return;
        var prompt = PillPrompt;
        var asking = prompt switch
        {
            PillPrompt.MeetingDetected shown => ReferenceEquals(shown.Meeting, meeting),
            PillPrompt.CalendarEvent => Equals(prompt, calendarPrompt),
            _ => false,
        };
        var behavior = Settings.PerAppBehavior.GetValueOrDefault(match.Service.SettingsKey(), MeetingBehavior.Ask);
        if (behavior != MeetingBehavior.Always || !asking || IsRecording || IsStarting) return;
        // Its mic went off before this post ran (its Ended is queued): nothing to record.
        lock (_raisedMeetings)
        {
            if (!_raisedMeetings.Contains(meeting.Exe)) return;
        }
        StartupTrace.Write($"web meeting auto-start: {match.Service}");
        if (prompt is PillPrompt.MeetingDetected) PillPrompt = null;
        CalendarWaitEvent = null;
        AutoStartedAppName = match.Service.DisplayName();
        _ = StartRecordingAsync(meeting.Group, bringForward: false);
    }

    /// <summary>
    /// The app's mic is off (call over, or a muted web client): forget it and drop its prompt. Never an end signal
    /// alone: the call-ended trigger also needs the system channel silent.
    /// </summary>
    private void OnMeetingEnded(DetectedMeeting meeting)
    {
        if (!_detectorRunning) return;
        StartupTrace.Write($"meeting ended: {meeting.Exe}");
        _meetingMics.Remove(meeting.Exe);
        SyncMeetingMic();
        if (!string.Equals(_detectedMeeting?.Exe, meeting.Exe, StringComparison.OrdinalIgnoreCase)) return;
        SetDetectedMeeting(null);
        if (PillPrompt is PillPrompt.MeetingDetected shown && string.Equals(shown.Meeting.Exe, meeting.Exe, StringComparison.OrdinalIgnoreCase))
        {
            PillPrompt = null;
        }
    }

    /// <summary>The detected app changed: a calendar prompt's pill follows it (<see cref="PillAppRootPid"/>).</summary>
    private void SetDetectedMeeting(DetectedMeeting? meeting)
    {
        _detectedMeeting = meeting;
        if (PillPrompt is PillPrompt.CalendarEvent) OnPropertyChanged(nameof(PillAppRootPid));
    }

    /// <summary>
    /// Feeds the call-ended trigger whether the recorded meeting app's mic is on (any known app's for all system
    /// audio). Off is fed only after on, so a recording that never saw a meeting mic never gets the prompt.
    /// </summary>
    private void SyncMeetingMic()
    {
        if (_endWatch is not { } watch) return;
        var active = watch.MeetingExe is { } exe ? _meetingMics.Contains(exe) : _meetingMics.Count > 0;
        if (active == watch.MeetingMic) return;
        watch.MeetingMic = active;
        RecordEnd(new MeetingEndMonitor.Input.SourceInputActive(active));
    }

    /// <summary>
    /// Starts the end monitor of the recording that just started on <paramref name="target"/>: a 1 s evaluation timer
    /// and, for an app, its root process's exit and its audio activity.
    /// </summary>
    private void BeginEndWatch(CaptureTarget target)
    {
        var autoStarted = AutoStartedAppName;
        // The engine may already have stopped (disk full), its end snapshot handled.
        if (_closing || _services.Engine.CurrentSnapshot().State == RecordingEngine.State.Idle)
        {
            AutoStartedAppName = null;
            return;
        }
        EndEndWatch();
        DismissMeetingPrompt();
        var generation = ++_endWatchGeneration;
        var now = DateTimeOffset.Now;
        var timer = _dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => EndTick();
        var watch = new EndWatch(new MeetingEndMonitor(Settings.EndMonitor, now), timer);
        if (target.App is { } group)
        {
            watch.MeetingExe = group.Exe;
            _ = WatchSourceExitAsync(group.RootPid, now, generation, watch.ExitWatch.Token);
            try
            {
                var activity = new ProcessActivityWatch(group.RootPid);
                activity.Changed += changed =>
                {
                    var running = changed.IsRunning;
                    Post(() => RecordEnd(new MeetingEndMonitor.Input.SourceActive(running), generation));
                };
                activity.Start();
                watch.Activity = activity;
            }
            catch (Exception e)
            {
                AppLog.Warning("recording", $"could not watch the source's audio activity: {AppLog.Describe(e)}");
            }
        }
        _endWatch = watch;
        timer.Start();
        SyncMeetingMic();
        if (autoStarted is not null) ShowAutoStartNotice(autoStarted);
    }

    /// <summary>The source's root process exited (at once when it is already gone): <c>SourceExited</c>.</summary>
    private async Task WatchSourceExitAsync(int rootPid, DateTimeOffset startedAt, int generation, CancellationToken cancellationToken)
    {
        try
        {
            await SystemEvents.WatchProcessExitAsync(rootPid, startedAt, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            AppLog.Warning("recording", $"could not watch the source's exit: {AppLog.Describe(e)}");
            return;
        }
        Post(() => RecordEnd(new MeetingEndMonitor.Input.SourceExited(), generation));
    }

    /// <summary>Stops the timer and the feeds, and drops the end prompt. Safe to call repeatedly.</summary>
    private void EndEndWatch()
    {
        if (_endWatch is { } watch)
        {
            _endWatch = null;
            watch.Timer.Stop();
            // Not disposed: the exit watch may still be reading its token.
            watch.ExitWatch.Cancel();
            try
            {
                watch.Activity?.Dispose();
            }
            catch (Exception e)
            {
                AppLog.Warning("recording", $"could not stop the activity watch: {AppLog.Describe(e)}");
            }
        }
        _autoStartNoticeTimer?.Stop();
        AutoStartedAppName = null;
        if (PillPrompt is PillPrompt.MeetingEnded) PillPrompt = null;
    }

    /// <summary>Keeps "Recording &lt;App&gt;" on the pill for 10 s after an automatic start.</summary>
    private void ShowAutoStartNotice(string name)
    {
        AutoStartedAppName = name;
        if (_autoStartNoticeTimer is null)
        {
            _autoStartNoticeTimer = _dispatcher.CreateTimer();
            _autoStartNoticeTimer.Interval = AutoStartNoticeDuration;
            _autoStartNoticeTimer.IsRepeating = false;
            _autoStartNoticeTimer.Tick += (_, _) =>
            {
                if (!_closing) AutoStartedAppName = null;
            };
        }
        _autoStartNoticeTimer.Stop();
        _autoStartNoticeTimer.Start();
    }

    /// <summary><paramref name="generation"/> (from a feed armed by <see cref="BeginEndWatch"/>) drops inputs meant for an earlier recording.</summary>
    private void RecordEnd(MeetingEndMonitor.Input input, int? generation = null)
    {
        if (_closing || _endWatch is not { } watch || (generation is { } g && g != _endWatchGeneration)) return;
        watch.Monitor.Record(input, DateTimeOffset.Now);
        EvaluateEnd();
    }

    /// <summary>Shows or dismisses the end prompt, or stops now. A shown prompt keeps its deadline while its reason holds.</summary>
    private void EvaluateEnd()
    {
        if (_endWatch is not { } watch) return;
        var now = DateTimeOffset.Now;
        switch (watch.Monitor.Evaluate(now))
        {
            case MeetingEndMonitor.Decision.PromptStop prompt:
                if (PillPrompt is PillPrompt.MeetingEnded shown && shown.Reason == prompt.Reason) return;
                PillPrompt = new PillPrompt.MeetingEnded(prompt.Reason, now.AddSeconds(prompt.Countdown));
                StartupTrace.Write($"end prompt: {prompt.Reason}");
                break;
            case MeetingEndMonitor.Decision.StopNow stop:
                StartupTrace.Write($"recording stopped: {stop.Reason}");
                AppLog.Info("recording", $"recording stopped: {stop.Reason}");
                EndEndWatch();
                if (stop.Reason == MeetingEndMonitor.Reason.SystemSleep) StopNowForSleep();
                else _ = StopRecordingAsync();
                break;
            default:
                if (PillPrompt is PillPrompt.MeetingEnded dismissed)
                {
                    StartupTrace.Write($"end prompt dismissed: {dismissed.Reason}");
                    PillPrompt = null;
                }
                break;
        }
    }

    /// <summary>
    /// Every second while recording: feeds <c>Audible</c> (paused counts as silent: wall clock), <c>Paused</c> and
    /// <c>SystemAudible</c> from the writer's silence runs, evaluates, then stops once a still-shown end prompt's
    /// countdown is over.
    /// </summary>
    private void EndTick()
    {
        if (_closing || _endWatch is not { } watch) return;
        var now = DateTimeOffset.Now;
        var snapshot = _services.Engine.CurrentSnapshot();
        var recording = snapshot.State == RecordingEngine.State.Recording;
        var quiet = Math.Min(snapshot.MicSilentSeconds, snapshot.SystemSilentSeconds);
        // A silence run as long as the recording means nothing rose above the floor yet.
        var audible = recording && quiet < 2 && quiet + 0.5 < snapshot.Elapsed;
        if (audible != watch.Audible)
        {
            watch.Audible = audible;
            var since = audible || !recording ? now : now.AddSeconds(-quiet);
            watch.Monitor.Record(new MeetingEndMonitor.Input.Audible(audible), since);
        }
        var paused = !recording;
        if (paused != watch.Paused)
        {
            watch.Paused = paused;
            watch.Monitor.Record(new MeetingEndMonitor.Input.Paused(paused), now);
        }
        // Not fed while paused: the call-ended trigger does not count a pause as silence.
        var systemQuiet = snapshot.SystemSilentSeconds;
        var systemAudible = systemQuiet < 2 && systemQuiet + 0.5 < snapshot.Elapsed;
        if (!paused && systemAudible != watch.SystemAudible)
        {
            watch.SystemAudible = systemAudible;
            var since = systemAudible ? now : now.AddSeconds(-systemQuiet);
            watch.Monitor.Record(new MeetingEndMonitor.Input.SystemAudible(systemAudible), since);
        }
        EvaluateEnd();
        // Only a prompt that still holds after the fresh inputs stops the recording.
        if (PillPrompt is PillPrompt.MeetingEnded ended && now >= ended.Deadline) StopFromEndPrompt();
    }

    /// <summary>
    /// The system is about to sleep: the recording stops now, synchronously (little time is left). Before its end
    /// watch is armed, the engine is stopped directly.
    /// </summary>
    private void OnSystemSleep()
    {
        if (_closing) return;
        if (_endWatch is not null)
        {
            RecordEnd(new MeetingEndMonitor.Input.SystemSleep());
        }
        else if (_services.Engine.CurrentSnapshot().State != RecordingEngine.State.Idle)
        {
            StartupTrace.Write($"recording stopped: {MeetingEndMonitor.Reason.SystemSleep}");
            StopNowForSleep();
        }
    }

    /// <summary>The engine stops on this thread, so its audio file is finished before the system sleeps.</summary>
    private void StopNowForSleep()
    {
        var snapshot = _services.Engine.CurrentSnapshot();
        if (snapshot.State != RecordingEngine.State.Idle)
            AppLog.Info("recording", $"recording stopped ({LogSeconds(snapshot.Elapsed)} s)");
        try
        {
            // A title edit still waiting for its delay is written first (small file writes, off this thread).
            FlushRecordingTitle();
            // A native wait, as in Shutdown: a managed wait on this STA thread would run queued XAML work.
            WaitForSingleObject(((IAsyncResult)_titleWrite).AsyncWaitHandle.SafeWaitHandle, 1_000);
            _services.Engine.Stop();
        }
        catch (Exception e)
        {
            AppLog.Error("recording", $"could not stop recording before sleep: {AppLog.Describe(e)}");
        }
    }

    private static void Trace(string message)
    {
#if DEBUG
        StartupTrace.Write(message);
#endif
    }
}

/// <summary>
/// The web meeting service a detected browser meeting seems to be in, from the browser's front window title: that
/// window, not necessarily the tab using the mic, so a heuristic (macOS <c>WebMeetingMatch</c>). Only the service is
/// kept: the title itself is matched and dropped, never stored, logged or sent anywhere. <paramref name="Strict"/>:
/// <see cref="MeetingTitle.StrictService"/> matched, so the service's own "Always" (<c>PerAppBehavior[SettingsKey]</c>)
/// applies; a match never suppresses a detection. A loose match only labels the detection.
/// </summary>
public sealed record WebMeetingMatch(DetectedMeeting Meeting, WebMeetingService Service, bool Strict);
