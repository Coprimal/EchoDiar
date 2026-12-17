using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using EchoDiar.AI;
using EchoDiar.AI.Cloud;
using EchoDiar.App.Services;
using EchoDiar.App.Views;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;
using Microsoft.UI.Xaml;

namespace EchoDiar.App.ViewModels;

/// <summary>
/// The state and every transition of the "Set up EchoDiar" window (macOS SetupWizard.swift <c>SetupWizardModel</c>,
/// same rules); <see cref="Views.OnboardingWindow"/> only calls these members and shows what they say. The AI steps (AI
/// choices, Cloud providers, Built-in models) edit one answer, <see cref="Choices"/>, which is written once, when the
/// user leaves the last of them shown (README "Pending AI choices"). Made for each show of the window and dropped when it
/// closes; on the UI thread. <see cref="PropertyChanged"/> is raised with an empty name after every change.
/// </summary>
public sealed class SetupWizardViewModel : ObservableObject
{
    private static readonly SetupFeature[] Features = Enum.GetValues<SetupFeature>();
    private static readonly IReadOnlySet<SetupFeature> AllFeatures = new HashSet<SetupFeature>(Features);

    private readonly AppViewModel _app;
    private readonly Action _close;
    private readonly HashSet<SetupStep> _visited = [SetupStep.Welcome];
    private readonly HashSet<SetupStep> _answered = [];
    private readonly HashSet<SetupFeature> _unmetFeatures = [];
    /// <summary>The English labels of the settings each preference step's Continue changed, for Done.</summary>
    private readonly Dictionary<SetupStep, List<string>> _written = [];
    private readonly List<string> _addedNames = [];
    /// <summary>The preference fields as they were when their step was last shown, written or skipped.</summary>
    private AppSettings _draftStart;
    private OrganizeChoice _organizeStart = OrganizeChoice.None;
    private bool _aiChoicesWritten;
    /// <summary>The Live choice the picked transcription cannot run, shown as Local until it can again or Live is picked.</summary>
    private SetupChoice? _blockedLive;
    /// <summary>Continue on Cloud providers is saving the typed keys: the buttons wait, the step stays.</summary>
    private bool _savingKeys;
    /// <summary>The last key save: each waits for the one before, so a save never returns before the keys are read again.</summary>
    private Task _keySave = Task.CompletedTask;

    /// <param name="close">Closes the window, after Skip setup and Finish have completed the setup.</param>
    public SetupWizardViewModel(AppViewModel app, Action close)
    {
        _app = app;
        _close = close;
        IsRerun = app.Settings.OnboardingCompleted;
        // Replaced by LoadAsync.
        Context = BuildContext();
        Choices = new SetupChoices(app.Settings, Context);
        Baseline = Choices with { };
        Draft = app.Settings with { };
        _draftStart = app.Settings with { };
        app.PropertyChanged += OnAppChanged;
        // The keys, Windows AI, the installed models and the configs (macOS: refresh() on each of them).
        app.ProvidersModel.Changed += Refresh;
    }

    internal AppViewModel App => _app;

    /// <summary>Opened again after a first setup: Welcome says that the answers start from the current settings.</summary>
    public bool IsRerun { get; }

    public SetupStep Current { get; private set; } = SetupStep.Welcome;

    /// <summary>The steps shown so far, which a click in the step list opens again.</summary>
    public IReadOnlySet<SetupStep> Visited => _visited;

    /// <summary>The steps left with Continue.</summary>
    public IReadOnlySet<SetupStep> Answered => _answered;

    /// <summary>Skip setup, Finish or a close the user started has completed the setup; nothing is written after it.</summary>
    public bool IsCompleted { get; private set; }

    /// <summary>What the AI steps show and edit (copy before keeping it: a mutable record); nothing is written before Continue. Meaningless until <see cref="IsLoaded"/>.</summary>
    public SetupChoices Choices { get; set; }

    /// <summary>What the app can run, as of the last change of the keys, the installed models or the settings.</summary>
    public SetupContext Context { get; private set; }

    /// <summary>False while the installed models and the saved keys are read; the AI steps wait for it.</summary>
    public bool IsLoaded { get; private set; }

    /// <summary>The AI steps were answered, and the answer is not written yet.</summary>
    public bool PendingAIChoices { get; private set; }

    /// <summary>
    /// The AI rows that cannot run as answered, as of the last write: a Cloud row needs a key, a Local row a model. Their
    /// answer stays in <see cref="Choices"/>, so going back finds it.
    /// </summary>
    public IReadOnlySet<SetupFeature> UnmetFeatures => _unmetFeatures;

    /// <summary>
    /// What "Skip this step" puts back in <see cref="Choices"/>: the pending answer, else the current settings (with the
    /// answer of the <see cref="UnmetFeatures"/>).
    /// </summary>
    public SetupChoices Baseline { get; private set; }

    /// <summary>The AI rows as saved when the wizard opened, for Done's "Not changed".</summary>
    public SetupChoices? OpenedChoices { get; private set; }

    /// <summary>The keys typed in "Cloud providers" and not saved yet, by provider id; only ever kept here and in the credential store.</summary>
    public Dictionary<string, string> TypedKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the preference steps (Transcription and language … Tags and folders) show and edit, in a copy of the
    /// settings; only their <see cref="PreferenceFields"/> count. Replaced, never changed in place (<see cref="EditDraft"/>).
    /// </summary>
    public AppSettings Draft { get; private set; }

    /// <summary>The Organize model "Tags and folders" shows (as the Organize model picker of Settings shows it); written on Continue.</summary>
    public OrganizeChoice OrganizeDraft { get; private set; } = OrganizeChoice.None;

    /// <summary>The tags and folders made in the wizard, for Done.</summary>
    public IReadOnlyList<string> AddedNames => _addedNames;

    /// <summary>The steps to show, in order. The current one stays, even when a finished download or a changed row removes it.</summary>
    public IReadOnlyList<SetupStep> Steps
    {
        get
        {
            var needed = Choices.Steps(Context);
            return [.. Enum.GetValues<SetupStep>().Where(step => needed.Contains(step) || step == Current)];
        }
    }

    /// <summary>Whether Continue and "Skip this step" are on.</summary>
    public bool CanContinue => (IsLoaded || !IsAIStep(Current)) && !_savingKeys;

    /// <summary>The step's title, in the step list, over its card and in Done.</summary>
    public static string Title(SetupStep step) => step switch
    {
        SetupStep.Welcome => Loc.T("Welcome"),
        SetupStep.Consent => Loc.T("Before you record"),
        SetupStep.Microphone => Loc.T("Microphone"),
        SetupStep.SystemAudio => Loc.T("System audio"),
        SetupStep.AIChoices => Loc.T("AI choices"),
        SetupStep.CloudProviders => Loc.T("Cloud providers"),
        SetupStep.BuiltInModels => Loc.T("Built-in models"),
        SetupStep.Language => Loc.T("Transcription and language"),
        SetupStep.Recording => Loc.T("Recording"),
        SetupStep.Calendar => Loc.T("Calendar"),
        SetupStep.SummariesChat => Loc.T("Summaries and chat"),
        SetupStep.TagsFolders => Loc.T("Tags and folders"),
        SetupStep.Done => Loc.T("Done"),
        _ => throw new ArgumentOutOfRangeException(nameof(step), step, null),
    };

    /// <summary>An AI row's title, in AI choices, Cloud providers, Built-in models and Done.</summary>
    public static string Title(SetupFeature feature) => feature switch
    {
        SetupFeature.Transcription => Loc.T("Transcription"),
        SetupFeature.Diarization => Loc.T("Tell speakers apart"),
        SetupFeature.LiveTranscript => Loc.T("Live transcript"),
        SetupFeature.SummaryChat => Loc.T("Summaries and chat"),
        SetupFeature.LibraryChat => Loc.T("Library chat"),
        _ => throw new ArgumentOutOfRangeException(nameof(feature), feature, null),
    };

    public static string Title(SetupMode mode) => mode switch
    {
        SetupMode.Local => Loc.T("On this computer"),
        SetupMode.Cloud => Loc.T("Cloud"),
        SetupMode.Off => Loc.T("Off"),
        SetupMode.Keep => Loc.T("Keep current (custom)"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>
    /// The content of a step the window has no panel for (AI choices … Done), built when the step shows and when
    /// <see cref="IsLoaded"/> turns true; null shows an empty card. The window shows Welcome, Before you record,
    /// Microphone and System audio itself, and a loading ring while <see cref="CanContinue"/> is false.
    /// <paramref name="resources"/> holds the window's note, icon, badge and card styles (OnboardingWindow.xaml).
    /// </summary>
    internal UIElement? CreateStepContent(SetupStep step, ResourceDictionary resources) => step switch
    {
        SetupStep.AIChoices => new AIChoicesStep(this, resources).Element,
        SetupStep.CloudProviders => new CloudProvidersStep(this, resources).Element,
        SetupStep.BuiltInModels => new BuiltInModelsStep(this, resources).Element,
        SetupStep.Language => new LanguageStep(this, resources).Element,
        SetupStep.Recording => new RecordingStep(this, resources).Element,
        SetupStep.Calendar => new CalendarStep(this, resources).Element,
        SetupStep.SummariesChat => new SummariesChatStep(this, resources).Element,
        SetupStep.TagsFolders => new TagsFoldersStep(this, resources).Element,
        SetupStep.Done => new DoneStep(this, resources).Element,
        _ => null,
    };

    /// <summary>
    /// Reads the installed models, the saved keys and (Windows) Windows AI's state off the UI thread, then prefills the AI
    /// steps (macOS <c>load()</c>). A failed read still lets the steps show, with what is known.
    /// </summary>
    public async Task LoadAsync()
    {
        var providers = _app.ProvidersModel;
        try
        {
            await _app.RefreshModelsAsync();
            await providers.RefreshKeysAsync();
#if !HAS_UNO
            // Phi Silica must be known before the answers the wizard opened with are taken.
            if (providers.WindowsAI is null) await providers.RefreshWindowsAIAsync();
#endif
        }
        catch (Exception e)
        {
            AppLog.Warning("setup", $"could not read the models and keys: {AppLog.Describe(e)}");
        }
        if (IsCompleted || _app.IsClosing) return;
        try
        {
            Rebase();
            OpenedChoices = Baseline with { };
            IsLoaded = true;
            Changed();
        }
        catch (Exception e)
        {
            AppLog.Warning("setup", $"could not prefill the AI steps: {AppLog.Describe(e)}");
            // The AI steps show what is known instead of loading forever.
            if (IsLoaded) return;
            IsLoaded = true;
            Changed();
        }
    }

    /// <summary>Call after a change of the keys, the installed models or the settings.</summary>
    public void Refresh()
    {
        if (IsCompleted) return;
        FollowSettings();
        if (IsLoaded) Rebase();
        Changed();
    }

    /// <summary>Lets go of the app's events; the window calls it when it closes, the app quitting included.</summary>
    public void Detach()
    {
        _app.PropertyChanged -= OnAppChanged;
        _app.ProvidersModel.Changed -= Refresh;
        // The pasted keys not saved are not kept in memory once the window is gone.
        TypedKeys.Clear();
    }

    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.Settings)) Refresh();
    }

    // Navigation

    /// <summary>Continue ("Set up", "Finish"): writes the step's draft (an AI step's once the last AI step is left).</summary>
    public void ContinueStep()
    {
        if (!CanContinue || IsCompleted) return;
        if (Current == SetupStep.Done)
        {
            Finish();
            return;
        }
        // A key pasted without Save counts: it is saved first, off the UI thread (macOS saveTypedKeys).
        if (Current == SetupStep.CloudProviders
            && CloudProviderIDs.Any(id => TypedKeys.TryGetValue(id, out var key) && !string.IsNullOrWhiteSpace(key)))
        {
            _ = SaveKeysThenContinueAsync();
            return;
        }
        ContinueNow();
    }

    private void ContinueNow()
    {
        Apply(Current);
        _answered.Add(Current);
        GoForward();
        Changed();
    }

    /// <summary>Continue on Cloud providers with typed keys: the buttons wait for the saves, then the step is left.</summary>
    private async Task SaveKeysThenContinueAsync()
    {
        _savingKeys = true;
        Changed();
        try
        {
            await SaveTypedKeysAsync();
        }
        catch (Exception e)
        {
            AppLog.Warning("setup", $"could not save the typed keys: {AppLog.Describe(e)}");
        }
        finally
        {
            _savingKeys = false;
        }
        if (IsCompleted || _app.IsClosing) return;
        if (Current == SetupStep.CloudProviders) ContinueNow();
        else Changed();
    }

    /// <summary>"Skip this step": puts the step's draft back to the current settings and writes nothing of it.</summary>
    public void SkipStep()
    {
        if (!CanContinue || IsCompleted) return;
        Reset(Current);
        GoForward();
        Changed();
    }

    /// <summary>Neither writes nor resets anything, as a click in the step list.</summary>
    public void Back()
    {
        // The window keeps the step's content only while the step stays.
        if (_savingKeys) return;
        var previous = Steps.Where(step => step < Current).ToList();
        if (previous.Count == 0) return;
        Current = previous[^1];
        Changed();
    }

    /// <summary>A click in the step list: opens a visited step, and only navigates (the drafts are kept).</summary>
    public void GoTo(SetupStep step)
    {
        if (_savingKeys || !_visited.Contains(step) || step == Current) return;
        Current = step;
        Changed();
    }

    /// <summary>"Skip setup": keeps the steps answered so far.</summary>
    public void SkipSetup()
    {
        Complete();
        _close();
    }

    public void Finish()
    {
        Complete();
        _close();
    }

    /// <summary>
    /// The end of every way out but quitting: Skip setup, Finish, and the window's close button or Alt+F4 (called by
    /// the window when it closes, unless the app is shutting down). Once only.
    /// </summary>
    public void Complete()
    {
        if (IsCompleted) return;
        WritePendingAIChoices();
        IsCompleted = true;
        _app.CompleteOnboarding();
        // The pasted keys not saved are not kept in memory once the wizard ends.
        TypedKeys.Clear();
    }

    /// <summary>By Continue or "Skip this step": the AI answer is written when no other AI step follows.</summary>
    private void GoForward()
    {
        var later = Steps.Where(step => step > Current).ToList();
        if (later.Count == 0) return;
        var next = later[0];
        if (IsAIStep(Current) && !IsAIStep(next)) WritePendingAIChoices();
        // The preference steps start from the settings of the moment they are first shown.
        if (_visited.Add(next) && !IsAIStep(next)) Reset(next);
        Current = next;
    }

    private static bool IsAIStep(SetupStep step) =>
        step is SetupStep.AIChoices or SetupStep.CloudProviders or SetupStep.BuiltInModels;

    // Drafts

    /// <summary>Continue on <paramref name="step"/>: writes what its draft changed, then takes the result as the values it starts from.</summary>
    private void Apply(SetupStep step)
    {
        switch (step)
        {
            case SetupStep.AIChoices or SetupStep.CloudProviders or SetupStep.BuiltInModels:
                // Continue on Cloud providers saved the typed keys first (ContinueStep); the Live choice the
                // transcription could not run is let go.
                _blockedLive = null;
                Rebase();
                // An untouched provider or model step answers nothing by itself.
                PendingAIChoices = PendingAIChoices || step == SetupStep.AIChoices || Choices != Baseline
                    || _unmetFeatures.Count > 0;
                Baseline = Choices with { };
                break;
            case SetupStep.Language or SetupStep.Recording or SetupStep.Calendar or SetupStep.SummariesChat
                or SetupStep.TagsFolders:
                ApplyPreferences(step);
                break;
        }
    }

    /// <summary>"Skip this step", and the first show of a preference step: the draft is filled from the current settings.</summary>
    private void Reset(SetupStep step)
    {
        if (IsAIStep(step))
        {
            TypedKeys.Clear();
            _blockedLive = null;
        }
        switch (step)
        {
            case SetupStep.AIChoices:
                if (PendingAIChoices && !_aiChoicesWritten) _answered.Remove(SetupStep.AIChoices);
                PendingAIChoices = false;
                _unmetFeatures.Clear();
                Rebase();
                Choices = Baseline with { };
                break;
            case SetupStep.CloudProviders or SetupStep.BuiltInModels:
                Rebase();
                Choices = Baseline with { };
                break;
            case SetupStep.Language or SetupStep.Recording or SetupStep.Calendar or SetupStep.SummariesChat
                or SetupStep.TagsFolders:
                ResetPreferences(step);
                break;
        }
    }

    // Preferences (steps 8-12)

    /// <summary>
    /// A setting a preference step edits, with the English key of its Settings label (Done lists what was changed):
    /// whether two settings differ in it, and a copy of the first with the second's value (macOS <c>PreferenceField</c>).
    /// </summary>
    private sealed class PreferenceField(string label, Func<AppSettings, AppSettings, bool> differs, Func<AppSettings, AppSettings, AppSettings> copy)
    {
        public string Label { get; } = label;

        public bool Differs(AppSettings a, AppSettings b) => differs(a, b);

        /// <summary><paramref name="to"/> with <paramref name="from"/>'s value, as a new copy.</summary>
        public AppSettings Copy(AppSettings to, AppSettings from) => copy(to, from);
    }

    private static PreferenceField Field<T>(string label, Func<AppSettings, T> get, Func<AppSettings, T, AppSettings> set) =>
        new(label, (a, b) => !EqualityComparer<T>.Default.Equals(get(a), get(b)), (to, from) => set(to, get(from)));

    /// <summary>
    /// The settings of each preference step. The Organize model is written apart (<see cref="ApplyPreferences"/>), but
    /// counts for Done. The calendar is a whole configuration, of which the step writes the mode only.
    /// </summary>
    private static readonly Dictionary<SetupStep, PreferenceField[]> PreferenceFieldsByStep = new()
    {
        [SetupStep.Language] =
        [
            Field("Default language", s => s.DefaultLanguage, (s, v) => s with { DefaultLanguage = v }),
            Field("AI answer language", s => s.SummaryLanguage, (s, v) => s with { SummaryLanguage = v }),
            Field("Transcribe automatically", s => s.AutoTranscribe, (s, v) => s with { AutoTranscribe = v }),
        ],
        [SetupStep.Recording] =
        [
            Field("Microphone", s => s.MicDeviceUID, (s, v) => s with { MicDeviceUID = v }),
            Field("Detect meetings", s => s.MeetingDetection, (s, v) => s with { MeetingDetection = v }),
            Field("Show floating indicator while recording", s => s.ShowPill, (s, v) => s with { ShowPill = v }),
            Field("When the microphone disconnects", s => s.RouteChangeBehavior, (s, v) => s with { RouteChangeBehavior = v }),
        ],
        [SetupStep.Calendar] =
        [
            Field("When a meeting starts", s => s.Calendar.Mode, (s, v) => s with { Calendar = s.Calendar with { Mode = v } }),
        ],
        [SetupStep.SummariesChat] =
        [
            Field("Summary length", s => s.SummaryLength, (s, v) => s with { SummaryLength = v }),
            Field("Default template", s => s.DefaultSummaryTemplateID, (s, v) => s with { DefaultSummaryTemplateID = v }),
            Field("Answer length", s => s.ChatLength, (s, v) => s with { ChatLength = v }),
        ],
        [SetupStep.TagsFolders] =
        [
            Field("Name meetings after transcription", s => s.OrganizeNamesMeetings, (s, v) => s with { OrganizeNamesMeetings = v }),
            Field("Add the date to the title", s => s.OrganizeTitleDate, (s, v) => s with { OrganizeTitleDate = v }),
            Field("Tag meetings after transcription", s => s.OrganizeTagsMeetings, (s, v) => s with { OrganizeTagsMeetings = v }),
            Field("Put meetings in a folder after transcription", s => s.OrganizeFilesMeetings, (s, v) => s with { OrganizeFilesMeetings = v }),
            Field("Organize model", s => s.OrganizeAIProviderID, (s, v) => s with { OrganizeAIProviderID = v }),
            Field("Organize model", s => s.OrganizeAIModel, (s, v) => s with { OrganizeAIModel = v }),
        ],
    };

    private static PreferenceField[] PreferenceFields(SetupStep step) => PreferenceFieldsByStep.GetValueOrDefault(step, []);

    /// <summary>An edit of a preference step's draft (a new copy of it); nothing is written before Continue.</summary>
    public void EditDraft(Func<AppSettings, AppSettings> edit)
    {
        Draft = edit(Draft);
        Changed();
    }

    /// <summary>The Organize model picked in "Tags and folders"; written on Continue, once a switch is on.</summary>
    public void PickOrganizeModel(OrganizeChoice choice)
    {
        if (choice == OrganizeDraft) return;
        OrganizeDraft = choice;
        Changed();
    }

    /// <summary>A tag or folder made in "Tags and folders" (right away, as in Settings), for Done.</summary>
    public void AddCreated(string name)
    {
        _addedNames.Add(name);
        Changed();
    }

    /// <summary>The English labels of the settings <paramref name="step"/>'s Continue changed.</summary>
    public IReadOnlyList<string> Written(SetupStep step) => _written.TryGetValue(step, out var labels) ? labels : [];

    /// <summary>
    /// "Transcribe automatically" turned off here also stops the live transcript the settings, or the AI answer not
    /// written yet, turn on (macOS <c>stopsLiveTranscript</c>).
    /// </summary>
    public bool StopsLiveTranscript =>
        _draftStart.AutoTranscribe && !Draft.AutoTranscribe && Baseline.LiveTranscript.Mode is SetupMode.Local or SetupMode.Cloud;

    /// <summary>The picked Organize provider, when it can run.</summary>
    public AIProviderInfo? OrganizeProvider =>
        _app.ProvidersModel.AIProviders.FirstOrDefault(p => p.Id == OrganizeDraft.ProviderID && p.UnavailableReason is null);

    /// <summary>A switch that organizes was turned on with no model that can run it: Continue writes none of the switches.</summary>
    public bool OrganizeBlocked =>
        OrganizeProvider is null
        && (Draft.OrganizeNamesMeetings && !_draftStart.OrganizeNamesMeetings
            || Draft.OrganizeTagsMeetings && !_draftStart.OrganizeTagsMeetings
            || Draft.OrganizeFilesMeetings && !_draftStart.OrganizeFilesMeetings);

    /// <summary>
    /// Writes the fields the step's draft changed, then re-baselines the step (macOS <c>applyPreferences</c>): the
    /// organize switches only with a model that can run them, and the Organize model, before them, only with a switch on.
    /// Each write refreshes the wizard at once (<see cref="Refresh"/>), so the order is macOS's.
    /// </summary>
    private void ApplyPreferences(SetupStep step)
    {
        var before = _app.Settings;
        var organizes = Draft.OrganizeNamesMeetings || Draft.OrganizeTagsMeetings || Draft.OrganizeFilesMeetings;
        if (step == SetupStep.TagsFolders && OrganizeDraft != _organizeStart && organizes)
        {
            var providers = _app.ProvidersModel;
            if (providers.AIProviders.FirstOrDefault(p => p.Id == OrganizeDraft.ProviderID) is { } provider)
            {
                providers.SetAIModel(OrganizeDraft.Model, provider, AIPurpose.Organize);
            }
            else
            {
                _app.SettingsModel.Update(s => s with { OrganizeAIProviderID = null, OrganizeAIModel = null });
            }
        }
        var fields = PreferenceFields(step);
        List<PreferenceField> changed = step == SetupStep.TagsFolders && OrganizeBlocked
            ? []
            : [.. fields.Where(f => f.Differs(Draft, _draftStart))];
        var draft = Draft;
        if (changed.Count > 0) _app.SettingsModel.Update(s => changed.Aggregate(s, (next, f) => f.Copy(next, draft)));
        if (!_written.TryGetValue(step, out var written)) _written[step] = written = [];
        foreach (var field in fields.Where(f => f.Differs(before, _app.Settings) && !written.Contains(f.Label)))
        {
            written.Add(field.Label);
        }
        ResetPreferences(step);
    }

    /// <summary>Fills the step's draft from the current settings (macOS <c>resetPreferences</c>).</summary>
    private void ResetPreferences(SetupStep step)
    {
        var settings = _app.Settings;
        foreach (var field in PreferenceFields(step))
        {
            Draft = field.Copy(Draft, settings);
            _draftStart = field.Copy(_draftStart, settings);
        }
        if (step != SetupStep.TagsFolders) return;
        OrganizeDraft = SavedOrganizeModel;
        _organizeStart = OrganizeDraft;
    }

    /// <summary>A setting changed elsewhere (the Settings page) shows in the draft fields the user did not touch.</summary>
    private void FollowSettings()
    {
        var settings = _app.Settings;
        foreach (var field in PreferenceFieldsByStep.Values.SelectMany(fields => fields))
        {
            if (field.Differs(Draft, _draftStart) || !field.Differs(Draft, settings)) continue;
            Draft = field.Copy(Draft, settings);
            _draftStart = field.Copy(_draftStart, settings);
        }
        var saved = SavedOrganizeModel;
        if (OrganizeDraft == _organizeStart && OrganizeDraft != saved)
        {
            OrganizeDraft = saved;
            _organizeStart = saved;
        }
    }

    /// <summary>What the Organize model picker of Settings shows: the saved provider when it can run, with its model.</summary>
    private OrganizeChoice SavedOrganizeModel
    {
        get
        {
            var providers = _app.ProvidersModel;
            return providers.OrganizeProvider is { } provider
                ? new OrganizeChoice(provider.Id, providers.AIModelFor(provider, AIPurpose.Organize))
                : OrganizeChoice.None;
        }
    }

    // AI choices

    /// <summary>
    /// What the app can run now (macOS <c>SetupContext(app)</c>), from what the app last read off the UI thread: the
    /// installed models, the saved keys and Windows AI's state (<see cref="LoadAsync"/> reads them first).
    /// </summary>
    private SetupContext BuildContext()
    {
        var providers = _app.ProvidersModel;
        List<string> languageModels = [];
        var installed = new HashSet<string>(_app.InstalledModelIds);
#if !HAS_UNO
        // Phi Silica first when it can run (as the AI pickers list it); a model that installs itself at its first job
        // needs no download, but is "Available", not "Built in".
        if (providers.AIProviders.FirstOrDefault(p => p.UnavailableReason is null
                && ModelCatalog.Entry(p.Id)?.Runtime == ModelRuntime.WindowsAI) is { } phiSilica)
        {
            languageModels.Add(phiSilica.Id);
            if (!providers.WindowsAINotReady) installed.Add(phiSilica.Id);
        }
#endif
        // The recommended model, then the others.
        var gguf = ProvidersViewModel.LocalModelEntries;
        languageModels.AddRange(gguf.Where(e => e.IsDefault).Concat(gguf.Where(e => !e.IsDefault)).Select(e => e.Id));
        return new SetupContext
        {
            DefaultASRModelID = ModelCatalog.DefaultASR.Id,
            DefaultDiarizerModelID = ModelCatalog.DefaultDiarizer.Id,
            LocalEmbeddingModelID = ModelCatalog.Embedding.First(e => e.IsDefault).Id,
            LanguageModelIDs = languageModels,
            InstalledModelIDs = installed,
            Providers = [.. providers.ProviderConfigs.Select(ContextProvider)],
            // As ProvidersViewModel.CurrentAIProvider with no saved pick.
            AutomaticProviderID = providers.AIProviders
                .FirstOrDefault(p => p.UnavailableReason is null && !_app.Settings.AutoExcludedProviderIDs.Contains(p.Id))?.Id,
        };
    }

    /// <summary>What <paramref name="config"/> can do and whether it can run now (macOS <c>SetupContext.provider</c>).</summary>
    private SetupProvider ContextProvider(ProviderConfig config)
    {
        var hasBaseURL = config.BaseURL.Trim().Length > 0;
        var capabilities = SetupCapabilities.None;
        if (CloudTranscription.IsComplete(config)) capabilities |= SetupCapabilities.Transcribe;
        // As AppViewModel.CloudDiarizerConfigs.
        if (CloudTranscription.DiarizationPresets.Contains(config.Preset ?? "") && CloudTranscription.Supports(config)
            && CloudTranscription.Destination(config) is not null) capabilities |= SetupCapabilities.Diarize;
        if (AppViewModel.RealtimeAvailable(config)) capabilities |= SetupCapabilities.StreamLive;
        // As ProvidersViewModel.AIProviders.
        if (config.Kind == ProviderKind.Cli || config.Kind != ProviderKind.SpeechToText && hasBaseURL)
            capabilities |= SetupCapabilities.Chat;
        // The providers RAGSettingsPage lists.
        var embeds = config.Kind switch
        {
            ProviderKind.Local => true,
            ProviderKind.OpenAICompatible => config.Preset is not { } preset || RAGSettingsPage.EmbeddingPresets.Contains(preset),
            _ => false,
        };
        if (embeds && hasBaseURL) capabilities |= SetupCapabilities.Embed;
        return new SetupProvider
        {
            Id = config.Id,
            IsLocalHost = config.Kind == ProviderKind.Local || ProviderInput.IsLoopback(config.BaseURL),
            IsUsable = _app.IsProviderUsable(config)
                && (config.AuthStyle == AuthStyle.None || _app.ProvidersModel.HasApiKey(config.Id)),
            Capabilities = capabilities,
            DefaultModel = config.DefaultModel,
            SuggestedEmbeddingModel = RAGSettingsPage.SuggestedModels.GetValueOrDefault(config.Preset ?? "", ""),
        };
    }

    /// <summary>Builds <see cref="Context"/> again. Without a pending answer, the rows the user did not change follow the settings.</summary>
    private void Rebase()
    {
        Context = BuildContext();
        if (PendingAIChoices) return;
        var saved = new SetupChoices(_app.Settings, Context);
        foreach (var feature in _unmetFeatures) saved[feature] = Baseline[feature];
        foreach (var feature in Features.Where(feature => Choices[feature] == Baseline[feature]))
        {
            Choices[feature] = saved[feature];
        }
        Baseline = saved;
    }

    /// <summary>Writes the answer, not what was changed after the last Continue.</summary>
    private void WritePendingAIChoices()
    {
        if (!PendingAIChoices) return;
        var answer = Baseline with { };
        var before = BuildContext();
        _app.SettingsModel.Update(settings => answer.Applying(settings, AllFeatures, before));
        Context = BuildContext();
        var saved = new SetupChoices(_app.Settings, Context);
        _unmetFeatures.Clear();
        _unmetFeatures.UnionWith(Features.Where(feature => !Runs(answer[feature], saved[feature], feature)));
        PendingAIChoices = false;
        _aiChoicesWritten = true;
        Rebase();
    }

    /// <summary>Whether the settings <paramref name="saved"/> run the row as answered.</summary>
    public bool Runs(SetupChoice answer, SetupChoice saved, SetupFeature feature)
    {
        if (answer.Mode == SetupMode.Keep) return true;
        if (answer.Mode != saved.Mode) return false;
        if (answer.Mode == SetupMode.Cloud && saved.ProviderID is { } id)
        {
            return string.Equals(answer.ProviderID ?? id, id, StringComparison.OrdinalIgnoreCase) && Context.IsUsable(id);
        }
        // No provider picked itself, and there is no model to download either.
        return feature != SetupFeature.SummaryChat || saved.ProviderID is not null || Context.LanguageModelIDs.Count > 0;
    }

    // Editing the AI choices (macOS SetupAISteps.swift: every click, the shortcuts included, goes through Pick or
    // PickProvider)

    /// <summary>
    /// What <paramref name="feature"/>'s row offers: Live's Cloud only while the transcription provider can stream, and
    /// "Keep current" only for a row that started with it.
    /// </summary>
    public IReadOnlyList<SetupMode> Modes(SetupFeature feature)
    {
        List<SetupMode> modes = feature switch
        {
            SetupFeature.Transcription or SetupFeature.SummaryChat => [SetupMode.Local, SetupMode.Cloud],
            SetupFeature.LiveTranscript => CanStreamLive
                ? [SetupMode.Local, SetupMode.Cloud, SetupMode.Off]
                : [SetupMode.Local, SetupMode.Off],
            _ => [SetupMode.Local, SetupMode.Cloud, SetupMode.Off],
        };
        if (StartedChoice(feature, c => c.Mode == SetupMode.Keep) is { } kept
            && (feature != SetupFeature.LiveTranscript || CanRunLive(kept)))
        {
            modes.Add(SetupMode.Keep);
        }
        return modes;
    }

    /// <summary>Moves a row to <paramref name="mode"/>. The mode it started with brings its whole choice back, so the row counts as unchanged.</summary>
    public void Pick(SetupMode mode, SetupFeature feature)
    {
        PickMode(mode, feature);
        Changed();
    }

    /// <summary>The shortcut "Everything on this computer", features that are off included.</summary>
    public void PickEverythingLocal()
    {
        foreach (var feature in Features) PickMode(SetupMode.Local, feature);
        Changed();
    }

    /// <summary>
    /// The shortcut "Cloud where it helps": the two features where a bigger model gives a better result. The others stay
    /// as they are: they run well here, and a cloud one costs on top of the transcription.
    /// </summary>
    public void PickCloudWhereItHelps()
    {
        PickMode(SetupMode.Cloud, SetupFeature.Transcription);
        PickMode(SetupMode.Cloud, SetupFeature.SummaryChat);
        Changed();
    }

    private void PickMode(SetupMode mode, SetupFeature feature)
    {
        // Also for a Live that already shows as Local: picked now, it stays there.
        if (feature == SetupFeature.LiveTranscript) _blockedLive = null;
        if (Choices[feature].Mode == mode) return;
        // An id stays only where it names something: the stored one of a Local row, never a Cloud row's model.
        Choices[feature] = StartedChoice(feature, c => c.Mode == mode) ?? new SetupChoice(
            mode, mode == SetupMode.Cloud ? SuggestedProvider(feature) : null, mode == SetupMode.Local ? StoredLocalID(feature) : null);
        if (feature == SetupFeature.Transcription) SettleLive();
    }

    /// <summary>The choices <paramref name="feature"/> can go back to as they were: the one of the last Continue, then the settings'.</summary>
    private SetupChoice[] Started(SetupFeature feature) => [Baseline[feature], new SetupChoices(_app.Settings, Context)[feature]];

    /// <summary>The first of <see cref="Started"/> that <paramref name="match"/>es; null when none does.</summary>
    private SetupChoice? StartedChoice(SetupFeature feature, Func<SetupChoice, bool> match)
    {
        foreach (var choice in Started(feature))
        {
            if (match(choice)) return choice;
        }
        return null;
    }

    /// <summary>The local engine or embedder saved for a row that is off; null = the default one.</summary>
    private string? StoredLocalID(SetupFeature feature) =>
        Started(feature).Select(c => c.ModelID).FirstOrDefault(id => id is not null && feature switch
        {
            SetupFeature.Transcription or SetupFeature.Diarization => CloudTranscription.ProviderId(id) is null,
            SetupFeature.LibraryChat => ModelCatalog.EmbeddingEntry(id) is not null
                || Context.Providers.Any(p => p.IsLocalHost && SameId(ModelCatalog.ApiEmbedderPrefix + p.Id, id)),
            _ => false,
        });

    // Live transcript

    private bool CanStreamLive =>
        Choices.Transcription.Mode == SetupMode.Cloud
        && ProviderInfo(Choices.Transcription.ProviderID)?.Capabilities.HasFlag(SetupCapabilities.StreamLive) == true;

    /// <summary>
    /// Whether the picked transcription runs <paramref name="live"/> as its row says. A kept realtime source, idle because
    /// its provider cannot stream, would start with one that can, and bill.
    /// </summary>
    private bool CanRunLive(SetupChoice live) => live.Mode switch
    {
        SetupMode.Cloud => CanStreamLive,
        SetupMode.Keep => !(CanStreamLive && _app.Settings.TranscribeWhileRecording),
        _ => true,
    };

    /// <summary>After a change of the transcription: Live goes to Local when it cannot run as picked, and back once it can.</summary>
    private void SettleLive()
    {
        var live = _blockedLive ?? Choices.LiveTranscript;
        _blockedLive = CanRunLive(live) ? null : live;
        Choices.LiveTranscript = _blockedLive is null ? live : new SetupChoice(SetupMode.Local);
    }

    // Cloud providers

    /// <summary>
    /// The providers <paramref name="feature"/>'s Cloud mode offers, set up or not. A CLI or a local host only once it is
    /// turned on in Settings; a local host is no cloud for text.
    /// </summary>
    public IReadOnlyList<ProviderConfig> ProvidersFor(SetupFeature feature)
    {
        var capability = feature switch
        {
            SetupFeature.Transcription => SetupCapabilities.Transcribe,
            SetupFeature.Diarization => SetupCapabilities.Diarize,
            SetupFeature.LiveTranscript => SetupCapabilities.StreamLive,
            SetupFeature.SummaryChat => SetupCapabilities.Chat,
            _ => SetupCapabilities.Embed,
        };
        var isText = feature is SetupFeature.SummaryChat or SetupFeature.LibraryChat;
        var capable = Context.Providers.Where(p => p.Capabilities.HasFlag(capability) && !(isText && p.IsLocalHost)).ToList();
        return
        [
            .. _app.ProvidersModel.ProviderConfigs.Where(config =>
                capable.Any(p => SameId(p.Id, config.Id) && (p.IsUsable || CloudTranscription.NeedsKey(config)))),
        ];
    }

    /// <summary>Picks <paramref name="id"/> for a Cloud row. Another provider never keeps the model's name.</summary>
    public void PickProvider(string id, SetupFeature feature)
    {
        if (SameId(Choices[feature].ProviderID, id)) return;
        Choices[feature] = StartedChoice(feature, c => c.Mode == SetupMode.Cloud && SameId(c.ProviderID, id))
            ?? new SetupChoice(SetupMode.Cloud, id);
        if (feature == SetupFeature.Transcription) SettleLive();
        Changed();
    }

    /// <summary>
    /// The provider a row moved to Cloud starts with: the one saved for it while it was off, one another Cloud row uses,
    /// one that can run now, else the first. Null for Live, which follows the transcription.
    /// </summary>
    private string? SuggestedProvider(SetupFeature feature)
    {
        if (feature == SetupFeature.LiveTranscript) return null;
        var capable = ProvidersFor(feature).Select(c => c.Id).ToList();
        var started = Started(feature);
        var saved = capable.Where(id => started.Any(c =>
            c.ModelID == CloudTranscription.EngineId(id) || c.ModelID == ModelCatalog.ApiEmbedderPrefix + id));
        var used = Features.Where(f => f != feature).Select(CloudProvider).OfType<string>();
        return saved.FirstOrDefault() ?? used.FirstOrDefault(id => capable.Any(c => SameId(c, id)))
            ?? capable.FirstOrDefault(Context.IsUsable) ?? capable.FirstOrDefault();
    }

    /// <summary>The provider <paramref name="feature"/>'s Cloud row runs on; null for another mode.</summary>
    public string? CloudProvider(SetupFeature feature) =>
        Choices[feature].Mode != SetupMode.Cloud
            ? null
            : Choices[feature == SetupFeature.LiveTranscript ? SetupFeature.Transcription : feature].ProviderID;

    /// <summary>The distinct providers of the Cloud rows, in row order.</summary>
    public IReadOnlyList<string> CloudProviderIDs =>
        [.. Features.Select(CloudProvider).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    public ProviderConfig? Config(string? id) => id is null ? null : _app.ProvidersModel.Config(id);

    /// <summary>A provider's name, or an in-app model's.</summary>
    public string Name(string id)
    {
        if (Config(id) is not { } config) return ModelCatalog.Entry(id)?.DisplayName ?? id;
        return config.DisplayName.Length == 0 ? Loc.T("Untitled") : config.DisplayName;
    }

    /// <summary>Whether <paramref name="feature"/>'s Cloud provider has no model of its own to fall back on, so its name is asked.</summary>
    public bool NeedsModelName(SetupFeature feature)
    {
        if (Config(CloudProvider(feature)) is not { } config) return false;
        return feature switch
        {
            SetupFeature.SummaryChat => config.Kind != ProviderKind.Cli && config.DefaultModel.Trim().Length == 0,
            SetupFeature.LibraryChat => config.EmbeddingModel.Trim().Length == 0
                && !RAGSettingsPage.SuggestedModels.ContainsKey(config.Preset ?? ""),
            _ => false,
        };
    }

    /// <summary>The model name typed for <paramref name="feature"/>'s Cloud provider; empty = none.</summary>
    public void SetModelName(SetupFeature feature, string text)
    {
        Choices[feature] = Choices[feature] with { ModelID = text.Length == 0 ? null : text };
        Changed();
    }

    /// <summary>
    /// Saves the key typed for <paramref name="id"/> (nothing when blank) after any save still running, and forgets it
    /// once saved; one the credential store refuses stays typed. Returns the error to show, or null.
    /// </summary>
    internal async Task<string?> SaveTypedKeyAsync(string id)
    {
        var previous = _keySave;
        var done = new TaskCompletionSource();
        _keySave = done.Task;
        try
        {
            await previous;
            if (!TypedKeys.TryGetValue(id, out var text) || string.IsNullOrWhiteSpace(text)) return null;
            var error = await _app.ProvidersModel.SaveApiKeyAsync(id, text);
            if (error is null && TypedKeys.TryGetValue(id, out var now) && now == text) TypedKeys.Remove(id);
            return error;
        }
        finally
        {
            done.SetResult();
        }
    }

    /// <summary>The keys still typed for the providers in use (macOS <c>saveTypedKeys</c>), one after the other.</summary>
    private async Task SaveTypedKeysAsync()
    {
        foreach (var id in CloudProviderIDs) await SaveTypedKeyAsync(id);
    }

    // Built-in models

    /// <summary>
    /// The features "Built-in models" lists the models of, in its order. Live has none of its own: it uses a speech model.
    /// </summary>
    public static readonly IReadOnlyList<SetupFeature> BuiltInModelFeatures =
        [SetupFeature.SummaryChat, SetupFeature.Transcription, SetupFeature.Diarization, SetupFeature.LibraryChat];

    /// <summary>
    /// What a Local "Summaries and chat" can run on: the in-app models, then the local hosts that are set up. The one it
    /// runs on is always in it.
    /// </summary>
    public IReadOnlyList<string> LanguageModelChoices
    {
        get
        {
            List<string> ids = [.. Context.LanguageModelIDs, .. LocalHostIDs];
            if (LanguageModelID is { } id && !ids.Contains(id)) ids.Insert(0, id);
            return ids;
        }
    }

    /// <summary>The one it runs on, as <see cref="SetupChoices"/> picks it: the picked one, else one ready to run, else the recommended one.</summary>
    public string? LanguageModelID
    {
        get
        {
            var local = Context.LanguageModelIDs;
            var hosts = LocalHostIDs;
            if (Choices.SummaryChat.ProviderID is { } id && (local.Contains(id) || hosts.Contains(id))) return id;
            return local.FirstOrDefault(Context.InstalledModelIDs.Contains) ?? hosts.FirstOrDefault() ?? local.FirstOrDefault();
        }
    }

    public void PickLanguageModel(string id)
    {
        Choices.SummaryChat = StartedChoice(SetupFeature.SummaryChat, c => c.Mode == SetupMode.Local && SameId(c.ProviderID, id))
            ?? new SetupChoice(SetupMode.Local, id);
        Changed();
    }

    /// <summary>"More in Settings" of a Built-in models row: Settings › AI Providers › Local AI on the models of <paramref name="feature"/>.</summary>
    public void OpenLocalModels(SetupFeature feature)
    {
        var (group, title) = feature switch
        {
            SetupFeature.Transcription or SetupFeature.LiveTranscript => (ProvidersSettingsPage.TranscriptionGroup, "Transcription models"),
            SetupFeature.Diarization => (ProvidersSettingsPage.DiarizationGroup, "Diarization models"),
            SetupFeature.SummaryChat when Context.LanguageModelIDs.Count == 0 => (ProvidersSettingsPage.LocalHostsGroup, "Local hosts"),
            SetupFeature.SummaryChat => (ProvidersSettingsPage.LanguageModelsGroup, "Language models"),
            _ => (ProvidersSettingsPage.EmbeddingGroup, "Embedding models"),
        };
        _app.SettingsLocalAIGroup = group;
        _app.ShowSettings(SettingsSearch.Providers, ProvidersSettingsPage.LocalAITab, title);
    }

    private List<string> LocalHostIDs =>
        [.. Context.Providers.Where(p => p.IsLocalHost && p.IsUsable && p.Capabilities.HasFlag(SetupCapabilities.Chat)).Select(p => p.Id)];

    /// <summary>
    /// The models "Built-in models" lists for <paramref name="feature"/>, as Settings lists them on this computer (the
    /// speech and speaker models of registered runtimes, by tier; every catalog embedder). The one the Local row runs, and
    /// the one it started with, are always in it.
    /// </summary>
    public IReadOnlyList<string> BuiltInModelIDs(SetupFeature feature)
    {
        List<string> ids;
        switch (feature)
        {
            case SetupFeature.SummaryChat:
                return LanguageModelChoices;
            case SetupFeature.Transcription or SetupFeature.Diarization:
                var kind = feature == SetupFeature.Transcription ? ModelKind.Asr : ModelKind.Diarization;
                ids = [.. _app.ModelsModel.Sections(kind).SelectMany(section => section.Entries).Select(e => e.Id)];
                break;
            case SetupFeature.LibraryChat:
                ids = [.. ModelCatalog.Embedding.Select(e => e.Id)];
                break;
            default:
                return [];
        }
        var kept = new[] { Choices[feature] }.Concat(Started(feature)).Select(c => LocalModelID(c, feature)).OfType<string>();
        foreach (var id in kept)
        {
            if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Insert(0, id);
        }
        return ids;
    }

    /// <summary>The model <paramref name="feature"/>'s Local row runs; null for another mode.</summary>
    public string? UsedModelID(SetupFeature feature)
    {
        if (feature != SetupFeature.SummaryChat) return LocalModelID(Choices[feature], feature);
        return Choices.SummaryChat.Mode == SetupMode.Local ? LanguageModelID : null;
    }

    /// <summary>
    /// The model a Local <paramref name="choice"/> of transcription, diarization or Library chat runs; null for another
    /// mode. An embedder as the app reads it: a macOS id as its catalog entry here, one with none here as the default.
    /// </summary>
    private string? LocalModelID(SetupChoice choice, SetupFeature feature)
    {
        if (choice.Mode != SetupMode.Local) return null;
        switch (feature)
        {
            case SetupFeature.Transcription:
                return choice.ModelID ?? Context.DefaultASRModelID;
            case SetupFeature.Diarization:
                return choice.ModelID ?? Context.DefaultDiarizerModelID;
            case SetupFeature.LibraryChat:
                var id = choice.ModelID ?? Context.LocalEmbeddingModelID;
                if (ModelCatalog.EmbeddingEntry(id) is { } entry) return entry.Id;
                return id.StartsWith(ModelCatalog.ApiEmbedderPrefix, StringComparison.Ordinal) ? id : Context.LocalEmbeddingModelID;
            default:
                return null;
        }
    }

    /// <summary>
    /// Makes <paramref name="id"/> the model <paramref name="feature"/>'s Local row runs. The one it runs already changes
    /// nothing, so a step only looked at answers nothing; the one it started with brings its whole choice back. Never
    /// starts a download.
    /// </summary>
    public void PickModel(string id, SetupFeature feature)
    {
        if (Choices[feature].Mode != SetupMode.Local || SameId(id, UsedModelID(feature))) return;
        if (feature == SetupFeature.SummaryChat)
        {
            PickLanguageModel(id);
            return;
        }
        Choices[feature] = StartedChoice(feature, c => SameId(LocalModelID(c, feature), id)) ?? new SetupChoice(SetupMode.Local, ModelID: id);
        Changed();
    }

    private SetupProvider? ProviderInfo(string? id) => Context.Providers.FirstOrDefault(p => SameId(p.Id, id));

    private static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void Changed() => OnPropertyChanged(string.Empty);
}

/// <summary>An Organize model as Settings' picker shows it (macOS <c>AIModelPicker.Choice</c>): a provider and its model; <see cref="None"/> = none.</summary>
public readonly record struct OrganizeChoice(string? ProviderID, string Model)
{
    public static readonly OrganizeChoice None = new(null, "");
}
