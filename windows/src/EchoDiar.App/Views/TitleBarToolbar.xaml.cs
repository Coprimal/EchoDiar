using System.ComponentModel;
using System.Diagnostics;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.SystemServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.UI.ViewManagement;
#if HAS_UNO
using LinuxPickers = Microsoft.Windows.Storage.Pickers;
#endif

namespace EchoDiar.App.Views;

/// <summary>
/// The window's header (macOS MainView.swift toolbar) in two rows. The title row is the window's title bar: the logo,
/// then the conversation's title with its date and duration, or the page's name (Settings, Calendar, Recording while
/// recording, else EchoDiar). The toolbar row: the sidebar button on the library pages (list, conversation, recording),
/// which hides or shows the library sidebar; Back, always shown and enabled off the list only (the library chat is the
/// sidebar's Chat tab, not a page to go back from); Record with its options, target and language (Stop, blinking, and
/// Pause or Resume while recording); Import Audio… (a file picker of mp3, m4a, wav and aiff files, several at once); Reveal
/// and Delete, always shown and enabled on a conversation; Settings (opens the
/// Settings page, or goes back from it), Calendar (the same for the Calendar page); Stack Panes or Side by Side on a
/// conversation and the live recording (<see cref="AppSettings.StackedPanes"/>); Update while an App Installer update
/// is available and nothing runs that installing would cut off (macOS hides it while recording); Offline while Offline
/// mode is on (opens Settings › General). At the right edge: a
/// Settings section's inner tabs (a conversation's tabs are in its AI panel). It also
/// hosts the window's dialogs (it lives as long as the window): the delete confirmations (of this conversation, and of
/// the library's cards and selection), "Recording problem", the cloud confirmations (audio for transcription,
/// transcripts for the library index), the update's confirmation and answers, and the Settings pages' confirmations
/// (<see cref="AppViewModel.Confirm"/>), one at a time. The lost-mic question is the pill's end prompt.
/// </summary>
public sealed partial class TitleBarToolbar : UserControl
{
    private const string PauseGlyph = "";
    private const string ResumeGlyph = "";

    /// <summary>The layout Stack Panes and Side by Side switch to: a pane along the bottom, a pane along the right.</summary>
    private const string StackGlyph = "\uE90E";
    private const string SideBySideGlyph = "\uE90D";

    /// <summary>The recording indicator dims every other second (macOS RecordingBlink).</summary>
    private static readonly TimeSpan BlinkInterval = TimeSpan.FromSeconds(1);

    private static readonly UISettings UISettings = new();

    private AppViewModel? _model;

    /// <summary>The open dialog: WinUI shows one at a time per window.</summary>
    private ContentDialog? _dialog;

    private DispatcherQueueTimer? _blinkTimer;

    /// <summary>The Settings section the inner tabs were built for.</summary>
    private string? _tabsSection;

    /// <summary>The inner tabs or their selection are being set from the model: not a pick.</summary>
    private bool _syncingSettingsTabs;

    /// <summary>Record's tooltip, "Record" and the target; set again only when the target changes.</summary>
    private string? _recordTip;

    /// <summary>The pause state Pause or Resume was last labeled for.</summary>
    private bool? _shownPaused;

    /// <summary>The screen state the screen button was last labeled for.</summary>
    private bool? _shownScreenOn;

    /// <summary>The screen state and "Camera bubble" the camera button was last labeled for.</summary>
    private (bool ScreenOn, bool Camera)? _shownCamera;

    /// <summary>The sidebar state the sidebar button was last labeled for.</summary>
    private bool? _shownSidebarHidden;

    /// <summary>The panes' layout the layout button was last labeled for.</summary>
    private bool? _shownStacked;

    public TitleBarToolbar()
    {
        InitializeComponent();
#if HAS_UNO
        // Linux: the window has the system's title bar, so the title row is hidden and takes no space.
        TitleBarGrid.Visibility = Visibility.Collapsed;
        ((Grid)Content).RowDefinitions[0].Height = new GridLength(0);
#endif
        SidebarButton.Click += (_, _) => _model?.ToggleSidebar();
        BackButton.Click += (_, _) => _model?.GoBack();
        SettingsButton.Click += (_, _) => ToggleSettings();
        CalendarButton.Click += (_, _) => ToggleCalendar();
        RecordSplitButton.Click += (_, _) => _model?.RequestRecording();
        TargetMenu.Opening += (_, _) => OnTargetMenuOpening();
        StopButton.Click += (_, _) => _ = _model?.StopRecordingAsync();
        ScreenButton.Click += (_, _) => _model?.ToggleScreenRecording();
        // macOS writes the setting (also for later recordings); the model applies it to the running video.
        CameraButton.Click += (_, _) =>
        {
            if (_model is not null) _model.SettingsModel.ScreenCamera = !_model.Settings.ScreenCamera;
        };
        ScreenOptionsPanel.Visibility = Shown(Features.ScreenRecording);
        ScreenRecordingCheckBox.Content = $"{Loc.T("Record the screen too")} {Loc.T("(Beta)")}";
        // Click, not Checked: only the user's toggle writes the setting, never a sync from the model.
        ScreenRecordingCheckBox.Click += (_, _) =>
        {
            var on = ScreenRecordingCheckBox.IsChecked == true;
            _model?.SettingsModel.Update(s => s with { ScreenRecordingEnabled = on });
        };
        ScreenTranscribesCheckBox.Click += (_, _) =>
        {
            if (_model is not null) _model.SettingsModel.ScreenTranscribes = ScreenTranscribesCheckBox.IsChecked == true;
        };
        ScreenCameraCheckBox.Click += (_, _) =>
        {
            if (_model is not null) _model.SettingsModel.ScreenCamera = ScreenCameraCheckBox.IsChecked == true;
        };
        ScreenClicksCheckBox.Click += (_, _) =>
        {
            if (_model is not null) _model.SettingsModel.ScreenShowsClicks = ScreenClicksCheckBox.IsChecked == true;
        };
        PauseButton.Click += (_, _) => _ = _model?.TogglePauseAsync();
        ImportButton.Click += (_, _) => _ = ImportAudioAsync();
        RevealButton.Click += (_, _) => Reveal();
        LayoutButton.Click += (_, _) => _model?.ToggleStackedPanes();
        UpdateButton.Click += (_, _) => _ = ConfirmUpdateAsync();
        OfflineButton.Click += (_, _) => _model?.OpenSettings(SettingsSearch.General);
        DeleteMenu.Opening += (_, _) => UpdateDeleteMenu();
        DeleteAudioItem.Click += async (_, _) => await DeleteShownAsync(DeletePart.Audio);
        DeleteVideoItem.Click += async (_, _) => await DeleteShownAsync(DeletePart.Video);
        DeleteConversationItem.Click += async (_, _) => await DeleteShownAsync(DeletePart.Conversation);
        SettingsTabsBar.SelectionChanged += (_, _) => OnSettingsTabSelected();
        // A start that failed before the window was shown still gets its dialog.
        Loaded += (_, _) => ShowNextDialog();
    }

    /// <summary>Follows <paramref name="model"/> for as long as the window lives.</summary>
    public void Attach(AppViewModel model)
    {
        _model = model;
        model.PropertyChanged += OnModelChanged;
        model.Updater.PropertyChanged += OnUpdaterChanged;
        // Settings pages ask through here too, so the window never has two dialogs.
        model.Confirm = ConfirmAsync;
        model.DeleteFlow = (conversations, part) => DeleteAsync(conversations, part);
        LanguageHost.Child ??= new LanguagePicker(model, shortLabel: false);
        _blinkTimer = DispatcherQueue.CreateTimer();
        _blinkTimer.Interval = BlinkInterval;
        _blinkTimer.Tick += (_, _) => Blink();
        UpdateSidebarButton();
        UpdateLayoutButton();
        UpdateOfflineButton();
        Update();
    }

    /// <summary>The window closed: its controls fail every call, so the model's changes no longer reach them.</summary>
    public void Detach()
    {
        if (_model is null) return;
        _model.PropertyChanged -= OnModelChanged;
        _model.Updater.PropertyChanged -= OnUpdaterChanged;
        _model.Confirm = null;
        _model.DeleteFlow = null;
        _model = null;
        _blinkTimer?.Stop();
        _blinkTimer = null;
    }

    /// <summary>The window's handle, which owns Import Audio…'s file picker; set by <see cref="MainWindow"/>.</summary>
    internal nint WindowHandle { get; set; }

    /// <summary>
    /// macOS File › Import Audio…: mp3, m4a, wav or aiff files, several at once, each imported as a new conversation
    /// (<see cref="AppViewModel.ImportAudioAsync"/>, which selects the first at once).
    /// </summary>
    internal async Task ImportAudioAsync()
    {
        if (_model is null || WindowHandle == 0) return;
        // The user asked for something else (macOS importAudio): from the button and from its in-app shortcut alike.
        _model.PostponeWhatsNew();
#if HAS_UNO
        // Linux: Uno's picker makes one filter per extension, so a folder of wav files looks empty.
        if (XamlRoot?.ContentIslandEnvironment is not { } environment) return;
        var paths = await LinuxPickers.FileChooserPortal.OpenFilesAsync(environment.AppWindowId,
            Loc.T("Import Audio…"), Loc.T("Audio"), AppViewModel.ImportExtensions,
            LinuxPickers.FileSavePicker.Folder(LinuxPickers.PickerLocationId.MusicLibrary));
        if (_model is null || paths.Length == 0) return;
        _ = _model.ImportAudioAsync(paths.Where(AppViewModel.AcceptsImport));
#else
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        foreach (var extension in AppViewModel.ImportExtensions) picker.FileTypeFilter.Add(extension);
        IReadOnlyList<global::Windows.Storage.StorageFile> files;
        try
        {
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
            files = await picker.PickMultipleFilesAsync();
        }
        catch (Exception e)
        {
            AppLog.Warning("import", $"could not show the audio file picker: {e.GetType().Name} 0x{e.HResult:X8}");
            return;
        }
        if (_model is null || files.Count == 0) return;
        _ = _model.ImportAudioAsync(files.Select(f => f.Path).Where(AppViewModel.AcceptsImport));
#endif
    }

    /// <summary>The title row, the window's title bar (<c>MainWindow.SetTitleBar</c>): all of it drags the window.</summary>
    public FrameworkElement TitleBar => TitleBarGrid;

    /// <summary>Keeps the title off the caption buttons (the title bar's insets, in view pixels).</summary>
    public void SetCaptionInsets(double left, double right)
    {
        SetWidth(LeftInsetColumn, left);
        SetWidth(RightInsetColumn, right);
    }

    /// <summary>GridLength throws on a negative, NaN or infinite width: those set 0, so LayoutUpdated never throws.</summary>
    private static void SetWidth(ColumnDefinition column, double width)
    {
        var length = new GridLength(double.IsFinite(width) && width > 0 ? width : 0);
        if (!column.Width.Equals(length))
        {
            column.Width = length;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Conversations):
                StartupTrace.Write($"toolbar update ({_model?.Conversations.Count} conversations)");
                Update();
                break;
            case nameof(AppViewModel.Route):
            case nameof(AppViewModel.RecordingSnapshot):
            case nameof(AppViewModel.IsStarting):
            case nameof(AppViewModel.TranscriptionProgress):
            case nameof(AppViewModel.TranscriptionErrors):
            case nameof(AppViewModel.ScreenOn):
            case nameof(AppViewModel.CanStartDuringRecording):
            // Not a row sync: it is raised before SystemAudioOff is cleared, which raises its own.
            case nameof(AppViewModel.SelectedTarget):
                Update();
                break;
            case nameof(AppViewModel.SystemAudioOff):
            case nameof(AppViewModel.ScreenRecordingOn):
                Update();
                SyncScreenOptions();
                break;
            case nameof(AppViewModel.RecordingError):
            case nameof(AppViewModel.PendingCloudRuns):
            case nameof(AppViewModel.PendingEmbeddingConsent):
                ShowNextDialog();
                break;
            case nameof(AppViewModel.AIJobs):
                UpdateUpdateButton();
                break;
            case nameof(AppViewModel.SettingsSection):
            case nameof(AppViewModel.SettingsSubTab):
            case nameof(AppViewModel.SettingsSearchTerm):
                UpdateSettingsTabs();
                break;
            case nameof(AppViewModel.SidebarHidden):
                UpdateSidebarButton();
                break;
            case nameof(AppViewModel.Settings):
                UpdateLayoutButton();
                UpdateCameraButton();
                SyncScreenOptions();
                UpdateOfflineButton();
                break;
            case nameof(AppViewModel.RecordTargets):
                // Apps that started playing since the options opened show up in them.
                if (TargetMenu.IsOpen) BuildTargetMenu();
                break;
        }
    }

    private void Update()
    {
        if (_model is null) return;
        // The library pages (macOS Page.library: the list, a conversation, the recording).
        SidebarButton.Visibility = Shown(_model.Route.Kind is RouteKind.List or RouteKind.Conversation or RouteKind.Recording);
        BackButton.IsEnabled = _model.Route.Kind != RouteKind.List;
        UpdateSettingsTabs();

        var recording = _model.IsRecording;
        var paused = _model.RecordingSnapshot.State == RecordingEngine.State.Paused;
        RecordSplitButton.Visibility = Shown(!recording);
        // Installing the update closes the app: no recording starts meanwhile.
        var installing = _model.Updater.IsInstalling;
        RecordSplitButton.IsEnabled = !_model.IsStarting && !installing;
        var recordTip = installing ? Loc.T("Installing the update…") : RecordTip(_model);
        if (recordTip != _recordTip) ToolTipService.SetToolTip(RecordSplitButton, _recordTip = recordTip);
        StopButton.Visibility = Shown(recording);
        StopButton.IsEnabled = !_model.IsStarting;
        UpdateScreenButton(recording, paused);
        UpdateCameraButton();
        PauseButton.Visibility = Shown(recording);
        // The snapshot changes at 15 Hz: a tooltip set again each time would close under the pointer.
        if (paused != _shownPaused)
        {
            _shownPaused = paused;
            PauseIcon.Glyph = paused ? ResumeGlyph : PauseGlyph;
            var pauseLabel = Loc.T(paused ? "Resume recording" : "Pause recording");
            AutomationProperties.SetName(PauseButton, pauseLabel);
            ToolTipService.SetToolTip(PauseButton, pauseLabel);
        }
        UpdateBlink(recording && !paused);
        UpdateUpdateButton();
        var conversation = ShownConversation();
        var onConversation = conversation is not null;
        RevealButton.IsEnabled = onConversation;
        LayoutButton.Visibility = Shown(onConversation || (_model.Route.Kind == RouteKind.Recording && recording));
        DeleteButton.IsEnabled = conversation is not null && _model.CanDelete(conversation);
        TitleText.Text = conversation?.Title ?? _model.Route.Kind switch
        {
            RouteKind.Settings => Loc.T("Settings"),
            RouteKind.Calendar => Loc.T("Calendar"),
            RouteKind.Recording when recording => Loc.T("Recording"),
            _ => "EchoDiar",
        };
        DetailText.Text = conversation is null ? "" : ConversationText.When(conversation);
        DetailText.Visibility = Shown(onConversation);
    }

    /// <summary>
    /// What Record records (macOS MainView Record's help, without the shortcut, as Windows' own Record tooltip): the
    /// screen and the mic only, the screen and the target, or the target.
    /// </summary>
    private static string RecordTip(AppViewModel model)
    {
        var target = model.SelectedTarget?.Name ?? Loc.T("All system audio");
        if (!model.ScreenRecordingOn) return Loc.Format("Record %@", target);
        return model.SystemAudioOff ? Loc.T("Record the screen and the microphone") : Loc.Format("Record the screen and %@", target);
    }

    /// <summary>
    /// The screen on or off while recording (macOS MainView <c>screenDisabled</c>): turning it on is off while paused
    /// or once the video ended on an error; turning it off works while paused. Its label and icon are set again only
    /// when the screen turns on or off, so a tooltip under the pointer stays (the snapshot changes at 15 Hz).
    /// </summary>
    private void UpdateScreenButton(bool recording, bool paused)
    {
        if (_model is null) return;
        ScreenButton.Visibility = Shown(Features.ScreenRecording && recording);
        var screenOn = _model.ScreenOn;
        ScreenButton.IsEnabled = screenOn || !paused && _model.CanStartDuringRecording;
        if (screenOn == _shownScreenOn) return;
        _shownScreenOn = screenOn;
        ScreenOffIcon.Visibility = Shown(!screenOn);
        ScreenOnIcon.Visibility = Shown(screenOn);
        var label = Loc.T(screenOn ? "Stop recording the screen" : "Record the screen");
        AutomationProperties.SetName(ScreenButton, label);
        ToolTipService.SetToolTip(ScreenButton, label);
    }

    /// <summary>
    /// The camera bubble shown or hidden while recording (macOS MainView's camera button): enabled only while the screen
    /// is recorded, red while it is and "Camera bubble" is on. Its label and icon are set again only when either changes,
    /// so a tooltip under the pointer stays (the snapshot changes at 15 Hz).
    /// </summary>
    private void UpdateCameraButton()
    {
        if (_model is null) return;
        CameraButton.Visibility = Shown(Features.ScreenRecording && _model.IsRecording);
        var shown = (ScreenOn: _model.ScreenOn, Camera: _model.Settings.ScreenCamera);
        CameraButton.IsEnabled = shown.ScreenOn;
        if (shown == _shownCamera) return;
        _shownCamera = shown;
        CameraOffIcon.Visibility = Shown(!(shown.ScreenOn && shown.Camera));
        CameraOnIcon.Visibility = Shown(shown.ScreenOn && shown.Camera);
        var label = Loc.T(shown.Camera ? "Hide the camera bubble" : "Show the camera bubble");
        AutomationProperties.SetName(CameraButton, label);
        ToolTipService.SetToolTip(CameraButton, shown.ScreenOn ? label : Loc.T("Record the screen to show the camera bubble"));
    }

    /// <summary>The conversation page's conversation, while it exists; null on the other pages.</summary>
    private Conversation? ShownConversation() =>
        _model?.Route is { Kind: RouteKind.Conversation, ConversationId: { } id }
            ? _model.Conversations.FirstOrDefault(c => c.Id == id)
            : null;

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>"Hide Sidebar" or "Show Sidebar", set again only when the state changes.</summary>
    private void UpdateSidebarButton()
    {
        if (_model is null || _model.SidebarHidden == _shownSidebarHidden) return;
        _shownSidebarHidden = _model.SidebarHidden;
        var label = Loc.T(_model.SidebarHidden ? "Show Sidebar" : "Hide Sidebar");
        AutomationProperties.SetName(SidebarButton, label);
        ToolTipService.SetToolTip(SidebarButton, label);
    }

    /// <summary>
    /// "Stack Panes" or "Side by Side" with the icon of the layout it switches to (macOS <c>layoutItem</c>), set again
    /// only when the setting changes, so a tooltip under the pointer stays.
    /// </summary>
    private void UpdateLayoutButton()
    {
        if (_model is null || _model.Settings.StackedPanes == _shownStacked) return;
        var stacked = _model.Settings.StackedPanes;
        _shownStacked = stacked;
        LayoutIcon.Glyph = stacked ? SideBySideGlyph : StackGlyph;
        AutomationProperties.SetName(LayoutButton, Loc.T(stacked ? "Side by Side" : "Stack Panes"));
        ToolTipService.SetToolTip(LayoutButton,
            Loc.T(stacked ? "Show the transcript beside the panel" : "Show the transcript above the panel"));
    }

    /// <summary>macOS <c>offlineItem</c>: shown while Offline mode is on.</summary>
    private void UpdateOfflineButton()
    {
        if (_model is null) return;
        OfflineButton.Visibility = Shown(_model.Settings.OfflineMode);
    }

    // Update

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Updater.Report)) ShowNextDialog();
        else UpdateUpdateButton();
        // The Record button is off while the update installs.
        if (e.PropertyName == nameof(Updater.IsInstalling)) Update();
    }

    /// <summary>
    /// macOS <c>showsUpdate</c>, also hidden while work runs that installing would cut off; shown while installing, with
    /// a ring for how far it is.
    /// </summary>
    private void UpdateUpdateButton()
    {
        if (_model is null) return;
        var updater = _model.Updater;
        var installing = updater.IsInstalling;
        UpdateButton.Visibility = Shown(installing || updater.UpdateAvailable && !_model.UpdateBlocked);
        UpdateIcon.Visibility = Shown(!installing);
        UpdateProgress.Visibility = Shown(installing);
        UpdateProgress.Value = updater.InstallPercent;
        var tip = installing ? Loc.Format("Installing the update… %lld%%", updater.InstallPercent) : Loc.T("Install the available update");
        if (ToolTipService.GetToolTip(UpdateButton) as string != tip) ToolTipService.SetToolTip(UpdateButton, tip);
    }

    /// <summary>
    /// Update: asks first, then installs (Windows closes EchoDiar and opens the new version). A Store update asks in the
    /// Store's own dialog, so it installs without this one. Work that started meanwhile is not cut off: it is said instead.
    /// Offline mode refuses at once: the updater's refusal (its <see cref="Updater.Report"/>) shows why, without asking first.
    /// </summary>
    private async Task ConfirmUpdateAsync()
    {
        if (_model is not { } model || _dialog is not null || XamlRoot is null || model.Updater.IsInstalling) return;
#if HAS_UNO
        if (NetworkPolicy.Offline && !model.Updater.IsUpdateInPlace)
#else
        if (NetworkPolicy.Offline)
#endif
        {
            await model.Updater.InstallAsync();
            return;
        }
#if HAS_UNO
        if (model.Updater.ManualDownload is { } manual)
        {
            await ShowManualDownloadAsync(manual.Text, manual.Page);
            return;
        }
#endif
        if (model.UpdateBlocked)
        {
            await ShowUpdateBlockedAsync();
            return;
        }
        if (model.Updater.Source == UpdateSource.Store)
        {
            if (!await model.InstallUpdateAsync() && _model is not null) await ShowUpdateBlockedAsync();
            return;
        }
        var dialog = NewDialog(Loc.T("Install the update?"), Loc.T("EchoDiar closes, installs the new version and opens again."));
        dialog.PrimaryButtonText = Loc.T("Install and Relaunch");
        dialog.CloseButtonText = Loc.T("Cancel");
        dialog.DefaultButton = ContentDialogButton.Primary;
        var confirmed = false;
        await ShowAsync(dialog, result => confirmed = result == ContentDialogResult.Primary);
        if (!confirmed || _model is null) return;
        if (!await model.InstallUpdateAsync() && _model is not null) await ShowUpdateBlockedAsync();
    }

#if HAS_UNO
    /// <summary>An update EchoDiar can't install itself (<see cref="Updater.ManualDownload"/>) is downloaded in the browser.</summary>
    private async Task ShowManualDownloadAsync(string text, Uri page)
    {
        var dialog = NewDialog(Loc.T("Update"), text);
        dialog.PrimaryButtonText = Loc.T("Download");
        dialog.CloseButtonText = Loc.T("Cancel");
        dialog.DefaultButton = ContentDialogButton.Primary;
        var download = false;
        await ShowAsync(dialog, result => download = result == ContentDialogResult.Primary);
        if (download) await Windows.System.Launcher.LaunchUriAsync(page);
    }

#endif
    /// <summary>A recording or a job runs: the update waits (macOS hides Update while recording).</summary>
    private Task ShowUpdateBlockedAsync()
    {
        if (_dialog is not null || XamlRoot is null) return Task.CompletedTask;
        var dialog = NewDialog(Loc.T("Update after the current work"),
            Loc.T("EchoDiar installs the update once the recording, transcriptions and AI answers have finished."));
        dialog.CloseButtonText = Loc.T("OK");
        dialog.DefaultButton = ContentDialogButton.Close;
        return ShowAsync(dialog, _ => { });
    }

    /// <summary>The answer to the user's check or a failed install; a found update is offered at once.</summary>
    private Task ShowUpdateReportAsync(UpdateReport report)
    {
        if (_model is not { } model) return Task.CompletedTask;
        if (report.Kind == UpdateReportKind.Available)
        {
            model.Updater.DismissReport();
            return ConfirmUpdateAsync();
        }
        var (title, message) = report.Kind switch
        {
            UpdateReportKind.UpToDate => (Loc.T("You're up to date!"),
                Loc.Format("EchoDiar %@ is currently the newest version available.", AboutSettingsPage.Version)),
            UpdateReportKind.CheckFailed => (Loc.T("Could not check for updates"), report.Reason ?? Loc.T("Try again later.")),
            _ => (Loc.T("Could not install the update"), report.Reason ?? Loc.T("Try again later.")),
        };
        var dialog = NewDialog(title, message);
        dialog.CloseButtonText = Loc.T("OK");
        dialog.DefaultButton = ContentDialogButton.Close;
        return ShowAsync(dialog, _ => _model?.Updater.DismissReport());
    }

    // Settings

    /// <summary>macOS's Settings toggle: opens Settings, or on Settings goes back to the page it was opened from.</summary>
    private void ToggleSettings()
    {
        if (_model is null) return;
        if (_model.Route.Kind == RouteKind.Settings) _model.GoBack();
        else _model.OpenSettings();
    }

    /// <summary>
    /// The shown section's inner tabs, built again when another section shows (its own tabs, not the old ones'
    /// selection), with the model's tab selected. Hidden off Settings, for a section without tabs, and while the Settings
    /// search lists results in the section's place.
    /// </summary>
    private void UpdateSettingsTabs()
    {
        if (_model is null) return;
        var section = _model.Route.Kind == RouteKind.Settings ? SettingsSearch.Section(_model.SettingsSection) : null;
        var hasTabs = section is { SubTabs.Count: > 0 };
        SettingsTabsBar.Visibility = Shown(hasTabs && _model.SettingsSearchTerm.Length == 0);
        if (section is null || !hasTabs) return;
        _syncingSettingsTabs = true;
        try
        {
            if (section.Id != _tabsSection)
            {
                _tabsSection = section.Id;
                SettingsTabsBar.Items.Clear();
                foreach (var tab in section.SubTabs) SettingsTabsBar.Items.Add(new SelectorBarItem { Text = Loc.T(tab.Title), Tag = tab.Id });
            }
            var selected = SettingsTabsBar.Items.FirstOrDefault(i => i.Tag as string == _model.SettingsSubTab);
            if (SettingsTabsBar.SelectedItem != selected) SettingsTabsBar.SelectedItem = selected;
        }
        finally
        {
            _syncingSettingsTabs = false;
        }
    }

    /// <summary>A picked inner tab shows in the section.</summary>
    private void OnSettingsTabSelected()
    {
        if (_syncingSettingsTabs || _model is null || SettingsTabsBar.SelectedItem is not { Tag: string id }) return;
        _model.SetSettingsSubTab(_model.SettingsSection, id);
    }

    // Calendar

    /// <summary>macOS's Calendar toggle: opens the Calendar page, or on it goes back to the page it was opened from.</summary>
    private void ToggleCalendar()
    {
        if (_model is null) return;
        if (_model.Route.Kind == RouteKind.Calendar) _model.GoBack();
        else _model.OpenCalendar();
    }

    // Record options

    /// <summary>Built when it opens, then refreshed: apps that started playing since show up.</summary>
    private void OnTargetMenuOpening()
    {
        BuildTargetMenu();
        _ = _model?.RefreshRecordTargetsAsync();
    }

    /// <summary>
    /// "All system audio" first, then "No system audio" (screen recording only), then the apps with audio, the picked
    /// one checked. Only the targets are rebuilt, so an open language menu stays open.
    /// </summary>
    private void BuildTargetMenu()
    {
        if (_model is null) return;
        // A refresh that found the same apps (each one assigns a new list) keeps the buttons, and the focus on them.
        var shown = string.Join("\n", _model.RecordTargets.Select(g => $"{g.Exe}\t{g.Name}\t{g.NeedsGlobalTap}")
            .Prepend(_model.SelectedTarget?.Exe ?? ""));
        if (shown != _shownTargets)
        {
            _shownTargets = shown;
            TargetsPanel.Children.Clear();
            TargetsPanel.Children.Add(_allSystemAudioItem = TargetItem(Loc.T("All system audio"), null));
            _noSystemAudioItem = null;
            if (Features.ScreenRecording) TargetsPanel.Children.Add(_noSystemAudioItem = NoSystemAudioItem());
            foreach (var group in _model.RecordTargets)
            {
                TargetsPanel.Children.Add(TargetItem(group.NeedsGlobalTap ? Loc.Format("%@ (records all system audio)", group.Name) : group.Name, group));
            }
        }
        SyncScreenOptions();
    }

    /// <summary>The picked app and the apps the radio buttons were last built for.</summary>
    private string? _shownTargets;

    /// <summary>The "All system audio" and "No system audio" rows of the last build, kept in step with the model.</summary>
    private RadioButton? _allSystemAudioItem;
    private RadioButton? _noSystemAudioItem;

    /// <summary>The rows are being set from the model: their checks are not picks.</summary>
    private bool _syncingTargets;

    /// <summary>
    /// The screen options and the system audio rows that depend on them, set from the model in place (no rebuild, so
    /// the focus stays): "Transcribe this recording", "Camera bubble", "Highlight clicks" and "No system audio" are
    /// enabled only while "Record the screen too" is on, muted (WinUI's disabled text colour) otherwise; "All system audio" is checked again when the model
    /// leaves "No system audio" (turning the screen option off clears it).
    /// </summary>
    private void SyncScreenOptions()
    {
        if (_model is null || !Features.ScreenRecording) return;
        var screenOn = _model.ScreenRecordingOn;
        ScreenRecordingCheckBox.IsChecked = _model.Settings.ScreenRecordingEnabled;
        ScreenTranscribesCheckBox.IsChecked = _model.Settings.ScreenTranscribes;
        ScreenTranscribesCheckBox.IsEnabled = screenOn;
        ScreenCameraCheckBox.IsChecked = _model.Settings.ScreenCamera;
        ScreenCameraCheckBox.IsEnabled = screenOn;
        ScreenClicksCheckBox.IsChecked = _model.Settings.ScreenShowsClicks;
        ScreenClicksCheckBox.IsEnabled = screenOn;
        _syncingTargets = true;
        try
        {
            if (_noSystemAudioItem is { } none)
            {
                none.IsEnabled = screenOn;
                none.IsChecked = _model.SystemAudioOff;
            }
            if (_allSystemAudioItem is { } all && !_model.SystemAudioOff && _model.SelectedTarget is null) all.IsChecked = true;
        }
        finally
        {
            _syncingTargets = false;
        }
    }

    /// <summary>
    /// "No system audio" (macOS <c>noSystemAudioBinding</c>): a screen recording records the mic only; the target goes
    /// back to all system audio. Hooked after the initial check, so a rebuild picks nothing.
    /// </summary>
    private RadioButton NoSystemAudioItem()
    {
        var item = new RadioButton
        {
            Content = Loc.T("No system audio"),
            GroupName = "RecordTarget",
            IsChecked = _model?.SystemAudioOff == true,
            IsEnabled = _model?.ScreenRecordingOn == true,
        };
        item.Checked += (_, _) =>
        {
            if (!_syncingTargets && _model is { SystemAudioOff: false }) _model.SystemAudioOff = true;
        };
        return item;
    }

    /// <summary>
    /// Matched by app, since process lists change. Checking one picks it and leaves the options open; hooked after the
    /// initial check, so a rebuild picks nothing. "All system audio" is not checked while "No system audio" is.
    /// </summary>
    private RadioButton TargetItem(string text, AudioProcessGroup? group)
    {
        var item = new RadioButton
        {
            Content = text,
            GroupName = "RecordTarget",
            IsChecked = _model?.SystemAudioOff != true && _model?.SelectedTarget?.Exe == group?.Exe,
        };
        item.Checked += (_, _) =>
        {
            if (!_syncingTargets && _model is not null) _model.SelectedTarget = group;
        };
        return item;
    }

    // Reveal and Delete

    private void Reveal()
    {
        if (ShownConversation() is not { } conversation) return;
        try
        {
            ShellFiles.Reveal(conversation.Folder);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not reveal \"{conversation.Folder}\": {AppLog.Describe(e)}");
        }
    }

    /// <summary>Delete's choices: the audio only, the video (when there is one) or the whole conversation; "…" when each is asked first.</summary>
    private void UpdateDeleteMenu()
    {
        if (_model is null || ShownConversation() is not { } conversation) return;
        var asks = !_model.Settings.DeleteWithoutConfirmation;
        DeleteAudioItem.Text = conversation.HasAudio
            ? Loc.T(asks ? "Delete audio only…" : "Delete audio only")
            : Loc.T("Audio has been removed");
        DeleteAudioItem.IsEnabled = conversation.HasAudio;
        DeleteVideoItem.Text = Loc.T(asks ? "Delete video…" : "Delete video");
        DeleteVideoItem.Visibility = conversation.HasVideo ? Visibility.Visible : Visibility.Collapsed;
        DeleteConversationItem.Text = Loc.T(asks ? "Delete conversation…" : "Delete conversation");
    }

    private async Task DeleteShownAsync(DeletePart part)
    {
        if (ShownConversation() is { } conversation) await DeleteAsync([conversation], part);
    }

    /// <summary>
    /// macOS DeleteMenuItems.delete, for this conversation and the library's cards and selection: only the
    /// conversations that can be deleted now (and have audio or video, for those), asked once for all unless "Delete
    /// conversations without confirmation" is on; one is asked by its title. Then they are deleted one by one. True
    /// when any was deleted (not cancelled, not none). <paramref name="replacement"/>: the conversation that opens in place of
    /// the open one when it is deleted (a delete from the keyboard), instead of the list.
    /// </summary>
    public async Task<bool> DeleteAsync(IReadOnlyList<Conversation> conversations, DeletePart part, Guid? replacement = null)
    {
        if (_model is not { } model) return false;
        bool Eligible(Conversation c) => model.CanDelete(c) && part switch
        {
            DeletePart.Audio => c.HasAudio,
            DeletePart.Video => c.HasVideo,
            _ => true,
        };
        var eligible = conversations.Where(Eligible).ToList();
        if (eligible.Count == 0) return false;
        if (!model.Settings.DeleteWithoutConfirmation && !await ConfirmDeleteAsync(eligible, part)) return false;
        // The window closed while the dialog was open.
        if (_model is null) return false;
        // A job may have started, or a conversation gone, while the dialog was open.
        var ids = eligible
            .Select(c => model.Conversations.FirstOrDefault(current => current.Id == c.Id))
            .OfType<Conversation>()
            .Where(Eligible)
            .Select(c => c.Id)
            .ToList();
        // Gone, or deleted with them, while the dialog was open: the list.
        if (replacement is { } next && (ids.Contains(next) || !model.Conversations.Any(c => c.Id == next))) replacement = null;
        // Each delete first has the open player let go of that conversation's audio (ReleasingAudio).
        foreach (var id in ids)
        {
            await (part switch
            {
                DeletePart.Audio => model.DeleteAudioAsync(id),
                DeletePart.Video => model.DeleteVideoAsync(id),
                _ => model.DeleteConversationAsync(id, replacement),
            });
        }
        return true;
    }

    /// <summary>The macOS alerts' texts, with the Recycle Bin for the Trash.</summary>
    private async Task<bool> ConfirmDeleteAsync(IReadOnlyList<Conversation> conversations, DeletePart part)
    {
        if (_dialog is not null) return false;
        var one = conversations.Count == 1 ? conversations[0] : null;
        var title = (one, part) switch
        {
            ({ } c, DeletePart.Audio) => Loc.Format("Delete the audio of \"%@\"?", c.Title),
            ({ } c, DeletePart.Video) => Loc.Format("Delete the video of \"%@\"?", c.Title),
            ({ } c, _) => Loc.Format("Delete \"%@\"?", c.Title),
            (null, DeletePart.Audio) => Loc.Plural("Delete the audio of %lld conversations?", conversations.Count),
            (null, DeletePart.Video) => Loc.Plural("Delete the video of %lld conversations?", conversations.Count),
            (null, _) => Loc.Plural("Delete %lld conversations?", conversations.Count),
        };
        var body = (one, part) switch
        {
            (_, DeletePart.Audio) => Loc.T("The audio is moved to the Recycle Bin. The transcript, summary and chat stay; playback and re-transcribing are no longer possible."),
            ({ }, DeletePart.Video) => Loc.T("The screen recording is moved to the Recycle Bin. Everything else in the conversation stays."),
            (null, DeletePart.Video) => Loc.T("The screen recordings are moved to the Recycle Bin. Everything else in these conversations stays."),
            ({ }, _) => Loc.T("The recording and its files are moved to the Recycle Bin."),
            (null, _) => Loc.T("The recordings and their files are moved to the Recycle Bin."),
        };
        var dialog = NewDialog(title, body);
        dialog.PrimaryButtonText = Loc.T("Delete");
        dialog.CloseButtonText = Loc.T("Cancel");
        dialog.DefaultButton = ContentDialogButton.Close;
        var confirmed = false;
        await ShowAsync(dialog, result => confirmed = result == ContentDialogResult.Primary);
        return confirmed;
    }

    /// <summary>
    /// A confirmation for a page without a window of its own (Settings › Storage): the confirming button and Cancel,
    /// Cancel the default. False when cancelled, when another dialog is open, or when the window closed meanwhile.
    /// </summary>
    private async Task<bool> ConfirmAsync(string title, string message, string confirm)
    {
        if (_model is null || _dialog is not null || XamlRoot is null) return false;
        var dialog = NewDialog(title, message);
        dialog.PrimaryButtonText = confirm;
        dialog.CloseButtonText = Loc.T("Cancel");
        dialog.DefaultButton = ContentDialogButton.Close;
        var confirmed = false;
        await ShowAsync(dialog, result => confirmed = result == ContentDialogResult.Primary);
        return confirmed;
    }

    // Recording dialogs and indicator

    /// <summary>
    /// Shows a recording problem that waits, else a cloud confirmation that waits, else the update's answer, unless a
    /// dialog is open.
    /// </summary>
    private void ShowNextDialog()
    {
        if (_model is null || _dialog is not null || XamlRoot is null) return;
        if (_model.RecordingError is { } error) _ = ShowRecordingProblemAsync(error);
        else if (_model.PendingCloudRuns.FirstOrDefault() is { } run) _ = ShowCloudConsentAsync(run);
        else if (_model.PendingEmbeddingConsent is { } consent) _ = ShowEmbeddingConsentAsync(consent);
        else if (_model.Updater.Report is { } report) _ = ShowUpdateReportAsync(report);
    }

    /// <summary>
    /// "Send transcripts to …?" (macOS RAGSettingsView alert): Understood remembers the destination and indexes; Cancel
    /// sends nothing.
    /// </summary>
    private Task ShowEmbeddingConsentAsync(PendingEmbeddingConsent consent) =>
        ShowAsync(CloudConsent.EmbeddingDialog(XamlRoot, consent),
            result => _model?.ResolveCloudEmbeddingConsent(result == ContentDialogResult.Primary));

    /// <summary>
    /// "Send audio to …?" (macOS MainView.swift alert on pendingCloudRuns): Send submits every run for that destination
    /// and remembers it; Cancel drops them, uploading nothing.
    /// </summary>
    private Task ShowCloudConsentAsync(PendingCloudRun run) =>
        ShowAsync(CloudConsent.Dialog(XamlRoot, run), result => _model?.ResolvePendingCloudRuns(result == ContentDialogResult.Primary));

    /// <summary>
    /// "Recording problem" (macOS MainView.swift alert on recordingError): the only UI for a start or resume that
    /// failed and for a recording the engine stopped on its own.
    /// </summary>
    private Task ShowRecordingProblemAsync(string error)
    {
        var dialog = NewDialog(Loc.T("Recording problem"), error);
        dialog.CloseButtonText = Loc.T("OK");
        dialog.DefaultButton = ContentDialogButton.Close;
        return ShowAsync(dialog, _ => _model?.DismissRecordingError(error));
    }

    /// <summary>
    /// Shows a page's own dialog (the event editor) as the open one, so the dialogs above wait for it; false when
    /// another dialog is open.
    /// </summary>
    internal async Task<bool> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialog is not null || XamlRoot is null) return false;
        await ShowAsync(dialog, _ => { });
        return true;
    }

    private ContentDialog NewDialog(string title, string? content) => new()
    {
        XamlRoot = XamlRoot,
        Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
        Title = title,
        Content = content,
    };

    /// <summary>
    /// Shows <paramref name="dialog"/> as the open one, hands its result to <paramref name="answered"/> (not once the
    /// window closed), then shows what waits.
    /// </summary>
    private async Task ShowAsync(ContentDialog dialog, Action<ContentDialogResult> answered)
    {
        _dialog = dialog;
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not show a dialog: {AppLog.Describe(e)}");
            result = ContentDialogResult.None;
        }
        finally
        {
            _dialog = null;
        }
        if (_model is null) return;
        answered(result);
        ShowNextDialog();
    }

    /// <summary>Stop blinks while recording, unless paused, the window is hidden or Windows animations are off.</summary>
    private void UpdateBlink(bool active)
    {
        if (_blinkTimer is null) return;
        active &= UISettings.AnimationsEnabled;
        if (active && !_blinkTimer.IsRunning) _blinkTimer.Start();
        if (!active)
        {
            _blinkTimer.Stop();
            StopIcon.Opacity = 1;
        }
    }

    private void Blink()
    {
        if (_model is null) return;
        StopIcon.Opacity = StopIcon.Opacity < 1 || XamlRoot is not { IsHostVisible: true } ? 1 : 0.35;
    }
}
