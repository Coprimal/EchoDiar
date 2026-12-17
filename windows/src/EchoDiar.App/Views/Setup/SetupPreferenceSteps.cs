using System.ComponentModel;
using EchoDiar.AI.Cloud;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Calendar;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.SystemServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static EchoDiar.App.Views.ProviderModelFields;

namespace EchoDiar.App.Views;

/// <summary>
/// The base of the preference steps of the "Set up EchoDiar" window (macOS SetupPreferenceSteps.swift): each edits the
/// wizard's <see cref="SetupWizardViewModel.Draft"/>, which Continue writes, as Settings rows (macOS <c>SettingRow</c>:
/// the Settings label with the control on the right, its help text and a note under them), then "More in Settings".
/// </summary>
internal abstract class PreferenceStepView(SetupWizardViewModel wizard, ResourceDictionary resources) : SetupStepView(wizard, resources)
{
    /// <summary>A setting as a Settings row, on the step's card.</summary>
    internal Border SettingRow(string label, TextBlock help, FrameworkElement control, TextBlock? note = null)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(TwoColumns(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, control));
        panel.Children.Add(help);
        if (note is not null)
        {
            note.Visibility = Visibility.Collapsed;
            panel.Children.Add(note);
        }
        AutomationProperties.SetName(panel, label);
        return Card(panel);
    }

    internal Border SettingRow(string label, string help, FrameworkElement control, TextBlock? note = null) =>
        SettingRow(label, Note("NoteStyle", help), control, note);

    /// <summary>
    /// "More in Settings", last: the Settings section and inner tab of the step, its row titled
    /// <paramref name="highlight"/> (an English title) highlighted, the main window in front (macOS <c>openSettings</c>).
    /// </summary>
    protected void AddMoreInSettings(string section, string? subTab, string highlight)
    {
        var button = new Button { Content = Loc.T("More in Settings") };
        button.Click += (_, _) =>
        {
            if (!Closing) Wizard.App.ShowSettings(section, subTab, highlight);
        };
        Root.Children.Add(button);
    }

    internal static ComboBox Combo(string label, double minWidth = 170)
    {
        var combo = new ComboBox { MinWidth = minWidth, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(combo, label);
        return combo;
    }

    /// <summary>A compact switch on the right, as macOS's mini switch: no "On"/"Off" text and no wide minimum width.</summary>
    internal static ToggleSwitch Switch(string label)
    {
        var toggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toggle, label);
        return toggle;
    }

    /// <summary>The value picked in <paramref name="combo"/> by the user (not while the step shows the wizard's state).</summary>
    protected bool TryPicked<T>(ComboBox combo, IReadOnlyList<T> values, out T value)
    {
        var index = combo.SelectedIndex;
        value = default!;
        if (Syncing || Closing || index < 0 || index >= values.Count) return false;
        value = values[index];
        return true;
    }

    /// <summary>
    /// A switch the user turned, of a draft field: <paramref name="set"/> makes the new draft. Not while the step shows
    /// the wizard's state, nor for the value it already has.
    /// </summary>
    protected void Bind(ToggleSwitch toggle, Func<AppSettings, bool> get, Func<AppSettings, bool, AppSettings> set)
    {
        toggle.Toggled += (_, _) =>
        {
            var on = toggle.IsOn;
            if (Syncing || Closing || on == get(Wizard.Draft)) return;
            Wizard.EditDraft(s => set(s, on));
        };
    }

    /// <summary>Lists <paramref name="codes"/> by <paramref name="name"/> unless listed, and selects <paramref name="selection"/>.</summary>
    protected static List<string> ShowCodes(ComboBox combo, List<string> codes, Func<string, string> name, string selection)
    {
        SetItems(combo, [.. codes.Select(name)]);
        combo.SelectedIndex = codes.IndexOf(selection);
        return codes;
    }
}

/// <summary>
/// Transcription and language (macOS <c>LanguageStep</c>): the recording language and the AI answer language, as the
/// Settings menus list them (the toolbar's language picker sets the recording's language at once, so it is not reused),
/// and "Transcribe automatically".
/// </summary>
internal sealed class LanguageStep : PreferenceStepView
{
    private readonly ComboBox _language = Combo(Loc.T("Default language"), 200);
    private readonly ComboBox _answerLanguage = Combo(Loc.T("AI answer language"), 200);
    private readonly ToggleSwitch _autoTranscribe = Switch(Loc.T("Transcribe automatically"));
    private readonly TextBlock _liveNote;
    private List<string> _languageCodes = [];
    private List<string> _answerCodes = [];

    public LanguageStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        _language.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_language, _languageCodes, out var code) && code != Wizard.Draft.DefaultLanguage)
                Wizard.EditDraft(s => s with { DefaultLanguage = code });
        };
        _answerLanguage.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_answerLanguage, _answerCodes, out var code) && code != Wizard.Draft.SummaryLanguage)
                Wizard.EditDraft(s => s with { SummaryLanguage = code });
        };
        Bind(_autoTranscribe, s => s.AutoTranscribe, (s, on) => s with { AutoTranscribe = on });
        _liveNote = Note("CautionNoteStyle", Loc.T("This also turns off the live transcript."));

        Root.Children.Add(SettingRow(
            Loc.T("Default language"),
            Loc.T("The language people speak in your meetings. Auto detects it, but picking one is more accurate."),
            _language));
        Root.Children.Add(SettingRow(Loc.T("AI answer language"), Loc.T("The language of summaries and chat answers."), _answerLanguage));
        Root.Children.Add(SettingRow(
            Loc.T("Transcribe automatically"),
            Loc.T("Starts the transcript as soon as a recording stops. Off: you start it yourself."),
            _autoTranscribe, _liveNote));
        AddMoreInSettings(SettingsSearch.Transcription, null, "Default language");
        Refresh();
    }

    protected override void Update()
    {
        var draft = Wizard.Draft;
        var app = Wizard.App;
        _languageCodes = ShowCodes(_language,
            [.. LanguageOptions.Groups(draft.DefaultLanguage, app.Settings.RecentLanguages, app.SupportedLanguages()).SelectMany(g => g)],
            LanguageOptions.Name, draft.DefaultLanguage);
        _answerCodes = ShowCodes(_answerLanguage,
            [.. LanguageOptions.Groups(draft.SummaryLanguage, [], LanguageOptions.AILanguages).SelectMany(g => g)],
            LanguageOptions.AIName, draft.SummaryLanguage);
        _autoTranscribe.IsOn = draft.AutoTranscribe;
        _liveNote.Visibility = Show(Wizard.StopsLiveTranscript);
    }
}

/// <summary>
/// Recording (macOS <c>RecordingStep</c>): the microphone (listed off the UI thread when the step shows; the saved one
/// stays listed while unplugged, as in Settings), meeting detection, the floating indicator and what a disconnected
/// microphone does.
/// </summary>
internal sealed class RecordingStep : PreferenceStepView
{
    private static readonly RouteChangeBehavior[] RouteBehaviors = [RouteChangeBehavior.Ask, RouteChangeBehavior.Continue, RouteChangeBehavior.Stop];

    private readonly ComboBox _microphone = Combo(Loc.T("Microphone"), 240);
    private readonly ToggleSwitch _detect = Switch(Loc.T("Detect meetings"));
    private readonly ToggleSwitch _pill = Switch(Loc.T("Show floating indicator while recording"));
    private readonly ComboBox _route = Combo(Loc.T("When the microphone disconnects"), 200);
    private readonly TextBlock _routeHelp;
    private IReadOnlyList<AudioInputDevice> _microphones = [];
    private List<string?> _microphoneIds = [];
    private bool _listing;

    public RecordingStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        _microphone.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_microphone, _microphoneIds, out var id) && id != Wizard.Draft.MicDeviceUID)
                Wizard.EditDraft(s => s with { MicDeviceUID = id });
        };
        Bind(_detect, s => s.MeetingDetection, (s, on) => s with { MeetingDetection = on });
        Bind(_pill, s => s.ShowPill, (s, on) => s with { ShowPill = on });
        foreach (var title in new[] { Loc.T("Ask to stop"), Loc.T("Keep recording"), Loc.T("Stop recording") }) _route.Items.Add(title);
        _route.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_route, RouteBehaviors, out var behavior) && behavior != Wizard.Draft.RouteChangeBehavior)
                Wizard.EditDraft(s => s with { RouteChangeBehavior = behavior });
        };
        _routeHelp = Note("NoteStyle");

        Root.Children.Add(SettingRow(Loc.T("Microphone"), Loc.T("The microphone that records your voice."), _microphone));
        Root.Children.Add(SettingRow(Loc.T("Detect meetings"), Loc.T("Offers to record when a meeting app starts using the microphone."), _detect));
        Root.Children.Add(SettingRow(Loc.T("Show floating indicator while recording"), Loc.T("Meeting prompts show either way."), _pill));
        Root.Children.Add(SettingRow(Loc.T("When the microphone disconnects"), _routeHelp, _route));
        AddMoreInSettings(SettingsSearch.Recording, RecordingSettingsPage.MicrophoneTab, "Microphone");
        Refresh();
    }

    protected override void OnAttached() => _ = ListMicrophonesAsync();

    protected override void Update()
    {
        var draft = Wizard.Draft;
        ShowMicrophones();
        _detect.IsOn = draft.MeetingDetection;
        _pill.IsOn = draft.ShowPill;
        var route = draft.RouteChangeBehavior;
        _route.SelectedIndex = Array.IndexOf(RouteBehaviors, route);
        _routeHelp.Text = route switch
        {
            RouteChangeBehavior.Continue => Loc.T("Recording switches to the default input."),
            RouteChangeBehavior.Stop => Loc.T("Recording stops at once."),
            _ => Loc.T("Recording continues with the default input until then."),
        };
    }

    /// <summary>Lists the active inputs off the UI thread, then shows them.</summary>
    private async Task ListMicrophonesAsync()
    {
        if (_listing) return;
        _listing = true;
        try
        {
            var microphones = await Task.Run(AudioRouteMonitor.ListInputDevices);
            if (Closing) return;
            _microphones = [.. microphones.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (Exception e)
        {
            AppLog.Warning("setup", $"could not list the microphones: {AppLog.Describe(e)}");
            return;
        }
        finally
        {
            _listing = false;
        }
        Refresh();
    }

    /// <summary>System default, every listed input, and the drafted one when it is not listed.</summary>
    private void ShowMicrophones()
    {
        var picked = Wizard.Draft.MicDeviceUID;
        List<string?> ids = [null, .. _microphones.Select(m => m.Id)];
        List<string> names = [Loc.T("System default"), .. _microphones.Select(m => m.Name)];
        if (picked is not null && !ids.Contains(picked))
        {
            ids.Add(picked);
            names.Add(Loc.T("Unavailable device"));
        }
        _microphoneIds = ids;
        SetItems(_microphone, names);
        _microphone.SelectedIndex = ids.IndexOf(picked);
    }
}

/// <summary>
/// Calendar (macOS <c>CalendarStep</c>): calendar access, as the Calendar settings page shows it (read again when the step
/// shows; neither OS asks for consent, and the store is read off the UI thread), and what a meeting starting does, the only
/// calendar setting the step writes.
/// </summary>
internal sealed class CalendarStep : PreferenceStepView
{
    private static readonly CalendarScheduler.Mode[] Modes =
        [CalendarScheduler.Mode.Off, CalendarScheduler.Mode.Ask, CalendarScheduler.Mode.WaitForCall, CalendarScheduler.Mode.RecordAtStart];

    private readonly StackPanel _granted = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly TextBlock _accessText;
    private readonly Button _grant = new() { Content = Loc.T("Grant Access") };
    private readonly Button _privacy = new() { Content = Loc.T("Open Windows privacy settings") };
    private readonly ComboBox _mode = Combo(Loc.T("When a meeting starts"), 200);
    private readonly TextBlock _modeNote;

    public CalendarStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        _granted.Children.Add(new FontIcon { Style = (Style)resources["SuccessIconStyle"], Glyph = "\uE73E" });
        _granted.Children.Add(new TextBlock { Text = Loc.T("Calendar access is on."), TextWrapping = TextWrapping.Wrap });
        _accessText = Note("NoteStyle");
        _grant.Click += (_, _) =>
        {
            if (!Closing) Wizard.App.RefreshCalendar();
        };
        _privacy.Click += (_, _) => SystemSettingsLinks.OpenCalendarPrivacy();
        var access = new StackPanel { Spacing = 8 };
        access.Children.Add(new TextBlock
        {
            Text = Loc.T("EchoDiar reads your calendar on this computer to know when meetings start. Nothing is uploaded."),
            TextWrapping = TextWrapping.Wrap,
        });
        access.Children.Add(_granted);
        access.Children.Add(_accessText);
        access.Children.Add(_grant);
        access.Children.Add(_privacy);
        AutomationProperties.SetName(access, SetupWizardViewModel.Title(SetupStep.Calendar));
        Root.Children.Add(Card(access));

        foreach (var title in new[] { Loc.T("Off"), Loc.T("Ask"), Loc.T("Wait for the call"), Loc.T("Record at start") }) _mode.Items.Add(title);
        _mode.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_mode, Modes, out var mode) && mode != Wizard.Draft.Calendar.Mode)
                Wizard.EditDraft(s => s with { Calendar = s.Calendar with { Mode = mode } });
        };
        _modeNote = Note("CautionNoteStyle", Loc.T("Detect meetings is off, so EchoDiar asks instead."));
        Root.Children.Add(SettingRow(Loc.T("When a meeting starts"), Loc.T("What EchoDiar does when a calendar meeting starts."), _mode, _modeNote));
        AddMoreInSettings(SettingsSearch.Calendar, null, "When a meeting starts");
        Refresh();
    }

    protected override void OnAttached()
    {
        Wizard.App.PropertyChanged += OnAppChanged;
        // Access may have been turned on in the system's settings since (macOS: back from System Settings).
        Wizard.App.RefreshCalendar();
    }

    protected override void OnDetached() => Wizard.App.PropertyChanged -= OnAppChanged;

    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.CalendarAccess)) Refresh();
    }

    protected override void Update()
    {
        var access = Wizard.App.CalendarAccess;
        var notDetermined = access == CalendarAccess.NotDetermined;
        _granted.Visibility = Show(access == CalendarAccess.Granted);
        _accessText.Visibility = Show(access != CalendarAccess.Granted);
        _accessText.Text = notDetermined
            ? Loc.T("EchoDiar has no calendar access yet.")
            : Loc.T("Calendar access is off. Turn on EchoDiar in Windows Settings › Privacy & security › Calendar.");
        _grant.Visibility = Show(notDetermined);
        _privacy.Visibility = Show(access == CalendarAccess.Denied);
        var mode = Wizard.Draft.Calendar.Mode;
        _mode.SelectedIndex = Array.IndexOf(Modes, mode);
        _modeNote.Visibility = Show(mode == CalendarScheduler.Mode.WaitForCall && !Wizard.App.Settings.MeetingDetection);
    }
}

/// <summary>
/// Summaries and chat (macOS <c>SummariesChatStep</c>): the summary length and default template (off while the custom
/// summary prompt is on, as in Settings) and the chat answer length.
/// </summary>
internal sealed class SummariesChatStep : PreferenceStepView
{
    private static readonly AnswerLength[] SummaryLengths = [AnswerLength.Brief, AnswerLength.Concise, AnswerLength.Full];
    private static readonly AnswerLength[] ChatLengths = [AnswerLength.Concise, AnswerLength.Full];

    private readonly ComboBox _summaryLength = Combo(Loc.T("Summary length"));
    private readonly ComboBox _template = Combo(Loc.T("Default template"));
    private readonly ComboBox _chatLength = Combo(Loc.T("Answer length"));
    private List<string> _templateIds = [];

    public SummariesChatStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        _template.MaxWidth = 300;
        foreach (var length in SummaryLengths) _summaryLength.Items.Add(LengthTitle(length));
        foreach (var length in ChatLengths) _chatLength.Items.Add(LengthTitle(length));
        _summaryLength.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_summaryLength, SummaryLengths, out var length) && length != Wizard.Draft.SummaryLength)
                Wizard.EditDraft(s => s with { SummaryLength = length });
        };
        _chatLength.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_chatLength, ChatLengths, out var length) && length != Wizard.Draft.ChatLength)
                Wizard.EditDraft(s => s with { ChatLength = length });
        };
        // Untouched, the saved id stays, also one this PC does not know.
        _template.SelectionChanged += (_, _) =>
        {
            if (TryPicked(_template, _templateIds, out var id) && id != ShownTemplateId())
                Wizard.EditDraft(s => s with { DefaultSummaryTemplateID = id });
        };

        Root.Children.Add(SettingRow(
            Loc.T("Summary length"),
            Loc.T("Brief: only the conclusions and action items. Concise: the main points, with every decision and action item."),
            _summaryLength));
        Root.Children.Add(SettingRow(
            Loc.T("Default template"),
            Loc.T("Used for new summaries. The template menu in the Summary tab picks another for one conversation."),
            _template));
        Root.Children.Add(SettingRow(Loc.T("Answer length"), Loc.T("Concise: one to three sentences or a few short bullets."), _chatLength));
        AddMoreInSettings(SettingsSearch.AISettings, AISettingsPage.SummaryTab, "Summary length");
        Refresh();
    }

    /// <summary>Literal <c>Loc.T</c> calls, so the strings check sees each title.</summary>
    private static string LengthTitle(AnswerLength value) => value switch
    {
        AnswerLength.Brief => Loc.T("Brief"),
        AnswerLength.Full => Loc.T("Full"),
        _ => Loc.T("Concise"),
    };

    /// <summary>The template that runs: General for an id this PC does not know.</summary>
    private string ShownTemplateId() =>
        SummaryTemplate.Resolve(Wizard.Draft.DefaultSummaryTemplateID, Wizard.App.Settings.SummaryTemplates).Id;

    protected override void Update()
    {
        var draft = Wizard.Draft;
        var settings = Wizard.App.Settings;
        var custom = settings.CustomPrompts.Summary.Active is not null;
        _summaryLength.IsEnabled = !custom;
        _template.IsEnabled = !custom;
        // A hand-edited length shows as Concise, as in Settings.
        var summaryIndex = Array.IndexOf(SummaryLengths, draft.SummaryLength);
        _summaryLength.SelectedIndex = summaryIndex >= 0 ? summaryIndex : Array.IndexOf(SummaryLengths, AnswerLength.Concise);
        var chatIndex = Array.IndexOf(ChatLengths, draft.ChatLength);
        _chatLength.SelectedIndex = chatIndex >= 0 ? chatIndex : Array.IndexOf(ChatLengths, AnswerLength.Concise);
        var templates = SummaryTemplate.BuiltIns.Concat(settings.SummaryTemplates).ToList();
        _templateIds = [.. templates.Select(t => t.Id)];
        SetItems(_template, [.. templates.Select(AppViewModel.SummaryTemplateName)]);
        _template.SelectedIndex = _templateIds.IndexOf(ShownTemplateId());
    }
}

/// <summary>
/// Tags and folders (macOS <c>TagsFoldersStep</c>): suggested tags made at once when clicked, Settings' Add Tag and Add
/// Folder dialogs (a taken name is refused, ignoring case), then the organize switches of Settings, written on Continue;
/// turned on, they need an Organize model picked here.
/// </summary>
internal sealed class TagsFoldersStep : PreferenceStepView
{
    private const int ChipColumns = 3;

    /// <summary>A suggested tag: its name, its button and the icon on it.</summary>
    private sealed record Chip(string Name, Button Button, FontIcon Icon);

    private readonly List<Chip> _chips = [];
    /// <summary>The suggested tags clicked; they stay checked while and after they are made.</summary>
    private readonly HashSet<string> _adding = [];
    private readonly TextBlock _tagError;
    private readonly ToggleSwitch _names = Switch(Loc.T("Name meetings after transcription"));
    private readonly ToggleSwitch _titleDate = Switch(Loc.T("Add the date to the title"));
    private readonly ToggleSwitch _tags = Switch(Loc.T("Tag meetings after transcription"));
    private readonly ToggleSwitch _files = Switch(Loc.T("Put meetings in a folder after transcription"));
    private readonly Grid _titleDateRow;
    private readonly StackPanel _modelPanel = new() { Spacing = 4 };
    private readonly ComboBox _model = Combo(Loc.T("Organize model"), 220);
    private readonly TextBlock _noModel;
    private readonly TextBlock _blocked;
    private List<OrganizeChoice> _choices = [];
    private bool _dialogOpen;

    public TagsFoldersStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        Root.Children.Add(new TextBlock
        {
            Text = Loc.T("Tags and folders keep your meetings organized. You can add more anytime."),
            TextWrapping = TextWrapping.Wrap,
        });

        // Suggested tags, side by side.
        var chips = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (var column = 0; column < ChipColumns; column++)
            chips.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] suggested = [Loc.T("Work"), Loc.T("Personal"), Loc.T("1:1"), Loc.T("Team"), Loc.T("Customer"), Loc.T("Interview")];
        for (var i = 0; i < suggested.Length; i++)
        {
            if (i % ChipColumns == 0) chips.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = suggested[i];
            var icon = new FontIcon { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(icon);
            content.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => _ = AddSuggestedAsync(name);
            Grid.SetRow(button, i / ChipColumns);
            Grid.SetColumn(button, i % ChipColumns);
            chips.Children.Add(button);
            _chips.Add(new Chip(name, button, icon));
        }
        _tagError = Note("CriticalNoteStyle");
        _tagError.Visibility = Visibility.Collapsed;
        var addTag = new Button { Content = Loc.T("Add a tag") };
        addTag.Click += (_, _) => _ = AddTagAsync();
        var addFolder = new Button { Content = Loc.T("Add a folder") };
        addFolder.Click += (_, _) => _ = AddFolderAsync();
        var adds = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        adds.Children.Add(addTag);
        adds.Children.Add(addFolder);
        var tagsPanel = new StackPanel { Spacing = 8 };
        tagsPanel.Children.Add(Heading(Loc.T("Suggested tags")));
        tagsPanel.Children.Add(chips);
        tagsPanel.Children.Add(_tagError);
        tagsPanel.Children.Add(adds);
        AutomationProperties.SetName(tagsPanel, SetupWizardViewModel.Title(SetupStep.TagsFolders));
        Root.Children.Add(Card(tagsPanel));

        // The organize switches.
        Bind(_names, s => s.OrganizeNamesMeetings, (s, on) => s with { OrganizeNamesMeetings = on });
        Bind(_titleDate, s => s.OrganizeTitleDate, (s, on) => s with { OrganizeTitleDate = on });
        Bind(_tags, s => s.OrganizeTagsMeetings, (s, on) => s with { OrganizeTagsMeetings = on });
        Bind(_files, s => s.OrganizeFilesMeetings, (s, on) => s with { OrganizeFilesMeetings = on });
        _model.MaxWidth = 300;
        _model.SelectionChanged += (_, _) =>
        {
            var index = _model.SelectedIndex;
            if (Syncing || Closing || index < 0 || index > _choices.Count) return;
            Wizard.PickOrganizeModel(index == 0 ? OrganizeChoice.None : _choices[index - 1]);
        };
        _noModel = Note("NoteStyle", Loc.T("Choose a model to organize meetings with AI."));
        _blocked = Note("CautionNoteStyle", Loc.T("Without a model, these switches are not saved."));
        _modelPanel.Children.Add(TwoColumns(Label(Loc.T("Organize model")), _model));
        _modelPanel.Children.Add(_noModel);
        _modelPanel.Children.Add(_blocked);
        var organize = new StackPanel { Spacing = 8 };
        organize.Children.Add(Heading(Loc.T("Let AI organize new meetings")));
        organize.Children.Add(Note("NoteStyle",
            Loc.T("Off by default. When on, each new meeting is sent once to the provider you pick; a cloud provider uses tokens.")));
        organize.Children.Add(TwoColumns(Label(Loc.T("Name meetings after transcription")), _names));
        _titleDateRow = TwoColumns(Label(Loc.T("Add the date to the title")), _titleDate);
        _titleDateRow.Margin = new Thickness(32, 0, 0, 0);
        organize.Children.Add(_titleDateRow);
        organize.Children.Add(TwoColumns(Label(Loc.T("Tag meetings after transcription")), _tags));
        organize.Children.Add(TwoColumns(Label(Loc.T("Put meetings in a folder after transcription")), _files));
        organize.Children.Add(_modelPanel);
        AutomationProperties.SetName(organize, Loc.T("Let AI organize new meetings"));
        Root.Children.Add(Card(organize));
        AddMoreInSettings(SettingsSearch.Organize, OrganizeSettingsPage.TagsTab, "Tags");
        Refresh();
    }

    private static TextBlock Label(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    protected override void OnAttached() => Wizard.App.PropertyChanged += OnAppChanged;

    protected override void OnDetached() => Wizard.App.PropertyChanged -= OnAppChanged;

    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.Organize)) Refresh();
    }

    protected override void Update()
    {
        var tags = Wizard.App.Organize.Tags;
        foreach (var chip in _chips)
        {
            // Checked when a tag has its name (ignoring case), or while it is made.
            var added = _adding.Contains(chip.Name) || tags.Tag(chip.Name) is not null;
            chip.Icon.Glyph = added ? "\uE73E" : "\uE710";
            chip.Button.IsEnabled = !added;
        }

        var draft = Wizard.Draft;
        _names.IsOn = draft.OrganizeNamesMeetings;
        _titleDate.IsOn = draft.OrganizeTitleDate;
        _titleDateRow.Opacity = draft.OrganizeNamesMeetings ? 1 : 0.5;
        _titleDate.IsEnabled = draft.OrganizeNamesMeetings;
        _tags.IsOn = draft.OrganizeTagsMeetings;
        _files.IsOn = draft.OrganizeFilesMeetings;
        var organizes = draft.OrganizeNamesMeetings || draft.OrganizeTagsMeetings || draft.OrganizeFilesMeetings;
        _modelPanel.Visibility = Show(organizes);
        if (!organizes) return;
        ShowModels();
        _noModel.Visibility = Show(Wizard.OrganizeProvider is null);
        _blocked.Visibility = Show(Wizard.OrganizeBlocked);
    }

    /// <summary>
    /// The choices of Settings' Organize model picker (<see cref="AISettingsPage.ModelPicker"/>: "None", the in-app
    /// models, the local hosts, then what leaves this PC); a provider that cannot run shows as None. Settings' picker writes
    /// each pick at once, this one on Continue.
    /// </summary>
    private void ShowModels()
    {
        var current = Wizard.OrganizeProvider is null ? OrganizeChoice.None : Wizard.OrganizeDraft;
        var usable = Wizard.App.ProvidersModel.AIProviders.Where(p => p.UnavailableReason is null).ToList();
        var ordered = usable.Where(p => p.Kind == AIProviderKind.InApp)
            .Concat(usable.Where(p => p.Kind != AIProviderKind.InApp && !p.LeavesPC))
            .Concat(usable.Where(p => p.LeavesPC));
        List<OrganizeChoice> choices = [];
        List<string> titles = [Loc.T("None")];
        foreach (var provider in ordered)
        {
            var isCurrent = provider.Id == current.ProviderID;
            if (provider.Kind == AIProviderKind.InApp)
            {
                choices.Add(new OrganizeChoice(provider.Id, isCurrent ? current.Model : provider.DefaultModel));
                titles.Add(provider.Name);
                continue;
            }
            List<string> ids = [.. provider.Models];
            if (isCurrent && !ids.Contains(current.Model)) ids.Add(current.Model);
            var name = provider.LeavesPC ? Loc.Format("%@ (leaves this PC)", provider.Name) : provider.Name;
            foreach (var id in ids)
            {
                choices.Add(new OrganizeChoice(provider.Id, id));
                titles.Add($"{name} · {(id.Length == 0 ? Loc.T("Default") : id)}");
            }
        }
        _choices = choices;
        SetItems(_model, titles);
        // Nothing picked (-1) selects "None".
        _model.SelectedIndex = (current.ProviderID is null ? -1 : choices.IndexOf(current)) + 1;
    }

    /// <summary>A suggested tag: made at once when clicked; one that exists already is not made again.</summary>
    private async Task AddSuggestedAsync(string name)
    {
        if (Closing || Wizard.App.Organize.Tags.Tag(name) is not null || !_adding.Add(name)) return;
        _tagError.Visibility = Visibility.Collapsed;
        Refresh();
        var id = await Wizard.App.CreateTagAsync(name);
        if (Closing) return;
        if (id is null)
        {
            _adding.Remove(name);
            _tagError.Text = Loc.T("Could not add the tag.");
            _tagError.Visibility = Visibility.Visible;
            Refresh();
            return;
        }
        Wizard.AddCreated(name);
    }

    /// <summary>Settings' Add Tag dialog; a name taken (ignoring case) is refused there.</summary>
    private Task AddTagAsync() => PromptAsync(
        Loc.T("Add Tag"), description: "", caption: Loc.T("Used by AI to choose this tag."),
        nameIsValid: name => LibraryTags.NormalizedName(name) is not null,
        save: async (name, description) =>
        {
            // CreateTagAsync gives back an existing tag of that name.
            if (Wizard.App.Organize.Tags.Tag(name) is not null) return Loc.T("A tag with this name already exists.");
            if (await Wizard.App.CreateTagAsync(name, description) is null) return Loc.T("Could not add the tag.");
            if (!Closing) Wizard.AddCreated(name);
            return null;
        });

    /// <summary>Settings' Add Folder dialog, at the top level.</summary>
    private Task AddFolderAsync() => PromptAsync(
        Loc.T("Add Folder"), nameIsValid: name => LibraryFolders.NormalizedName(name) is not null,
        save: async (name, _) =>
        {
            if (await Wizard.App.CreateFolderAsync(name) is null) return Loc.T("A folder with this name already exists here.");
            if (!Closing) Wizard.AddCreated(name);
            return null;
        });

    private async Task PromptAsync(
        string title, string? description = null, string? caption = null, Func<string, bool>? nameIsValid = null,
        Func<string, string, Task<string?>>? save = null)
    {
        if (Closing || Root.XamlRoot is not { } root) return;
        await TextPromptDialog.ShowAsync(ShowDialogAsync, root, title, "", description, caption, nameIsValid, save);
    }

    /// <summary>The setup window's one dialog at a time; false when one is open already.</summary>
    private async Task<bool> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception e)
        {
            AppLog.Warning("setup", $"could not show a dialog: {AppLog.Describe(e)}");
        }
        finally
        {
            _dialogOpen = false;
        }
        return true;
    }
}

/// <summary>
/// Done (macOS <c>DoneStep</c>): one line per AI row and per preference step, with what the wizard set or why it could
/// not; a click on a line opens its step again. Then "Open Settings".
/// </summary>
internal sealed class DoneStep : SetupStepView
{
    private static readonly SetupStep[] PreferenceSteps =
        [SetupStep.Language, SetupStep.Recording, SetupStep.Calendar, SetupStep.SummariesChat, SetupStep.TagsFolders];

    /// <summary>A line: its button, the status on the right and the provider or model under it.</summary>
    private sealed record Line(Button Button, TextBlock Status, TextBlock Detail);

    private readonly TextBlock _offline;
    private readonly Dictionary<SetupFeature, Line> _aiLines = [];
    private readonly TextBlock _downloadNote;
    private readonly Dictionary<SetupStep, Line> _preferenceLines = [];

    public DoneStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        Root.Children.Add(Heading(Loc.T("You're all set.")));
        _offline = Note("NoteStyle", Loc.T("Cloud and CLI providers are unavailable in offline mode."));
        Root.Children.Add(_offline);
        var ai = new StackPanel { Spacing = 2 };
        foreach (var feature in Enum.GetValues<SetupFeature>())
        {
            _aiLines[feature] = CreateLine(SetupWizardViewModel.Title(feature), SetupStep.AIChoices);
            ai.Children.Add(_aiLines[feature].Button);
        }
        AutomationProperties.SetName(ai, SetupWizardViewModel.Title(SetupStep.AIChoices));
        Root.Children.Add(Card(ai));
        _downloadNote = Note("NoteStyle");
        Root.Children.Add(_downloadNote);
        var preferences = new StackPanel { Spacing = 2 };
        foreach (var step in PreferenceSteps)
        {
            _preferenceLines[step] = CreateLine(SetupWizardViewModel.Title(step), step);
            preferences.Children.Add(_preferenceLines[step].Button);
        }
        Root.Children.Add(Card(preferences));
        var open = new Button { Content = Loc.T("Open Settings") };
        open.Click += (_, _) =>
        {
            if (Closing) return;
            // First, so the main window is in front as the wizard closes.
            Wizard.App.ShowSettings();
            Wizard.Finish();
        };
        Root.Children.Add(open);
        Refresh();
    }

    protected override void OnAttached() => Wizard.App.ProvidersModel.LocalModelStatesChanged += Refresh;

    protected override void OnDetached() => Wizard.App.ProvidersModel.LocalModelStatesChanged -= Refresh;

    private Line CreateLine(string title, SetupStep step)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, HorizontalAlignment = HorizontalAlignment.Right };
        var detail = Note("NoteStyle");
        detail.TextAlignment = TextAlignment.Right;
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        var right = new StackPanel { Spacing = 2, MaxWidth = 300 };
        right.Children.Add(status);
        right.Children.Add(detail);
        var grid = TwoColumns(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top }, right);
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        button.Click += (_, _) =>
        {
            if (!Closing) Wizard.GoTo(step);
        };
        return new Line(button, status, detail);
    }

    protected override void Update()
    {
        var settings = Wizard.App.Settings;
        _offline.Visibility = Show(settings.OfflineMode && Enum.GetValues<SetupFeature>().Any(f => Answer(f).Mode == SetupMode.Cloud));
        foreach (var (feature, line) in _aiLines) ShowStatus(feature, line);
        var note = DownloadNote();
        _downloadNote.Text = note ?? "";
        _downloadNote.Visibility = Show(note is not null);
        foreach (var (step, line) in _preferenceLines) ShowPreferences(step, line);
    }

    /// <summary>
    /// The row's answer: the pending one, else the saved one (<see cref="SetupWizardViewModel.Baseline"/> follows the
    /// settings, but for the rows that could not run as answered, which keep the answer).
    /// </summary>
    private SetupChoice Answer(SetupFeature feature) => Wizard.Baseline[feature];

    private void ShowStatus(SetupFeature feature, Line line)
    {
        var answer = Answer(feature);
        var provider = (feature == SetupFeature.LiveTranscript ? Answer(SetupFeature.Transcription) : answer).ProviderID;
        // Pending: a Cloud row needs its provider usable (Live the transcription's), a Local one something to run on.
        var unmet = !Wizard.PendingAIChoices ? Wizard.UnmetFeatures.Contains(feature)
            : answer.Mode == SetupMode.Cloud ? !Wizard.Context.IsUsable(provider)
            : !Wizard.Runs(answer, answer, feature);
        string? detail = null;
        if (unmet && answer.Mode == SetupMode.Cloud && Wizard.App.Settings.OfflineMode && provider is not null
            && (Wizard.App.ProvidersModel.HasApiKey(provider)
                || !(Wizard.Config(provider) is { } config ? CloudTranscription.NeedsKey(config) : true)))
        {
            // Offline, with the key there (or none needed), the answer could not be written: the line above says why.
            SetStatus(line, Loc.T("Not changed"), "NoteStyle");
        }
        else if (unmet)
        {
            SetStatus(line, answer.Mode == SetupMode.Cloud ? Loc.T("Needs a key") : Loc.T("Needs a model"), "CautionNoteStyle");
        }
        else if (answer.Mode == SetupMode.Cloud && Wizard.NeedsModelName(feature) && string.IsNullOrEmpty(answer.ModelID))
        {
            SetStatus(line, Loc.T("Needs a model"), "CautionNoteStyle");
        }
        else if (Wizard.OpenedChoices is { } opened && answer == opened[feature])
        {
            SetStatus(line, Loc.T("Not changed"), "NoteStyle");
        }
        else
        {
            SetStatus(line, SetupWizardViewModel.Title(answer.Mode), null);
            detail = RunsOn(feature, answer, provider);
        }
        line.Detail.Text = detail ?? "";
        line.Detail.Visibility = Show(detail is not null);
    }

    /// <summary>The status text, in one of the window's note styles, or as body text for <paramref name="style"/> null.</summary>
    private void SetStatus(Line line, string text, string? style)
    {
        line.Status.Text = text;
        if (style is null) line.Status.ClearValue(FrameworkElement.StyleProperty);
        else line.Status.Style = (Style)Resources[style];
    }

    /// <summary>The provider or model a set row runs on, when the mode alone does not tell it.</summary>
    private string? RunsOn(SetupFeature feature, SetupChoice answer, string? provider) => answer.Mode switch
    {
        SetupMode.Cloud => provider is null ? null : Wizard.Name(provider),
        SetupMode.Local when feature == SetupFeature.SummaryChat => (answer.ProviderID ?? Wizard.LanguageModelID) is { } id ? Wizard.Name(id) : null,
        _ => null,
    };

    /// <summary>A built-in model for summaries and chat that is still downloading, and what runs them until it is there.</summary>
    private string? DownloadNote()
    {
        var answer = Answer(SetupFeature.SummaryChat);
        if (answer.Mode != SetupMode.Local || (answer.ProviderID ?? Wizard.LanguageModelID) is not { } id
            || !Wizard.App.Downloads.ContainsKey(id)) return null;
        var model = Wizard.Name(id);
        if (Wizard.App.ProvidersModel.CurrentAIProvider(AIPurpose.Summary) is { } fallback && fallback.Id != id)
            return Loc.Format("Summaries and chat wait for %@ to download. Until then, they use %@.", model, fallback.Name);
        return Loc.Format("Summaries and chat wait for %@ to download.", model);
    }

    /// <summary>The settings the step's Continue changed, and for "Tags and folders" the tags and folders made here.</summary>
    private void ShowPreferences(SetupStep step, Line line)
    {
        List<string> names = [.. Wizard.Written(step).Select(Loc.T), .. step == SetupStep.TagsFolders ? Wizard.AddedNames : []];
        if (names.Count == 0) SetStatus(line, Loc.T("Not changed"), "NoteStyle");
        else SetStatus(line, names.Count == 1 ? names[0] : Loc.Format("%@ and %@", string.Join(", ", names[..^1]), names[^1]), null);
        line.Detail.Visibility = Visibility.Collapsed;
    }
}
