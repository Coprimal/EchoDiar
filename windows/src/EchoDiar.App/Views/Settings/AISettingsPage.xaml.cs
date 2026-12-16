using System.ComponentModel;
using System.Text;
using CommunityToolkit.WinUI.Controls;
using EchoDiar.AI;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EchoDiar.App.Views;

/// <summary>
/// Settings › AI Settings (macOS AISettingsView.swift), the Chat, Summary, Catch-up and Library chat inner
/// tabs; the title bar picks the tab (<see cref="AppViewModel.SubTabOf"/>). Chat and Summary each pick their own default
/// model (macOS <c>AIModelPicker</c>, <see cref="AIPurpose"/>) and share the AI answer language; Chat also has the chat
/// context and the user's own saved prompts, each edited in a dialog shown in the toolbar's dialog queue (macOS
/// <c>SavedPromptEditor</c>) and saved with <see cref="AppViewModel.ApplySettings"/>. Summary also has the default summary
/// template and the user's own templates, edited the same way (macOS <c>SummaryTemplateEditor</c>).
/// Catch-up is where "Catch up" runs while recording. Chat, Summary and Catch-up end with the custom system prompts
/// (macOS <c>CustomPromptSection</c>, <see cref="CustomPromptSection"/>), edited in a dialog in the same queue
/// (<see cref="ShowCustomPromptEditorAsync"/>); while the summary one is on and not blank, Summary length and Default
/// template are off. A card under each model opens AI Providers (macOS
/// <c>AIProvidersLinkRow</c>). Library chat is the RAG page (<see cref="RAGSettingsPage"/>), whose
/// providers and keys changed elsewhere are picked up each time it is shown (macOS RAGSettingsView <c>shown</c>). Every
/// change goes through <see cref="ProvidersViewModel"/> and is saved after the settings delay.
/// </summary>
public sealed partial class AISettingsPage : UserControl
{
    // macOS ids (SettingsTab.aiSettings.subTabs).
    public const string ChatTab = "chat";
    public const string SummaryTab = "summary";
    public const string CatchUpTab = "catchUp";
    public const string LibraryTab = "library";

    /// <summary>macOS <c>SettingsTab.aiSettings.subTabs</c>.</summary>
    public static IReadOnlyList<SettingsSubTab> SubTabs { get; } =
    [
        new(ChatTab, "Chat"),
        new(SummaryTab, "Summary"),
        new(CatchUpTab, "Catch-up"),
        new(LibraryTab, "Library chat"),
    ];

    /// <summary>The searchable rows (macOS SettingsSearch.swift, AI Settings), each the Tag of its element.</summary>
    public static IReadOnlyList<SettingsEntry> SearchEntries { get; } =
    [
        new("Chat model", ["chat", "questions", "LLM", "default model", "library chat"], ChatTab),
        new("Chat context", ["chat", "history", "context", "messages", "memory"], ChatTab),
        new("Answer length", ["chat", "concise", "full", "short", "detail", "verbose"], ChatTab),
        new("AI answer language", ["language", "output language", "answers", "summaries"], ChatTab),
        new("Custom prompt", [.. CustomPromptWords, "chat", "questions"], ChatTab),
        new("Summary model", ["summary", "summaries", "LLM", "default model"], SummaryTab),
        new("Summary length", ["summary", "brief", "concise", "full", "short", "detail", "verbose"], SummaryTab),
        new("Default template", ["template", "templates", "summary", "sections", "meeting type"], SummaryTab),
        new("Your templates",
            ["template", "templates", "custom template", "add template", "edit template", "instructions", "summary"],
            SummaryTab),
        new("AI answer language", ["language", "output language", "answers", "summaries"], SummaryTab),
        new("Custom prompt", [.. CustomPromptWords, "summary", "summaries"], SummaryTab),
        new("Catch-up", ["catch up", "live summary", "recording", "meeting so far"], CatchUpTab),
        new("Catch-up provider", ["catch up", "live summary", "cloud", "CLI", "local server", "live chat"], CatchUpTab),
        new("Catch-up model", ["catch up", "live summary", "LLM"], CatchUpTab),
        new("Catch-up length", ["catch up", "live chat", "concise", "full", "short", "detail", "verbose"], CatchUpTab),
        new("Re-summarize from the start each time", ["catch up", "incremental", "whole recording", "from start"], CatchUpTab),
        new("Custom catch-up prompt", [.. CustomPromptWords, "catch up", "live summary"], CatchUpTab),
        new("Custom live chat prompt", [.. CustomPromptWords, "live chat", "questions", "while recording"], CatchUpTab),
        .. RAGSettingsPage.SearchEntries,
    ];

    /// <summary>
    /// The words for every "Custom prompt" section of AI Settings (macOS <c>customPromptWords</c>). A getter, not a field:
    /// <see cref="RAGSettingsPage.SearchEntries"/> reads it while this type's statics may still be initializing.
    /// </summary>
    internal static string[] CustomPromptWords => ["system prompt", "instructions", "custom prompt", "override", "own prompt"];

    private readonly AppViewModel _model;
    private readonly ProvidersViewModel _providers;

    /// <summary>Library chat's page, shown on its tab.</summary>
    private readonly RAGSettingsPage _library;

    private readonly ModelPicker _chatModel;
    private readonly ModelPicker _summaryModel;

    /// <summary>A picked cloud catch-up provider's key status.</summary>
    private readonly ApiKeyStatus _catchUpKeyStatus;

    /// <summary>The controls are being set from the settings: their change events are not the user's.</summary>
    private bool _syncing;

    /// <summary>Library chat showed at the last check: it is refreshed when it becomes shown (macOS <c>onChange(of: shown)</c>).</summary>
    private bool _libraryShown;

    /// <summary>Each language box's codes as listed, rebuilt only when these change.</summary>
    private readonly Dictionary<ComboBox, List<string>> _languageCodes = [];

    /// <summary>Each length box's values as listed.</summary>
    private readonly Dictionary<ComboBox, AnswerLength[]> _lengthValues = [];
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

    /// <summary>The custom prompts of the Chat, Summary and Catch-up tabs (macOS <c>CustomPromptSection</c>).</summary>
    private readonly List<CustomPromptSection> _customPrompts = [];

    /// <summary>A custom prompt editor is up.</summary>
    private bool _editingCustomPrompt;

    private Func<ContentDialog, Task<bool>>? _showDialog;

    /// <summary>
    /// Shows the template, saved prompt and custom prompt editors in the toolbar's dialog queue; false when another dialog
    /// is open. Passed on to Library chat's page, made before this is set (the page's object initializer).
    /// </summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog
    {
        get => _showDialog;
        set
        {
            _showDialog = value;
            _library.ShowDialog = value;
        }
    }

    public AISettingsPage(AppViewModel model)
    {
        _model = model;
        _providers = model.ProvidersModel;
        InitializeComponent();
        _library = new RAGSettingsPage(model);
        LibraryHost.Children.Add(_library);
        var languageNote = Loc.T("Auto = the transcript's language for summaries and suggested prompts, the question's language for typed questions.");
        ChatLanguageCard.Description = languageNote;
        SummaryLanguageCard.Description = languageNote;
        _chatModel = new ModelPicker(ChatModelCombo, _providers, AIPurpose.Chat, () => _syncing);
        _summaryModel = new ModelPicker(SummaryModelCombo, _providers, AIPurpose.Summary, () => _syncing);
        _catchUpKeyStatus = new ApiKeyStatus(model, (Style)Resources["SuccessIconStyle"]);
        CatchUpKeyCard.Content = _catchUpKeyStatus.Element;
        foreach (var button in new[] { ChatProvidersButton, SummaryProvidersButton, CatchUpProvidersButton })
        {
            button.Click += (_, _) => _model.OpenSettings(SettingsSearch.Providers);
        }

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
        SetUpLengthCombo(ChatLengthCombo, [AnswerLength.Concise, AnswerLength.Full],
            () => _providers.ChatLength, value => _providers.ChatLength = value);
        SetUpLengthCombo(SummaryLengthCombo, [AnswerLength.Brief, AnswerLength.Concise, AnswerLength.Full],
            () => _providers.SummaryLength, value => _providers.SummaryLength = value);
        SetUpLengthCombo(CatchUpLengthCombo, [AnswerLength.Concise, AnswerLength.Full],
            () => _providers.CatchUpLength, value => _providers.CatchUpLength = value);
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
        AddCustomPrompts();

        Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            _providers.Changed += Refresh;
            Refresh();
            ShowTab();
            // The saved keys read again, for the catch-up key status and the cloud engines (Changed follows).
            _ = _providers.RefreshKeysAsync();
            // The installed models read again: the in-app models the pickers offer follow them (ProvidersViewModel).
            _ = _model.RefreshModelsAsync();
        };
        Unloaded += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            _providers.Changed -= Refresh;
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
            RefreshLength(ChatLengthCombo, _providers.ChatLength);
            RefreshLength(SummaryLengthCombo, _providers.SummaryLength);
            RefreshDefaultTemplate();
            RefreshTemplateRows();
            RefreshLength(CatchUpLengthCombo, _providers.CatchUpLength);
            RefreshCatchUp();
            RefreshCustomPrompts();
        }
        finally
        {
            _syncing = false;
        }
    }

    // Chat and summary

    /// <summary>
    /// <c>summaryLanguage</c>, one setting for summaries and answers, with the options of the AI pane's language menu
    /// (macOS <c>languagePicker</c>), plus a hand-edited code.
    /// </summary>
    private void RefreshLanguages(ComboBox combo)
    {
        var selection = _providers.SummaryLanguage;
        List<string> codes = [.. LanguageOptions.Groups(selection, [], LanguageOptions.AILanguages).SelectMany(g => g)];
        if (!_languageCodes.TryGetValue(combo, out var listed) || !codes.SequenceEqual(listed))
        {
            _languageCodes[combo] = listed = codes;
            combo.Items.Clear();
            foreach (var code in codes) combo.Items.Add(LanguageOptions.AIName(code));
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
    /// An <see cref="AnswerLength"/> picker listing <paramref name="values"/> in order (macOS: Brief, then
    /// <c>lengthOptions</c> Concise, Full, for the summary picker only); a pick other than <paramref name="current"/>
    /// goes to <paramref name="pick"/>.
    /// </summary>
    private void SetUpLengthCombo(ComboBox combo, AnswerLength[] values, Func<AnswerLength> current,
        Action<AnswerLength> pick)
    {
        _lengthValues[combo] = values;
        foreach (var value in values) combo.Items.Add(LengthTitle(value));
        combo.SelectionChanged += (_, _) =>
        {
            var index = combo.SelectedIndex;
            if (_syncing || index < 0 || index >= values.Length || values[index] == current()) return;
            pick(values[index]);
        };
    }

    /// <summary>Selects <paramref name="value"/>, or Concise when the box does not list it (a hand-edited value).</summary>
    private void RefreshLength(ComboBox combo, AnswerLength value)
    {
        var values = _lengthValues[combo];
        var index = Array.IndexOf(values, value);
        combo.SelectedIndex = index >= 0 ? index : Array.IndexOf(values, AnswerLength.Concise);
    }

    /// <summary>Literal <c>Loc.T</c> calls, so the strings check sees each title.</summary>
    private static string LengthTitle(AnswerLength value) => value switch
    {
        AnswerLength.Brief => Loc.T("Brief"),
        AnswerLength.Full => Loc.T("Full"),
        _ => Loc.T("Concise"),
    };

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

    // Custom prompts

    /// <summary>
    /// The custom prompt sections (macOS <c>CustomPromptSection</c>), placed as on macOS: Chat and Summary after their
    /// lists, Catch-up's two after its settings. Each starter is EchoDiar's own prompt for the feature from the current
    /// settings, as macOS builds it.
    /// </summary>
    private void AddCustomPrompts()
    {
        var chat = new CustomPromptSection(
            _model, Resources, "Custom prompt", Loc.T("Custom prompt"),
            Loc.T("Your own instructions for questions in the Chat tab, in place of EchoDiar's."),
            Loc.T("Your prompt replaces EchoDiar's meeting chat prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt."),
            Loc.Format("The meeting arrives in the user message in a %@ block, after its summary in a %@ block when there is one. Each question arrives on a line of its own, as %@ followed by the question.",
                "<transcript>", "<summary>", "Question:"),
            Loc.T("While your prompt is on, Answer length and AI answer language do not apply to meeting chat."),
            prompts => prompts.Chat, (prompts, prompt) => prompts with { Chat = prompt },
            () =>
            {
                var settings = _model.Settings;
                return PromptBuilder.QuestionSystemPrompt(OutputLanguage.Answer(settings.SummaryLanguage), settings.ChatLength);
            },
            EditCustomPromptAsync);
        var summary = new CustomPromptSection(
            _model, Resources, "Custom prompt", Loc.T("Custom prompt"),
            Loc.T("Your own instructions for new summaries, in place of EchoDiar's."),
            Loc.T("Your prompt replaces EchoDiar's summary prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt."),
            Loc.Format("The meeting arrives in the user message in a %@ block. For a long recording, notes on its parts made by EchoDiar's note-taking step arrive in a %@ block instead. Your own notes on the meeting follow in a %@ block when there are any.",
                "<transcript>", "<notes>", "<user_notes>"),
            Loc.T("While your prompt is on, Summary length and Default template are turned off, and AI answer language does not apply to summaries."),
            prompts => prompts.Summary, (prompts, prompt) => prompts with { Summary = prompt },
            () =>
            {
                var settings = _model.Settings;
                return PromptBuilder.SummarySystemPrompt(
                    settings.SummaryLanguage, settings.SummaryLength,
                    SummaryTemplate.Resolve(settings.DefaultSummaryTemplateID, settings.SummaryTemplates));
            },
            EditCustomPromptAsync);
        var catchUp = new CustomPromptSection(
            _model, Resources, "Custom catch-up prompt", Loc.T("Custom catch-up prompt"),
            Loc.T("Your own instructions for catch-ups, in place of EchoDiar's."),
            Loc.T("Your prompt replaces EchoDiar's catch-up prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt."),
            Loc.Format("The lines to cover arrive in the user message in a %@ block, after the previous catch-up in a %@ block and the lines just before it in a %@ block when there is one.",
                "<transcript>", "<previous_catch_up>", "<context>"),
            Loc.T("While your prompt is on, Catch-up length and AI answer language do not apply to catch-ups."),
            prompts => prompts.CatchUp, (prompts, prompt) => prompts with { CatchUp = prompt },
            () =>
            {
                var settings = _model.Settings;
                return PromptBuilder.CatchUpSystemPrompt(
                    OutputLanguage.CatchUp(settings.SummaryLanguage, _model.RecordingLanguage), settings.CatchUpLength);
            },
            EditCustomPromptAsync);
        var liveChat = new CustomPromptSection(
            _model, Resources, "Custom live chat prompt", Loc.T("Custom live chat prompt"),
            Loc.T("Your own instructions for questions in the Chat tab while recording, in place of EchoDiar's."),
            Loc.T("Your prompt replaces EchoDiar's live chat prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt."),
            Loc.Format("The live transcript arrives in the user message in a %@ block, after the earlier catch-ups in a %@ block when there are any. Each question arrives as %@ followed by the question, just after a line %@ with the time elapsed.",
                "<transcript>", "<catch_ups>", "Question:", "Now: [mm:ss]"),
            Loc.T("While your prompt is on, Catch-up length and AI answer language do not apply to questions while recording."),
            prompts => prompts.LiveChat, (prompts, prompt) => prompts with { LiveChat = prompt },
            () =>
            {
                var settings = _model.Settings;
                return PromptBuilder.LiveQuestionSystemPrompt(OutputLanguage.Answer(settings.SummaryLanguage), settings.CatchUpLength);
            },
            EditCustomPromptAsync);
        ChatCustomPromptHost.Children.Add(chat.Element);
        SummaryCustomPromptHost.Children.Add(summary.Element);
        CatchUpCustomPromptsHost.Children.Add(catchUp.Element);
        CatchUpCustomPromptsHost.Children.Add(liveChat.Element);
        _customPrompts.AddRange([chat, summary, catchUp, liveChat]);
    }

    /// <summary>
    /// The sections show the settings; Summary length and Default template are off while the custom summary prompt is on
    /// and not blank (macOS <c>customSummaryPromptActive</c>).
    /// </summary>
    private void RefreshCustomPrompts()
    {
        foreach (var section in _customPrompts) section.Refresh();
        var summaryCustom = _model.Settings.CustomPrompts.Summary.Active is not null;
        SummaryLengthCombo.IsEnabled = !summaryCustom;
        DefaultTemplateCombo.IsEnabled = !summaryCustom;
    }

    /// <summary>
    /// <paramref name="section"/>'s editor in the toolbar's dialog queue; its text is saved on Save. Nothing when another
    /// custom prompt editor, or another dialog, is open.
    /// </summary>
    private async Task EditCustomPromptAsync(CustomPromptSection section)
    {
        if (_editingCustomPrompt || XamlRoot is not { } root || ShowDialog is not { } show) return;
        string? text;
        _editingCustomPrompt = true;
        try
        {
            text = await ShowCustomPromptEditorAsync(root, show, section.Title, section.Prompt.Text, section.Starter);
        }
        finally
        {
            _editingCustomPrompt = false;
        }
        if (_model.IsClosing || text is null) return;
        section.Save(text);
    }

    /// <summary>
    /// A custom prompt's editor (macOS <c>CustomPromptEditor</c>), shown with <paramref name="show"/> (a page's dialog
    /// queue): <paramref name="text"/> in a monospaced box, "Start from EchoDiar's prompt" (replaces the text with
    /// <paramref name="starter"/>'s), and Save, off while the text is longer than <see cref="CustomPrompt.MaxBytes"/> UTF-8
    /// bytes. The text as typed on Save, line breaks as \n (<see cref="CustomPrompt.Active"/> trims it), null on Cancel or when the queue
    /// did not show it.
    /// </summary>
    internal static async Task<string?> ShowCustomPromptEditorAsync(XamlRoot root, Func<ContentDialog, Task<bool>> show,
        string title, string text, Func<string> starter)
    {
        var box = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            IsSpellCheckEnabled = false,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Height = 320,
        };
        AutomationProperties.SetName(box, title);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var tooLong = new TextBlock
        {
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var critical) && critical is Brush brush)
            tooLong.Foreground = brush;
        var starterButton = new Button { Content = Loc.T("Start from EchoDiar's prompt") };
        starterButton.Click += (_, _) => box.Text = PromptBuilder.EditorText(starter());
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = title,
            Content = new StackPanel { MinWidth = 480, Spacing = 12, Children = { box, tooLong, starterButton } },
            PrimaryButtonText = Loc.T("Save"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        void Update()
        {
            var bytes = Encoding.UTF8.GetByteCount(box.Text);
            var over = bytes > CustomPrompt.MaxBytes;
            dialog.IsPrimaryButtonEnabled = !over;
            tooLong.Visibility = Show(over);
            tooLong.Text = over
                ? Loc.Format("Too long: %lld of %lld bytes. EchoDiar's limit keeps room for the meeting in small models.",
                    bytes, CustomPrompt.MaxBytes)
                : "";
        }
        box.TextChanged += (_, _) => Update();
        Update();
        // The queue throws the result away: Save is read from its click.
        var saved = false;
        dialog.PrimaryButtonClick += (_, _) => saved = true;
        await show(dialog);
        // As typed (not trimmed), with the TextBox's \r line breaks stored as \n, as macOS stores them.
        return saved ? AppViewModel.NormalizedNotes(box.Text) : null;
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
    /// "No AI model" (the placeholder) while no provider can run. For <see cref="AIPurpose.Organize"/> (Settings ›
    /// Organize), "None" comes first and is shown while no usable provider is picked (organizing never falls back to
    /// another provider); picking it runs <c>clear</c>.
    /// </summary>
    internal sealed class ModelPicker
    {
        private readonly ComboBox _combo;
        private readonly ProvidersViewModel _providers;
        private readonly Func<bool> _isSyncing;
        private readonly Action? _clear;
        private List<(AIProviderInfo Provider, string Model)> _choices = [];
        /// <summary>The choices' titles as listed: the list is rebuilt only when they change (rebuilding closes it).</summary>
        private List<string> _titles = [];

        /// <param name="clear">For <see cref="AIPurpose.Organize"/>: clears the picked provider and model ("None").</param>
        public ModelPicker(ComboBox combo, ProvidersViewModel providers, AIPurpose purpose, Func<bool> isSyncing, Action? clear = null)
        {
            _combo = combo;
            _providers = providers;
            Purpose = purpose;
            _isSyncing = isSyncing;
            _clear = clear;
            combo.SelectionChanged += (_, _) => OnPicked();
        }

        public AIPurpose Purpose { get; }

        /// <summary>The box starts with "None" (macOS <c>AIModelPicker</c> for <c>.organize</c>).</summary>
        private bool HasNone => Purpose == AIPurpose.Organize;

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
            if (HasNone) titles.Insert(0, Loc.T("None"));
            if (!titles.SequenceEqual(_titles))
            {
                _titles = titles;
                _combo.Items.Clear();
                foreach (var title in titles) _combo.Items.Add(title);
            }
            _choices = choices;
            _combo.IsEnabled = HasNone || choices.Count > 0;
            var index = current is null ? -1 : choices.FindIndex(c => c.Provider.Id == current.Id && c.Model == currentModel);
            // With "None" first, nothing picked (-1) selects it.
            _combo.SelectedIndex = HasNone ? index + 1 : index;
        }

        private void OnPicked()
        {
            var index = _combo.SelectedIndex;
            if (_isSyncing() || index < 0) return;
            if (HasNone)
            {
                if (index == 0)
                {
                    if (_providers.CurrentAIProvider(Purpose) is not null) _clear?.Invoke();
                    return;
                }
                index--;
            }
            if (index >= _choices.Count) return;
            var (provider, model) = _choices[index];
            var current = _providers.CurrentAIProvider(Purpose);
            if (current?.Id == provider.Id && _providers.AIModelFor(current, Purpose) == model) return;
            _providers.SetAIModel(model, provider, Purpose);
        }
    }
}

/// <summary>
/// One AI feature's custom system prompt (macOS <c>CustomPromptSection</c>), made in code for AI Settings' tabs and
/// Library chat: its title and description, "Use my own prompt", a preview of its first non-blank line with Edit… (the
/// page opens the editor, <see cref="AISettingsPage.ShowCustomPromptEditorAsync"/>), then the warning, where the data
/// arrives, the output formats and the settings that stop applying. The texts come localized; the toggle's card is tagged
/// with the English title of its search entry. Every change is saved with <see cref="AppViewModel.ApplySettings"/>.
/// </summary>
internal sealed class CustomPromptSection
{
    private readonly AppViewModel _model;
    private readonly Func<CustomPrompts, CustomPrompt> _get;
    private readonly Func<CustomPrompts, CustomPrompt, CustomPrompts> _set;
    private readonly ToggleSwitch _toggle = new();
    private readonly TextBlock _firstLine = new()
    {
        MaxLines = 1,
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _empty;

    /// <summary>The toggle is being set from the settings: its change event is not the user's.</summary>
    private bool _syncing;

    /// <param name="resources">The page's resources: SectionDescriptionStyle, NoteStyle and NoticeIconStyle.</param>
    /// <param name="tag">The English title of the section's search entry.</param>
    /// <param name="edit">Opens the editor for this section (the page's dialog queue and its "editing" flag).</param>
    public CustomPromptSection(
        AppViewModel model, ResourceDictionary resources, string tag, string title, string description, string warning,
        string dataTags, string note, Func<CustomPrompts, CustomPrompt> get,
        Func<CustomPrompts, CustomPrompt, CustomPrompts> set, Func<string> starter, Func<CustomPromptSection, Task> edit)
    {
        _model = model;
        _get = get;
        _set = set;
        Title = title;
        Starter = starter;

        var useOwn = Loc.T("Use my own prompt");
        AutomationProperties.SetName(_toggle, $"{useOwn}, {title}");
        _toggle.Toggled += (_, _) =>
        {
            if (_syncing || _toggle.IsOn == Prompt.IsOn) return;
            Apply(Prompt with { IsOn = _toggle.IsOn });
        };
        _empty = new TextBlock
        {
            Style = (Style)resources["SectionDescriptionStyle"],
            Text = Loc.T("Empty: EchoDiar's prompt is used."),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var editButton = new Button { Content = Loc.T("Edit…") };
        AutomationProperties.SetName(editButton, $"{Loc.T("Edit…")}, {title}");
        editButton.Click += (_, _) => _ = edit(this);

        TextBlock Note(string text) => new() { Style = (Style)resources["NoteStyle"], Text = text };
        var warningRow = new Grid { ColumnSpacing = 8 };
        warningRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        warningRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        warningRow.Children.Add(new FontIcon { Style = (Style)resources["NoticeIconStyle"], Glyph = "\uE7BA" });
        var warningText = Note(warning);
        Grid.SetColumn(warningText, 1);
        warningRow.Children.Add(warningText);
        var formats = Loc.Format(
            "The action-item checklist (%@), clickable %@ timestamps and %@ citations work only if your prompt asks for those formats.",
            "- [ ] owner - task - due date", "[mm:ss]", "[n mm:ss]");

        Element = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new StackPanel
                {
                    Margin = new Thickness(1, 24, 0, 4),
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Style = Application.Current.Resources["BodyStrongTextBlockStyle"] as Style, Text = title },
                        new TextBlock { Style = (Style)resources["SectionDescriptionStyle"], Text = description },
                    },
                },
                new SettingsCard { Header = useOwn, Content = _toggle, Tag = tag },
                new SettingsCard { Header = new Grid { Children = { _firstLine, _empty } }, Content = editButton },
                new StackPanel
                {
                    Margin = new Thickness(1, 4, 0, 0),
                    Spacing = 4,
                    Children = { warningRow, Note(dataTags), Note(formats), Note(note) },
                },
            },
        };
    }

    /// <summary>The section's title, as shown (the editor's title).</summary>
    public string Title { get; }

    /// <summary>EchoDiar's own prompt for the feature, built from the current settings.</summary>
    public Func<string> Starter { get; }

    public StackPanel Element { get; }

    /// <summary>The feature's prompt in the current settings.</summary>
    public CustomPrompt Prompt => _get(_model.Settings.CustomPrompts);

    /// <summary>The toggle and the preview show the settings.</summary>
    public void Refresh()
    {
        var prompt = Prompt;
        _syncing = true;
        try
        {
            _toggle.IsOn = prompt.IsOn;
        }
        finally
        {
            _syncing = false;
        }
        var line = FirstLine(prompt.Text);
        _firstLine.Text = line ?? "";
        _firstLine.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        _empty.Visibility = line is null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Saves <paramref name="text"/> as typed.</summary>
    public void Save(string text) => Apply(Prompt with { Text = text });

    private void Apply(CustomPrompt prompt)
    {
        var settings = _model.Settings;
        _model.ApplySettings(settings with { CustomPrompts = _set(settings.CustomPrompts, prompt) });
    }

    /// <summary>The first non-blank line of <paramref name="text"/>, trimmed (TextBox lines end in \r); null when blank.</summary>
    private static string? FirstLine(string text) =>
        text.Split(['\r', '\n']).Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
}
