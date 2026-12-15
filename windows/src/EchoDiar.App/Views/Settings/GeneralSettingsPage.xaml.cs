using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
#if HAS_UNO
using EchoDiar.Platform.SystemServices;
#endif
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization;

namespace EchoDiar.App.Views;

/// <summary>
/// Settings › General (macOS GeneralSettingsView.swift). Every control shows <see cref="SettingsViewModel"/> and
/// changes it; the change is saved after its delay. Launch at login follows the startup task's real state each time
/// the page shows (macOS <c>onAppear</c>). The app language is Windows' language override for the app, read by the
/// next launch: "Relaunch now" shows while the choice differs from this run's.
/// </summary>
public sealed partial class GeneralSettingsPage : UserControl
{
    /// <summary>
    /// The consent message people are told (macOS <c>consentMessage</c>, "on my Mac" made "on my PC"); the onboarding's
    /// consent step shows the same text.
    /// </summary>
    public const string ConsentMessage = "Heads up: I'm recording this call to take notes. The recording stays on my PC.";

    /// <summary>The searchable rows (macOS SettingsSearch.swift, General), each the Tag of its card.</summary>
    public static IReadOnlyList<SettingsEntry> SearchEntries { get; } =
    [
        new("Launch at login", ["startup", "startup apps", "login item", "open at login", "sign in"]),
        new("App language", ["language", "locale", "interface", "relaunch"]),
        new("Offline mode", ["offline", "network", "internet", "airplane", "no connection", "privacy"]),
        new("Show floating indicator while recording", ["pill", "overlay", "floating"]),
        new("Hide it while an EchoDiar window is in front", ["floating indicator", "pill", "hide"]),
        new("Show it in screenshots and screen recordings", ["floating indicator", "pill", "screenshot", "screen sharing", "capture"]),
        new("Indicator size", ["floating indicator", "pill", "small", "medium", "large"]),
        new("Delete conversations without confirmation", ["confirm", "Recycle Bin", "trash", "library"]),
        new("Entries per page", ["page", "pagination", "sidebar", "list", "library"]),
        new("Notes position", ["notes", "panel", "tab", "layout"]),
        new("Copy consent message", ["consent", "privacy", "tell people"]),
#if HAS_UNO
        new("GNOME helper", ["extension", "GNOME Shell", "window titles", "clicks"]),
#endif
        new("Show onboarding again", ["permissions", "welcome", "setup"]),
    ];

    private readonly AppViewModel _model;
    private readonly SettingsViewModel _settings;

    /// <summary>The controls are being set from the settings: their change events are not the user's.</summary>
    private bool _syncing;

    public GeneralSettingsPage(AppViewModel model)
    {
        _model = model;
        _settings = model.SettingsModel;
        InitializeComponent();
        ConsentText.Text = $"\"{Loc.T(ConsentMessage)}\"";
        // macOS "on this Mac" made "on this PC", then what Windows itself may still do.
        OfflineCard.Description =
            Loc.T("Stops model downloads, update checks, and cloud and CLI providers. On-device models and local servers on this PC keep working.")
            + "\n" + Loc.T("Windows may still check for App Installer updates and download Phi Silica by itself.");
        var system = Loc.T("System");
        LanguageCombo.ItemsSource = AppLanguages.All.Select(language => language.DisplayName(system)).ToList();
        foreach (var size in LibraryPaging.SizeOptions) PageSizeCombo.Items.Add(size.ToString(CultureInfo.CurrentCulture));
        _syncing = true;
        LanguageCombo.SelectedIndex = IndexOf(AppLanguages.Matching(ReadLanguageOverride()));
        _syncing = false;

        LaunchToggle.Toggled += (_, _) => _ = OnLaunchToggledAsync();
        ShowPillToggle.Toggled += (_, _) => Set(() => _settings.ShowPill = ShowPillToggle.IsOn);
        HidePillToggle.Toggled += (_, _) => Set(() => _settings.HidePillWhenAppActive = HidePillToggle.IsOn);
        CapturesToggle.Toggled += (_, _) => Set(() => _settings.ShowPillInScreenCaptures = CapturesToggle.IsOn);
        PillSizeCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncing && PillSizeCombo.SelectedIndex >= 0) _settings.PillSize = (PillSize)PillSizeCombo.SelectedIndex;
        };
        LanguageCombo.SelectionChanged += (_, _) => OnLanguageChosen();
        RelaunchButton.Click += (_, _) => OnRelaunchClicked();
        OfflineToggle.Toggled += (_, _) => Set(() => _settings.Update(s => s with { OfflineMode = OfflineToggle.IsOn }));
        DeleteToggle.Toggled += (_, _) => Set(() => _settings.DeleteWithoutConfirmation = DeleteToggle.IsOn);
        PageSizeCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncing && PageSizeCombo.SelectedIndex >= 0) _settings.LibraryPageSize = LibraryPaging.SizeOptions[PageSizeCombo.SelectedIndex];
        };
        // Through the model, which takes the pages off a Notes tab that Panel removes.
        NotesPositionCombo.SelectionChanged += (_, _) =>
        {
            if (!_syncing && NotesPositionCombo.SelectedIndex >= 0) _model.SetNotesPosition((NotesPosition)NotesPositionCombo.SelectedIndex);
        };
        CopyConsentButton.Click += (_, _) => CopyConsent();
        ShowOnboardingButton.Click += (_, _) => _model.ShowOnboarding();
#if HAS_UNO
        GnomeHelperButton.Click += (_, _) => _ = InstallGnomeHelperAsync();
#endif

        Loaded += (_, _) =>
        {
            _settings.PropertyChanged += OnSettingsChanged;
            _model.PropertyChanged += OnModelChanged;
            _model.Updater.PropertyChanged += OnUpdaterChanged;
            Refresh();
            RefreshRelaunch();
            _ = _settings.SyncLaunchAtLoginAsync();
#if HAS_UNO
            ShellHelper.StateChanged += OnGnomeHelperChanged;
            ShowGnomeHelper();
            _ = ShellHelper.RefreshAsync(); // a change made elsewhere, e.g. in Extensions
#endif
        };
        Unloaded += (_, _) =>
        {
            _settings.PropertyChanged -= OnSettingsChanged;
            _model.PropertyChanged -= OnModelChanged;
            _model.Updater.PropertyChanged -= OnUpdaterChanged;
#if HAS_UNO
            ShellHelper.StateChanged -= OnGnomeHelperChanged;
#endif
        };
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    /// <summary>The work that blocks "Relaunch now" started or ended (the same changes as the toolbar's Update button).</summary>
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppViewModel.RecordingSnapshot) or nameof(AppViewModel.IsStarting)
            or nameof(AppViewModel.TranscriptionProgress) or nameof(AppViewModel.Conversations) or nameof(AppViewModel.AIJobs))
        {
            RefreshRelaunch();
        }
    }

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Updater.IsInstalling)) RefreshRelaunch();
    }

    private void Set(Action change)
    {
        if (!_syncing) change();
    }

    /// <summary>Every control shows the current settings.</summary>
    private void Refresh()
    {
        _syncing = true;
        try
        {
            LaunchToggle.IsOn = _settings.LaunchAtLogin;
            LaunchToggle.IsEnabled = _settings.CanChangeLaunchAtLogin;
            LaunchCard.Description = _settings.LaunchAtLoginNote!; // null hides it
            OfflineToggle.IsOn = _settings.Settings.OfflineMode;
            ShowPillToggle.IsOn = _settings.ShowPill;
            HidePillToggle.IsOn = _settings.HidePillWhenAppActive;
            // macOS disables "Hide it…" while the indicator is off.
            HidePillCard.IsEnabled = _settings.ShowPill;
            CapturesToggle.IsOn = _settings.ShowPillInScreenCaptures;
            PillSizeCombo.SelectedIndex = (int)_settings.PillSize;
            DeleteToggle.IsOn = _settings.DeleteWithoutConfirmation;
            // A size outside the choices (an edited settings file) selects none.
            PageSizeCombo.SelectedIndex = LibraryPaging.SizeOptions.ToList().IndexOf(_settings.LibraryPageSize);
            NotesPositionCombo.SelectedIndex = (int)_model.Settings.NotesPosition;
        }
        finally
        {
            _syncing = false;
        }
    }

    private static int IndexOf(AppLanguage language) => AppLanguages.All.ToList().IndexOf(language);

    private AppLanguage? ChosenLanguage =>
        LanguageCombo.SelectedIndex >= 0 ? AppLanguages.All[LanguageCombo.SelectedIndex] : null;

    /// <summary>The picked language is the override the next launch reads ("" for System); the relaunch row follows.</summary>
    private void OnLanguageChosen()
    {
        if (_syncing || ChosenLanguage is not { } language) return;
        try
        {
            ApplicationLanguages.PrimaryLanguageOverride = language.OverrideTag();
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not set the app language: {AppLog.Describe(e)}");
            return;
        }
        RefreshRelaunch();
    }

    /// <summary>The override the next launch reads; none (System) without package identity, as in App.</summary>
    private static string? ReadLanguageOverride()
    {
        try
        {
            return ApplicationLanguages.PrimaryLanguageOverride;
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not read the app language: {AppLog.Describe(e)}");
            return null;
        }
    }

    /// <summary>
    /// Why "Relaunch now" is off (macOS <c>relaunchBlocker</c>): the relaunch would cut off a recording, a transcription,
    /// a compression or an AI answer (<see cref="AppViewModel.UpdateBlocked"/>), and an installing update closes the app
    /// itself.
    /// </summary>
    private string? RelaunchBlocker =>
        _model.IsRecording || _model.IsStarting ? Loc.T("Stop the recording first")
        : _model.Updater.IsInstalling ? Loc.T("Installing the update…")
        : _model.UpdateBlocked ? Loc.T("Wait for the transcriptions and AI answers to finish")
        : null;

    /// <summary>
    /// The relaunch row shows while the choice differs from this run's language; its button is off with the reason as the
    /// row's description (a disabled button shows no tooltip). Called at 15 Hz while recording: it only sets values.
    /// </summary>
    private void RefreshRelaunch()
    {
        var shown = ChosenLanguage is { } language && language != App.LanguageAtLaunch;
        RelaunchCard.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown) return;
        var blocker = RelaunchBlocker;
        RelaunchButton.IsEnabled = blocker is null;
        if (RelaunchCard.Description as string != blocker) RelaunchCard.Description = blocker!; // null hides it
    }

    /// <summary>Checked again on click (macOS): work may have started since the row was shown.</summary>
    private void OnRelaunchClicked()
    {
        if (RelaunchBlocker is not null)
        {
            RefreshRelaunch();
            return;
        }
        RelaunchButton.IsEnabled = false;
        ((App)Application.Current).Relaunch();
    }

    /// <summary>A flip by the user asks the startup task; the toggle then shows its real state.</summary>
    private async Task OnLaunchToggledAsync()
    {
        if (_syncing || LaunchToggle.IsOn == _settings.LaunchAtLogin) return;
        LaunchToggle.IsEnabled = false;
        try
        {
            await _settings.SetLaunchAtLoginAsync(LaunchToggle.IsOn);
        }
        finally
        {
            Refresh();
        }
    }

#if HAS_UNO
    /// <summary>An install started by the GNOME helper row is running.</summary>
    private bool _installingGnomeHelper;

    /// <summary>The GNOME helper row says that its button also turns on GNOME's user extensions.</summary>
    private bool _saysUserExtensions;

    /// <summary>Background thread.</summary>
    private void OnGnomeHelperChanged(ShellHelperState state) => DispatcherQueue.TryEnqueue(() => ShowGnomeHelper());

    /// <summary>The GNOME helper row shows the helper's last known state, or that the install just failed.</summary>
    private void ShowGnomeHelper(bool failed = false)
    {
        GnomeHelperButton.IsEnabled = !_installingGnomeHelper;
        if (_installingGnomeHelper)
        {
            GnomeHelperStatus.Text = Loc.T("Checking…");
            return;
        }
        var state = ShellHelper.State;
        GnomeHelperStatus.Text = failed ? Loc.T("Could not turn on the GNOME helper.") : state switch
        {
            ShellHelperState.Checking => Loc.T("Checking…"),
            ShellHelperState.Unsupported => Loc.T("This desktop or GNOME version is not supported."),
            ShellHelperState.NotInstalled => Loc.T("Not installed"),
            ShellHelperState.Disabled => Loc.T("Off"),
            ShellHelperState.NeedsRelogin => Loc.T("Log out and back in to finish."),
            _ => Loc.T("On"),
        };
        GnomeHelperButton.Content = state == ShellHelperState.NotInstalled ? Loc.T("Install") : Loc.T("Enable");
        GnomeHelperButton.Visibility =
            state is ShellHelperState.NotInstalled or ShellHelperState.Disabled ? Visibility.Visible : Visibility.Collapsed;
        _saysUserExtensions = ShellHelper.UserExtensionsOff;
        GnomeHelperCard.Description =
            Loc.T("A GNOME extension that lets EchoDiar read browser meeting titles, attach the indicator to the meeting window, highlight the window you pick to record, and show clicks in screen recordings.")
            + (_saysUserExtensions ? "\n" + Loc.T("GNOME's user extensions are off. The button turns them on, including any others you have installed.") : "");
    }

    /// <summary>Install or Enable: turns on GNOME's user extensions only when the row said so before the click.</summary>
    private async Task InstallGnomeHelperAsync()
    {
        var turnOnUserExtensions = _saysUserExtensions;
        _installingGnomeHelper = true;
        ShowGnomeHelper();
        var installed = await Task.Run(() => ShellHelper.Install(turnOnUserExtensions: turnOnUserExtensions));
        _installingGnomeHelper = false;
        ShowGnomeHelper(failed: !installed);
    }

#endif
    /// <summary>The message on the clipboard; the button says "Copied" from then on (macOS).</summary>
    private void CopyConsent()
    {
        if (!CopyConsentMessage()) return;
        CopyConsentText.Text = Loc.T("Copied");
        CopyConsentIcon.Glyph = "";
    }

    /// <summary>Puts <see cref="ConsentMessage"/> on the clipboard (here and in the onboarding); false when it failed.</summary>
    internal static bool CopyConsentMessage()
    {
        var package = new DataPackage();
        package.SetText(Loc.T(ConsentMessage));
        try
        {
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not copy the consent message: {AppLog.Describe(e)}");
            return false;
        }
    }
}
