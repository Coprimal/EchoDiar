using System.ComponentModel;
using CommunityToolkit.WinUI.Controls;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EchoDiar.App.Views;

/// <summary>
/// Settings › AI Settings (macOS AISettingsView.swift), the Chat, Summary, Catch-up, Transcription and Library chat inner
/// tabs; the title bar picks the tab (<see cref="AppViewModel.SubTabOf"/>). Chat and Summary each pick their own default
/// model (macOS <c>AIModelPicker</c>, <see cref="AIPurpose"/>) and share the AI answer language; Chat also has the chat
/// context and the user's own saved prompts, each edited in a dialog shown in the toolbar's dialog queue (macOS
/// <c>SavedPromptEditor</c>) and saved with <see cref="AppViewModel.ApplySettings"/>. Summary also has the default summary
/// template and the user's own templates, edited the same way (macOS <c>SummaryTemplateEditor</c>).
/// Catch-up is where "Catch up" runs while recording. Transcription (macOS <c>transcription</c>) has the default
/// transcription and diarization models' pickers (<see cref="DefaultEnginePicker"/>), the same settings as Settings ›
/// Transcription's. Library chat is the RAG page (<see cref="RAGSettingsPage"/>), whose
/// providers and keys changed elsewhere are picked up each time it is shown (macOS RAGSettingsView <c>shown</c>). Every
/// change goes through <see cref="ProvidersViewModel"/> and is saved after the settings delay.
/// </summary>
public sealed partial class AISettingsPage : UserControl
{
    // macOS ids (SettingsTab.aiSettings.subTabs).
    public const string ChatTab = "chat";
    public const string SummaryTab = "summary";
    public const string CatchUpTab = "catchUp";
    public const string TranscriptionTab = "transcription";
    public const string LibraryTab = "library";

    /// <summary>macOS <c>SettingsTab.aiSettings.subTabs</c>.</summary>
    public static IReadOnlyList<SettingsSubTab> SubTabs { get; } =
    [
        new(ChatTab, "Chat"),
        new(SummaryTab, "Summary"),
        new(CatchUpTab, "Catch-up"),
        new(TranscriptionTab, "Transcription"),
        new(LibraryTab, "Library chat"),
    ];

    /// <summary>The searchable rows (macOS SettingsSearch.swift, AI Settings), each the Tag of its element.</summary>
    public static IReadOnlyList<SettingsEntry> SearchEntries { get; } =
    [
        new("Chat model", ["chat", "questions", "LLM", "default model", "library chat"], ChatTab),
        new("Chat context", ["chat", "history", "context", "messages", "memory"], ChatTab),
        new("Answer length", ["chat", "concise", "full", "short", "detail", "verbose"], ChatTab),
        new("AI answer language", ["language", "output language", "answers", "summaries"], ChatTab),
        new("Summary model", ["summary", "summaries", "LLM", "default model"], SummaryTab),
        new("Summary length", ["summary", "concise", "full", "short", "detail", "verbose"], SummaryTab),
        new("Default template", ["template", "templates", "summary", "sections", "meeting type"], SummaryTab),
        new("Your templates",
            ["template", "templates", "custom template", "add template", "edit template", "instructions", "summary"],
            SummaryTab),
        new("AI answer language", ["language", "output language", "answers", "summaries"], SummaryTab),
        new("Catch-up", ["catch up", "live summary", "recording", "meeting so far"], CatchUpTab),
        new("Catch-up provider", ["catch up", "live summary", "cloud", "CLI", "local server", "live chat"], CatchUpTab),
        new("Catch-up model", ["catch up", "live summary", "LLM"], CatchUpTab),
        new("Catch-up length", ["catch up", "live chat", "concise", "full", "short", "detail", "verbose"], CatchUpTab),
        new("Re-summarize from the start each time", ["catch up", "incremental", "whole recording", "from start"], CatchUpTab),
        new("Default transcription model",
            ["default engine", "Whisper", "Parakeet", "cloud", "speech to text", .. TranscriptionSettingsPage.SpeechToTextNames()],
            TranscriptionTab),
        new("Default diarization model", ["diarization", "speakers", "speaker model", "pyannote", "cloud"], TranscriptionTab),
        .. RAGSettingsPage.SearchEntries,
    ];

    /// <summary>The summary languages offered (macOS <c>AILanguageMenu</c>), plus a hand-edited one.</summary>
    private static readonly (string Code, string Name)[] Languages =
        [("auto", "Auto"), ("en", "English"), ("fr", "French"), ("vi", "Vietnamese")];

    private readonly AppViewModel _model;
    private readonly ProvidersViewModel _providers;
    private readonly ModelsViewModel _models;

    /// <summary>Library chat's page, shown on its tab.</summary>
    private readonly RAGSettingsPage _library;

    private readonly ModelPicker _chatModel;
    private readonly ModelPicker _summaryModel;

    /// <summary>The Transcription tab's default transcription model and diarizer (macOS <c>DefaultEnginePicker</c>).</summary>
    private readonly DefaultEnginePicker _asrPicker;
    private readonly DefaultEnginePicker _diarizationPicker;

    /// <summary>A picked cloud catch-up provider's key status.</summary>
    private readonly ApiKeyStatus _catchUpKeyStatus;

    /// <summary>The controls are being set from the settings: their change events are not the user's.</summary>
    private bool _syncing;

    /// <summary>Library chat showed at the last check: it is refreshed when it becomes shown (macOS <c>onChange(of: shown)</c>).</summary>
    private bool _libraryShown;

    /// <summary>Each language box's codes as listed, rebuilt only when these change.</summary>
    private readonly Dictionary<ComboBox, List<string>> _languageCodes = [];
    private List<int> _chatContextValues = [];

    /// <summary>The catch-up pickers' values as listed ("" = Automatic) and their titles, rebuilt only when these change.</summary>
    private List<string> _catchUpProviderIds = [];
    private List<string> _catchUpProviderTitles = [];
    private List<string> _catchUpModels = [];

    /// <summary>The default template box's ids as listed (null = the separator) and their titles, rebuilt only when these change.</summary>
    private List<string?> _templateIds = [];
    private List<string> _templateTitles = [];

    /// <summary>The user templates' ids and names the rows show, rebuilt only when these change.</summary>
    private List<(string Id, string Name)> _templateRows = [];

    /// <summary>The template editor is up.</summary>
    private bool _editingTemplate;

    /// <summary>The saved prompts' ids and names the rows show, rebuilt only when these change.</summary>
    private List<(string Id, string Name)> _promptRows = [];

    /// <summary>The saved prompt editor is up.</summary>
    private bool _editingPrompt;

    /// <summary>Shows the template and saved prompt editors in the toolbar's dialog queue; false when another dialog is open.</summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog { get; set; }

    public AISettingsPage(AppViewModel model)
    {
        _model = model;
        _providers = model.ProvidersModel;
        _models = model.ModelsModel;
        InitializeComponent();
        _library = new RAGSettingsPage(model);
        LibraryHost.Children.Add(_library);
        var languageNote = Loc.T("Auto = the transcript's language for summaries, the question's for answers.");
        ChatLanguageCard.Description = languageNote;
        SummaryLanguageCard.Description = languageNote;
        _chatModel = new ModelPicker(ChatModelCombo, _providers, AIPurpose.Chat, () => _syncing);
        _summaryModel = new ModelPicker(SummaryModelCombo, _providers, AIPurpose.Summary, () => _syncing);
        _catchUpKeyStatus = new ApiKeyStatus(model, (Style)Resources["SuccessIconStyle"]);
        CatchUpKeyCard.Content = _catchUpKeyStatus.Element;
        _asrPicker = new DefaultEnginePicker(model, diarization: false, Resources);
        _diarizationPicker = new DefaultEnginePicker(model, diarization: true, Resources);
        TranscriptionModelHost.Children.Add(_asrPicker.Card);
        DiarizationModelHost.Children.Add(_diarizationPicker.Card);

        ChatLanguageCombo.SelectionChanged += (_, _) => OnLanguagePicked(ChatLanguageCombo);
        SummaryLanguageCombo.SelectionChanged += (_, _) => OnLanguagePicked(SummaryLanguageCombo);
        ChatContextCombo.SelectionChanged += (_, _) =>
        {
            var index = ChatContextCombo.SelectedIndex;
            if (_syncing || index < 0 || index >= _chatContextValues.Count
                || _chatContextValues[index] == _providers.ChatContextMessages) return;
            _providers.ChatContextMessages = _chatContextValues[index];
        };
        CatchUpProviderCombo.SelectionChanged += (_, _) =>
        {
            var index = CatchUpProviderCombo.SelectedIndex;
            if (_syncing || index < 0 || index >= _catchUpProviderIds.Count
                || _catchUpProviderIds[index] == ShownCatchUpProviderId(CatchUpProviders())) return;
            _providers.SetCatchUpProvider(_catchUpProviderIds[index]);
        };
        CatchUpModelCombo.SelectionChanged += (_, _) =>
        {
            var index = CatchUpModelCombo.SelectedIndex;
            if (_syncing || index < 0 || index >= _catchUpModels.Count || _catchUpModels[index] == _providers.CatchUpModel) return;
            _providers.CatchUpModel = _catchUpModels[index];
        };
        SetUpLengthCombo(ChatLengthCombo, () => _providers.ChatLength, value => _providers.ChatLength = value);
        SetUpLengthCombo(SummaryLengthCombo, () => _providers.SummaryLength, value => _providers.SummaryLength = value);
        SetUpLengthCombo(CatchUpLengthCombo, () => _providers.CatchUpLength, value => _providers.CatchUpLength = value);
        CatchUpFromStartToggle.Toggled += (_, _) =>
        {
            if (_syncing || CatchUpFromStartToggle.IsOn == _providers.CatchUpFromStart) return;
            _providers.CatchUpFromStart = CatchUpFromStartToggle.IsOn;
        };
        DefaultTemplateCombo.SelectionChanged += (_, _) =>
        {
            var index = DefaultTemplateCombo.SelectedIndex;
            if (_syncing || index < 0 || index >= _templateIds.Count || _templateIds[index] is not { } id
                || id == ShownDefaultTemplateId()) return;
            _model.ApplySettings(_model.Settings with { DefaultSummaryTemplateID = id });
        };
        AddTemplateButton.Click += (_, _) =>
            _ = EditTemplateAsync(new SummaryTemplate { Id = Guid.NewGuid().ToString().ToUpperInvariant(), Name = "", Instructions = "" });
        AddPromptButton.Click += (_, _) =>
            _ = EditPromptAsync(new SavedPrompt { Id = Guid.NewGuid().ToString().ToUpperInvariant(), Name = "", Prompt = "" });

        Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            _providers.Changed += Refresh;
            _models.StatesChanged += UpdatePickers;
            Refresh();
            UpdatePickers();
            ShowTab();
            // The saved keys read again, for the catch-up key status and the cloud engines (Changed follows).
            _ = _providers.RefreshKeysAsync();
            // The pickers offer the installed models (macOS refreshInstalledModels).
            _ = _model.RefreshModelsAsync();
        };
        Unloaded += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            _providers.Changed -= Refresh;
            _models.StatesChanged -= UpdatePickers;
            _libraryShown = false;
        };
    }

    private bool Closing => _model.IsClosing;

    private string? Tab => _model.SubTabOf(SettingsSearch.AISettings);

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.SettingsSubTab)) ShowTab();
    }

    /// <summary>
    /// The picked tab's panel, in the same frame (click first). Library chat, once it becomes shown, reads the providers,
    /// keys and models changed elsewhere again: the tabs switch by visibility, so its page's Loaded does not run then.
    /// </summary>
    private void ShowTab()
    {
        if (Closing) return;
        var tab = Tab;
        var library = tab == LibraryTab;
        FormScroller.Visibility = Show(!library);
        LibraryHost.Visibility = Show(library);
        ChatPanel.Visibility = Show(tab == ChatTab);
        SummaryPanel.Visibility = Show(tab == SummaryTab);
        CatchUpPanel.Visibility = Show(tab == CatchUpTab);
        TranscriptionPanel.Visibility = Show(tab == TranscriptionTab);

        // Called while the page is loaded only (Loaded, then the model's changes until Unloaded).
        var shown = library && _model.SettingsSection == SettingsSearch.AISettings;
        if (shown && !_libraryShown) _library.Shown();
        _libraryShown = shown;
    }

    /// <summary>Every control shows the current settings and providers.</summary>
    private void Refresh()
    {
        if (Closing) return;
        _syncing = true;
        try
        {
            _chatModel.Refresh();
            _summaryModel.Refresh();
            RefreshLanguages(ChatLanguageCombo);
            RefreshLanguages(SummaryLanguageCombo);
            RefreshChatContext();
            RefreshPromptRows();
            ChatLengthCombo.SelectedIndex = (int)_providers.ChatLength;
            SummaryLengthCombo.SelectedIndex = (int)_providers.SummaryLength;
            RefreshDefaultTemplate();
            RefreshTemplateRows();
            CatchUpLengthCombo.SelectedIndex = (int)_providers.CatchUpLength;
            RefreshCatchUp();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>The Transcription tab's pickers show the installed models, the cloud engines and the defaults.</summary>
    private void UpdatePickers()
    {
        _asrPicker.Update();
        _diarizationPicker.Update();
    }

    // Chat and summary

    /// <summary>
    /// <c>summaryLanguage</c>, one setting for summaries and answers, with the options of the AI pane's language menu
    /// (macOS <c>languagePicker</c>), plus a hand-edited code.
    /// </summary>
    private void RefreshLanguages(ComboBox combo)
    {
        var selection = _providers.SummaryLanguage;
        List<string> codes = [.. Languages.Select(l => l.Code)];
        if (!codes.Contains(selection)) codes.Add(selection);
        if (!_languageCodes.TryGetValue(combo, out var listed) || !codes.SequenceEqual(listed))
        {
            _languageCodes[combo] = listed = codes;
            combo.Items.Clear();
            foreach (var code in codes)
            {
                combo.Items.Add(Languages.FirstOrDefault(l => l.Code == code).Name is { } name ? Loc.T(name) : code);
            }
        }
        combo.SelectedIndex = listed.IndexOf(selection);
    }

    private void OnLanguagePicked(ComboBox combo)
    {
        var index = combo.SelectedIndex;
        if (_syncing || !_languageCodes.TryGetValue(combo, out var codes) || index < 0 || index >= codes.Count
            || codes[index] == _providers.SummaryLanguage) return;
        _providers.SummaryLanguage = codes[index];
    }

    /// <summary>
    /// An <see cref="AnswerLength"/> picker: Concise, Full, in the enum's order (macOS <c>lengthOptions</c>); a pick
    /// other than <paramref name="current"/> goes to <paramref name="pick"/>.
    /// </summary>
    private void SetUpLengthCombo(ComboBox combo, Func<AnswerLength> current, Action<AnswerLength> pick)
    {
        combo.Items.Add(Loc.T("Concise"));
        combo.Items.Add(Loc.T("Full"));
        combo.SelectionChanged += (_, _) =>
        {
            if (_syncing || combo.SelectedIndex < 0 || (AnswerLength)combo.SelectedIndex == current()) return;
            pick((AnswerLength)combo.SelectedIndex);
        };
    }

    /// <summary>The offered sizes, the whole chat, plus a hand-edited value (macOS <c>chatSection</c>).</summary>
    private void RefreshChatContext()
    {
        var current = _providers.ChatContextMessages;
        List<int> values = [.. AppSettings.ChatContextOptions, 0];
        if (!values.Contains(current)) values.Add(current);
        if (!values.SequenceEqual(_chatContextValues))
        {
            _chatContextValues = values;
            ChatContextCombo.Items.Clear();
            foreach (var value in values)
            {
                ChatContextCombo.Items.Add(value == 0 ? Loc.T("Whole chat") : Loc.Plural("%lld messages", value));
            }
        }
        ChatContextCombo.SelectedIndex = _chatContextValues.IndexOf(current);
    }

    // Summary templates

    /// <summary>
    /// The template new summaries use (macOS <c>defaultTemplatePicker</c>), with the choices of the Summary tab's template
    /// menu: the built-ins, then a separator and the user's own.
    /// </summary>
    private void RefreshDefaultTemplate()
    {
        var userTemplates = _model.Settings.SummaryTemplates;
        List<string?> ids = [.. SummaryTemplate.BuiltIns.Select(t => t.Id)];
        List<string> titles = [.. SummaryTemplate.BuiltIns.Select(AppViewModel.SummaryTemplateName)];
        if (userTemplates.Count > 0)
        {
            ids.Add(null);
            titles.Add("");
            ids.AddRange(userTemplates.Select(t => t.Id));
            titles.AddRange(userTemplates.Select(AppViewModel.SummaryTemplateName));
        }
        // Rebuilt only when the choices change: rebuilding closes an open list.
        if (!ids.SequenceEqual(_templateIds) || !titles.SequenceEqual(_templateTitles))
        {
            _templateIds = ids;
            _templateTitles = titles;
            DefaultTemplateCombo.Items.Clear();
            for (var i = 0; i < ids.Count; i++)
            {
                DefaultTemplateCombo.Items.Add(ids[i] is null
                    ? new ComboBoxItem
                    {
                        IsEnabled = false,
                        IsTabStop = false,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new Microsoft.UI.Xaml.Shapes.Rectangle { Style = (Style)Resources["TemplateSeparatorStyle"] },
                    }
                    : titles[i]);
            }
        }
        DefaultTemplateCombo.SelectedIndex = _templateIds.IndexOf(ShownDefaultTemplateId());
    }

    /// <summary>
    /// <c>defaultSummaryTemplateID</c>, General when this PC does not know the saved id (a template made on the other OS),
    /// so the picker shows what runs (<see cref="SummaryTemplate.Resolve"/>); the saved id is kept until the user picks.
    /// </summary>
    private string ShownDefaultTemplateId()
    {
        var settings = _model.Settings;
        var id = settings.DefaultSummaryTemplateID;
        return SummaryTemplate.BuiltIns.Concat(settings.SummaryTemplates).Any(t => t.Id == id) ? id : SummaryTemplate.GeneralID;
    }

    /// <summary>The user's own saved prompts, each with Edit and Delete, or "No saved prompts yet." (macOS <c>savedPromptsSection</c>).</summary>
    private void RefreshPromptRows()
    {
        var prompts = _model.Settings.SavedPrompts;
        List<(string Id, string Name)> rows = [.. prompts.Select(p => (p.Id, p.Name))];
        NoPromptsText.Visibility = Show(rows.Count == 0);
        if (rows.SequenceEqual(_promptRows)) return;
        _promptRows = rows;
        PromptsList.Children.Clear();
        foreach (var (id, name) in rows)
        {
            var edit = new Button { Content = Loc.T("Edit") };
            AutomationProperties.SetName(edit, $"{Loc.T("Edit")}, {name}");
            edit.Click += (_, _) =>
            {
                if (_model.Settings.SavedPrompts.FirstOrDefault(p => p.Id == id) is { } prompt) _ = EditPromptAsync(prompt);
            };
            var delete = new Button { Content = Loc.T("Delete") };
            AutomationProperties.SetName(delete, $"{Loc.T("Delete")}, {name}");
            delete.Click += (_, _) => DeletePrompt(id);
            PromptsList.Children.Add(new SettingsCard
            {
                Header = new TextBlock { Text = name, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap },
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { edit, delete } },
            });
        }
    }

    /// <summary>
    /// The saved prompt editor (macOS <c>SavedPromptEditor</c>) for <paramref name="prompt"/>, a new one (a fresh id) or a
    /// saved one: its name and text; Save is off while either is empty (trimmed) and saves them trimmed. Shown in the
    /// toolbar's dialog queue; nothing when another dialog is open.
    /// </summary>
    private async Task EditPromptAsync(SavedPrompt prompt)
    {
        if (_editingPrompt || XamlRoot is not { } root || ShowDialog is not { } show) return;
        // Fixed when the dialog opens, as on macOS.
        var isNew = !_model.Settings.SavedPrompts.Any(p => p.Id == prompt.Id);
        var nameBox = new TextBox { Header = Loc.T("Name"), Text = prompt.Name };
        var promptBox = new TextBox
        {
            Header = Loc.T("Prompt"),
            Text = prompt.Prompt,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 220,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(promptBox, ScrollBarVisibility.Auto);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = isNew ? Loc.T("New Prompt") : Loc.T("Edit Prompt"),
            Content = new StackPanel { MinWidth = 400, Spacing = 12, Children = { nameBox, promptBox } },
            PrimaryButtonText = Loc.T("Save"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        void UpdateSave() => dialog.IsPrimaryButtonEnabled =
            nameBox.Text.Trim().Length > 0 && promptBox.Text.Trim().Length > 0;
        nameBox.TextChanged += (_, _) => UpdateSave();
        promptBox.TextChanged += (_, _) => UpdateSave();
        UpdateSave();
        // The queue throws the result away: Save is read from its click.
        var saved = false;
        dialog.PrimaryButtonClick += (_, _) => saved = true;
        _editingPrompt = true;
        try
        {
            await show(dialog);
        }
        finally
        {
            _editingPrompt = false;
        }
        if (_model.IsClosing || !saved) return;
        SavePrompt(prompt with { Name = nameBox.Text.Trim(), Prompt = promptBox.Text.Trim() });
    }

    /// <summary>Replaces the saved prompt with the same id, or adds it as a new one; a new list, so the change is seen and saved.</summary>
    private void SavePrompt(SavedPrompt prompt)
    {
        var settings = _model.Settings;
        List<SavedPrompt> prompts = [.. settings.SavedPrompts];
        var index = prompts.FindIndex(p => p.Id == prompt.Id);
        if (index >= 0) prompts[index] = prompt;
        else prompts.Add(prompt);
        _model.ApplySettings(settings with { SavedPrompts = prompts });
    }

    private void DeletePrompt(string id)
    {
        var settings = _model.Settings;
        _model.ApplySettings(settings with { SavedPrompts = [.. settings.SavedPrompts.Where(p => p.Id != id)] });
    }

    /// <summary>The user's own templates, each with Edit and Delete, or "No templates yet." (macOS <c>userTemplatesSection</c>).</summary>
    private void RefreshTemplateRows()
    {
        var templates = _model.Settings.SummaryTemplates;
        List<(string Id, string Name)> rows = [.. templates.Select(t => (t.Id, t.Name))];
        NoTemplatesText.Visibility = Show(rows.Count == 0);
        if (rows.SequenceEqual(_templateRows)) return;
        _templateRows = rows;
        TemplatesList.Children.Clear();
        foreach (var (id, name) in rows)
        {
            var edit = new Button { Content = Loc.T("Edit") };
            AutomationProperties.SetName(edit, $"{Loc.T("Edit")}, {name}");
            edit.Click += (_, _) =>
            {
                if (_model.Settings.SummaryTemplates.FirstOrDefault(t => t.Id == id) is { } template) _ = EditTemplateAsync(template);
            };
            var delete = new Button { Content = Loc.T("Delete") };
            AutomationProperties.SetName(delete, $"{Loc.T("Delete")}, {name}");
            delete.Click += (_, _) => DeleteTemplate(id);
            TemplatesList.Children.Add(new SettingsCard
            {
                Header = new TextBlock { Text = name, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap },
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { edit, delete } },
            });
        }
    }

    /// <summary>
    /// The template editor (macOS <c>SummaryTemplateEditor</c>) for <paramref name="template"/>, a new one (a fresh id) or
    /// a saved one: its name and instructions; Save is off while either is empty (trimmed) and saves them trimmed. Shown
    /// in the toolbar's dialog queue; nothing when another dialog is open.
    /// </summary>
    private async Task EditTemplateAsync(SummaryTemplate template)
    {
        if (_editingTemplate || XamlRoot is not { } root || ShowDialog is not { } show) return;
        // Fixed when the dialog opens, as on macOS.
        var isNew = !_model.Settings.SummaryTemplates.Any(t => t.Id == template.Id);
        var nameBox = new TextBox
        {
            Header = Loc.T("Name"),
            PlaceholderText = Loc.T("Weekly review"),
            Text = template.Name,
        };
        var instructionsBox = new TextBox
        {
            Header = Loc.T("Instructions"),
            Description = Loc.T("The sections the summary has and what goes in each."),
            Text = template.Instructions,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 220,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(instructionsBox, ScrollBarVisibility.Auto);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = isNew ? Loc.T("New Template") : Loc.T("Edit Template"),
            Content = new StackPanel { MinWidth = 400, Spacing = 12, Children = { nameBox, instructionsBox } },
            PrimaryButtonText = Loc.T("Save"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        void UpdateSave() => dialog.IsPrimaryButtonEnabled =
            nameBox.Text.Trim().Length > 0 && instructionsBox.Text.Trim().Length > 0;
        nameBox.TextChanged += (_, _) => UpdateSave();
        instructionsBox.TextChanged += (_, _) => UpdateSave();
        UpdateSave();
        // The queue throws the result away: Save is read from its click.
        var saved = false;
        dialog.PrimaryButtonClick += (_, _) => saved = true;
        _editingTemplate = true;
        try
        {
            await show(dialog);
        }
        finally
        {
            _editingTemplate = false;
        }
        if (_model.IsClosing || !saved) return;
        SaveTemplate(template with { Name = nameBox.Text.Trim(), Instructions = instructionsBox.Text.Trim() });
    }

    /// <summary>Replaces the template with the same id, or adds it as a new one; a new list, so the change is seen and saved.</summary>
    private void SaveTemplate(SummaryTemplate template)
    {
        var settings = _model.Settings;
        List<SummaryTemplate> templates = [.. settings.SummaryTemplates];
        var index = templates.FindIndex(t => t.Id == template.Id);
        if (index >= 0) templates[index] = template;
        else templates.Add(template);
        _model.ApplySettings(settings with { SummaryTemplates = templates });
    }

    /// <summary>Removes the template; when it was the default, General becomes the default.</summary>
    private void DeleteTemplate(string id)
    {
        var settings = _model.Settings;
        _model.ApplySettings(settings with
        {
            SummaryTemplates = [.. settings.SummaryTemplates.Where(t => t.Id != id)],
            DefaultSummaryTemplateID = settings.DefaultSummaryTemplateID == id
                ? SummaryTemplate.GeneralID
                : settings.DefaultSummaryTemplateID,
        });
    }

    // Catch-up

    /// <summary>
    /// The Catch-up tab (macOS <c>catchUpSection</c>): the provider a catch-up runs on, among the usable ones outside the
    /// app ("Automatic" names what it runs, <see cref="AppViewModel.AutomaticCatchUpProvider"/>); the model of a picked
    /// one, and the key status of a picked cloud API; the notes of the provider it runs on; why none can; from the start
    /// or not.
    /// </summary>
    private void RefreshCatchUp()
    {
        var external = CatchUpProviders();
        List<string> ids = [""];
        List<string> titles = [_model.AutomaticCatchUpProvider is { } automatic
            ? WithLeavesPC(Loc.Format("Automatic (%@)", automatic.Name), automatic)
            : Loc.T("Automatic")];
        foreach (var provider in external)
        {
            ids.Add(provider.Id);
            titles.Add(WithLeavesPC(provider.Name, provider));
        }
        // Rebuilt only when the choices change: rebuilding closes an open list.
        if (!titles.SequenceEqual(_catchUpProviderTitles) || !ids.SequenceEqual(_catchUpProviderIds))
        {
            _catchUpProviderIds = ids;
            _catchUpProviderTitles = titles;
            CatchUpProviderCombo.Items.Clear();
            foreach (var title in titles) CatchUpProviderCombo.Items.Add(title);
        }
        CatchUpProviderCombo.IsEnabled = external.Count > 0;
        var pickedId = ShownCatchUpProviderId(external);
        CatchUpProviderCombo.SelectedIndex = _catchUpProviderIds.IndexOf(pickedId);

        var picked = external.FirstOrDefault(p => p.Id == pickedId);
        CatchUpModelCombo.Visibility = Show(picked is not null);
        CatchUpModelAutoText.Visibility = Show(picked is null);
        CatchUpModelCard.Description = picked is null
            ? Loc.T("The Summary model. Pick a provider above to choose another.")
            : null!; // null hides it
        if (picked is null)
        {
            // Automatic runs the Summary model: shown, not picked (macOS automaticCatchUpModelLabel).
            var automaticModel = _model.CatchUpProvider is { } runs ? _model.CatchUpModel(runs) : "";
            CatchUpModelAutoText.Text = automaticModel.Length == 0
                ? Loc.T("Automatic")
                : Loc.Format("Automatic (%@)", automaticModel);
        }
        else
        {
            // Its models without a CLI's own default ("Automatic" covers it), then the saved pick when no longer listed.
            var saved = _providers.CatchUpModel;
            List<string> models = ["", .. picked.Models.Where(m => m.Length > 0)];
            if (!models.Contains(saved)) models.Add(saved);
            if (!models.SequenceEqual(_catchUpModels))
            {
                _catchUpModels = models;
                CatchUpModelCombo.Items.Clear();
                foreach (var model in models) CatchUpModelCombo.Items.Add(model.Length == 0 ? Loc.T("Automatic") : model);
            }
            CatchUpModelCombo.SelectedIndex = _catchUpModels.IndexOf(saved);
        }
        var pickedCloud = picked is { Kind: AIProviderKind.Cloud } ? _providers.Config(picked.Id) : null;
        CatchUpKeyCard.Visibility = Show(pickedCloud is not null);
        if (pickedCloud is not null)
        {
            CatchUpKeyCard.Header = picked!.Name;
            _catchUpKeyStatus.Update(pickedCloud);
        }

        var runsOn = _model.CatchUpProvider;
        CatchUpLeavesText.Text = runsOn?.LeavesPCNote ?? "";
        CatchUpLeavesRow.Visibility = Show(runsOn?.LeavesPCNote is not null);
        CatchUpContainmentText.Text = runsOn?.ContainmentNote ?? "";
        CatchUpContainmentRow.Visibility = Show(runsOn?.ContainmentNote is not null);
        CatchUpNoProviderText.Visibility = Show(external.Count == 0);
        CatchUpFromStartToggle.IsOn = _providers.CatchUpFromStart;
    }

    /// <summary>The usable providers outside the app, as <see cref="AppViewModel.CatchUpProvider"/> filters them.</summary>
    private List<AIProviderInfo> CatchUpProviders() =>
        [.. _providers.AIProviders.Where(p => p.Kind != AIProviderKind.InApp && p.UnavailableReason is null)];

    /// <summary>The picked provider, "" (Automatic) when it is not usable now, as a catch-up then runs on Automatic's.</summary>
    private string ShownCatchUpProviderId(List<AIProviderInfo> external)
    {
        var id = _model.Settings.CatchUpProviderID;
        return external.Any(p => p.Id == id) ? id : "";
    }

    /// <summary>The model menu's "(leaves this PC)" after <paramref name="title"/> when <paramref name="provider"/>'s data does.</summary>
    private static string WithLeavesPC(string title, AIProviderInfo provider) =>
        provider.LeavesPC ? Loc.Format("%@ (leaves this PC)", title) : title;

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// A purpose's default model in a combo box (macOS <c>AIModelPicker</c>), with the choices of the AI
    /// pane's model menu that can run now: the in-app models first, then each host's listed models, then the providers
    /// whose data leaves this PC; what runs now is added to its provider when not listed, so the box always shows it.
    /// "No AI model" (the placeholder) while no provider can run.
    /// </summary>
    private sealed class ModelPicker
    {
        private readonly ComboBox _combo;
        private readonly ProvidersViewModel _providers;
        private readonly Func<bool> _isSyncing;
        private List<(AIProviderInfo Provider, string Model)> _choices = [];
        /// <summary>The choices' titles as listed: the list is rebuilt only when they change (rebuilding closes it).</summary>
        private List<string> _titles = [];

        public ModelPicker(ComboBox combo, ProvidersViewModel providers, AIPurpose purpose, Func<bool> isSyncing)
        {
            _combo = combo;
            _providers = providers;
            Purpose = purpose;
            _isSyncing = isSyncing;
            combo.SelectionChanged += (_, _) => OnPicked();
        }

        public AIPurpose Purpose { get; }

        public void Refresh()
        {
            var current = _providers.CurrentAIProvider(Purpose);
            var currentModel = current is null ? null : _providers.AIModelFor(current, Purpose);
            var usable = _providers.AIProviders.Where(p => p.UnavailableReason is null).ToList();
            var ordered = usable.Where(p => p.Kind == AIProviderKind.InApp)
                .Concat(usable.Where(p => p.Kind != AIProviderKind.InApp && !p.LeavesPC))
                .Concat(usable.Where(p => p.LeavesPC));
            List<(AIProviderInfo Provider, string Model)> choices = [];
            List<string> titles = [];
            foreach (var provider in ordered)
            {
                var isCurrent = provider.Id == current?.Id;
                if (provider.Kind == AIProviderKind.InApp)
                {
                    choices.Add((provider, isCurrent ? currentModel! : provider.DefaultModel));
                    titles.Add(provider.Name);
                    continue;
                }
                List<string> ids = [.. provider.Models];
                if (isCurrent && !ids.Contains(currentModel!)) ids.Add(currentModel!);
                var name = provider.LeavesPC ? Loc.Format("%@ (leaves this PC)", provider.Name) : provider.Name;
                foreach (var id in ids)
                {
                    choices.Add((provider, id));
                    titles.Add($"{name} · {(id.Length == 0 ? Loc.T("Default") : id)}");
                }
            }
            if (!titles.SequenceEqual(_titles))
            {
                _titles = titles;
                _combo.Items.Clear();
                foreach (var title in titles) _combo.Items.Add(title);
            }
            _choices = choices;
            _combo.IsEnabled = choices.Count > 0;
            _combo.SelectedIndex = current is null ? -1 : choices.FindIndex(c => c.Provider.Id == current.Id && c.Model == currentModel);
        }

        private void OnPicked()
        {
            var index = _combo.SelectedIndex;
            if (_isSyncing() || index < 0 || index >= _choices.Count) return;
            var (provider, model) = _choices[index];
            var current = _providers.CurrentAIProvider(Purpose);
            if (current?.Id == provider.Id && _providers.AIModelFor(current, Purpose) == model) return;
            _providers.SetAIModel(model, provider, Purpose);
        }
    }
}
