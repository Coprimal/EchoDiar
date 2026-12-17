using System.Diagnostics;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.SystemServices;
#if HAS_UNO
using EchoDiar.Core.Audio;
#endif

namespace EchoDiar.App.ViewModels;

/// <summary>
/// The global shortcuts (macOS AppModel, "Global shortcut"): <c>globalHotKeyWindows</c> starts or stops a recording,
/// <c>globalPauseHotKeyWindows</c> pauses or resumes it and <c>globalMarkHotKeyWindows</c> marks its current moment
/// (<see cref="MarkMoment"/>), from any app and while the window is hidden. Registered at
/// launch once the settings are loaded, again when Settings › Shortcuts changes them, off while a recorder there takes a
/// new one, and unregistered at <see cref="Shutdown"/>. UI thread only (<see cref="GlobalHotKeys"/> lives on it).
/// </summary>
public sealed partial class AppViewModel
{
    private const int RecordHotKeyId = 1;
    private const int PauseHotKeyId = 2;
    private const int MarkHotKeyId = 3;

    private GlobalHotKeys? _hotKeys;
    private bool _capturingHotKey;
    private string? _hotKeyError;
    private string? _pauseHotKeyError;
    private string? _markHotKeyError;

    /// <summary>Why the global record shortcut could not be registered; null when registered or off.</summary>
    public string? HotKeyError
    {
        get => _hotKeyError;
        private set => SetProperty(ref _hotKeyError, value);
    }

    /// <summary>Why the global pause shortcut could not be registered; null when registered or off.</summary>
    public string? PauseHotKeyError
    {
        get => _pauseHotKeyError;
        private set => SetProperty(ref _pauseHotKeyError, value);
    }

    /// <summary>Why the global Mark moment shortcut could not be registered; null when registered or off.</summary>
    public string? MarkHotKeyError
    {
        get => _markHotKeyError;
        private set => SetProperty(ref _markHotKeyError, value);
    }

    /// <summary>A recorder in Settings › Shortcuts is taking a new shortcut: the registered ones are off meanwhile.</summary>
    public bool IsCapturingHotKey => _capturingHotKey;

    /// <summary>
    /// While a recorder takes a new shortcut the current ones are unregistered, so pressing one reaches the recorder
    /// instead of toggling a recording (macOS <c>setHotKeyCapture</c>).
    /// </summary>
    public void SetHotKeyCapture(bool capturing)
    {
        if (capturing == _capturingHotKey) return;
        _capturingHotKey = capturing;
        OnPropertyChanged(nameof(IsCapturingHotKey));
        SyncHotKeys();
    }

    /// <summary>Creates the shortcuts' window and registers them; on the normal launch path only, once the settings are loaded.</summary>
    private void StartHotKeys()
    {
        if (_closing || _hotKeys is not null) return;
        try
        {
            var hotKeys = new GlobalHotKeys(Trace);
            hotKeys.Pressed += OnHotKeyPressed;
#if HAS_UNO
            hotKeys.Refused += OnHotKeyRefused;
            hotKeys.Released += OnHotKeyReleased;
#endif
            _hotKeys = hotKeys;
        }
        catch (Exception e)
        {
            // The app runs on without global shortcuts.
            AppLog.Error("app", $"could not set up the global shortcuts: {AppLog.Describe(e)}");
            return;
        }
        SyncHotKeys();
    }

    /// <summary>Unregisters the shortcuts; at quit, on the UI thread.</summary>
    private void StopHotKeys()
    {
        try
        {
            _hotKeys?.Dispose();
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not unregister the global shortcuts: {AppLog.Describe(e)}");
        }
        _hotKeys = null;
    }

    /// <summary>
    /// Registers each shortcut when on (and no recorder is taking one), else unregisters it; a refusal is shown under it
    /// (macOS <c>syncHotKey</c>).
    /// </summary>
    private void SyncHotKeys()
    {
        if (_hotKeys is null || _closing) return;
        HotKeyError = Register(RecordHotKeyId, Settings.GlobalHotKeyEnabled && !_capturingHotKey ? Settings.GlobalHotKeyWindows : null);
        PauseHotKeyError = Register(
            PauseHotKeyId, Settings.GlobalPauseHotKeyEnabled && !_capturingHotKey ? Settings.GlobalPauseHotKeyWindows : null);
        MarkHotKeyError = Register(
            MarkHotKeyId, Settings.GlobalMarkHotKeyEnabled && !_capturingHotKey ? Settings.GlobalMarkHotKeyWindows : null);
    }

    /// <summary>Replaces shortcut <paramref name="id"/> with <paramref name="key"/> (null only unregisters); why it failed, or null.</summary>
    private string? Register(int id, WindowsHotKey? key)
    {
        if (_hotKeys is null) return null;
        if (key is not { } hotKey)
        {
            _hotKeys.Unregister(id);
            return null;
        }
        var error = _hotKeys.Register(id, hotKey);
        if (error != 0) Trace($"hot key {id}: RegisterHotKey failed, {error}");
        return error switch
        {
            0 => null,
            GlobalHotKeys.ErrorAlreadyRegistered => Loc.Format(
                "%@ is already used by another app. Pick another shortcut.", GlobalHotKeys.Describe(hotKey)),
            _ => Loc.Format("%@ could not be registered (error %lld).", GlobalHotKeys.Describe(hotKey), error),
        };
    }

    /// <summary>
    /// Inside the shortcuts' window procedure: the action runs after it (macOS toggleRecording, togglePause and
    /// markMoment).
    /// </summary>
    private void OnHotKeyPressed(int id)
    {
        Trace($"hot key {id} pressed");
        // Queued, so it runs after the shortcut's own action; a postpone never needs to come first.
        Post(PostponeWhatsNew);
#if HAS_UNO
        if (id == RecordHotKeyId)
        {
            OnRecordHotKeyPressed();
            return;
        }
#endif
        Post(() =>
        {
            switch (id)
            {
                case RecordHotKeyId:
                    ToggleRecording();
                    break;
                case PauseHotKeyId:
                    _ = TogglePauseAsync();
                    break;
                case MarkHotKeyId:
                    MarkMoment();
                    break;
            }
        });
    }

#if HAS_UNO
    /// <summary>The last resort, should the release never be reported (key repeats put it off for as long as they come).</summary>
    private static readonly TimeSpan RecordKeysMaxWait = TimeSpan.FromMinutes(1);

    private bool _recordKeysDown;
    private Action? _whenRecordKeysUp;
    private RecordingEngine.Snapshot? _endWaitingForKeys;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _recordKeysTimer;

    /// <summary>
    /// Linux: the record shortcut does what it does on Windows, but no EchoDiar window takes the focus before its keys are
    /// up. A window that gets it while they are held leaves XWayland with a key it believes pressed for good (GNOME keeps
    /// the release), repeated into that window: "r" in a text field, and the in-app Ctrl+R once Alt is up (QA 18.2). So the
    /// recording starts at once, and the main window comes forward on the release; the screen picker, which takes the
    /// focus itself, opens on the release. A stop stops the audio at once, and the windows follow on the release
    /// (<see cref="ApplySnapshotKeysUp"/>).
    /// </summary>
    private void OnRecordHotKeyPressed()
    {
        _recordKeysDown = true;
        ShieldRecordKey();
        if (_recordKeysTimer is null)
        {
            _recordKeysTimer = _dispatcher.CreateTimer();
            _recordKeysTimer.Interval = RecordKeysMaxWait;
            _recordKeysTimer.IsRepeating = false;
            _recordKeysTimer.Tick += (_, _) => RecordKeysUp();
        }
        _recordKeysTimer.Stop();
        _recordKeysTimer.Start();
        Post(() =>
        {
            if (IsRecording || IsStarting)
            {
                ToggleRecording();
            }
            else if (ScreenRecordingOn)
            {
                WhenRecordKeysUp(() =>
                {
                    if (!IsRecording && !IsStarting) ToggleRecording();
                });
            }
            else
            {
                _ = StartRecordingAsync(SelectedTarget, bringForward: false);
                WhenRecordKeysUp(() =>
                {
                    if (IsRecording || IsStarting) ShowRecording();
                    MainWindowRequested?.Invoke();
                });
            }
        });
    }

    private void OnHotKeyReleased(int id)
    {
        if (id == RecordHotKeyId) RecordKeysUp();
    }

    /// <summary>The main window's in-app shortcuts ignore the record shortcut's key until it was quiet.</summary>
    private void ShieldRecordKey() =>
        Views.InAppKeyShield.Arm((global::Windows.System.VirtualKey)Settings.GlobalHotKeyWindows.VirtualKey);

    /// <summary>Runs <paramref name="action"/> once the record shortcut's keys are up; the last one asked for only.</summary>
    private void WhenRecordKeysUp(Action action)
    {
        if (_recordKeysDown) _whenRecordKeysUp = action;
        else action();
    }

    /// <summary>
    /// Linux: the recording ended. While the record shortcut's keys are down, what follows in the windows (the pill goes,
    /// the page and the tray icon change) waits for them: after a stop from the desktop GNOME focused the main window
    /// before the release, though nothing here asks for it (QA 18.2). The audio is stopped already, and no other snapshot
    /// can follow: a start needs this one applied first.
    /// </summary>
    private void ApplySnapshotKeysUp(RecordingEngine.Snapshot snapshot)
    {
        if (_recordKeysDown && snapshot.State == RecordingEngine.State.Idle) _endWaitingForKeys = snapshot;
        else ApplySnapshot(snapshot);
    }

    /// <summary>
    /// The record shortcut's keys are up (or the last resort's time is): does what waited for them. The shield starts
    /// again now, as the window may take the focus long after the press: without Alt, or at the last resort, the letter
    /// can still be down.
    /// </summary>
    private void RecordKeysUp()
    {
        _recordKeysTimer?.Stop();
        _recordKeysDown = false;
        var ended = _endWaitingForKeys;
        var action = _whenRecordKeysUp;
        _endWaitingForKeys = null;
        _whenRecordKeysUp = null;
        if (_closing || (ended is null && action is null)) return;
        ShieldRecordKey();
        if (ended is not null) ApplySnapshot(ended);
        action?.Invoke();
    }

    /// <summary>
    /// Linux: GNOME's shortcuts dialog was cancelled for <paramref name="refused"/> after it was saved: the setting goes
    /// back to <paramref name="previous"/>, the key bound before, so the field shows the shortcut that works. GNOME binds
    /// that one again without a dialog, and a refusal of it reports no other key, so this does not repeat. Nothing when
    /// the setting changed meanwhile.
    /// </summary>
    private void OnHotKeyRefused(int id, WindowsHotKey refused, WindowsHotKey previous)
    {
        if (_closing) return;
        var settings = Settings;
        AppSettings? reverted = id switch
        {
            RecordHotKeyId when settings.GlobalHotKeyWindows == refused => settings with { GlobalHotKeyWindows = previous },
            PauseHotKeyId when settings.GlobalPauseHotKeyWindows == refused => settings with { GlobalPauseHotKeyWindows = previous },
            MarkHotKeyId when settings.GlobalMarkHotKeyWindows == refused => settings with { GlobalMarkHotKeyWindows = previous },
            _ => null,
        };
        Trace($"hot key {id}: refused by the portal, {(reverted is null ? "setting changed meanwhile" : "back to the key bound before")}");
        if (reverted is not null) ApplySettings(reverted);
    }

#endif
    /// <summary>A shortcut or its on/off changed (macOS <c>updateSettings</c> hotKeyChanged).</summary>
    private static bool HotKeysChanged(AppSettings old, AppSettings updated) =>
        old.GlobalHotKeyWindows != updated.GlobalHotKeyWindows
        || old.GlobalHotKeyEnabled != updated.GlobalHotKeyEnabled
        || old.GlobalPauseHotKeyWindows != updated.GlobalPauseHotKeyWindows
        || old.GlobalPauseHotKeyEnabled != updated.GlobalPauseHotKeyEnabled
        || old.GlobalMarkHotKeyWindows != updated.GlobalMarkHotKeyWindows
        || old.GlobalMarkHotKeyEnabled != updated.GlobalMarkHotKeyEnabled;
}
